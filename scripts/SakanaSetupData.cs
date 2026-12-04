using System;
using System.Globalization;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;

// Velopack clears its install root wholesale on a fresh install or uninstall.
internal static class SakanaSetupData
{
    public static void RequireSafeCleanup(string root)
    {
        if (SakanaInstallLifecycle.HasUnmanagedRootEntries(root))
        {
            throw new IOException(Localize("安装目录包含额外文件。请先将它们移到其他目录，再继续。\n",
                "The installation folder contains additional files. Move them to another folder before continuing.\n") + root);
        }

        var bootstrap = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Sakana", "storage-root.json");
        if (!File.Exists(bootstrap)) return;
        StorageRootPreference preference;
        try
        {
            using (var stream = File.OpenRead(bootstrap))
            {
                preference = (StorageRootPreference)new DataContractJsonSerializer(typeof(StorageRootPreference)).ReadObject(stream);
            }
        }
        catch (SerializationException)
        {
            return; // The launcher ignores malformed storage preferences as well.
        }

        var custom = preference == null ? null : preference.CustomDataDirectory;
        if (string.IsNullOrWhiteSpace(custom) || !Path.IsPathRooted(custom)) return;
        string full;
        try { full = Path.GetFullPath(custom).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
        catch (ArgumentException) { return; }
        catch (NotSupportedException) { return; }
        if (string.Equals(full, SakanaInstallLifecycle.Games(root), StringComparison.OrdinalIgnoreCase)) return;
        var support = SakanaInstallLifecycle.SupportDirectory(root);
        if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase) ||
            full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(full, support, StringComparison.OrdinalIgnoreCase) ||
            full.StartsWith(support + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException(Localize("自定义游戏数据位于安装目录中。请先将数据目录迁移到安装目录外，再继续。\n",
                "Move your custom game data outside the installation folder before continuing.\n") + full);
        }
    }

    private static string Localize(string chinese, string english)
    {
        return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh" ? chinese : english;
    }

    [DataContract]
    private sealed class StorageRootPreference
    {
        [DataMember]
        public string CustomDataDirectory { get; set; }
    }
}
