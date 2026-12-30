using System.Numerics;
using NUnit.Framework;
using Robust.Client.Graphics;
using Robust.Client.Graphics.Clyde;
using Robust.Shared.Graphics;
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
}
