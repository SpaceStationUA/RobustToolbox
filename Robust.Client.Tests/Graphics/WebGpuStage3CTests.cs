using System.Numerics;
using NUnit.Framework;
using Robust.Client.Graphics;
using Robust.Client.Graphics.Clyde;
using Robust.Shared.Graphics;
using Robust.Shared.Map;
using Robust.Shared.Maths;

namespace Robust.Client.Tests.Graphics;

[TestFixture]
public sealed class WebGpuStage3CTests
{
    [Test]
    public void ComputeWgpuScaledSize_RoundsEvenAndClamps()
    {
        Assert.That(Clyde.ComputeWgpuScaledSize(new Vector2i(1366, 769), 1.0f), Is.EqualTo(new Vector2i(1366, 769)));
        Assert.That(Clyde.ComputeWgpuScaledSize(new Vector2i(1366, 769), 0.999f), Is.EqualTo(new Vector2i(1366, 769)));
        Assert.That(Clyde.ComputeWgpuScaledSize(new Vector2i(1920, 1080), 0.80f), Is.EqualTo(new Vector2i(1536, 864)));
        Assert.That(Clyde.ComputeWgpuScaledSize(new Vector2i(1280, 720), 0.75f), Is.EqualTo(new Vector2i(960, 540)));
        Assert.That(Clyde.ComputeWgpuScaledSize(new Vector2i(256, 256), 0.50f), Is.EqualTo(new Vector2i(128, 128)));
        Assert.That(Clyde.ComputeWgpuScaledSize(new Vector2i(160, 160), 0.50f), Is.EqualTo(new Vector2i(128, 128)));
        Assert.That(Clyde.ComputeWgpuScaledSize(new Vector2i(129, 129), 0.50f), Is.EqualTo(new Vector2i(128, 128)));

        foreach (var size in new[]
                 {
                     new Vector2i(1366, 769), new Vector2i(1920, 1080), new Vector2i(1601, 901),
                     new Vector2i(128, 128), new Vector2i(300, 200),
                 })
        {
            foreach (var scale in new[] { 0.5f, 0.6f, 0.75f, 0.8f, 0.93f })
            {
                var scaled = Clyde.ComputeWgpuScaledSize(size, scale);
                Assert.That(scaled.X % 2, Is.Zero);
                Assert.That(scaled.Y % 2, Is.Zero);
                Assert.That(scaled.X, Is.GreaterThanOrEqualTo(128));
                Assert.That(scaled.Y, Is.GreaterThanOrEqualTo(128));
                Assert.That(scaled.X, Is.LessThanOrEqualTo(size.X));
                Assert.That(scaled.Y, Is.LessThanOrEqualTo(size.Y));
            }
        }
    }

    [Test]
    public void GetWgpuEffectiveRenderScale_KeepsProjectionInvariant()
    {
        var viewportSize = new Vector2i(1280, 720);
        var viewportRenderScale = new Vector2(1.0f, 1.0f);
        var scaledSize = new Vector2i(1024, 576);
        var effective = Clyde.GetWgpuEffectiveRenderScale(viewportSize, viewportRenderScale, scaledSize);
        Assert.That(effective.X, Is.EqualTo(0.8f).Within(1e-6f));
        Assert.That(effective.Y, Is.EqualTo(0.8f).Within(1e-6f));
        Assert.That(Clyde.GetWgpuEffectiveRenderScale(viewportSize, viewportRenderScale, viewportSize), Is.EqualTo(viewportRenderScale));

        var camera = new Vector2(12.5f, -7.25f);
        var worldPoint = new Vector2(19.0f, 3.5f);
        const float eyeScale = 1.0f;
        const float ppm = EyeManager.PixelsPerMeter;

        Matrix3x2 BuildView(Vector2i targetSize, Vector2 renderScale)
        {
            var view = Matrix3Helpers.CreateInverseTransform(
                camera.X,
                camera.Y,
                0f,
                1f / (eyeScale * renderScale.X),
                1f / (eyeScale * renderScale.Y));
            return view;
        }

        Matrix3x2 BuildProj(Vector2i targetSize)
        {
            return new Matrix3x2(ppm * 2f / targetSize.X, 0f, 0f, ppm * 2f / targetSize.Y, 0f, 0f);
        }

        var fullView = BuildView(viewportSize, viewportRenderScale);
        var fullProj = BuildProj(viewportSize);
        var scaledView = BuildView(scaledSize, effective);
        var scaledProj = BuildProj(scaledSize);

        var fullClip = Vector2.Transform(Vector2.Transform(worldPoint, fullView), fullProj);
        var scaledClip = Vector2.Transform(Vector2.Transform(worldPoint, scaledView), scaledProj);
        Assert.That(scaledClip.X, Is.EqualTo(fullClip.X).Within(1e-5f));
        Assert.That(scaledClip.Y, Is.EqualTo(fullClip.Y).Within(1e-5f));
    }

    [Test]
    public void ComputeWgpuGiReprojMatrix_PositiveXYPanMatchesExactUvShift()
    {
        const int W = 1280;
        const int H = 720;
        const float ppm = EyeManager.PixelsPerMeter;
        var proj = new Matrix3x2(ppm * 2f / W, 0f, 0f, ppm * 2f / H, 0f, 0f);
        const float dx = 5.0f;
        const float dy = 3.0f;

        var prevView = Matrix3Helpers.CreateInverseTransform(10f, 20f, 0f, 1f, 1f);
        var currView = Matrix3Helpers.CreateInverseTransform(10f + dx, 20f + dy, 0f, 1f, 1f);

        var ok = Clyde.ComputeWgpuGiReprojMatrix(proj, prevView, proj, currView, out var reproj);
        Assert.That(ok, Is.True);

        var expectedShift = new Vector2(dx * ppm / W, dy * ppm / H);
        Assert.That(expectedShift.X, Is.GreaterThan(0f));
        Assert.That(expectedShift.Y, Is.GreaterThan(0f));
        Assert.That(reproj.M11, Is.EqualTo(1f).Within(1e-5f));
        Assert.That(reproj.M22, Is.EqualTo(1f).Within(1e-5f));
        Assert.That(reproj.M12, Is.EqualTo(0f).Within(1e-5f));
        Assert.That(reproj.M21, Is.EqualTo(0f).Within(1e-5f));
        Assert.That(reproj.M31, Is.EqualTo(expectedShift.X).Within(1e-5f));
        Assert.That(reproj.M32, Is.EqualTo(expectedShift.Y).Within(1e-5f));

        var sampleUv = new Vector2(0.23f, 0.67f);
        var reprojected = Vector2.Transform(sampleUv, reproj);
        Assert.That(reprojected.X, Is.EqualTo(sampleUv.X + expectedShift.X).Within(1e-5f));
        Assert.That(reprojected.Y, Is.EqualTo(sampleUv.Y + expectedShift.Y).Within(1e-5f));
    }

    [Test]
    public void ComputeWgpuGiReprojMatrix_RejectsInvalidMatrices()
    {
        const int W = 1280;
        const int H = 720;
        const float ppm = EyeManager.PixelsPerMeter;
        var proj = new Matrix3x2(ppm * 2f / W, 0f, 0f, ppm * 2f / H, 0f, 0f);
        var view = Matrix3Helpers.CreateInverseTransform(0f, 0f, 0f, 1f, 1f);

        // Singular current matrix.
        var singular = new Matrix3x2(0f, 0f, 0f, 0f, 0f, 0f);
        Assert.That(Clyde.ComputeWgpuGiReprojMatrix(proj, view, singular, view, out _), Is.False);

        // Zoom/scale ratio outside [0.8, 1.25].
        var zoomedProj = Matrix3x2.CreateScale(2.0f) * proj;
        Assert.That(Clyde.ComputeWgpuGiReprojMatrix(zoomedProj, view, proj, view, out _), Is.False);
        var mildProj = Matrix3x2.CreateScale(1.1f) * proj;
        Assert.That(Clyde.ComputeWgpuGiReprojMatrix(mildProj, view, proj, view, out _), Is.True);

        // Translation magnitude > 0.35 UV.
        var farView = Matrix3Helpers.CreateInverseTransform(W * 0.5f / ppm, 0f, 0f, 1f, 1f);
        Assert.That(Clyde.ComputeWgpuGiReprojMatrix(proj, farView, proj, view, out _), Is.False);
    }

    [Test]
    public void GetWgpuWorldToSceneLocalMatrix_MatchesScaledWorldAndScreenClip()
    {
        var eye = new Eye
        {
            Position = new MapCoordinates(12.5f, -7.25f, new MapId(1)),
            Offset = new Vector2(0.75f, -0.35f),
            Rotation = Angle.FromDegrees(22.5),
            Zoom = new Vector2(1.4f, 1.4f),
        };
        var viewportSize = new Vector2i(2560, 1440);
        var worldPoints = new[]
        {
            eye.Position.Position + eye.Offset,
            eye.Position.Position + new Vector2(3.5f, -2.0f),
            eye.Position.Position + new Vector2(-6.25f, 4.75f),
            eye.Position.Position + new Vector2(10.0f, 5.5f),
        };

        foreach (var viewportRenderScale in new[] { Vector2.One, new Vector2(1.25f, 0.9f) })
        {
            foreach (var scale in new[] { 1.0f, 0.80f, 0.75f, 0.50f })
            {
                var scaledSize = Clyde.ComputeWgpuScaledSize(viewportSize, scale);
                var effective = Clyde.GetWgpuEffectiveRenderScale(viewportSize, viewportRenderScale, scaledSize);
                var worldToScene = Clyde.GetWgpuWorldToSceneLocalMatrix(eye, viewportSize, viewportRenderScale, scaledSize);

                var screenProj = new Matrix3x2(
                    2f / scaledSize.X, 0f,
                    0f, -2f / scaledSize.Y,
                    -1f, 1f);

                eye.GetViewMatrix(out var worldView, effective);
                var worldProj = new Matrix3x2(
                    EyeManager.PixelsPerMeter * 2f / scaledSize.X, 0f,
                    0f, EyeManager.PixelsPerMeter * 2f / scaledSize.Y,
                    0f, 0f);

                foreach (var wp in worldPoints)
                {
                    var local = Vector2.Transform(wp, worldToScene);
                    var clipFromLocal = Vector2.Transform(local, screenProj);
                    var clipFromWorld = Vector2.Transform(Vector2.Transform(wp, worldView), worldProj);
                    Assert.That(clipFromLocal.X, Is.EqualTo(clipFromWorld.X).Within(1e-4f));
                    Assert.That(clipFromLocal.Y, Is.EqualTo(clipFromWorld.Y).Within(1e-4f));
                }
            }
        }

        // At 0.80 render_scale on 2560x1440, the unscaled viewport matrix disagrees by >100 px at screen center.
        var scaled80 = Clyde.ComputeWgpuScaledSize(viewportSize, 0.80f);
        var unscaledMat = Clyde.GetWgpuWorldToSceneLocalMatrix(eye, viewportSize, Vector2.One, viewportSize);
        var scaledMat = Clyde.GetWgpuWorldToSceneLocalMatrix(eye, viewportSize, Vector2.One, scaled80);
        var centerWorld = eye.Position.Position + eye.Offset;
        Assert.That(Vector2.Distance(Vector2.Transform(centerWorld, unscaledMat), Vector2.Transform(centerWorld, scaledMat)), Is.GreaterThan(100f));
    }

    [Test]
    public void PostShaderFullScreenBoxClamp_PreservesOneToOneTexelsAndHandlesOffscreen()
    {
        var screenSize = new Vector2i(2048, 1152);

        // (a) Interior box stays unchanged with exact 1:1 sub-region dimensions.
        var interior = Box2i.FromDimensions(new Vector2i(500, 400), new Vector2i(64, 80));
        var clampedInterior = Clyde.ClampPostShaderScreenBox(interior, screenSize);
        Assert.That(clampedInterior, Is.EqualTo(interior));
        var subInterior = Clyde.ComputeEntityPostShaderFullScreenSubRegion(screenSize, clampedInterior, screenSize);
        Assert.That(subInterior.Width, Is.EqualTo(clampedInterior.Width));
        Assert.That(subInterior.Height, Is.EqualTo(clampedInterior.Height));
        var uvInterior = Clyde.GetEntityPostShaderScreenUvRect(screenSize, clampedInterior);
        Assert.That(uvInterior.X, Is.InRange(0f, 1f));
        Assert.That(uvInterior.Y, Is.InRange(0f, 1f));
        Assert.That(uvInterior.Z, Is.InRange(0f, 1f));
        Assert.That(uvInterior.W, Is.InRange(0f, 1f));

        // (b) Edge-straddling boxes clamp identically to the sub-region with [0,1] UV rect.
        var edges = new[]
        {
            Box2i.FromDimensions(new Vector2i(-20, 300), new Vector2i(64, 64)),
            Box2i.FromDimensions(new Vector2i(2020, 300), new Vector2i(64, 64)),
            Box2i.FromDimensions(new Vector2i(300, -15), new Vector2i(64, 64)),
            Box2i.FromDimensions(new Vector2i(300, 1130), new Vector2i(64, 64)),
        };
        foreach (var box in edges)
        {
            var clamped = Clyde.ClampPostShaderScreenBox(box, screenSize);
            var sub = Clyde.ComputeEntityPostShaderFullScreenSubRegion(screenSize, clamped, screenSize);
            Assert.That(clamped.Width, Is.GreaterThan(0));
            Assert.That(clamped.Height, Is.GreaterThan(0));
            Assert.That(sub.Width, Is.EqualTo(clamped.Width));
            Assert.That(sub.Height, Is.EqualTo(clamped.Height));
            var uv = Clyde.GetEntityPostShaderScreenUvRect(screenSize, clamped);
            Assert.That(uv.X, Is.InRange(0f, 1f));
            Assert.That(uv.Y, Is.InRange(0f, 1f));
            Assert.That(uv.Z, Is.InRange(0f, 1f));
            Assert.That(uv.W, Is.InRange(0f, 1f));
            Assert.That(uv.X, Is.LessThan(uv.Z));
            Assert.That(uv.Y, Is.LessThan(uv.W));
        }

        // (c) Completely off-screen boxes collapse to zero width or height.
        Assert.That(Clyde.ClampPostShaderScreenBox(Box2i.FromDimensions(new Vector2i(-100, 100), new Vector2i(40, 40)), screenSize).Width, Is.Zero);
        Assert.That(Clyde.ClampPostShaderScreenBox(Box2i.FromDimensions(new Vector2i(2100, 100), new Vector2i(40, 40)), screenSize).Width, Is.Zero);
        Assert.That(Clyde.ClampPostShaderScreenBox(Box2i.FromDimensions(new Vector2i(100, -100), new Vector2i(40, 40)), screenSize).Height, Is.Zero);
        Assert.That(Clyde.ClampPostShaderScreenBox(Box2i.FromDimensions(new Vector2i(100, 1200), new Vector2i(40, 40)), screenSize).Height, Is.Zero);
    }
}
