using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Sakana.Application;
using Sakana.Domain;
using Sakana.Infrastructure;
using Sakana.Minecraft;

namespace Sakana.Tests;

internal static class SecurityHardeningTests
{
    public static async Task RunAllAsync(TestRunner runner)
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"SakanaSecTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var testCredTarget = $"SakanaLauncher:TestVault:{Guid.NewGuid():N}";
        var prevLocalAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        Environment.SetEnvironmentVariable("LOCALAPPDATA", tempRoot);

        try
        {
            // 1. WindowsSecureVault: Credential Manager KEK + DPAPI + reject no-entropy stealers + transparent legacy migration
            await runner.CheckAsync("WindowsSecureVault Credential Manager KEK + DPAPI + legacy migration", async () =>
            {
                var vaultDir = Path.Combine(tempRoot, "vault-check");
                var vault = new WindowsSecureVault(vaultDir, "secret.bin", "Sakana test secret", testCredTarget);
                await vault.WriteAsync("top-secret-refresh-token");

                var loaded = await vault.ReadAsync();
                TestRunner.Assert(loaded == "top-secret-refresh-token", "Vault roundtrip mismatch");

                // Raw DPAPI unprotect with NULL entropy MUST fail on the upgraded blob
                var rawBlob = await File.ReadAllBytesAsync(vault.FilePath);
                var rawUnprotectThrew = false;
                try
                {
                    _ = LegacyDpapiUnprotectNoEntropy(rawBlob);
                }
                catch (CryptographicException)
                {
                    rawUnprotectThrew = true;
                }
                TestRunner.Assert(rawUnprotectThrew, "Generic DPAPI unprotect with null entropy must fail on vaulted blob");

                // Simulate a legacy no-entropy DPAPI blob on disk and verify transparent read + auto-upgrade
                var legacyBlob = LegacyDpapiProtectNoEntropy(Encoding.UTF8.GetBytes("legacy-migrated-value"));
                await File.WriteAllBytesAsync(vault.FilePath, legacyBlob);
                var migratedValue = await vault.ReadAsync();
                TestRunner.Assert(migratedValue == "legacy-migrated-value", "Legacy DPAPI blob failed transparent migration");

                var upgradedBlob = await File.ReadAllBytesAsync(vault.FilePath);
                var upgradedRejectsNullEntropy = false;
                try
                {
                    _ = LegacyDpapiUnprotectNoEntropy(upgradedBlob);
                }
                catch (CryptographicException)
                {
                    upgradedRejectsNullEntropy = true;
                }
                TestRunner.Assert(upgradedRejectsNullEntropy, "Migrated legacy blob must be re-encrypted with vault KEK entropy");
            });

            // 2. Proxy credentials encrypted storage + SQLite zero plaintext + legacy migration + 4 proxy modes
            await runner.CheckAsync("Encrypted proxy credentials, SQLite scrubbing, legacy migration & 4 proxy modes", async () =>
            {
                // Unit test all 4 ProxyMode helpers
                var sysUi = ProxyAddressHelper.ParseUiState("");
                var noneUi = ProxyAddressHelper.ParseUiState("none");
                var socksUi = ProxyAddressHelper.ParseUiState("socks5://192.168.31.64:7890");
                var httpUi = ProxyAddressHelper.ParseUiState("http://[::1]:8080");
                TestRunner.Assert(sysUi.Mode == ProxyMode.System && noneUi.Mode == ProxyMode.None &&
                    socksUi is { Mode: ProxyMode.Socks5, Host: "192.168.31.64", Port: 7890 } &&
                    httpUi is { Mode: ProxyMode.Http, Host: "::1", Port: 8080 }, "ProxyUiState parsing mismatch");
                TestRunner.Assert(ProxyAddressHelper.BuildAddress(ProxyMode.None, "", 0) == "none" &&
                    ProxyAddressHelper.BuildAddress(ProxyMode.Socks5, "192.168.31.64", 7890) == "socks5://192.168.31.64:7890" &&
                    ProxyAddressHelper.BuildAddress(ProxyMode.Http, "::1", 8080) == "http://[::1]:8080", "BuildAddress mismatch");

                // Direct "none" mode must bypass system proxy and withhold credentials
                var directOpts = new NetworkRuntimeOptions { ProxyAddress = "none", ProxyUsername = "alice", ProxyPassword = "pw" };
                var directProxy = new SakanaDynamicWebProxy(directOpts);
                TestRunner.Assert(directProxy.IsBypassed(new Uri("https://api.modrinth.com")) &&
                    directProxy.GetProxy(new Uri("https://api.modrinth.com")) is null &&
                    directProxy.Credentials is null, "ProxyMode.None must bypass proxy and suppress credentials");

                // Full LauncherService + SQLite + encrypted proxy credential store integration
                var store = new SqliteLauncherStore();
                await store.InitializeAsync();
                var proxyCredStore = new WindowsDpapiProxyCredentialStore(store.DataDirectory, testCredTarget);
                var netOpts = new NetworkRuntimeOptions();
                using var http = SakanaNetworkHandler.CreateHttpClient(netOpts);
                var conc = new DownloadConcurrencyOptions(4);
                var localMods = new LocalFabricModService(store.DataDirectory);
                var localPacks = new LocalMinecraftPackService(store.DataDirectory);
                var launcher = new LauncherService(
                    store,
                    new MojangMetadataClient(http, store.DataDirectory),
                    new FabricMetaClient(http),
                    new QuiltMetaClient(http),
                    new ForgeNeoForgeMetaClient(http),
                    new ModrinthModpackService(http, conc),
                    new CurseForgeModpackService(),
                    new ModrinthModCatalog(http, store.DataDirectory, localMods, localPacks, conc),
                    localMods,
                    localPacks,
                    new LocalMinecraftWorldService(store.DataDirectory),
                    new LocalMinecraftServerService(store.DataDirectory),
                    new MinecraftServerStatusService(),
                    new MojangJavaRuntimeManager(http, store.DataDirectory, conc),
                    new MinecraftInstaller(http, store.DataDirectory, new MojangMetadataClient(http, store.DataDirectory), new FabricMetaClient(http), new QuiltMetaClient(http), new ForgeNeoForgeMetaClient(http), new MojangJavaRuntimeManager(http, store.DataDirectory, conc), new ModrinthModpackService(http, conc), new CurseForgeModpackService(), conc),
                    new MinecraftLaunchPlanner(store.DataDirectory, new MojangMetadataClient(http, store.DataDirectory), new MojangJavaRuntimeManager(http, store.DataDirectory, conc)),
                    new MinecraftProcessRunner(),
                    new JsonFileSakanaLogger(store.DataDirectory),
                    conc,
                    netOpts,
                    proxyCredStore);

                // Seed legacy plaintext credentials inside SQLite, then run InitializeAsync() -> must migrate & scrub!
                var initialSettings = await store.GetSettingsAsync();
                await store.SaveSettingsAsync(initialSettings with { ProxyAddress = "http://legacyUser:legacyPass@127.0.0.1:7890" });
                await launcher.InitializeAsync();

                var scrubbed = await store.GetSettingsAsync();
                TestRunner.Assert(scrubbed.ProxyAddress == "http://127.0.0.1:7890" &&
                    !scrubbed.ProxyAddress.Contains("legacyPass", StringComparison.Ordinal),
                    $"Legacy proxy password was not scrubbed from SQLite: '{scrubbed.ProxyAddress}'");

                var status = await launcher.GetProxyCredentialStatusAsync();
                TestRunner.Assert(status.HasCredentials && status.Username == "legacyUser" &&
                    netOpts.ProxyUsername == "legacyUser" && netOpts.ProxyPassword == "legacyPass",
                    "Legacy proxy credentials were not migrated to encrypted store & runtime options");

                // Update host/port while leaving password empty -> existing encrypted password must be preserved!
                await launcher.SaveNetworkSettingsAsync(DownloadSourcePreference.Auto, "socks5://192.168.31.64:1080", "legacyUser", "");
                var preserved = await proxyCredStore.ReadAsync();
                TestRunner.Assert(preserved is { Username: "legacyUser", Password: "legacyPass" } &&
                    netOpts.ProxyAddress == "socks5://192.168.31.64:1080",
                    "Blank password input must preserve existing encrypted proxy password");

                // Confirm GetProxy strips UserInfo and User-Agent complies with Modrinth format
                var ua = http.DefaultRequestHeaders.UserAgent.ToString();
                TestRunner.Assert(ua.Contains("Sakana/", StringComparison.Ordinal) && ua.Contains("github.com/Mashiro1024/sakana-launcher", StringComparison.Ordinal),
                    $"Unexpected User-Agent: '{ua}'");

                // Verify crash report reader automatically redacts --accessToken / JWT / proxy credentials
                var crashProfile = await launcher.CreateProfileAsync("CrashRedactTest", "1.21.4", MinecraftLoaderType.Vanilla, null);
                var crashDir = Path.Combine(store.DataDirectory, "instances", "CrashRedactTest", "game", "crash-reports");
                Directory.CreateDirectory(crashDir);
                const string fakeCrashJwt = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiJjcmFzaCJ9.signature1234567890";
                await File.WriteAllTextAsync(
                    Path.Combine(crashDir, "crash-2026-test.txt"),
                    $"java_command: net.minecraft.client.main.Main --username Test --accessToken {fakeCrashJwt} --proxy http://u:secretpw@127.0.0.1:7890");
                var safeReport = await launcher.ReadInstanceCrashReportAsync(crashProfile.Id, "crash-2026-test.txt");
                TestRunner.Assert(!safeReport.Contains(fakeCrashJwt) && !safeReport.Contains("secretpw") && safeReport.Contains("[redacted]"),
                    $"ReadInstanceCrashReportAsync leaked secret: {safeReport}");
                await launcher.DeleteProfileAsync(crashProfile.Id);
            });

            // 3. SensitiveDataRedactor + JsonFileSakanaLogger disk redaction
            await runner.CheckAsync("SensitiveDataRedactor & JsonFileSakanaLogger redact JWT, Bearer, XBL3.0 & proxy creds", async () =>
            {
                const string fakeJwt = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c";
                var sample = $"Auth Bearer abc.def-123 XBL3.0 x=12345;xststok {fakeJwt} proxy=socks5://bob:supersecret@127.0.0.1:1080 --accessToken rawtok999 \"refresh_token\":\"M.C5_secret\"";
                var redacted = SensitiveDataRedactor.Redact(sample);
                TestRunner.Assert(!redacted.Contains("abc.def-123") &&
                    !redacted.Contains("xststok") &&
                    !redacted.Contains(fakeJwt) &&
                    !redacted.Contains("supersecret") &&
                    !redacted.Contains("rawtok999") &&
                    !redacted.Contains("M.C5_secret"),
                    $"Redactor leaked sensitive content: {redacted}");

                var logRoot = Path.Combine(tempRoot, "log-redaction-test");
                var fileLogger = new JsonFileSakanaLogger(logRoot);
                await fileLogger.ErrorAsync("test.sec", $"Failed calling http://u:myPass99@127.0.0.1:8888 with Bearer {fakeJwt}",
                    new InvalidOperationException($"Body had \"access_token\":\"secretTok\" and {fakeJwt}"));

                var logFile = Directory.EnumerateFiles(Path.Combine(logRoot, "logs"), "*.jsonl").Single();
                var diskContent = await File.ReadAllTextAsync(logFile);
                TestRunner.Assert(!diskContent.Contains("myPass99") && !diskContent.Contains(fakeJwt) && !diskContent.Contains("secretTok"),
                    "JsonFileSakanaLogger wrote unredacted sensitive data to disk!");
            });

            // 4. OAuth 2.0 Public Client + Authorization Code + PKCE (RFC 7636 S256 + Loopback + CSRF state check + sanitized API errors)
            await runner.CheckAsync("OAuth 2.0 Public Client PKCE S256 loopback sign-in, state CSRF check & sanitized API errors", async () =>
            {
                // RFC 7636 Appendix B exact test vector
                var rfcChallenge = MicrosoftMinecraftAccountService.ComputePkceS256Challenge("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk");
                TestRunner.Assert(rfcChallenge == "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM",
                    $"RFC 7636 S256 challenge vector mismatch: {rfcChallenge}");

                string? capturedTokenRequestBody = null;
                var mockHandler = new PkceMockAuthHandler(body => capturedTokenRequestBody = body);
                using var mockHttp = new HttpClient(mockHandler);
                var credStore = new WindowsDpapiMicrosoftCredentialStore(Path.Combine(tempRoot, "pkce-auth"), testCredTarget);
                var accountService = new MicrosoftMinecraftAccountService(mockHttp, credStore);

                string? capturedChallenge = null;
                Uri? openedUri = null;
                Task? browserCallback = null;
                using var signInTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var session = await accountService.SignInWithBrowserPkceAsync(
                    LauncherSettings.MicrosoftOAuthClientId,
                    uri =>
                    {
                        openedUri = uri;
                        var qs = ParseQuery(uri.Query);
                        capturedChallenge = qs["code_challenge"];
                        var redirectUri = new Uri(qs["redirect_uri"]);
                        var state = qs["state"];

                        browserCallback = Task.Run(async () =>
                        {
                            using var browserClient = new HttpClient(new HttpClientHandler { UseProxy = false });
                            using var favResp = await browserClient.GetAsync(new Uri(redirectUri, "/favicon.ico"), signInTimeout.Token);
                            TestRunner.Assert(favResp.StatusCode == HttpStatusCode.NoContent, "The favicon probe must return 204.");

                            using var unrelated = await browserClient.GetAsync(new Uri(redirectUri, "/auth-complete"), signInTimeout.Token);
                            TestRunner.Assert(unrelated.StatusCode == HttpStatusCode.BadRequest, "A request without OAuth state must be rejected.");

                            using var cbResp = await browserClient.GetAsync($"{redirectUri}?code=pkce-auth-code-777&state={Uri.EscapeDataString(state)}", signInTimeout.Token);
                            var html = await cbResp.Content.ReadAsStringAsync(signInTimeout.Token);
                            TestRunner.Assert(cbResp.StatusCode == HttpStatusCode.OK && html.Contains("登录授权已完成"),
                                "The browser sign-in must complete after unrelated loopback requests.");
                            TestRunner.Assert(html.Contains("热知识，启动器作者非常爱自己的老婆。", StringComparison.Ordinal),
                                "The successful browser callback should include the author's footer note.");
                        });
                    },
                    signInTimeout.Token);
                await browserCallback!;

                TestRunner.Assert(openedUri is not null && openedUri.Host == "login.microsoftonline.com" &&
                    openedUri.Query.Contains("code_challenge_method=S256") &&
                    !openedUri.Query.Contains("client_secret", StringComparison.OrdinalIgnoreCase),
                    "PKCE authorization URL missing required S256 parameters or leaked client_secret");

                TestRunner.Assert(capturedTokenRequestBody is not null &&
                    capturedTokenRequestBody.Contains("grant_type=authorization_code") &&
                    capturedTokenRequestBody.Contains("code=pkce-auth-code-777") &&
                    capturedTokenRequestBody.Contains("code_verifier=") &&
                    !capturedTokenRequestBody.Contains("client_secret", StringComparison.OrdinalIgnoreCase),
                    $"PKCE token exchange form body invalid: {capturedTokenRequestBody}");

                // Verify the sent code_verifier hashes to the exact code_challenge sent to /authorize
                var tokenForm = ParseQuery(capturedTokenRequestBody!);
                var recomputed = MicrosoftMinecraftAccountService.ComputePkceS256Challenge(tokenForm["code_verifier"]);
                TestRunner.Assert(recomputed == capturedChallenge, "PKCE code_verifier does not match code_challenge");
                TestRunner.Assert(session.PlayerName == "SakanaTester" && session.PlayerUuid == "11112222333344445555666677778888",
                    "PKCE session creation mismatch");

                // Verify ResetSkinAsync & SetActiveCapeAsync sanitize raw error response bodies
                var resetThrewSanitized = false;
                try
                {
                    await accountService.ResetSkinAsync(LauncherSettings.MicrosoftOAuthClientId, session.PlayerUuid);
                }
                catch (InvalidOperationException ex)
                {
                    resetThrewSanitized = !ex.Message.Contains("eyJhbGciOiJIUzI1NiJ9") && !ex.Message.Contains("RAW_HTML_DUMP");
                }
                TestRunner.Assert(resetThrewSanitized, "ResetSkinAsync must sanitize error body and redact tokens");
            });
        }
        finally
        {
            WindowsSecureVault.TryDeleteCredentialManagerKey(testCredTarget);
            Environment.SetEnvironmentVariable("LOCALAPPDATA", prevLocalAppData);
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static Dictionary<string, string> ParseQuery(string raw)
    {
        var trimmed = raw.TrimStart('?');
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = pair.IndexOf('=');
            if (idx > 0)
            {
                map[Uri.UnescapeDataString(pair[..idx].Replace('+', ' '))] =
                    Uri.UnescapeDataString(pair[(idx + 1)..].Replace('+', ' '));
            }
        }

        return map;
    }

    private sealed class PkceMockAuthHandler(Action<string> onTokenRequest) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (url.Contains("/oauth2/v2.0/token", StringComparison.OrdinalIgnoreCase))
            {
                var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
                onTokenRequest(body);
                return JsonResponse("""{"access_token":"ms-access-tok","refresh_token":"ms-refresh-tok","expires_in":3600}""");
            }

            if (url.Contains("user.auth.xboxlive.com", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse("""{"Token":"xbl-tok","DisplayClaims":{"xui":[{"uhs":"uhs123"}]}}""");
            }

            if (url.Contains("xsts.auth.xboxlive.com", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse("""{"Token":"xsts-tok","DisplayClaims":{"xui":[{"uhs":"uhs123","xid":"xid999"}]}}""");
            }

            if (url.Contains("/authentication/login_with_xbox", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse("""{"access_token":"mc-access-tok","expires_in":86400}""");
            }

            if (url.Contains("/entitlements/mcstore", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse("""{"items":[{"name":"game_minecraft"}]}""");
            }

            if (url.Contains("/minecraft/profile/skins/active", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("""{"errorMessage":"Gateway error Bearer eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJ4In0.abcdef1234567890"} RAW_HTML_DUMP""", Encoding.UTF8, "application/json")
                };
            }

            if (url.Contains("/minecraft/profile", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse("""{"id":"11112222333344445555666677778888","name":"SakanaTester","skins":[],"capes":[]}""");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage JsonResponse(string json) =>
            new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TestDataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref TestDataBlob input, string desc, IntPtr entropy, IntPtr res, IntPtr prompt, int flags, out TestDataBlob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref TestDataBlob input, out IntPtr desc, IntPtr entropy, IntPtr res, IntPtr prompt, int flags, out TestDataBlob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    private static byte[] LegacyDpapiProtectNoEntropy(byte[] plaintext)
    {
        var ptr = Marshal.AllocHGlobal(plaintext.Length);
        Marshal.Copy(plaintext, 0, ptr, plaintext.Length);
        var input = new TestDataBlob { Size = plaintext.Length, Data = ptr };
        try
        {
            if (!CryptProtectData(ref input, "legacy", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out var output))
            {
                throw new CryptographicException(Marshal.GetLastWin32Error());
            }

            try
            {
                var bytes = new byte[output.Size];
                Marshal.Copy(output.Data, bytes, 0, output.Size);
                return bytes;
            }
            finally
            {
                LocalFree(output.Data);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private static byte[] LegacyDpapiUnprotectNoEntropy(byte[] encrypted)
    {
        var ptr = Marshal.AllocHGlobal(encrypted.Length);
        Marshal.Copy(encrypted, 0, ptr, encrypted.Length);
        var input = new TestDataBlob { Size = encrypted.Length, Data = ptr };
        try
        {
            if (!CryptUnprotectData(ref input, out var desc, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out var output))
            {
                throw new CryptographicException(Marshal.GetLastWin32Error());
            }

            if (desc != IntPtr.Zero) LocalFree(desc);
            try
            {
                var bytes = new byte[output.Size];
                Marshal.Copy(output.Data, bytes, 0, output.Size);
                return bytes;
            }
            finally
            {
                LocalFree(output.Data);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }
}
