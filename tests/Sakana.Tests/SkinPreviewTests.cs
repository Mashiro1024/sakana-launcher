using Sakana.Application;
using RenderOptions = Sakana.Application.MinecraftSkin3DRenderer.RenderOptions;
using TextureBuffer = Sakana.Application.MinecraftSkin3DRenderer.TextureBuffer;

namespace Sakana.Tests;

internal static class SkinPreviewTests
{
    private const int Width = 380;
    private const int Height = 390;

    public static async Task RunAsync(TestRunner runner)
    {
        await runner.CheckAsync("Default elytra keeps the player's scale and has continuous wings from the back", () =>
        {
            var skin = CreateFixtureSkin();
            foreach (var yaw in new[] { 165f, 180f, 195f })
            {
                var pose = new RenderOptions(YawDegrees: yaw, PitchDegrees: 4f);
                var wings = MinecraftSkin3DRenderer.Render3D(skin, null, Width, Height, pose with { PreviewElytra = true });
                var withoutWings = MinecraftSkin3DRenderer.Render3D(skin, null, Width, Height, pose);
                TestRunner.Assert(wings.AsSpan(0, Width * 95 * 4).SequenceEqual(withoutWings.AsSpan(0, Width * 95 * 4)),
                    $"Toggling elytra moved the player's head at yaw {yaw}");
                var components = GetWingComponentSizes(wings);
                TestRunner.Assert(components.Count >= 2 && components[1] > 500 && components.Skip(2).Sum() <= 2,
                    $"Broken or missing default elytra at yaw {yaw}: [{string.Join(", ", components)}]");
            }

            return Task.CompletedTask;
        });

        await runner.CheckAsync("Cape padding and side texels do not replace the default elytra wings", () =>
        {
            var skin = CreateFixtureSkin();
            var capePixels = new byte[128 * 64 * 4];
            for (var y = 0; y < 44; y++)
            {
                for (var x = 0; x < 48; x++)
                {
                    var index = (y * 128 + x) * 4;
                    capePixels[index + 1] = 255;
                    capePixels[index + 3] = 255;
                }
            }

            var cape = new TextureBuffer(capePixels, 128, 64);
            var pose = new RenderOptions(YawDegrees: 180, PitchDegrees: 4, PreviewElytra: true);
            var expected = MinecraftSkin3DRenderer.Render3D(skin, null, Width, Height, pose);
            var actual = MinecraftSkin3DRenderer.Render3D(skin, cape, Width, Height, pose);
            TestRunner.Assert(expected.AsSpan().SequenceEqual(actual), "The cape has no wing faces to use");
            return Task.CompletedTask;
        });

        await runner.CheckAsync("High-DPI skin preview does not sample adjacent UV regions at the leg seam", () =>
        {
            var skin = CreateFixtureSkin();
            PaintLegBack(12, 20);
            PaintLegBack(28, 52);
            // The adjoining texel at the right edge of one leg's back belongs to a different part.
            for (var y = 52; y < 64; y++)
            {
                var i = (y * 64 + 32) * 4;
                skin.BgraPixels[i] = 0;
                skin.BgraPixels[i + 1] = 255;
                skin.BgraPixels[i + 2] = 0;
            }

            const int w = 379, h = 390;
            var pixels = MinecraftSkin3DRenderer.Render3D(skin, null, w, h,
                new RenderOptions(YawDegrees: 180, PitchDegrees: 4, ShowOuterLayer: false));
            for (var y = 252; y < 318; y++)
            {
                var i = (y * w + w / 2) * 4;
                TestRunner.Assert(pixels[i + 2] > 120 && pixels[i + 1] < 75 && pixels[i] < 115,
                    $"The leg seam sampled an unrelated atlas texel at row {y}");
            }

            return Task.CompletedTask;

            void PaintLegBack(int u, int v)
            {
                for (var y = v; y < v + 12; y++)
                {
                    for (var x = u; x < u + 4; x++)
                    {
                        var i = (y * 64 + x) * 4;
                        skin.BgraPixels[i] = 94;
                        skin.BgraPixels[i + 1] = 61;
                        skin.BgraPixels[i + 2] = 204;
                    }
                }
            }
        });

        await runner.CheckAsync("Skin preview buffers can be reused across rotation, theme and scale changes", () =>
        {
            var skin = CreateFixtureSkin();
            var pixels = new byte[Width * Height * 4];
            var depth = new float[Width * Height];
            MinecraftSkin3DRenderer.Render3D(skin, null, Width, Height, new RenderOptions(), pixels, depth);
            var options = new RenderOptions(YawDegrees: 180, PreviewElytra: true, DarkCheckerboard: true, CheckerboardCellSize: 24);
            MinecraftSkin3DRenderer.Render3D(skin, null, Width, Height, options, pixels, depth);
            var expected = MinecraftSkin3DRenderer.Render3D(skin, null, Width, Height, options);
            TestRunner.Assert(expected.AsSpan().SequenceEqual(pixels), "A previously rendered frame changed the new frame");
            TestRunner.Assert(pixels[0] == pixels[23 * 4] && pixels[0] != pixels[24 * 4],
                "The checker pattern did not use the requested physical pixel size");
            return Task.CompletedTask;
        });
    }

    private static List<int> GetWingComponentSizes(byte[] pixels)
    {
        var wings = new bool[Width * Height];
        for (var index = 0; index < wings.Length; index++)
        {
            var i = index * 4;
            // The fallback uses blue-gray; the checker is neutral and the test skin is red/orange.
            wings[index] = pixels[i] > pixels[i + 1] && pixels[i + 1] > pixels[i + 2];
        }

        var sizes = new List<int>();
        var queue = new Queue<int>();
        for (var index = 0; index < wings.Length; index++)
        {
            if (!wings[index]) continue;
            Visit(index);
            var size = 0;
            while (queue.TryDequeue(out var current))
            {
                size++;
                if (current % Width > 0) Visit(current - 1);
                if (current % Width < Width - 1) Visit(current + 1);
                if (current >= Width) Visit(current - Width);
                if (current < wings.Length - Width) Visit(current + Width);
            }

            sizes.Add(size);
        }

        sizes.Sort((a, b) => b.CompareTo(a));
        return sizes;

        void Visit(int index)
        {
            if (!wings[index]) return;
            wings[index] = false;
            queue.Enqueue(index);
        }
    }

    private static TextureBuffer CreateFixtureSkin()
    {
        var pixels = new byte[64 * 64 * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 24;
            pixels[i + 1] = 110;
            pixels[i + 2] = 212;
            pixels[i + 3] = 255;
        }

        return new TextureBuffer(pixels, 64, 64);
    }
}
