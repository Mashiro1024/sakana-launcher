using System.Numerics;

namespace Sakana.Application;

/// <summary>
/// Pure-C# software 3D rasterizer for Minecraft skins, capes, and elytra.
/// Uses strict nearest-neighbor texture sampling and Z-buffered pixel rasterization
/// so skins look razor-sharp like Minecraft and Prism Launcher, with zero bilinear blur.
/// Output format is premultiplied BGRA8 (matching WinUI 3 WriteableBitmap PixelBuffer).
/// </summary>
public static class MinecraftSkin3DRenderer
{
    public sealed record RenderOptions(
        float YawDegrees = 22f,
        float PitchDegrees = 8f,
        float Zoom = 1.0f,
        bool IsSlim = false,
        bool ShowOuterLayer = true,
        bool WalkingPose = false,
        bool PreviewElytra = false,
        bool DarkCheckerboard = false,
        int CheckerboardCellSize = 12);

    public readonly record struct TextureBuffer(byte[] BgraPixels, int Width, int Height)
    {
        public bool IsValid => BgraPixels is not null && Width > 0 && Height > 0 && (long)Width * Height <= BgraPixels.LongLength / 4;
    }

    private readonly record struct Vertex3D(Vector3 Pos, float U, float V);

    private readonly record struct Quad3D(
        Vertex3D V0,
        Vertex3D V1,
        Vertex3D V2,
        Vertex3D V3,
        Vector3 Normal,
        TextureBuffer Texture,
        bool IsOuterLayer,
        bool TwoSided = false);

    private readonly record struct ProjectedVertex(float X, float Y, float Z, float U, float V);

    private readonly record struct ProjectedQuad(
        ProjectedVertex V0,
        ProjectedVertex V1,
        ProjectedVertex V2,
        ProjectedVertex V3,
        float Light,
        float AvgZ,
        TextureBuffer Texture,
        bool IsOuterLayer);

    private const float RasterCoverageTolerance = 0.0001f;
    private const float WingHingeX = 0.5f;
    private const float WingHingeY = 23.5f;
    private const float WingHingeZ = -2.35f;
    private const int WingWidth = 10;
    private const int WingHeight = 20;
    private static readonly (int Y, float Width)[] DefaultWingOutline =
        [(0, 8f), (2, 10f), (10, 9.5f), (14, 8f), (17, 6.5f), (WingHeight, 4f)];
    private static readonly TextureBuffer DefaultElytraTexture = CreateDefaultElytraTexture();

    /// <summary>
    /// Renders a full 3D Minecraft character (with optional outer layer, cape, or elytra) into a BGRA8 buffer.
    /// </summary>
    public static byte[] Render3D(
        TextureBuffer skin,
        TextureBuffer? cape,
        int outputWidth,
        int outputHeight,
        RenderOptions options)
    {
        var pixelCount = GetPixelCount(outputWidth, outputHeight);
        var pixels = new byte[pixelCount * 4];
        Render3D(skin, cape, outputWidth, outputHeight, options, pixels, skin.IsValid ? new float[pixelCount] : []);
        return pixels;
    }

    private static int GetPixelCount(int outputWidth, int outputHeight)
    {
        if (outputWidth <= 0 || outputHeight <= 0 || (long)outputWidth * outputHeight > Array.MaxLength / 4)
        {
            throw new ArgumentOutOfRangeException(nameof(outputWidth), "Output dimensions must be positive and fit in a BGRA buffer.");
        }

        return outputWidth * outputHeight;
    }

    /// <summary>Renders into reusable buffers so dragging and zooming need not allocate a new frame.</summary>
    public static void Render3D(
        TextureBuffer skin,
        TextureBuffer? cape,
        int outputWidth,
        int outputHeight,
        RenderOptions options,
        Span<byte> pixels,
        Span<float> depth)
    {
        var pixelCount = GetPixelCount(outputWidth, outputHeight);
        pixels = pixels[..(pixelCount * 4)];
        FillCheckerboard(pixels, outputWidth, outputHeight, options.DarkCheckerboard, options.CheckerboardCellSize);
        if (!skin.IsValid)
        {
            return;
        }

        depth = depth[..pixelCount];
        depth.Fill(float.PositiveInfinity);

        var isLegacy = skin.Height * 2 == skin.Width; // 64x32 (or 128x64 HD legacy)
        var armWidth = options.IsSlim && !isLegacy ? 3f : 4f;
        var swingDeg = options.WalkingPose ? 22f : 0f;

        var quads = new List<Quad3D>(128);

        // Head: [-4, 4] x [24, 32] x [-4, 4]
        AddMinecraftBox(quads, skin, -4f, 24f, -4f, 8f, 8f, 8f, 0, 0, mirror: false, isOuter: false, Matrix4x4.Identity);
        if (options.ShowOuterLayer)
        {
            AddMinecraftBox(quads, skin, -4.5f, 23.5f, -4.5f, 9f, 9f, 9f, 32, 0, mirror: false, isOuter: true, Matrix4x4.Identity, uvW: 8, uvH: 8, uvD: 8);
        }

        // Body: [-4, 4] x [12, 24] x [-2, 2]
        AddMinecraftBox(quads, skin, -4f, 12f, -2f, 8f, 12f, 4f, 16, 16, mirror: false, isOuter: false, Matrix4x4.Identity);
        if (options.ShowOuterLayer && !isLegacy)
        {
            AddMinecraftBox(quads, skin, -4.25f, 11.75f, -2.25f, 8.5f, 12.5f, 4.5f, 16, 32, mirror: false, isOuter: true, Matrix4x4.Identity, uvW: 8, uvH: 12, uvD: 4);
        }

        // Right Arm (-X side), pivoted at shoulder y=22
        var rightArmTransform = CreatePivotXRotation(yPivot: 22f, zPivot: 0f, degrees: swingDeg);
        AddMinecraftBox(quads, skin, -4f - armWidth, 12f, -2f, armWidth, 12f, 4f, 40, 16, mirror: false, isOuter: false, rightArmTransform, uvW: (int)armWidth, uvH: 12, uvD: 4);
        if (options.ShowOuterLayer && !isLegacy)
        {
            AddMinecraftBox(quads, skin, -4f - armWidth - 0.25f, 11.75f, -2.25f, armWidth + 0.5f, 12.5f, 4.5f, 40, 32, mirror: false, isOuter: true, rightArmTransform, uvW: (int)armWidth, uvH: 12, uvD: 4);
        }

        // Left Arm (+X side), pivoted at shoulder y=22
        var leftArmTransform = CreatePivotXRotation(yPivot: 22f, zPivot: 0f, degrees: -swingDeg);
        if (isLegacy)
        {
            AddMinecraftBox(quads, skin, 4f, 12f, -2f, armWidth, 12f, 4f, 40, 16, mirror: true, isOuter: false, leftArmTransform, uvW: (int)armWidth, uvH: 12, uvD: 4);
        }
        else
        {
            AddMinecraftBox(quads, skin, 4f, 12f, -2f, armWidth, 12f, 4f, 32, 48, mirror: false, isOuter: false, leftArmTransform, uvW: (int)armWidth, uvH: 12, uvD: 4);
            if (options.ShowOuterLayer)
            {
                AddMinecraftBox(quads, skin, 3.75f, 11.75f, -2.25f, armWidth + 0.5f, 12.5f, 4.5f, 48, 48, mirror: false, isOuter: true, leftArmTransform, uvW: (int)armWidth, uvH: 12, uvD: 4);
            }
        }

        // Right Leg (-X side), pivoted at hip y=12
        var rightLegTransform = CreatePivotXRotation(yPivot: 12f, zPivot: 0f, degrees: -swingDeg);
        AddMinecraftBox(quads, skin, -4f, 0f, -2f, 4f, 12f, 4f, 0, 16, mirror: false, isOuter: false, rightLegTransform);
        if (options.ShowOuterLayer && !isLegacy)
        {
            AddMinecraftBox(quads, skin, -4.25f, -0.25f, -2.25f, 4.5f, 12.5f, 4.5f, 0, 32, mirror: false, isOuter: true, rightLegTransform, uvW: 4, uvH: 12, uvD: 4);
        }

        // Left Leg (+X side), pivoted at hip y=12
        var leftLegTransform = CreatePivotXRotation(yPivot: 12f, zPivot: 0f, degrees: swingDeg);
        if (isLegacy)
        {
            AddMinecraftBox(quads, skin, 0f, 0f, -2f, 4f, 12f, 4f, 0, 16, mirror: true, isOuter: false, leftLegTransform);
        }
        else
        {
            AddMinecraftBox(quads, skin, 0f, 0f, -2f, 4f, 12f, 4f, 16, 48, mirror: false, isOuter: false, leftLegTransform);
            if (options.ShowOuterLayer)
            {
                AddMinecraftBox(quads, skin, -0.25f, -0.25f, -2.25f, 4.5f, 12.5f, 4.5f, 0, 48, mirror: false, isOuter: true, leftLegTransform, uvW: 4, uvH: 12, uvD: 4);
            }
        }

        // Cape or Elytra on back
        if (options.PreviewElytra)
        {
            // Padding or edge texels alone do not provide a wing face.
            var wingTexture = cape is { IsValid: true } c &&
                              (HasVisibleWingFace(c, 24) || HasVisibleWingFace(c, 36)) ? c : (TextureBuffer?)null;
            var wingPitch = (options.WalkingPose ? 22f : 14f) * MathF.PI / 180f;
            AddWing(mirror: false);
            AddWing(mirror: true);

            void AddWing(bool mirror)
            {
                var side = mirror ? -1f : 1f;
                var hinge = new Vector3(side * WingHingeX, WingHingeY, WingHingeZ);
                // Splay the tips outward and sweep them back, clear of the arms.
                var transform = Matrix4x4.CreateTranslation(-hinge) *
                                Matrix4x4.CreateRotationZ(side * 15f * MathF.PI / 180f) *
                                Matrix4x4.CreateRotationX(wingPitch) *
                                Matrix4x4.CreateRotationY(side * 10f * MathF.PI / 180f) *
                                Matrix4x4.CreateTranslation(hinge);
                if (wingTexture is { } texture)
                {
                    AddTexturedElytraWing(quads, texture, mirror, transform);
                }
                else
                {
                    AddDefaultElytraWing(quads, mirror, transform);
                }
            }
        }
        else if (cape is { IsValid: true } activeCape)
        {
            var capeTiltDeg = options.WalkingPose ? 22f : 9f;
            var capeTransform = CreatePivotXRotation(yPivot: 24f, zPivot: -2.05f, degrees: capeTiltDeg);
            AddCapeBox(quads, activeCape, capeTransform);
        }

        // Camera & rotation transform: center character vertically at (0, 16, 0)
        var yawRad = options.YawDegrees * MathF.PI / 180f;
        var pitchRad = Math.Clamp(options.PitchDegrees, -80f, 80f) * MathF.PI / 180f;
        var modelRot = Matrix4x4.CreateRotationY(yawRad) * Matrix4x4.CreateRotationX(pitchRad);

        const float cameraDistance = 68f;
        var zoom = Math.Clamp(options.Zoom, 0.5f, 2.2f);
        var focalLength = MathF.Min(outputWidth, outputHeight) * 1.48f * zoom;
        var centerX = outputWidth * 0.5f;
        var centerY = outputHeight * 0.5f;
        var lightDir = Vector3.Normalize(new Vector3(0.32f, 0.72f, 0.62f));

        var baseQuads = new List<ProjectedQuad>(quads.Count);
        var outerQuads = new List<ProjectedQuad>(quads.Count);

        foreach (var quad in quads)
        {
            var p0 = TransformPoint(quad.V0.Pos, modelRot);
            var p1 = TransformPoint(quad.V1.Pos, modelRot);
            var p2 = TransformPoint(quad.V2.Pos, modelRot);
            var p3 = TransformPoint(quad.V3.Pos, modelRot);

            var n = Vector3.Normalize(Vector3.TransformNormal(quad.Normal, modelRot));
            var pv0 = Project(p0, quad.V0.U, quad.V0.V, cameraDistance, focalLength, centerX, centerY);
            var pv1 = Project(p1, quad.V1.U, quad.V1.V, cameraDistance, focalLength, centerX, centerY);
            var pv2 = Project(p2, quad.V2.U, quad.V2.V, cameraDistance, focalLength, centerX, centerY);
            var pv3 = Project(p3, quad.V3.U, quad.V3.V, cameraDistance, focalLength, centerX, centerY);

            // Screen-space winding backface culling for opaque base layer; outer layer and elytra wings render two-sided (armorCutoutNoCull)
            var cross = (pv1.X - pv0.X) * (pv2.Y - pv0.Y) - (pv1.Y - pv0.Y) * (pv2.X - pv0.X);
            if (!quad.IsOuterLayer && !quad.TwoSided && cross < 0f)
            {
                continue;
            }

            var lightingNormal = cross < 0f ? -n : n;
            var ndotl = MathF.Max(0f, Vector3.Dot(lightingNormal, lightDir));
            var light = 0.78f + 0.24f * ndotl;
            var avgZ = (pv0.Z + pv1.Z + pv2.Z + pv3.Z) * 0.25f;

            var projected = new ProjectedQuad(pv0, pv1, pv2, pv3, light, avgZ, quad.Texture, quad.IsOuterLayer);
            if (quad.IsOuterLayer)
            {
                outerQuads.Add(projected);
            }
            else
            {
                baseQuads.Add(projected);
            }
        }

        // Rasterize opaque base body first (front-to-back for early Z reject)
        baseQuads.Sort((a, b) => a.AvgZ.CompareTo(b.AvgZ));
        foreach (var q in baseQuads)
        {
            RasterizeQuad(pixels, depth, outputWidth, outputHeight, q, writeDepthForTranslucent: true);
        }

        // Rasterize outer layers back-to-front so translucent outer pixels blend cleanly over inner layers
        outerQuads.Sort((a, b) => b.AvgZ.CompareTo(a.AvgZ));
        foreach (var q in outerQuads)
        {
            RasterizeQuad(pixels, depth, outputWidth, outputHeight, q, writeDepthForTranslucent: false);
        }
    }

    /// <summary>
    /// Renders a crisp nearest-neighbor 2D front + back thumbnail (just like Prism Launcher's skin wardrobe cards).
    /// </summary>
    public static byte[] RenderFrontBackThumbnail(
        TextureBuffer skin,
        bool isSlim,
        bool showOuterLayer,
        int scale = 2)
    {
        // Front (16x32) + 4px gap + Back (16x32) = 36x32 logical Minecraft pixels
        const int logicalW = 36;
        const int logicalH = 32;
        scale = Math.Clamp(scale, 1, 16);
        var outW = logicalW * scale;
        var outH = logicalH * scale;
        var output = new byte[outW * outH * 4];
        if (!skin.IsValid)
        {
            return output;
        }

        var isLegacy = skin.Height * 2 == skin.Width;
        isSlim &= !isLegacy;
        var armW = isSlim ? 3 : 4;
        var leftArmOffset = isSlim ? 1 : 0;

        // Draw Front at xOffset=0
        Blit2DPart(output, outW, outH, scale, skin, 8, 8, 8, 8, 4, 0, flipX: false); // Head
        Blit2DPart(output, outW, outH, scale, skin, 20, 20, 8, 12, 4, 8, flipX: false); // Body
        Blit2DPart(output, outW, outH, scale, skin, 44, 20, armW, 12, leftArmOffset, 8, flipX: false); // Right Arm
        Blit2DPart(output, outW, outH, scale, skin, isLegacy ? 44 : 36, isLegacy ? 20 : 52, armW, 12, 12, 8, flipX: isLegacy); // Left Arm
        Blit2DPart(output, outW, outH, scale, skin, 4, 20, 4, 12, 4, 20, flipX: false); // Right Leg
        Blit2DPart(output, outW, outH, scale, skin, isLegacy ? 4 : 20, isLegacy ? 20 : 52, 4, 12, 8, 20, flipX: isLegacy); // Left Leg

        if (showOuterLayer)
        {
            Blit2DPart(output, outW, outH, scale, skin, 40, 8, 8, 8, 4, 0, flipX: false); // Hat
            if (!isLegacy)
            {
                Blit2DPart(output, outW, outH, scale, skin, 20, 36, 8, 12, 4, 8, flipX: false); // Jacket
                Blit2DPart(output, outW, outH, scale, skin, 44, 36, armW, 12, leftArmOffset, 8, flipX: false); // Right Sleeve
                Blit2DPart(output, outW, outH, scale, skin, 52, 52, armW, 12, 12, 8, flipX: false); // Left Sleeve
                Blit2DPart(output, outW, outH, scale, skin, 4, 36, 4, 12, 4, 20, flipX: false); // Right Pants
                Blit2DPart(output, outW, outH, scale, skin, 4, 52, 4, 12, 8, 20, flipX: false); // Left Pants
            }
        }

        // Draw Back at xOffset=20 (Exact Slim back UVs: 51, 43, 59!)
        const int bx = 20;
        var rArmBackU = isSlim ? 51 : 52;
        var lArmBackU = isSlim ? 43 : 44;
        var lSleeveBackU = isSlim ? 59 : 60;

        Blit2DPart(output, outW, outH, scale, skin, 24, 8, 8, 8, bx + 4, 0, flipX: false); // Head Back
        Blit2DPart(output, outW, outH, scale, skin, 32, 20, 8, 12, bx + 4, 8, flipX: false); // Body Back
        Blit2DPart(output, outW, outH, scale, skin, isLegacy ? rArmBackU : lArmBackU, isLegacy ? 20 : 52, armW, 12, bx + leftArmOffset, 8, flipX: isLegacy); // Left Arm Back (viewer's left)
        Blit2DPart(output, outW, outH, scale, skin, rArmBackU, 20, armW, 12, bx + 12, 8, flipX: false); // Right Arm Back (viewer's right)
        Blit2DPart(output, outW, outH, scale, skin, isLegacy ? 12 : 28, isLegacy ? 20 : 52, 4, 12, bx + 4, 20, flipX: isLegacy); // Left Leg Back
        Blit2DPart(output, outW, outH, scale, skin, 12, 20, 4, 12, bx + 8, 20, flipX: false); // Right Leg Back

        if (showOuterLayer)
        {
            Blit2DPart(output, outW, outH, scale, skin, 56, 8, 8, 8, bx + 4, 0, flipX: false); // Hat Back
            if (!isLegacy)
            {
                Blit2DPart(output, outW, outH, scale, skin, 32, 36, 8, 12, bx + 4, 8, flipX: false); // Jacket Back
                Blit2DPart(output, outW, outH, scale, skin, lSleeveBackU, 52, armW, 12, bx + leftArmOffset, 8, flipX: false); // Left Sleeve Back
                Blit2DPart(output, outW, outH, scale, skin, rArmBackU, 36, armW, 12, bx + 12, 8, flipX: false); // Right Sleeve Back
                Blit2DPart(output, outW, outH, scale, skin, 12, 52, 4, 12, bx + 4, 20, flipX: false); // Left Pants Back
                Blit2DPart(output, outW, outH, scale, skin, 12, 36, 4, 12, bx + 8, 20, flipX: false); // Right Pants Back
            }
        }

        return output;
    }

    /// <summary>
    /// Renders a razor-sharp nearest-neighbor flat preview of the cape's front face (10x16 logical pixels).
    /// </summary>
    public static byte[] RenderCapeFlatPreview(TextureBuffer cape, int scale = 12)
    {
        scale = Math.Clamp(scale, 1, 32);
        var outW = 10 * scale;
        var outH = 16 * scale;
        var output = new byte[outW * outH * 4];
        if (!cape.IsValid)
        {
            return output;
        }

        var unitX = cape.Width / 64f;
        var unitY = cape.Height / 32f;

        for (var y = 0; y < outH; y++)
        {
            var srcY = Math.Clamp((int)((1f + (y + 0.5f) / scale) * unitY), 0, cape.Height - 1);
            for (var x = 0; x < outW; x++)
            {
                var srcX = Math.Clamp((int)((1f + (x + 0.5f) / scale) * unitX), 0, cape.Width - 1);
                var srcIdx = (srcY * cape.Width + srcX) * 4;
                var dstIdx = (y * outW + x) * 4;
                var alpha = cape.BgraPixels[srcIdx + 3];
                output[dstIdx] = (byte)((cape.BgraPixels[srcIdx] * alpha + 127) / 255);
                output[dstIdx + 1] = (byte)((cape.BgraPixels[srcIdx + 1] * alpha + 127) / 255);
                output[dstIdx + 2] = (byte)((cape.BgraPixels[srcIdx + 2] * alpha + 127) / 255);
                output[dstIdx + 3] = alpha;
            }
        }

        return output;
    }

    private static void AddMinecraftBox(
        List<Quad3D> quads,
        TextureBuffer tex,
        float x0,
        float y0,
        float z0,
        float w,
        float h,
        float d,
        int u,
        int v,
        bool mirror,
        bool isOuter,
        Matrix4x4 localTransform,
        int? uvW = null,
        int? uvH = null,
        int? uvD = null)
    {
        var tw = uvW ?? (int)MathF.Round(w);
        var th = uvH ?? (int)MathF.Round(h);
        var td = uvD ?? (int)MathF.Round(d);
        var texW = 64f;
        var texH = tex.Height * 2 == tex.Width ? 32f : 64f;

        var x1 = x0 + w;
        var y1 = y0 + h;
        var z1 = z0 + d;

        float U(float px) => px / texW;
        float V(float py) => py / texH;

        void EmitFace(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, float u0, float v0, float u1, float v1, Vector3 normal)
        {
            if (mirror)
            {
                (u0, u1) = (u1, u0);
            }

            // Keep exact shared-edge samples inside this face's UV rectangle. Otherwise a
            // pixel on a limb seam can read an unrelated texel from the next atlas region.
            var leftU = InsetEdge(U(u0), U(u1), tex.Width);
            var rightU = InsetEdge(U(u1), U(u0), tex.Width);
            var topV = InsetEdge(V(v0), V(v1), tex.Height);
            var bottomV = InsetEdge(V(v1), V(v0), tex.Height);
            quads.Add(new Quad3D(
                new Vertex3D(Vector3.Transform(p0, localTransform), leftU, topV),
                new Vertex3D(Vector3.Transform(p1, localTransform), rightU, topV),
                new Vertex3D(Vector3.Transform(p2, localTransform), rightU, bottomV),
                new Vertex3D(Vector3.Transform(p3, localTransform), leftU, bottomV),
                Vector3.Normalize(Vector3.TransformNormal(normal, localTransform)),
                tex,
                isOuter));
        }

        // Front (+Z): (u+d, v+d) to (u+d+w, v+d+h)
        EmitFace(
            new Vector3(x0, y1, z1), new Vector3(x1, y1, z1), new Vector3(x1, y0, z1), new Vector3(x0, y0, z1),
            u + td, v + td, u + td + tw, v + td + th,
            new Vector3(0, 0, 1));

        // Back (-Z): (u+2d+w, v+d) to (u+2d+2w, v+d+h)
        EmitFace(
            new Vector3(x1, y1, z0), new Vector3(x0, y1, z0), new Vector3(x0, y0, z0), new Vector3(x1, y0, z0),
            u + 2 * td + tw, v + td, u + 2 * td + 2 * tw, v + td + th,
            new Vector3(0, 0, -1));

        // Right (-X) & Left (+X): swap UV rects when mirrored so legacy limbs mirror cleanly
        var rightU0 = mirror ? u + td + tw : u;
        var rightU1 = rightU0 + td;
        var leftU0 = mirror ? u : u + td + tw;
        var leftU1 = leftU0 + td;

        EmitFace(
            new Vector3(x0, y1, z0), new Vector3(x0, y1, z1), new Vector3(x0, y0, z1), new Vector3(x0, y0, z0),
            rightU0, v + td, rightU1, v + td + th,
            new Vector3(-1, 0, 0));

        EmitFace(
            new Vector3(x1, y1, z1), new Vector3(x1, y1, z0), new Vector3(x1, y0, z0), new Vector3(x1, y0, z1),
            leftU0, v + td, leftU1, v + td + th,
            new Vector3(1, 0, 0));

        // Top (+Y): (u+d, v) to (u+d+w, v+d)
        EmitFace(
            new Vector3(x0, y1, z0), new Vector3(x1, y1, z0), new Vector3(x1, y1, z1), new Vector3(x0, y1, z1),
            u + td, v, u + td + tw, v + td,
            new Vector3(0, 1, 0));

        // Bottom (-Y): (u+d+w, v) to (u+d+2w, v+d)
        EmitFace(
            new Vector3(x0, y0, z1), new Vector3(x1, y0, z1), new Vector3(x1, y0, z0), new Vector3(x0, y0, z0),
            u + td + tw, v, u + td + 2 * tw, v + td,
            new Vector3(0, -1, 0));
    }

    private static float InsetEdge(float edge, float towards, int textureSize) =>
        edge + MathF.CopySign(MathF.Min(0.002f / textureSize, MathF.Abs(towards - edge) / 2), towards - edge);

    private static void AddCapeBox(List<Quad3D> quads, TextureBuffer cape, Matrix4x4 transform)
    {
        const float x0 = -5f, x1 = 5f, y0 = 8f, y1 = 24f, z0 = -3.05f, z1 = -2.05f;
        static float U(float px) => px / 64f;
        static float V(float py) => py / 32f;

        void Emit(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, float u0, float v0, float u1, float v1, Vector3 normal)
        {
            quads.Add(new Quad3D(
                new Vertex3D(Vector3.Transform(p0, transform), U(u0), V(v0)),
                new Vertex3D(Vector3.Transform(p1, transform), U(u1), V(v0)),
                new Vertex3D(Vector3.Transform(p2, transform), U(u1), V(v1)),
                new Vertex3D(Vector3.Transform(p3, transform), U(u0), V(v1)),
                Vector3.Normalize(Vector3.TransformNormal(normal, transform)),
                cape,
                IsOuterLayer: false));
        }

        // Outward face (-Z, visible from player's back) -> (1, 1) to (11, 17)
        Emit(new Vector3(x1, y1, z0), new Vector3(x0, y1, z0), new Vector3(x0, y0, z0), new Vector3(x1, y0, z0), 1, 1, 11, 17, new Vector3(0, 0, -1));
        // Inner face (+Z, facing player's back) -> (12, 1) to (22, 17)
        Emit(new Vector3(x0, y1, z1), new Vector3(x1, y1, z1), new Vector3(x1, y0, z1), new Vector3(x0, y0, z1), 12, 1, 22, 17, new Vector3(0, 0, 1));
        // Edges
        Emit(new Vector3(x0, y1, z0), new Vector3(x0, y1, z1), new Vector3(x0, y0, z1), new Vector3(x0, y0, z0), 11, 1, 12, 17, new Vector3(-1, 0, 0));
        Emit(new Vector3(x1, y1, z1), new Vector3(x1, y1, z0), new Vector3(x1, y0, z0), new Vector3(x1, y0, z1), 0, 1, 1, 17, new Vector3(1, 0, 0));
        Emit(new Vector3(x1, y1, z1), new Vector3(x0, y1, z1), new Vector3(x0, y1, z0), new Vector3(x1, y1, z0), 1, 0, 11, 1, new Vector3(0, 1, 0));
        Emit(new Vector3(x1, y0, z0), new Vector3(x0, y0, z0), new Vector3(x0, y0, z1), new Vector3(x1, y0, z1), 11, 0, 21, 1, new Vector3(0, -1, 0));
    }

    private static void AddTexturedElytraWing(List<Quad3D> quads, TextureBuffer tex, bool mirror, Matrix4x4 transform)
    {
        var x0 = mirror ? -WingHingeX - WingWidth : WingHingeX;
        var x1 = x0 + WingWidth;
        const float y0 = WingHingeY - WingHeight, y1 = WingHingeY;
        const float z0 = WingHingeZ - 2f, z1 = WingHingeZ;

        static float U(float px) => px / 64f;
        static float V(float py) => py / 32f;

        void Emit(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, float u0, float v0, float u1, float v1, Vector3 normal)
        {
            if (mirror)
            {
                (u0, u1) = (u1, u0);
            }

            quads.Add(new Quad3D(
                new Vertex3D(Vector3.Transform(p0, transform), U(u0), V(v0)),
                new Vertex3D(Vector3.Transform(p1, transform), U(u1), V(v0)),
                new Vertex3D(Vector3.Transform(p2, transform), U(u1), V(v1)),
                new Vertex3D(Vector3.Transform(p3, transform), U(u0), V(v1)),
                Vector3.Normalize(Vector3.TransformNormal(normal, transform)),
                tex,
                IsOuterLayer: false,
                TwoSided: true));
        }

        // Standard Minecraft cape elytra wing UV starts at (22, 0), w=10, h=20, d=2:
        // Outward face (-Z): (24, 2) to (34, 22); Inward face (+Z): (36, 2) to (46, 22)
        // Swap side-edge UVs when mirrored so curved outer edge (22..24) always matches the wingtip.
        var negXEdgeU0 = mirror ? 22f : 34f;
        var posXEdgeU0 = mirror ? 34f : 22f;
        Emit(new Vector3(x1, y1, z0), new Vector3(x0, y1, z0), new Vector3(x0, y0, z0), new Vector3(x1, y0, z0), 24, 2, 34, 22, new Vector3(0, 0, -1));
        Emit(new Vector3(x0, y1, z1), new Vector3(x1, y1, z1), new Vector3(x1, y0, z1), new Vector3(x0, y0, z1), 36, 2, 46, 22, new Vector3(0, 0, 1));
        Emit(new Vector3(x0, y1, z0), new Vector3(x0, y1, z1), new Vector3(x0, y0, z1), new Vector3(x0, y0, z0), negXEdgeU0, 2, negXEdgeU0 + 2f, 22, new Vector3(-1, 0, 0));
        Emit(new Vector3(x1, y1, z1), new Vector3(x1, y1, z0), new Vector3(x1, y0, z0), new Vector3(x1, y0, z1), posXEdgeU0, 2, posXEdgeU0 + 2f, 22, new Vector3(1, 0, 0));
        Emit(new Vector3(x1, y1, z1), new Vector3(x0, y1, z1), new Vector3(x0, y1, z0), new Vector3(x1, y1, z0), 24, 0, 34, 2, new Vector3(0, 1, 0));
        Emit(new Vector3(x1, y0, z0), new Vector3(x0, y0, z0), new Vector3(x0, y0, z1), new Vector3(x1, y0, z1), 34, 0, 44, 2, new Vector3(0, -1, 0));
    }

    private static void AddDefaultElytraWing(List<Quad3D> quads, bool mirror, Matrix4x4 transform)
    {
        const float thickness = 0.9f;
        var side = mirror ? -1f : 1f;

        // Build the sides from the same outline as the two faces. Cutting holes in a box's face
        // with alpha leaves disconnected strips when the player or the camera is turned.
        for (var i = 1; i < DefaultWingOutline.Length; i++)
        {
            var (y0, outer0) = DefaultWingOutline[i - 1];
            var (y1, outer1) = DefaultWingOutline[i];
            Emit((outer0, y0, thickness), (0, y0, thickness), (0, y1, thickness), (outer1, y1, thickness), face: true);
            Emit((0, y0, 0), (outer0, y0, 0), (outer1, y1, 0), (0, y1, 0), face: true);
            Emit((outer0, y0, 0), (outer0, y0, thickness), (outer1, y1, thickness), (outer1, y1, 0), face: false);
        }

        var shoulder = DefaultWingOutline[0].Width;
        var tip = DefaultWingOutline[^1].Width;
        Emit((0, 0, thickness), (0, 0, 0), (0, WingHeight, 0), (0, WingHeight, thickness), face: false);
        Emit((shoulder, 0, 0), (0, 0, 0), (0, 0, thickness), (shoulder, 0, thickness), face: false);
        Emit((tip, WingHeight, thickness), (0, WingHeight, thickness), (0, WingHeight, 0), (tip, WingHeight, 0), face: false);

        void Emit((float X, float Y, float Depth) a, (float X, float Y, float Depth) b,
                  (float X, float Y, float Depth) c, (float X, float Y, float Depth) d, bool face)
        {
            if (mirror)
            {
                (b, d) = (d, b);
            }

            var v0 = Vertex(a, face);
            var v1 = Vertex(b, face);
            var v2 = Vertex(c, face);
            var v3 = Vertex(d, face);
            var normal = Vector3.Normalize(Vector3.Cross(v2.Pos - v0.Pos, v1.Pos - v0.Pos));
            quads.Add(new Quad3D(v0, v1, v2, v3, normal, DefaultElytraTexture, IsOuterLayer: false));
        }

        Vertex3D Vertex((float X, float Y, float Depth) point, bool face) => new(
            Vector3.Transform(new Vector3(side * (WingHingeX + point.X), WingHingeY - point.Y, WingHingeZ - point.Depth), transform),
            face ? point.X / WingWidth : 0.5f / WingWidth,
            face ? point.Y / (WingHeight + 1) : (WingHeight + 0.5f) / (WingHeight + 1));
    }

    private static TextureBuffer CreateDefaultElytraTexture()
    {
        // An original, pixel-art slate pattern, with a solid darker texel row for the bevels.
        var pixels = new byte[WingWidth * (WingHeight + 1) * 4];
        var segment = 1;
        for (var y = 0; y <= WingHeight; y++)
        {
            while (y >= DefaultWingOutline[segment].Y && segment < DefaultWingOutline.Length - 1)
            {
                segment++;
            }

            var (y0, x0) = DefaultWingOutline[segment - 1];
            var (y1, x1) = DefaultWingOutline[segment];
            var outline = x0 + (x1 - x0) * ((y + 0.5f - y0) / (y1 - y0));
            for (var x = 0; x < WingWidth; x++)
            {
                var rim = y is 0 or WingHeight || x == 0 || x + 0.5f > outline - 1.25f || y == WingHeight - 1;
                var band = (x + y / 3) % 4;
                var tone = rim ? 99 : 160 - y * 2 + (band == 0 ? -9 : band == 1 ? 4 : 0);
                var index = (y * WingWidth + x) * 4;
                pixels[index] = (byte)(tone + 15);
                pixels[index + 1] = (byte)(tone + 5);
                pixels[index + 2] = (byte)tone;
                pixels[index + 3] = 255;
            }
        }

        return new TextureBuffer(pixels, WingWidth, WingHeight + 1);
    }

    private static bool HasVisibleWingFace(TextureBuffer tex, int u)
    {
        var sx0 = (int)((long)u * tex.Width / 64);
        var sx1 = (int)((long)(u + WingWidth) * tex.Width / 64);
        var sy0 = (int)(2L * tex.Height / 32);
        var sy1 = (int)((long)(2 + WingHeight) * tex.Height / 32);
        var visibleCount = 0;
        for (var y = sy0; y < sy1; y++)
        {
            for (var x = sx0; x < sx1; x++)
            {
                if (tex.BgraPixels[(y * tex.Width + x) * 4 + 3] > 20)
                {
                    if (++visibleCount >= 12)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static Matrix4x4 CreatePivotXRotation(float yPivot, float zPivot, float degrees)
    {
        if (MathF.Abs(degrees) < 0.001f)
        {
            return Matrix4x4.Identity;
        }

        return Matrix4x4.CreateTranslation(0f, -yPivot, -zPivot)
            * Matrix4x4.CreateRotationX(degrees * MathF.PI / 180f)
            * Matrix4x4.CreateTranslation(0f, yPivot, zPivot);
    }

    private static Vector3 TransformPoint(Vector3 pos, Matrix4x4 modelRot)
    {
        var centered = new Vector3(pos.X, pos.Y - 16f, pos.Z);
        return Vector3.Transform(centered, modelRot);
    }

    private static ProjectedVertex Project(
        Vector3 world,
        float u,
        float v,
        float cameraDistance,
        float focalLength,
        float centerX,
        float centerY)
    {
        var depth = MathF.Max(1f, cameraDistance - world.Z);
        var inv = focalLength / depth;
        return new ProjectedVertex(
            centerX + world.X * inv,
            centerY - world.Y * inv,
            depth,
            u,
            v);
    }

    private static void RasterizeQuad(
        Span<byte> pixels,
        Span<float> depthBuffer,
        int width,
        int height,
        ProjectedQuad q,
        bool writeDepthForTranslucent)
    {
        RasterizeTriangle(pixels, depthBuffer, width, height, q.V0, q.V1, q.V2, q.Light, q.Texture, q.IsOuterLayer, writeDepthForTranslucent);
        RasterizeTriangle(pixels, depthBuffer, width, height, q.V0, q.V2, q.V3, q.Light, q.Texture, q.IsOuterLayer, writeDepthForTranslucent);
    }

    private static void RasterizeTriangle(
        Span<byte> pixels,
        Span<float> depthBuffer,
        int width,
        int height,
        ProjectedVertex a,
        ProjectedVertex b,
        ProjectedVertex c,
        float light,
        TextureBuffer tex,
        bool isOuterLayer,
        bool writeDepthForTranslucent)
    {
        var minX = Math.Clamp((int)MathF.Floor(MathF.Min(a.X, MathF.Min(b.X, c.X))), 0, width - 1);
        var maxX = Math.Clamp((int)MathF.Ceiling(MathF.Max(a.X, MathF.Max(b.X, c.X))), 0, width - 1);
        var minY = Math.Clamp((int)MathF.Floor(MathF.Min(a.Y, MathF.Min(b.Y, c.Y))), 0, height - 1);
        var maxY = Math.Clamp((int)MathF.Ceiling(MathF.Max(a.Y, MathF.Max(b.Y, c.Y))), 0, height - 1);

        var area = Edge(a.X, a.Y, b.X, b.Y, c.X, c.Y);
        if (MathF.Abs(area) < 1e-4f)
        {
            return;
        }

        var coverageTolerance = RasterCoverageTolerance / MathF.Abs(area);
        var invArea = 1f / area;
        var invZa = 1f / a.Z;
        var invZb = 1f / b.Z;
        var invZc = 1f / c.Z;

        var uZa = a.U * invZa;
        var uZb = b.U * invZb;
        var uZc = c.U * invZc;
        var vZa = a.V * invZa;
        var vZb = b.V * invZb;
        var vZc = c.V * invZc;

        var texW = tex.Width;
        var texH = tex.Height;
        var texPixels = tex.BgraPixels;

        for (var y = minY; y <= maxY; y++)
        {
            var py = y + 0.5f;
            var rowOffset = y * width;
            for (var x = minX; x <= maxX; x++)
            {
                var px = x + 0.5f;
                var w0 = Edge(b.X, b.Y, c.X, c.Y, px, py) * invArea;
                var w1 = Edge(c.X, c.Y, a.X, a.Y, px, py) * invArea;
                var w2 = 1f - w0 - w1;
                if (w0 < -coverageTolerance || w1 < -coverageTolerance || w2 < -coverageTolerance)
                {
                    continue;
                }

                var invZ = w0 * invZa + w1 * invZb + w2 * invZc;
                if (invZ <= 0f)
                {
                    continue;
                }

                var z = 1f / invZ;
                var bufIdx = rowOffset + x;
                if (z >= depthBuffer[bufIdx])
                {
                    continue;
                }

                var u = (w0 * uZa + w1 * uZb + w2 * uZc) * z;
                var v = (w0 * vZa + w1 * vZb + w2 * vZc) * z;

                var tx = Math.Clamp((int)MathF.Floor(u * texW), 0, texW - 1);
                var ty = Math.Clamp((int)MathF.Floor(v * texH), 0, texH - 1);
                var tidx = (ty * texW + tx) * 4;
                var srcB = texPixels[tidx];
                var srcG = texPixels[tidx + 1];
                var srcR = texPixels[tidx + 2];
                var srcA = texPixels[tidx + 3];

                if (srcA == 0)
                {
                    continue;
                }

                // Source textures are straight BGRA; the canvas is opaque after compositing.
                var litB = (byte)Math.Clamp((int)(srcB * light), 0, 255);
                var litG = (byte)Math.Clamp((int)(srcG * light), 0, 255);
                var litR = (byte)Math.Clamp((int)(srcR * light), 0, 255);

                var pidx = bufIdx * 4;
                if (srcA >= 250 || (!isOuterLayer && writeDepthForTranslucent))
                {
                    pixels[pidx] = litB;
                    pixels[pidx + 1] = litG;
                    pixels[pidx + 2] = litR;
                    pixels[pidx + 3] = 255;
                    depthBuffer[bufIdx] = z;
                }
                else
                {
                    var alpha = srcA / 255f;
                    var invAlpha = 1f - alpha;
                    pixels[pidx] = (byte)Math.Clamp((int)(litB * alpha + pixels[pidx] * invAlpha), 0, 255);
                    pixels[pidx + 1] = (byte)Math.Clamp((int)(litG * alpha + pixels[pidx + 1] * invAlpha), 0, 255);
                    pixels[pidx + 2] = (byte)Math.Clamp((int)(litR * alpha + pixels[pidx + 2] * invAlpha), 0, 255);
                    pixels[pidx + 3] = 255;
                    if (writeDepthForTranslucent)
                    {
                        depthBuffer[bufIdx] = z;
                    }
                }
            }
        }
    }

    private static float Edge(float ax, float ay, float bx, float by, float px, float py) =>
        (px - ax) * (by - ay) - (py - ay) * (bx - ax);

    private static void FillCheckerboard(Span<byte> pixels, int width, int height, bool dark, int cell)
    {
        byte c1 = dark ? (byte)36 : (byte)245;
        byte c2 = dark ? (byte)43 : (byte)236;
        cell = Math.Max(1, cell);

        for (var y = 0; y < height; y++)
        {
            var cy = y / cell;
            var row = y * width;
            for (var x = 0; x < width; x++)
            {
                var c = ((x / cell + cy) & 1) == 0 ? c1 : c2;
                var idx = (row + x) * 4;
                pixels[idx] = c;
                pixels[idx + 1] = c;
                pixels[idx + 2] = c;
                pixels[idx + 3] = 255;
            }
        }
    }

    private static void Blit2DPart(
        byte[] output,
        int outW,
        int outH,
        int scale,
        TextureBuffer skin,
        int srcU,
        int srcV,
        int partW,
        int partH,
        int dstLogicalX,
        int dstLogicalY,
        bool flipX)
    {
        var unitX = skin.Width / 64f;
        var unitY = skin.Height / (skin.Height * 2 == skin.Width ? 32f : 64f);

        for (var ly = 0; ly < partH; ly++)
        {
            var sy = Math.Clamp((int)((srcV + ly + 0.5f) * unitY), 0, skin.Height - 1);
            for (var lx = 0; lx < partW; lx++)
            {
                var sampleLx = flipX ? partW - 1 - lx : lx;
                var sx = Math.Clamp((int)((srcU + sampleLx + 0.5f) * unitX), 0, skin.Width - 1);
                var sIdx = (sy * skin.Width + sx) * 4;
                var srcA = skin.BgraPixels[sIdx + 3];
                if (srcA == 0)
                {
                    continue;
                }

                var srcB = skin.BgraPixels[sIdx];
                var srcG = skin.BgraPixels[sIdx + 1];
                var srcR = skin.BgraPixels[sIdx + 2];

                var px0 = (dstLogicalX + lx) * scale;
                var py0 = (dstLogicalY + ly) * scale;
                for (var dy = 0; dy < scale; dy++)
                {
                    var oy = py0 + dy;
                    if (oy < 0 || oy >= outH) continue;
                    for (var dx = 0; dx < scale; dx++)
                    {
                        var ox = px0 + dx;
                        if (ox < 0 || ox >= outW) continue;
                        var dIdx = (oy * outW + ox) * 4;
                        if (srcA == 255)
                        {
                            output[dIdx] = srcB;
                            output[dIdx + 1] = srcG;
                            output[dIdx + 2] = srcR;
                            output[dIdx + 3] = 255;
                        }
                        else
                        {
                            var a = srcA / 255f;
                            var inv = 1f - a;
                            var dstA = output[dIdx + 3] / 255f;
                            var outA = a + dstA * inv;
                            if (outA > 0f)
                            {
                                // Write premultiplied BGRA8 for WinUI 3 WriteableBitmap
                                output[dIdx] = (byte)Math.Clamp((int)((srcB * a + output[dIdx] * inv)), 0, 255);
                                output[dIdx + 1] = (byte)Math.Clamp((int)((srcG * a + output[dIdx + 1] * inv)), 0, 255);
                                output[dIdx + 2] = (byte)Math.Clamp((int)((srcR * a + output[dIdx + 2] * inv)), 0, 255);
                                output[dIdx + 3] = (byte)Math.Clamp((int)(outA * 255f), 0, 255);
                            }
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// Renders a razor-sharp 2D Minecraft player head avatar (base face + outer hat overlay)
    /// using strict nearest-neighbor sampling. Output is premultiplied BGRA8 (opaque alpha = 255).
    /// </summary>
    public static byte[] RenderAvatarHeadBgra(TextureBuffer skin, int outputSize = 64)
    {
        if (outputSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(outputSize), "Avatar size must be positive.");
        }

        var pixels = new byte[outputSize * outputSize * 4];
        if (!skin.IsValid)
        {
            return pixels;
        }

        var isLegacy = skin.Height * 2 == skin.Width;
        var scaleX = skin.Width / 64.0;
        var scaleY = skin.Height / (isLegacy ? 32.0 : 64.0);
        var applyHat = ShouldApplyHatOverlay(skin, scaleX, scaleY);

        for (var py = 0; py < outputSize; py++)
        {
            var localV = py * 8.0 / outputSize;
            for (var px = 0; px < outputSize; px++)
            {
                var localU = px * 8.0 / outputSize;

                var faceX = Math.Clamp((int)((8.0 + localU) * scaleX), 0, skin.Width - 1);
                var faceY = Math.Clamp((int)((8.0 + localV) * scaleY), 0, skin.Height - 1);
                var faceIdx = (faceY * skin.Width + faceX) * 4;
                int b = skin.BgraPixels[faceIdx];
                int g = skin.BgraPixels[faceIdx + 1];
                int r = skin.BgraPixels[faceIdx + 2];

                if (applyHat)
                {
                    var hatX = Math.Clamp((int)((40.0 + localU) * scaleX), 0, skin.Width - 1);
                    var hatY = Math.Clamp((int)((8.0 + localV) * scaleY), 0, skin.Height - 1);
                    var hatIdx = (hatY * skin.Width + hatX) * 4;
                    int ha = skin.BgraPixels[hatIdx + 3];
                    if (ha > 0)
                    {
                        int hb = skin.BgraPixels[hatIdx];
                        int hg = skin.BgraPixels[hatIdx + 1];
                        int hr = skin.BgraPixels[hatIdx + 2];
                        var inv = 255 - ha;
                        b = (hb * ha + b * inv + 127) / 255;
                        g = (hg * ha + g * inv + 127) / 255;
                        r = (hr * ha + r * inv + 127) / 255;
                    }
                }

                var dst = (py * outputSize + px) * 4;
                pixels[dst] = (byte)Math.Clamp(b, 0, 255);
                pixels[dst + 1] = (byte)Math.Clamp(g, 0, 255);
                pixels[dst + 2] = (byte)Math.Clamp(r, 0, 255);
                pixels[dst + 3] = 255;
            }
        }

        return pixels;
    }

    private static bool ShouldApplyHatOverlay(TextureBuffer skin, double scaleX, double scaleY)
    {
        var xStart = Math.Clamp((int)(40.0 * scaleX), 0, skin.Width - 1);
        var xEnd = Math.Clamp((int)(48.0 * scaleX), xStart + 1, skin.Width);
        var yStart = Math.Clamp((int)(8.0 * scaleY), 0, skin.Height - 1);
        var yEnd = Math.Clamp((int)(16.0 * scaleY), yStart + 1, skin.Height);

        var anyVisible = false;
        var allOpaque = true;
        var firstIdx = (yStart * skin.Width + xStart) * 4;
        var firstB = skin.BgraPixels[firstIdx];
        var firstG = skin.BgraPixels[firstIdx + 1];
        var firstR = skin.BgraPixels[firstIdx + 2];
        var allSameColor = true;

        for (var y = yStart; y < yEnd; y++)
        {
            for (var x = xStart; x < xEnd; x++)
            {
                var idx = (y * skin.Width + x) * 4;
                var a = skin.BgraPixels[idx + 3];
                if (a > 0) anyVisible = true;
                if (a < 255) allOpaque = false;
                if (skin.BgraPixels[idx] != firstB ||
                    skin.BgraPixels[idx + 1] != firstG ||
                    skin.BgraPixels[idx + 2] != firstR)
                {
                    allSameColor = false;
                }
            }
        }

        if (!anyVisible) return false;
        if (allOpaque && allSameColor) return false;
        return true;
    }
}
