using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using NUnit.Framework;
using Robust.Client.Graphics.Clyde;
using SwslWgslCompiler;

namespace Robust.Client.Tests.Graphics;

[TestFixture]
public sealed class WebGpuInstancingCpuTests
{
    [Test]
    public void WidenIndicesSimd_MatchesScalar()
    {
        int[] lengths = { 0, 1, 7, 8, 15, 16, 1003 };
        foreach (var length in lengths)
        {
            var src = new ushort[length];
            for (var i = 0; i < length; i++)
                src[i] = unchecked((ushort)(i * 37 + 11));

            var dst = new uint[length];
            var scalar = new uint[length];
            for (var i = 0; i < length; i++)
                scalar[i] = src[i];

            Clyde.WidenIndicesSimd(src, dst);

            for (var i = 0; i < length; i++)
                Assert.That(dst[i], Is.EqualTo(scalar[i]), $"length={length}, index={i}");
        }
    }

    [Test]
    public void RebaseIndicesSimd_MatchesScalar()
    {
        int[] lengths = { 0, 1, 7, 8, 15, 16, 1003 };
        (int sourceStart, int vertexStart)[] deltas =
        {
            (0, 0),
            (0, 1024),
            (1024, 0),
            (120, 40),
            (40, 120),
            (65530, 5),
            (5, 65530),
            (30000, 30000),
            (65535, 0),
            (0, 65535),
        };

        foreach (var length in lengths)
        {
            var src = new ushort[length];
            for (var i = 0; i < length; i++)
                src[i] = unchecked((ushort)(i * 53 + 7));

            foreach (var (sourceStart, vertexStart) in deltas)
            {
                var dst = new ushort[length];
                Clyde.RebaseIndicesSimd(src, dst, sourceStart, vertexStart);
                for (var i = 0; i < length; i++)
                {
                    var expected = unchecked((ushort)(src[i] - sourceStart + vertexStart));
                    Assert.That(dst[i], Is.EqualTo(expected),
                        $"length={length}, sourceStart={sourceStart}, vertexStart={vertexStart}, index={i}");
                }
            }
        }
    }

    [Test]
    public void CachedUniformOffsetWrites_MatchWgslUniformPackerBitForBit()
    {
        var reflection = CreateDefaultSpriteReflection();
        var packer = new WgslUniformPacker(reflection);

        Clyde.ComputeWgpuFixedUniformOffsets(
            reflection,
            packer,
            out var modelOffset,
            out var modUvOffset,
            out var screenUvOffset,
            out var texelOffset);

        Assert.That(modelOffset, Is.EqualTo(16));
        Assert.That(modUvOffset, Is.EqualTo(64));
        Assert.That(screenUvOffset, Is.EqualTo(80));
        Assert.That(texelOffset, Is.EqualTo(0));

        var matrix = new Matrix3x2(1.25f, -0.5f, 0.75f, 2.5f, -12.5f, 33.25f);
        var modUv = new Vector4(0.125f, 0.25f, 0.75f, 0.875f);
        var screenUv = new Vector4(0.1f, 0.2f, 0.9f, 0.8f);
        var texel = new Vector2(1f / 64f, 1f / 32f);

        var expected = new byte[packer.SizeBytes];
        var actual = new byte[packer.SizeBytes];
        Assert.That(packer.TryWriteMatrix3x2(expected, modelOffset, matrix), Is.True);
        Assert.That(packer.TryWriteVector4(expected, modUvOffset, modUv), Is.True);
        Assert.That(packer.TryWriteVector4(expected, screenUvOffset, screenUv), Is.True);
        Assert.That(packer.TryWriteVector2(expected, texelOffset, texel), Is.True);

        Clyde.WriteWgpuModelMatrixAt(actual, modelOffset, matrix);
        Clyde.WriteWgpuVector4At(actual, modUvOffset, modUv);
        Clyde.WriteWgpuVector4At(actual, screenUvOffset, screenUv);
        Clyde.WriteWgpuVector2At(actual, texelOffset, texel);

        Assert.That(actual, Is.EqualTo(expected));

        // Missing fields must be reported as -1 rather than throwing or writing out of bounds.
        var sparseReflection = new WgslShaderReflection
        {
            UserUniformsSizeBytes = 16,
            Uniforms = new List<WgslUniformField>
            {
                new() { Name = "modifyUV", Type = "vec4", WgslType = "vec4<f32>", Offset = 0, SizeBytes = 16 },
            },
        };
        var sparsePacker = new WgslUniformPacker(sparseReflection);
        Clyde.ComputeWgpuFixedUniformOffsets(
            sparseReflection,
            sparsePacker,
            out var sparseModel,
            out var sparseModUv,
            out var sparseScreen,
            out var sparseTexel);
        Assert.That(sparseModel, Is.EqualTo(-1));
        Assert.That(sparseModUv, Is.EqualTo(0));
        Assert.That(sparseScreen, Is.EqualTo(-1));
        Assert.That(sparseTexel, Is.EqualTo(-1));
    }

    [Test]
    public void GridBatchCoalescing_CoalescesSameKeyChunksAndSplitsAtMaxBatchQuads()
    {
        const int maxBatchQuads = (2 << 13) - 1; // Clyde.MaxBatchQuads
        var keyA = new Matrix3x2(1f, 0f, 0f, 1f, 0f, 0f);
        var keyB = new Matrix3x2(1f, 0f, 0f, 1f, 32f, 64f);
        var screenUv = new Vector4(0f, 0f, 1f, 1f);

        List<int> Simulate(int chunkCount, int quadsPerChunk, bool alternateKey = false)
        {
            var batchQuads = new List<int>();
            var used = 0;
            var active = 0;
            var has = false;
            var activeMat = keyA;

            for (var chunk = 0; chunk < chunkCount; chunk++)
            {
                var key = alternateKey && (chunk & 1) == 1 ? keyB : keyA;
                var sameKey = has && Clyde.WgpuGridBatchKeyMatches(
                    default, default, in activeMat, in screenUv,
                    default, default, in key, in screenUv);
                var remaining = quadsPerChunk;

                while (remaining > 0)
                {
                    var action = Clyde.WgpuGridPlanAppend(
                        has,
                        sameKey,
                        active,
                        maxBatchQuads - used,
                        remaining,
                        maxBatchQuads,
                        out var take);

                    if (action == Clyde.WgpuGridAppendAction.Flush)
                    {
                        used = 0;
                        active = 0;
                        has = false;
                        sameKey = false;
                        continue;
                    }

                    if (action == Clyde.WgpuGridAppendAction.ExtendActive)
                    {
                        active += take;
                        batchQuads[^1] += take;
                    }
                    else
                    {
                        active = take;
                        has = true;
                        sameKey = true;
                        activeMat = key;
                        batchQuads.Add(take);
                    }

                    used += take;
                    remaining -= take;
                }
            }

            return batchQuads;
        }

        var coalesced = Simulate(chunkCount: 5, quadsPerChunk: 100);
        Assert.That(coalesced.Count, Is.EqualTo(1), "5 consecutive same-key chunks must coalesce into 1 DrawBatch");
        Assert.That(coalesced[0], Is.EqualTo(500));

        var split = Simulate(chunkCount: 5, quadsPerChunk: 4000);
        Assert.That(split.Count, Is.EqualTo(2), "20000 quads must split into 2 DrawBatches at MaxBatchQuads=16383");
        Assert.That(split[0], Is.EqualTo(maxBatchQuads));
        Assert.That(split[1], Is.EqualTo(5 * 4000 - maxBatchQuads));

        var alternating = Simulate(chunkCount: 4, quadsPerChunk: 100, alternateKey: true);
        Assert.That(alternating.Count, Is.EqualTo(4), "different grid keys must not coalesce");
        Assert.That(alternating, Is.EqualTo(new[] { 100, 100, 100, 100 }));
    }

    [Test]
    public void IsQuadParallelogram_ValidatesRectangleRotatedQuadAndTrapezoid()
    {
        // Axis-aligned rectangle.
        var r0 = new Vector2(0f, 0f);
        var r1 = new Vector2(10f, 0f);
        var r2 = new Vector2(10f, 5f);
        var r3 = new Vector2(0f, 5f);
        Assert.That(Clyde.IsQuadParallelogram(in r0, in r1, in r2, in r3), Is.True);

        // Rotated parallelogram (p2 = p1 + p3 - p0).
        var p0 = new Vector2(3f, 4f);
        var bx = new Vector2(8f, 2f);
        var by = new Vector2(-3f, 6f);
        var p1 = p0 + bx;
        var p3 = p0 + by;
        var p2 = p1 + p3 - p0;
        Assert.That(Clyde.IsQuadParallelogram(in p0, in p1, in p2, in p3), Is.True);

        // Trapezoid (non-parallelogram) must fall back to standard rendering.
        var t0 = new Vector2(0f, 0f);
        var t1 = new Vector2(10f, 0f);
        var t2 = new Vector2(12f, 5f);
        var t3 = new Vector2(0f, 5f);
        Assert.That(Clyde.IsQuadParallelogram(in t0, in t1, in t2, in t3), Is.False);
    }

    [Test]
    public void CpuMicrobench_OldVsNew()
    {
        const int widenCount = 60_000;
        const int iterations = 120;
        var ushorts = new ushort[widenCount];
        for (var i = 0; i < ushorts.Length; i++)
            ushorts[i] = unchecked((ushort)(i * 13 + 1));
        var widened = new uint[widenCount];

        // Warm up.
        Clyde.WidenIndicesSimd(ushorts, widened);
        for (var i = 0; i < widenCount; i++) widened[i] = ushorts[i];

        var sw = Stopwatch.StartNew();
        long sink = 0;
        for (var it = 0; it < iterations; it++)
        {
            for (var i = 0; i < widenCount; i++)
                widened[i] = ushorts[i];
            sink += widened[it % widenCount];
        }
        sw.Stop();
        var widenOldUs = sw.Elapsed.TotalMicroseconds / iterations;

        sw.Restart();
        for (var it = 0; it < iterations; it++)
        {
            Clyde.WidenIndicesSimd(ushorts, widened);
            sink += widened[it % widenCount];
        }
        sw.Stop();
        var widenNewUs = sw.Elapsed.TotalMicroseconds / iterations;

        // Uniform packing: dictionary-name packer vs cached-offset direct writes.
        var reflection = CreateDefaultSpriteReflection();
        var packer = new WgslUniformPacker(reflection);
        Clyde.ComputeWgpuFixedUniformOffsets(reflection, packer, out var modelOff, out var modUvOff, out var screenOff, out var texelOff);
        var bufA = new byte[packer.SizeBytes];
        var bufB = new byte[packer.SizeBytes];
        var matrix = new Matrix3x2(1.25f, -0.5f, 0.75f, 2.5f, -12.5f, 33.25f);
        var modUv = new Vector4(0, 0, 1, 1);
        var screen = new Vector4(0.1f, 0.2f, 0.9f, 0.8f);
        var texel = new Vector2(1f / 64f, 1f / 64f);
        const int packIters = 50_000;

        packer.TryWriteMatrix3x2(bufB, "modelMatrix", matrix);
        packer.TryWriteVector4(bufB, "modifyUV", modUv);
        packer.TryWriteVector4(bufB, "SCREEN_UV_RECT", screen);
        packer.TryWriteVector2(bufB, "TEXTURE_PIXEL_SIZE", texel);
        sw.Restart();
        for (var it = 0; it < packIters; it++)
        {
            packer.TryWriteMatrix3x2(bufA, "modelMatrix", matrix);
            packer.TryWriteVector4(bufA, "modifyUV", modUv);
            packer.TryWriteVector4(bufA, "SCREEN_UV_RECT", screen);
            packer.TryWriteVector2(bufA, "TEXTURE_PIXEL_SIZE", texel);
        }
        sw.Stop();
        var packOldNs = sw.Elapsed.TotalNanoseconds / packIters;

        sw.Restart();
        for (var it = 0; it < packIters; it++)
        {
            Clyde.WriteWgpuModelMatrixAt(bufB, modelOff, matrix);
            Clyde.WriteWgpuVector4At(bufB, modUvOff, modUv);
            Clyde.WriteWgpuVector4At(bufB, screenOff, screen);
            Clyde.WriteWgpuVector2At(bufB, texelOff, texel);
        }
        sw.Stop();
        var packNewNs = sw.Elapsed.TotalNanoseconds / packIters;

        // Grid coalescing: per-chunk scalar rebase + new batch vs SIMD rebase + coalesced batch.
        const int gridChunks = 64;
        const int quadsPerChunk = 200;
        const int quadIndices = 6;
        var gridIndices = new ushort[quadsPerChunk * quadIndices];
        for (var i = 0; i < gridIndices.Length; i++)
            gridIndices[i] = unchecked((ushort)(i % (quadsPerChunk * 4)));
        var gridDst = new ushort[gridIndices.Length];
        const int gridIters = 2000;
        sw.Restart();
        for (var it = 0; it < gridIters; it++)
        {
            for (var chunk = 0; chunk < gridChunks; chunk++)
            {
                for (var i = 0; i < gridIndices.Length; i++)
                    gridDst[i] = unchecked((ushort)(gridIndices[i] - 0 + 0));
            }
        }
        sw.Stop();
        var gridOldUs = sw.Elapsed.TotalMicroseconds / gridIters;

        sw.Restart();
        for (var it = 0; it < gridIters; it++)
        {
            var batchQuads = 0;
            for (var chunk = 0; chunk < gridChunks; chunk++)
            {
                var action = Clyde.WgpuGridPlanAppend(
                    batchQuads > 0,
                    true,
                    batchQuads,
                    (2 << 13) - 1 - batchQuads,
                    quadsPerChunk,
                    (2 << 13) - 1,
                    out var take);
                if (action != Clyde.WgpuGridAppendAction.Flush)
                    batchQuads += take;
                Clyde.RebaseIndicesSimd(gridIndices, gridDst, 0, 0);
            }
        }
        sw.Stop();
        var gridNewUs = sw.Elapsed.TotalMicroseconds / gridIters;

        TestContext.Progress.WriteLine(
            $"[microbench] index widen 60000 ushorts: old={widenOldUs:F1} us, new={widenNewUs:F1} us, speedup={(widenNewUs > 0 ? widenOldUs / widenNewUs : 0):F2}x");
        TestContext.Progress.WriteLine(
            $"[microbench] uniform pack 4 uniforms: old={packOldNs:F1} ns/draw, new={packNewNs:F1} ns/draw, speedup={(packNewNs > 0 ? packOldNs / packNewNs : 0):F2}x");
        TestContext.Progress.WriteLine(
            $"[microbench] grid 64 chunks x 200 quads: old={gridOldUs:F1} us, new={gridNewUs:F1} us, speedup={(gridNewUs > 0 ? gridOldUs / gridNewUs : 0):F2}x");
        Assert.That(sink, Is.Not.EqualTo(long.MinValue)); // keep sink observable
    }

    private static WgslShaderReflection CreateDefaultSpriteReflection()
    {
        return new WgslShaderReflection
        {
            UserUniformsSizeBytes = 96,
            Uniforms = new List<WgslUniformField>
            {
                new() { Name = "TEXTURE_PIXEL_SIZE", Type = "vec2", WgslType = "vec2<f32>", Offset = 0, SizeBytes = 8 },
                new() { Name = "SRGB_EMU_CONFIG", Type = "vec2", WgslType = "vec2<f32>", Offset = 8, SizeBytes = 8 },
                new() { Name = "modelMatrix", Type = "mat3", WgslType = "mat3x3<f32>", Offset = 16, SizeBytes = 48 },
                new() { Name = "modifyUV", Type = "vec4", WgslType = "vec4<f32>", Offset = 64, SizeBytes = 16 },
                new() { Name = "SCREEN_UV_RECT", Type = "vec4", WgslType = "vec4<f32>", Offset = 80, SizeBytes = 16 },
            },
            TextureSlots = new List<WgslTextureSlot>
            {
                new() { Slot = 0, Name = "TEXTURE", SamplerBinding = 0, TextureBinding = 2 },
                new() { Slot = 1, Name = "lightMap", SamplerBinding = 1, TextureBinding = 3 },
            },
        };
    }
}
