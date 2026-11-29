using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Sakana.Infrastructure;

/// <summary>
/// Dual-layer Windows secret vault combining:
/// 1. A per-user 256-bit random vault KEK stored in Windows Credential Manager (advapi32 CredWriteW/CredReadW).
/// 2. Windows DPAPI (CurrentUser scope, CRYPTPROTECT_UI_FORBIDDEN) using that KEK as additional entropy.
/// 3. Owner-only NTFS ACLs (CurrentUser + SYSTEM, protected DACL) on sensitive directories/files.
/// 4. Explicit plaintext buffer zeroization and transparent migration from legacy no-entropy DPAPI blobs.
/// </summary>
public sealed class WindowsSecureVault
{
    private const int CryptProtectUiForbidden = 0x1;
    private const uint CredTypeGeneric = 1;
    private const uint CredPersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;
    private const int MaximumEncryptedBytes = 4 * 1024 * 1024;
    private const uint TokenQuery = 0x0008;
    private const int TokenUserInfoClass = 1;
    private const uint SddlRevision1 = 1;
    private const uint SeFileObject = 1;
    private const uint DaclSecurityInformation = 0x00000004;
    private const uint ProtectedDaclSecurityInformation = 0x80000000;

    public const string DefaultCredentialManagerTarget = "SakanaLauncher:VaultEntropy:v2";
    private static readonly byte[] FallbackDomainEntropy = SHA256.HashData("SakanaLauncher:DPAPI:FallbackEntropy:v2"u8);

    private readonly string _filePath;
    private readonly string _description;
    private readonly string? _credentialManagerTarget;
    private readonly SemaphoreSlim _ioLock = new(1, 1);

    public WindowsSecureVault(
        string directoryPath,
        string fileName,
        string description,
        string? credentialManagerTarget = DefaultCredentialManagerTarget)
    {
        Directory.CreateDirectory(directoryPath);
        TryRestrictPathToCurrentUser(directoryPath);
        _filePath = Path.Combine(directoryPath, fileName);
        _description = description;
        _credentialManagerTarget = string.IsNullOrWhiteSpace(credentialManagerTarget) ? null : credentialManagerTarget;
    }

    public string FilePath => _filePath;

    public async Task<string?> ReadAsync(CancellationToken cancellationToken = default)
    {
        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_filePath))
            {
                return null;
            }

            byte[] encrypted;
            await using (var stream = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                4096, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                if (stream.Length is <= 0 or > MaximumEncryptedBytes)
                {
                    throw new InvalidDataException("The encrypted vault has an invalid size.");
                }

                encrypted = new byte[(int)stream.Length];
                await stream.ReadExactlyAsync(encrypted, cancellationToken).ConfigureAwait(false);
            }

            var entropy = GetVaultEntropy(allowCreate: false);
            byte[] plaintext;
            var migratedFromLegacy = false;
            try
            {
                plaintext = Unprotect(encrypted, entropy ?? FallbackDomainEntropy);
            }
            catch (CryptographicException)
            {
                // Existing vaults may use the old fallback entropy or legacy DPAPI without entropy.
                plaintext = UnprotectLegacy(encrypted, tryFallbackEntropy: entropy is not null);
                migratedFromLegacy = true;
            }
            finally
            {
                if (entropy is not null) CryptographicOperations.ZeroMemory(entropy);
            }

            try
            {
                var value = Encoding.UTF8.GetString(plaintext);
                if (migratedFromLegacy)
                {
                    try
                    {
                        await WriteLockedAsync(plaintext, cancellationToken).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Keep read resilient if disk is momentarily busy during migration.
                    }
                }

                return value;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task WriteAsync(string value, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(value);
        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var plaintext = Encoding.UTF8.GetBytes(value);
            try
            {
                await WriteLockedAsync(plaintext, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(_filePath))
            {
                File.Delete(_filePath);
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private async Task WriteLockedAsync(byte[] plaintext, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(_filePath)!;
        Directory.CreateDirectory(directory);
        TryRestrictPathToCurrentUser(directory);

        var entropy = GetVaultEntropy(allowCreate: true)!;
        byte[]? encrypted = null;
        var temporaryPath = $"{_filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            encrypted = Protect(plaintext, _description, entropy);
            if (encrypted.Length > MaximumEncryptedBytes)
            {
                throw new InvalidDataException("The encrypted vault exceeds the maximum size.");
            }
            await File.WriteAllBytesAsync(temporaryPath, encrypted, cancellationToken).ConfigureAwait(false);
            TryRestrictPathToCurrentUser(temporaryPath);
            File.Move(temporaryPath, _filePath, overwrite: true);
            TryRestrictPathToCurrentUser(_filePath);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(entropy);
            if (encrypted is not null)
            {
                CryptographicOperations.ZeroMemory(encrypted);
            }

            if (File.Exists(temporaryPath))
            {
                try { File.Delete(temporaryPath); } catch { }
            }
        }
    }

    private static byte[] UnprotectLegacy(byte[] encrypted, bool tryFallbackEntropy)
    {
        if (tryFallbackEntropy)
        {
            try
            {
                return Unprotect(encrypted, FallbackDomainEntropy);
            }
            catch (CryptographicException)
            {
            }
        }

        return Unprotect(encrypted, entropy: null);
    }

    private byte[]? GetVaultEntropy(bool allowCreate)
    {
        if (!OperatingSystem.IsWindows() || _credentialManagerTarget is null)
        {
            return (byte[])FallbackDomainEntropy.Clone();
        }

        var userSid = TryGetCurrentUserSidString()
            ?? throw new InvalidOperationException("Could not identify the current user for the vault lock.");
        var lockId = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes($"{userSid}:{_credentialManagerTarget.ToUpperInvariant()}")));
        using var keyMutex = new Mutex(initiallyOwned: false, $@"Global\SakanaLauncher.Vault.{lockId}");
        try
        {
            if (!keyMutex.WaitOne(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException("Timed out waiting for the Windows vault key.");
            }
        }
        catch (AbandonedMutexException)
        {
            // Ownership transfers here. Read the stored key again before deciding to create it.
        }

        try
        {
            var existing = ReadCredentialManagerKey(_credentialManagerTarget);
            if (existing is not null)
            {
                try
                {
                    return DeriveEntropy(existing);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(existing);
                }
            }

            if (!allowCreate)
            {
                return null;
            }

            var generated = RandomNumberGenerator.GetBytes(32);
            try
            {
                WriteCredentialManagerKey(_credentialManagerTarget, generated);
                return DeriveEntropy(generated);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(generated);
            }
        }
        finally
        {
            keyMutex.ReleaseMutex();
        }
    }

    private static byte[] DeriveEntropy(byte[] rawKey)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData("SakanaLauncher:DPAPI:v2:"u8);
        sha.AppendData(rawKey);
        return sha.GetHashAndReset();
    }

    public static bool TryDeleteCredentialManagerKey(string targetName)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(targetName))
        {
            return false;
        }

        try
        {
            return CredDeleteW(targetName, CredTypeGeneric, 0);
        }
        catch
        {
            return false;
        }
    }

    private static byte[]? ReadCredentialManagerKey(string targetName)
    {
        if (!CredReadW(targetName, CredTypeGeneric, 0, out var credPtr))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == ErrorNotFound)
            {
                return null;
            }

            throw new Win32Exception(error, "Could not read the vault key from Windows Credential Manager.");
        }

        if (credPtr == IntPtr.Zero)
        {
            throw new InvalidDataException("Windows Credential Manager returned an empty vault key.");
        }

        try
        {
            var cred = Marshal.PtrToStructure<NativeCredential>(credPtr);
            if (cred.CredentialBlob == IntPtr.Zero || cred.CredentialBlobSize is < 16 or > 512)
            {
                throw new InvalidDataException("Windows Credential Manager returned an invalid vault key.");
            }

            var bytes = new byte[cred.CredentialBlobSize];
            Marshal.Copy(cred.CredentialBlob, bytes, 0, (int)cred.CredentialBlobSize);
            return bytes;
        }
        finally
        {
            CredFree(credPtr);
        }
    }

    private static void WriteCredentialManagerKey(string targetName, byte[] keyBytes)
    {
        var targetPtr = IntPtr.Zero;
        var userPtr = IntPtr.Zero;
        var commentPtr = IntPtr.Zero;
        var blobPtr = IntPtr.Zero;
        try
        {
            targetPtr = Marshal.StringToCoTaskMemUni(targetName);
            userPtr = Marshal.StringToCoTaskMemUni("SakanaLauncher");
            commentPtr = Marshal.StringToCoTaskMemUni("Sakana Launcher encrypted vault key");
            blobPtr = Marshal.AllocHGlobal(keyBytes.Length);
            Marshal.Copy(keyBytes, 0, blobPtr, keyBytes.Length);

            var cred = new NativeCredential
            {
                Flags = 0,
                Type = CredTypeGeneric,
                TargetName = targetPtr,
                Comment = commentPtr,
                CredentialBlobSize = (uint)keyBytes.Length,
                CredentialBlob = blobPtr,
                Persist = CredPersistLocalMachine,
                AttributeCount = 0,
                Attributes = IntPtr.Zero,
                TargetAlias = IntPtr.Zero,
                UserName = userPtr
            };
            if (!CredWriteW(ref cred, 0))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not write the vault key to Windows Credential Manager.");
            }
        }
        finally
        {
            if (blobPtr != IntPtr.Zero)
            {
                Marshal.Copy(new byte[keyBytes.Length], 0, blobPtr, keyBytes.Length);
                Marshal.FreeHGlobal(blobPtr);
            }

            if (targetPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(targetPtr);
            if (userPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(userPtr);
            if (commentPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(commentPtr);
        }
    }

    /// <summary>
    /// Best-effort applies an owner-only protected NTFS DACL (CurrentUser + SYSTEM) to sensitive
    /// directories or files. Safely no-ops on non-NTFS volumes (e.g. exFAT/FAT32).
    /// </summary>
    public static bool TryRestrictPathToCurrentUser(string path)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            var sid = TryGetCurrentUserSidString();
            if (string.IsNullOrWhiteSpace(sid))
            {
                return false;
            }

            var sddl = $"D:P(A;OICI;FA;;;{sid})(A;OICI;FA;;;SY)";
            if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, SddlRevision1, out var sdPtr, IntPtr.Zero) ||
                sdPtr == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                if (!GetSecurityDescriptorDacl(sdPtr, out var daclPresent, out var daclPtr, out _) ||
                    !daclPresent || daclPtr == IntPtr.Zero)
                {
                    return false;
                }

                var result = SetNamedSecurityInfoW(
                    path,
                    SeFileObject,
                    DaclSecurityInformation | ProtectedDaclSecurityInformation,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    daclPtr,
                    IntPtr.Zero);
                return result == 0;
            }
            finally
            {
                LocalFree(sdPtr);
            }
        }
        catch
        {
            return false;
        }
    }

    private static string? TryGetCurrentUserSidString()
    {
        if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out var tokenHandle) || tokenHandle == IntPtr.Zero)
        {
            return null;
        }

        var tokenInfoPtr = IntPtr.Zero;
        var sidStringPtr = IntPtr.Zero;
        try
        {
            GetTokenInformation(tokenHandle, TokenUserInfoClass, IntPtr.Zero, 0, out var requiredLength);
            if (requiredLength <= 0 || requiredLength > 64 * 1024)
            {
                return null;
            }

            tokenInfoPtr = Marshal.AllocHGlobal((int)requiredLength);
            if (!GetTokenInformation(tokenHandle, TokenUserInfoClass, tokenInfoPtr, requiredLength, out _))
            {
                return null;
            }

            var userSid = Marshal.ReadIntPtr(tokenInfoPtr);
            if (userSid == IntPtr.Zero || !ConvertSidToStringSidW(userSid, out sidStringPtr) || sidStringPtr == IntPtr.Zero)
            {
                return null;
            }

            return Marshal.PtrToStringUni(sidStringPtr);
        }
        finally
        {
            if (sidStringPtr != IntPtr.Zero) LocalFree(sidStringPtr);
            if (tokenInfoPtr != IntPtr.Zero) Marshal.FreeHGlobal(tokenInfoPtr);
            CloseHandle(tokenHandle);
        }
    }

    private static byte[] Protect(byte[] plaintext, string description, byte[]? entropy)
    {
        var input = CreateBlob(plaintext);
        var entropyBlob = entropy is { Length: > 0 } ? CreateBlob(entropy) : default;
        var entropyPtr = IntPtr.Zero;
        try
        {
            if (entropy is { Length: > 0 })
            {
                entropyPtr = Marshal.AllocHGlobal(Marshal.SizeOf<DataBlob>());
                Marshal.StructureToPtr(entropyBlob, entropyPtr, fDeleteOld: false);
            }

            if (!CryptProtectData(ref input, description, entropyPtr, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out var output))
            {
                throw new CryptographicException(Marshal.GetLastWin32Error());
            }

            return CopyAndFree(output);
        }
        finally
        {
            if (entropyPtr != IntPtr.Zero) Marshal.FreeHGlobal(entropyPtr);
            FreeInput(entropyBlob);
            FreeInput(input);
        }
    }

    private static byte[] Unprotect(byte[] encrypted, byte[]? entropy)
    {
        var input = CreateBlob(encrypted);
        var entropyBlob = entropy is { Length: > 0 } ? CreateBlob(entropy) : default;
        var entropyPtr = IntPtr.Zero;
        try
        {
            if (entropy is { Length: > 0 })
            {
                entropyPtr = Marshal.AllocHGlobal(Marshal.SizeOf<DataBlob>());
                Marshal.StructureToPtr(entropyBlob, entropyPtr, fDeleteOld: false);
            }

            if (!CryptUnprotectData(ref input, out var description, entropyPtr, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out var output))
            {
                throw new CryptographicException(Marshal.GetLastWin32Error());
            }

            if (description != IntPtr.Zero)
            {
                LocalFree(description);
            }

            return CopyAndFree(output);
        }
        finally
        {
            if (entropyPtr != IntPtr.Zero) Marshal.FreeHGlobal(entropyPtr);
            FreeInput(entropyBlob);
            FreeInput(input);
        }
    }

    private static DataBlob CreateBlob(byte[] bytes)
    {
        var memory = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, memory, bytes.Length);
        return new DataBlob { Size = bytes.Length, Data = memory };
    }

    private static byte[] CopyAndFree(DataBlob blob)
    {
        try
        {
            var bytes = new byte[blob.Size];
            Marshal.Copy(blob.Data, bytes, 0, blob.Size);
            return bytes;
        }
        finally
        {
            if (blob.Data != IntPtr.Zero)
            {
                if (blob.Size > 0)
                {
                    Marshal.Copy(new byte[blob.Size], 0, blob.Data, blob.Size);
                }

                LocalFree(blob.Data);
            }
        }
    }

    private static void FreeInput(DataBlob blob)
    {
        if (blob.Data == IntPtr.Zero)
        {
            return;
        }

        if (blob.Size > 0)
        {
            Marshal.Copy(new byte[blob.Size], 0, blob.Data, blob.Size);
        }

        Marshal.FreeHGlobal(blob.Data);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeFileTime
    {
        public uint Low;
        public uint High;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public NativeFileTime LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob input,
        string description,
        IntPtr optionalEntropy,
        IntPtr reserved,
        IntPtr prompt,
        int flags,
        out DataBlob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob input,
        out IntPtr description,
        IntPtr optionalEntropy,
        IntPtr reserved,
        IntPtr prompt,
        int flags,
        out DataBlob output);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredReadW(
        string target,
        uint type,
        uint reservedFlag,
        out IntPtr credentialPtr);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWriteW(
        ref NativeCredential userCredential,
        uint flags);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDeleteW(
        string target,
        uint type,
        uint flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(
        IntPtr processHandle,
        uint desiredAccess,
        out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        IntPtr tokenHandle,
        int tokenInformationClass,
        IntPtr tokenInformation,
        uint tokenInformationLength,
        out uint returnLength);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertSidToStringSidW(
        IntPtr sid,
        out IntPtr stringSid);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor,
        uint stringSDRevision,
        out IntPtr securityDescriptor,
        IntPtr securityDescriptorSize);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSecurityDescriptorDacl(
        IntPtr securityDescriptor,
        [MarshalAs(UnmanagedType.Bool)] out bool daclPresent,
        out IntPtr dacl,
        [MarshalAs(UnmanagedType.Bool)] out bool daclDefaulted);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint SetNamedSecurityInfoW(
        string objectName,
        uint objectType,
        uint securityInfo,
        IntPtr sidOwner,
        IntPtr sidGroup,
        IntPtr dacl,
        IntPtr sacl);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
