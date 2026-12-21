using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Sakana.Domain;
using Sakana.Minecraft;

namespace Sakana.Tests;

internal static class LegacyForgeInstallerTests
{
    internal static async Task RunAsync(TestRunner runner)
    {
        await runner.CheckAsync("Legacy Forge launch arguments retain Forge's tweak class", () =>
        {
            var vanilla = new MojangVersionMetadata
            {
                Id = "1.7.10",
                MinecraftArguments = "--username ${auth_player_name} --version ${version_name}"
            };
            var forge = new MojangVersionMetadata
            {
                Id = "1.7.10-Forge10.13.4.1492-1.7.10",
                InheritsFrom = "1.7.10",
                MainClass = "net.minecraft.launchwrapper.Launch",
                MinecraftArguments = "--username ${auth_player_name} --version ${version_name} --tweakClass cpw.mods.fml.common.launcher.FMLTweaker"
            };

            var merged = MinecraftInstaller.MergeLoaderProfile(vanilla, forge, MinecraftLoaderType.Forge);
            TestRunner.Assert(merged.MinecraftArguments == forge.MinecraftArguments,
                "Forge's legacy tweak class arguments were replaced by vanilla arguments");
            return Task.CompletedTask;
        });

        var officialInstallerPath = Environment.GetEnvironmentVariable("SAKANA_TEST_LEGACY_FORGE_INSTALLER");
        if (!string.IsNullOrWhiteSpace(officialInstallerPath))
        {
            await runner.CheckAsync("Official Forge 1.7.10 installer checksum and embedded profile integration", async () =>
            {
                var bytes = await File.ReadAllBytesAsync(officialInstallerPath);
                var sha1 = Convert.ToHexString(SHA1.HashData(bytes));
                TestRunner.Assert(sha1 == "259835DAB27EAFC2BCF0731B2D8575503CF7E025",
                    "The provided official Forge installer does not match its published Maven SHA-1");

                var root = Path.Combine(Path.GetTempPath(), $"sakana-legacy-forge-official-{Guid.NewGuid():N}");
                try
                {
                    var profile = await LegacyForgeInstaller.TryInstallAsync(
                        officialInstallerPath, Path.Combine(root, "game"), "1.7.10", "10.13.4.1492-1.7.10", CancellationToken.None);
                    TestRunner.Assert(profile?.Id == "1.7.10-Forge10.13.4.1492-1.7.10",
                        "The official legacy Forge installer did not produce its expected launcher profile");
                    TestRunner.Assert(profile!.MinecraftArguments?.Contains(
                            "--tweakClass cpw.mods.fml.common.launcher.FMLTweaker", StringComparison.Ordinal) == true,
                        "The official legacy profile did not retain the Forge launch tweaker");
                    TestRunner.Assert(File.Exists(Path.Combine(
                            root, "game", "libraries", "net", "minecraftforge", "forge",
                            "1.7.10-10.13.4.1492-1.7.10", "forge-1.7.10-10.13.4.1492-1.7.10.jar")),
                        "The official embedded Forge client library was not installed at its Maven path");
                }
                finally
                {
                    if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
                }
            });
        }

        await runner.CheckAsync("Legacy Forge 1.7.10 profile installs its embedded client library", async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), $"sakana-legacy-forge-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            try
            {
                var installerPath = Path.Combine(root, "installer.jar");
                var gameDirectory = Path.Combine(root, "game");
                var expectedLibrary = Encoding.ASCII.GetBytes("trusted installer library fixture");
                CreateInstaller(installerPath, expectedLibrary);

                var profile = await LegacyForgeInstaller.TryInstallAsync(
                    installerPath, gameDirectory, "1.7.10", "10.13.4.1492-1.7.10", CancellationToken.None);

                TestRunner.Assert(profile?.Id == "1.7.10-Forge10.13.4.1492-1.7.10", "Legacy Forge profile ID was not preserved");
                var libraryPath = Path.Combine(gameDirectory, "libraries", "net", "minecraftforge", "forge",
                    "1.7.10-10.13.4.1492-1.7.10", "forge-1.7.10-10.13.4.1492-1.7.10.jar");
                TestRunner.Assert(File.ReadAllBytes(libraryPath).SequenceEqual(expectedLibrary), "Embedded Forge library did not install at its Maven coordinate");
                TestRunner.Assert(File.Exists(Path.Combine(gameDirectory, "versions", profile!.Id, $"{profile.Id}.json")), "Legacy Forge version profile was not written");
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        });

        await runner.CheckAsync("Legacy Forge installer rejects a mismatched loader coordinate", async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), $"sakana-legacy-forge-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            try
            {
                var installerPath = Path.Combine(root, "installer.jar");
                CreateInstaller(installerPath, [1, 2, 3]);
                try
                {
                    await LegacyForgeInstaller.TryInstallAsync(
                        installerPath, Path.Combine(root, "game"), "1.7.10", "10.13.4.1493-1.7.10", CancellationToken.None);
                    throw new Exception("A Forge profile for another loader version was accepted");
                }
                catch (InvalidDataException)
                {
                    TestRunner.Assert(!Directory.Exists(Path.Combine(root, "game")), "Mismatched installer wrote files before validation");
                }
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        });

        await runner.CheckAsync("Modern Forge installers do not match the legacy profile format", async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), $"sakana-legacy-forge-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            try
            {
                var installerPath = Path.Combine(root, "installer.jar");
                using (var file = File.Create(installerPath))
                using (var archive = new ZipArchive(file, ZipArchiveMode.Create))
                {
                    var profileEntry = archive.CreateEntry("install_profile.json");
                    await using var stream = profileEntry.Open();
                    await stream.WriteAsync(Encoding.UTF8.GetBytes("{\"versionInfo\":{\"id\":\"1.20.1-forge-47.2.0\"},\"json\":\"version.json\",\"processors\":[]}"));
                }

                var profile = await LegacyForgeInstaller.TryInstallAsync(
                    installerPath, Path.Combine(root, "game"), "1.20.1", "47.2.0", CancellationToken.None);
                TestRunner.Assert(profile is null, "Modern processor installer was handled as a legacy Forge installer");
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        });
    }

    private static void CreateInstaller(string path, byte[] libraryBytes)
    {
        const string coordinate = "net.minecraftforge:forge:1.7.10-10.13.4.1492-1.7.10";
        const string profileId = "1.7.10-Forge10.13.4.1492-1.7.10";
        var installProfile = $$"""
            {
              "install": {
                "target": "{{profileId}}",
                "path": "{{coordinate}}",
                "filePath": "forge-universal.jar",
                "minecraft": "1.7.10"
              },
              "versionInfo": {
                "id": "{{profileId}}",
                "inheritsFrom": "1.7.10",
                "mainClass": "net.minecraft.launchwrapper.Launch",
                "minecraftArguments": "--username ${auth_player_name} --version ${version_name} --gameDir ${game_directory} --assetsDir ${assets_root} --assetIndex ${assets_index_name} --uuid ${auth_uuid} --accessToken ${auth_access_token} --userProperties ${user_properties} --userType ${user_type} --tweakClass cpw.mods.fml.common.launcher.FMLTweaker",
                "libraries": [
                  { "name": "{{coordinate}}", "url": "https://maven.minecraftforge.net/" },
                  { "name": "net.minecraft:launchwrapper:1.12" }
                ]
              }
            }
            """;

        using var file = File.Create(path);
        using var archive = new ZipArchive(file, ZipArchiveMode.Create);
        var profileEntry = archive.CreateEntry("install_profile.json");
        using (var stream = profileEntry.Open())
        using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
        {
            writer.Write(installProfile);
        }

        var libraryEntry = archive.CreateEntry("forge-universal.jar");
        using var libraryStream = libraryEntry.Open();
        libraryStream.Write(libraryBytes);
    }
}
