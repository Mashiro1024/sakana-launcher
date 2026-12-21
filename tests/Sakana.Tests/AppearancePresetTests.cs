using Sakana.Domain;
using Sakana.Minecraft;

namespace Sakana.Tests;

internal static class AppearancePresetTests
{
    public static async Task RunAsync(TestRunner runner)
    {
        await runner.CheckAsync("Appearance presets save enabled resource/shader packs, preview diffs, apply, and toggle restore state", async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "Sakana-Appearance-Presets-" + Guid.NewGuid().ToString("N"));
            var instance = Path.Combine(root, "instances", "PresetInst");
            Directory.CreateDirectory(Path.Combine(instance, "game"));
            try
            {
                var service = new LocalMinecraftPackService(root);
                var source = Path.Combine(root, "source");
                var resourceOld = Path.Combine(source, "Old-Resource.zip");
                var resourceNew = Path.Combine(source, "New-Resource.zip");
                var shaderOld = Path.Combine(source, "Old-Shader.zip");
                var shaderNew = Path.Combine(source, "New-Shader.zip");
                TestRunner.CreateZip(resourceOld, new Dictionary<string, string>
                {
                    ["pack.mcmeta"] = "{\"pack\":{\"pack_format\":15,\"description\":\"Old\"}}",
                    ["assets/preset-test/old.txt"] = "old"
                });
                TestRunner.CreateZip(resourceNew, new Dictionary<string, string>
                {
                    ["pack.mcmeta"] = "{\"pack\":{\"pack_format\":15,\"description\":\"New\"}}",
                    ["assets/preset-test/new.txt"] = "new"
                });
                TestRunner.CreateZip(shaderOld, new Dictionary<string, string> { ["shaders/gbuffers_terrain.vsh"] = "old" });
                TestRunner.CreateZip(shaderNew, new Dictionary<string, string> { ["shaders/gbuffers_terrain.vsh"] = "new" });
                await service.ImportAsync("PresetInst", MinecraftLocalPackKind.ResourcePack, [resourceOld, resourceNew], null);
                await service.ImportAsync("PresetInst", MinecraftLocalPackKind.ShaderPack, [shaderOld, shaderNew], null);
                await service.SetEnabledAsync("PresetInst", MinecraftLocalPackKind.ResourcePack, "Old-Resource.zip", true, null);
                await service.SetEnabledAsync("PresetInst", MinecraftLocalPackKind.ResourcePack, "New-Resource.zip", false, null);
                await service.SetEnabledAsync("PresetInst", MinecraftLocalPackKind.ShaderPack, "Old-Shader.zip", true, null);
                await service.SetEnabledAsync("PresetInst", MinecraftLocalPackKind.ShaderPack, "New-Shader.zip", false, null);

                await service.SaveAppearancePresetAsync("PresetInst", "Soft Light");
                var saved = (await service.ListAppearancePresetsAsync("PresetInst")).Presets.Single();
                TestRunner.Assert(saved.EnabledResourcePacks.SequenceEqual(["Old-Resource.zip"]), $"The resource-pack snapshot did not match the enabled file: {string.Join(", ", saved.EnabledResourcePacks)}.");
                TestRunner.Assert(saved.EnabledShaderPacks.SequenceEqual(["Old-Shader.zip"]), $"The shader-pack snapshot did not match the enabled file: {string.Join(", ", saved.EnabledShaderPacks)}.");

                await service.SetEnabledAsync("PresetInst", MinecraftLocalPackKind.ResourcePack, "Old-Resource.zip", false, null);
                await service.SetEnabledAsync("PresetInst", MinecraftLocalPackKind.ResourcePack, "New-Resource.zip", true, null);
                await service.SetEnabledAsync("PresetInst", MinecraftLocalPackKind.ShaderPack, "Old-Shader.zip", false, null);
                await service.SetEnabledAsync("PresetInst", MinecraftLocalPackKind.ShaderPack, "New-Shader.zip", true, null);

                var preview = await service.PreviewAppearancePresetAsync("PresetInst", "Soft Light");
                TestRunner.Assert(preview.EnableResourcePacks.SequenceEqual(["Old-Resource.zip"]) &&
                                  preview.DisableResourcePacks.SequenceEqual(["New-Resource.zip"]), "The resource-pack diff was inaccurate.");
                TestRunner.Assert(preview.EnableShaderPacks.SequenceEqual(["Old-Shader.zip"]) &&
                                  preview.DisableShaderPacks.SequenceEqual(["New-Shader.zip"]), "The shader-pack diff was inaccurate.");

                await service.ApplyAppearancePresetAsync("PresetInst", "Soft Light", preview);
                AssertEnabledNames(await service.ListAsync("PresetInst", MinecraftLocalPackKind.ResourcePack, null), "Old-Resource.zip");
                AssertEnabledNames(await service.ListAsync("PresetInst", MinecraftLocalPackKind.ShaderPack, null), "Old-Shader.zip");

                var restorePreview = await service.PreviewAppearancePresetRestoreAsync("PresetInst");
                TestRunner.Assert(restorePreview is not null &&
                                  restorePreview.EnableResourcePacks.SequenceEqual(["New-Resource.zip"]) &&
                                  restorePreview.DisableResourcePacks.SequenceEqual(["Old-Resource.zip"]), "The previous-state preview was inaccurate.");
                await service.RestoreAppearancePresetAsync("PresetInst", restorePreview!);
                AssertEnabledNames(await service.ListAsync("PresetInst", MinecraftLocalPackKind.ResourcePack, null), "New-Resource.zip");
                AssertEnabledNames(await service.ListAsync("PresetInst", MinecraftLocalPackKind.ShaderPack, null), "New-Shader.zip");

                // Restore is deliberately reversible: it now points back to the state just restored from.
                var reverseRestorePreview = await service.PreviewAppearancePresetRestoreAsync("PresetInst");
                TestRunner.Assert(reverseRestorePreview is not null, "A reversible restore preview should be available.");
                await service.RestoreAppearancePresetAsync("PresetInst", reverseRestorePreview!);
                AssertEnabledNames(await service.ListAsync("PresetInst", MinecraftLocalPackKind.ResourcePack, null), "Old-Resource.zip");
                AssertEnabledNames(await service.ListAsync("PresetInst", MinecraftLocalPackKind.ShaderPack, null), "Old-Shader.zip");

                await service.DeleteAppearancePresetAsync("PresetInst", "Soft Light");
                TestRunner.Assert((await service.ListAppearancePresetsAsync("PresetInst")).Presets.Count == 0, "Deleting a preset did not remove its metadata.");
                TestRunner.Assert(File.Exists(Path.Combine(instance, "game", "resourcepacks", "Old-Resource.zip")) &&
                                  File.Exists(Path.Combine(instance, "game", "shaderpacks", "Old-Shader.zip")), "Deleting a preset removed pack files.");
                TestRunner.Assert(!Directory.EnumerateFiles(Path.Combine(instance, ".sakana")).Any(path => path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)),
                    "An atomic-write temporary file was left behind.");
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        });

        await runner.CheckAsync("Appearance preset preview reports packs removed since saving and applying skips them safely", async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "Sakana-Appearance-Missing-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(root, "instances", "MissingInst", "game"));
            try
            {
                var service = new LocalMinecraftPackService(root);
                var archive = Path.Combine(root, "Missing-Target.zip");
                TestRunner.CreateZip(archive, new Dictionary<string, string>
                {
                    ["pack.mcmeta"] = "{\"pack\":{\"pack_format\":15}}",
                    ["assets/preset-test/entry.txt"] = "fixture"
                });
                await service.ImportAsync("MissingInst", MinecraftLocalPackKind.ResourcePack, [archive], null);
                await service.SetEnabledAsync("MissingInst", MinecraftLocalPackKind.ResourcePack, "Missing-Target.zip", true, null);
                await service.SaveAppearancePresetAsync("MissingInst", "Will be missing");
                await service.RemoveAsync("MissingInst", MinecraftLocalPackKind.ResourcePack, "Missing-Target.zip", null);

                var alternative = Path.Combine(root, "instances", "MissingInst", "game", "resourcepacks", "Other.zip");
                File.Copy(archive, alternative);
                var preview = await service.PreviewAppearancePresetAsync("MissingInst", "Will be missing");
                TestRunner.Assert(preview.MissingResourcePacks.SequenceEqual(["Missing-Target.zip"]), "A pack removed after saving was not shown as missing.");
                await service.ApplyAppearancePresetAsync("MissingInst", "Will be missing", preview);
                TestRunner.Assert(!preview.HasChanges && File.Exists(alternative) && !(await service.ListAppearancePresetsAsync("MissingInst")).HasRestorePoint,
                    "Applying a preset should safely skip unavailable packs.");
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        });

        await runner.CheckAsync("Appearance preset names, count, and persisted pack paths are validated", async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "Sakana-Appearance-Validation-" + Guid.NewGuid().ToString("N"));
            var instance = Path.Combine(root, "instances", "ValidationInst");
            Directory.CreateDirectory(Path.Combine(instance, "game"));
            try
            {
                var service = new LocalMinecraftPackService(root);
                await service.SaveAppearancePresetAsync("ValidationInst", "Saved");
                await AssertThrowsAsync<InvalidOperationException>(() => service.SaveAppearancePresetAsync("ValidationInst", "saved"));
                await AssertThrowsAsync<ArgumentException>(() => service.SaveAppearancePresetAsync("ValidationInst", "  invalid  "));
                await AssertThrowsAsync<ArgumentException>(() => service.PreviewAppearancePresetAsync("ValidationInst", "bad\nname"));
                var longestName = new string('a', InstanceAppearancePreset.MaximumNameLength);
                await AssertThrowsAsync<ArgumentException>(() => service.SaveAppearancePresetAsync("ValidationInst", longestName + "x"));
                await service.SaveAppearancePresetAsync("ValidationInst", longestName);
                for (var i = 2; i < InstanceAppearancePreset.MaximumCount; i++)
                {
                    await service.SaveAppearancePresetAsync("ValidationInst", $"Preset {i}");
                }
                await AssertThrowsAsync<InvalidOperationException>(() => service.SaveAppearancePresetAsync("ValidationInst", "Overflow"));
                var catalog = await service.ListAppearancePresetsAsync("ValidationInst");
                TestRunner.Assert(catalog.Presets.Count == InstanceAppearancePreset.MaximumCount && !catalog.HasRestorePoint,
                    "The preset limit must preserve the existing catalog and leave recovery unchanged.");

                var metadataDirectory = Path.Combine(instance, ".sakana");
                var metadata = Path.Combine(metadataDirectory, "appearance-presets.json");
                await File.WriteAllTextAsync(metadata,
                    """{"SchemaVersion":1,"Presets":[{"Name":"unsafe","SavedAtUtc":"2026-12-13T00:00:00Z","EnabledResourcePacks":["../escape.zip"],"EnabledShaderPacks":[]}],"RestorePoint":null}""");
                await AssertThrowsAsync<InvalidDataException>(() => service.ListAppearancePresetsAsync("ValidationInst"));
                TestRunner.Assert(!File.Exists(Path.Combine(root, "escape.zip")), "An invalid preset path wrote outside the instance.");
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        });

        await runner.CheckAsync("Appearance presets reject stale previews without changing packs and preserve restore points on no-op", async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "Sakana-Appearance-Stale-" + Guid.NewGuid().ToString("N"));
            var instance = Path.Combine(root, "instances", "StaleInst");
            Directory.CreateDirectory(Path.Combine(instance, "game"));
            try
            {
                var service = new LocalMinecraftPackService(root);
                var source = Path.Combine(root, "source");
                var a = Path.Combine(source, "A.zip");
                var b = Path.Combine(source, "B.zip");
                TestRunner.CreateZip(a, new Dictionary<string, string> { ["pack.mcmeta"] = "{}", ["assets/a.txt"] = "a" });
                TestRunner.CreateZip(b, new Dictionary<string, string> { ["pack.mcmeta"] = "{}", ["assets/b.txt"] = "b" });
                await service.ImportAsync("StaleInst", MinecraftLocalPackKind.ResourcePack, [a, b], null);
                await service.SetEnabledAsync("StaleInst", MinecraftLocalPackKind.ResourcePack, "A.zip", true, null);
                await service.SetEnabledAsync("StaleInst", MinecraftLocalPackKind.ResourcePack, "B.zip", false, null);
                await service.SaveAppearancePresetAsync("StaleInst", "A only");

                var stalePreview = await service.PreviewAppearancePresetAsync("StaleInst", "A only");
                await service.SetEnabledAsync("StaleInst", MinecraftLocalPackKind.ResourcePack, "A.zip", false, null);
                await service.SetEnabledAsync("StaleInst", MinecraftLocalPackKind.ResourcePack, "B.zip", true, null);
                await AssertThrowsAsync<AppearancePreviewChangedException>(() => service.ApplyAppearancePresetAsync("StaleInst", "A only", stalePreview));
                AssertEnabledNames(await service.ListAsync("StaleInst", MinecraftLocalPackKind.ResourcePack, null), "B.zip");

                var currentPreview = await service.PreviewAppearancePresetAsync("StaleInst", "A only");
                await AssertThrowsAsync<OperationCanceledException>(() => service.ApplyAppearancePresetAsync("StaleInst", "A only", currentPreview, new CancellationToken(true)));
                TestRunner.Assert(!(await service.ListAppearancePresetsAsync("StaleInst")).HasRestorePoint, "Cancellation created a restore point.");
                await service.ApplyAppearancePresetAsync("StaleInst", "A only", currentPreview);
                var metadataPath = Path.Combine(instance, ".sakana", "appearance-presets.json");
                var beforeNoOp = await File.ReadAllBytesAsync(metadataPath);
                var noOpPreview = await service.PreviewAppearancePresetAsync("StaleInst", "A only");
                TestRunner.Assert(noOpPreview.EnableResourcePacks.Count + noOpPreview.DisableResourcePacks.Count == 0,
                    "Reapplying the current appearance should have no pack operations.");
                await service.ApplyAppearancePresetAsync("StaleInst", "A only", noOpPreview);
                TestRunner.Assert(beforeNoOp.SequenceEqual(File.ReadAllBytes(metadataPath)),
                    "Applying an unchanged preset overwrote the previous restore point.");
                var restorePreview = await service.PreviewAppearancePresetRestoreAsync("StaleInst");
                await service.SetEnabledAsync("StaleInst", MinecraftLocalPackKind.ResourcePack, "B.zip", true, null);
                await AssertThrowsAsync<AppearancePreviewChangedException>(() => service.RestoreAppearancePresetAsync("StaleInst", restorePreview!));
                TestRunner.Assert(beforeNoOp.SequenceEqual(File.ReadAllBytes(metadataPath)),
                    "A stale restore request should not replace the restore point.");
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        });

        await runner.CheckAsync("Appearance presets handle unpacked packs, conflicting copies and broken metadata", async () =>
        {
            var root = Directory.CreateTempSubdirectory("Sakana-Preset-Folders-");
            try
            {
                var service = new LocalMinecraftPackService(root.FullName);
                var instance = Path.Combine(root.FullName, "instances", "Folders");
                var folder = Path.Combine(instance, "game", "resourcepacks", "Unpacked");
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, "pack.mcmeta"), "{}");
                await service.SaveAppearancePresetAsync("Folders", "Day / Night");
                Directory.Move(folder, folder + ".disabled");
                var preview = await service.PreviewAppearancePresetAsync("Folders", "Day / Night");
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, "pack.mcmeta"), "{}");
                await AssertThrowsAsync<InvalidOperationException>(() => service.ApplyAppearancePresetAsync("Folders", "Day / Night", preview));
                Directory.Move(folder, folder + "-other");
                await AssertThrowsAsync<AppearancePreviewChangedException>(() => service.ApplyAppearancePresetAsync("Folders", "Day / Night", preview));
                var updated = await service.PreviewAppearancePresetAsync("Folders", "Day / Night");
                await service.ApplyAppearancePresetAsync("Folders", "Day / Night", updated);
                TestRunner.Assert(Directory.Exists(folder) && Directory.Exists(folder + "-other.disabled"), "Folder switches failed");
                var metadata = Path.Combine(instance, ".sakana", "appearance-presets.json");
                foreach (var broken in new[] { "{", "{}", """{"SchemaVersion":1,"Presets":[null]}""" })
                {
                    File.WriteAllText(metadata, broken);
                    await AssertThrowsAsync<InvalidDataException>(() => service.SaveAppearancePresetAsync("Folders", "Keep"));
                    TestRunner.Assert(File.ReadAllText(metadata) == broken, "The damaged file was overwritten.");
                }
            }
            finally { root.Delete(recursive: true); }
        });

        await runner.CheckAsync("Appearance preset rollback reverses successful moves and preserves an earlier restore point when a pack is locked", async () =>
        {
            if (!OperatingSystem.IsWindows()) return;
            var root = Path.Combine(Path.GetTempPath(), "Sakana-Appearance-Rollback-" + Guid.NewGuid().ToString("N"));
            var instance = Path.Combine(root, "instances", "RollbackInst");
            var resourceDirectory = Path.Combine(instance, "game", "resourcepacks");
            var shaderDirectory = Path.Combine(instance, "game", "shaderpacks");
            Directory.CreateDirectory(Path.Combine(instance, "game"));
            try
            {
                var service = new LocalMinecraftPackService(root);
                var source = Path.Combine(root, "source");
                var resource = Path.Combine(source, "Resource.zip");
                var shader = Path.Combine(source, "Shader.zip");
                TestRunner.CreateZip(resource, new Dictionary<string, string> { ["pack.mcmeta"] = "{}", ["assets/a.txt"] = "a" });
                TestRunner.CreateZip(shader, new Dictionary<string, string> { ["shaders/a.vsh"] = "a" });
                await service.ImportAsync("RollbackInst", MinecraftLocalPackKind.ResourcePack, [resource], null);
                await service.ImportAsync("RollbackInst", MinecraftLocalPackKind.ShaderPack, [shader], null);
                await service.SetEnabledAsync("RollbackInst", MinecraftLocalPackKind.ResourcePack, "Resource.zip", true, null);
                await service.SetEnabledAsync("RollbackInst", MinecraftLocalPackKind.ShaderPack, "Shader.zip", true, null);
                await service.SaveAppearancePresetAsync("RollbackInst", "Enabled");
                await service.SetEnabledAsync("RollbackInst", MinecraftLocalPackKind.ResourcePack, "Resource.zip", false, null);
                await service.SetEnabledAsync("RollbackInst", MinecraftLocalPackKind.ShaderPack, "Shader.zip", false, null);

                var initialPreview = await service.PreviewAppearancePresetAsync("RollbackInst", "Enabled");
                await service.ApplyAppearancePresetAsync("RollbackInst", "Enabled", initialPreview);
                var backToDisabledPreview = await service.PreviewAppearancePresetRestoreAsync("RollbackInst");
                await service.RestoreAppearancePresetAsync("RollbackInst", backToDisabledPreview!);
                var restoreMetadataBeforeFailure = await File.ReadAllBytesAsync(Path.Combine(instance, ".sakana", "appearance-presets.json"));

                var target = Path.Combine(shaderDirectory, "Shader.zip.disabled");
                using (var fileLock = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    var preview = await service.PreviewAppearancePresetAsync("RollbackInst", "Enabled");
                    await AssertThrowsAsync<IOException>(() => service.ApplyAppearancePresetAsync("RollbackInst", "Enabled", preview));
                }

                TestRunner.Assert(File.Exists(Path.Combine(resourceDirectory, "Resource.zip.disabled")) &&
                                  !File.Exists(Path.Combine(resourceDirectory, "Resource.zip")),
                    "A resource pack moved before the locked shader should have been rolled back.");
                TestRunner.Assert(restoreMetadataBeforeFailure.SequenceEqual(File.ReadAllBytes(Path.Combine(instance, ".sakana", "appearance-presets.json"))),
                    "A failed apply replaced an earlier restore point.");
                var retry = await service.PreviewAppearancePresetRestoreAsync("RollbackInst");
                await service.RestoreAppearancePresetAsync("RollbackInst", retry!);
                TestRunner.Assert(File.Exists(Path.Combine(shaderDirectory, "Shader.zip")), "Retry did not recover the shader.");
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        });
    }

    private static void AssertEnabledNames(IReadOnlyList<MinecraftLocalPack> packs, string expectedName)
    {
        var enabled = packs.Where(pack => pack.IsEnabled).Select(pack => pack.FileName).ToArray();
        TestRunner.Assert(enabled.SequenceEqual([expectedName]), $"Expected only '{expectedName}' enabled; got {string.Join(", ", enabled)}.");
    }

    private static async Task AssertThrowsAsync<TException>(Func<Task> action) where TException : Exception
    {
        try
        {
            await action();
        }
        catch (TException)
        {
            return;
        }

        throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
    }
}
