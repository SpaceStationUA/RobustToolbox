using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Security.Cryptography;
using System.Threading;
using Goob.WgpuBackend;
using ClearBufferMask = OpenToolkit.Graphics.OpenGL4.ClearBufferMask;
using Robust.Client.Utility;
using Robust.Shared.Graphics;
using Robust.Shared.IoC;
using Robust.Shared.Maths;
using Robust.Shared.Utility;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SwslWgslCompiler;
using Color = Robust.Shared.Maths.Color;
using WgpuVertex = Goob.WgpuBackend.Vertex2D;

namespace Robust.Client.Graphics.Clyde
{
    internal sealed partial class Clyde
    {
        private uint[] _wgpuIndexScratch = Array.Empty<uint>();
        private readonly List<WgpuRenderCmd> _wgpuCmdScratch = new(1024);
        private float[] _wgpuProjViewScratch = Array.Empty<float>();
        private int _wgpuProjViewSlotCount;
        private int _wgpuProjViewFloatCount;
        private int _wgpuCurrentProjViewSlot;
        private byte[] _wgpuUniformBlobScratch = Array.Empty<byte>();
        private int _wgpuUniformBlobUsed;

        private Matrix3x2 _wgpuActiveProj = Matrix3x2.Identity;
        private Matrix3x2 _wgpuActiveView = Matrix3x2.Identity;
        private UIBox2i? _wgpuActiveScissor;
        private Box2i _wgpuActiveViewport;
        private int _wgpuReplayRtId;
        private int _wgpuReplayWidth;
        private int _wgpuReplayHeight;
        private bool _wgpuReplayFlipY;
        private const int WgpuMaxSamplerCount = 16;
        private readonly int[] _wgpuReplayPassMaxUniform = new int[WgpuMaxSamplerCount + 1];

        private readonly Dictionary<WgpuStencilState, uint> _wgpuStencilKeys = new();
        private uint _wgpuNextStencilKey = 1;
        private const uint WgpuDefaultStencilKey = 0;

        private WgpuVertex[] _wgpuBlitVertices = Array.Empty<WgpuVertex>();
        private int _wgpuIndexScratchUsed;
        private int _wgpuCurrentVertexCount;
        private bool _wgpuBlitSlotBindLogged;
        private int _wgpuFrameCounter;
        private bool _wgpuScreenshotTaken;
        private bool _wgpuScreenshotBlitTaken;
        private bool _wgpuAutoExitRequested;
        private int _wgpuSurfaceFailCount;
        private string? _wgpuAutoScreenshotPath;
        private string? _wgpuAutoScreenshotBlitPath;
        private int _wgpuAutoScreenshotFrame = 30;
        private int _wgpuAutoExitFrames = -1;
        private bool _wgpuAutoWaitLights;
        private int _wgpuAutoLightsSettleFrames;
        private IGameController? _wgpuGameController;

        private const int WgpuSteadyWarmupFrames = 60;
        private float[] _wgpuSteadyFrameMs = new float[8192];
        private int _wgpuSteadyFrameCount;
        private long _wgpuSteadySubmitCount;
        private int _wgpuSteadyWarmup;
        private long _wgpuFrameStartTimestamp;
        private long _wgpuFrameSubmitsBefore;
        private bool _wgpuFrameTimingActive;
        private int _wgpuAutoBenchFrames;
        private bool _wgpuAutoBenchExitRequested;

        // ---- Phase profiler (WGPU_AUTO_BENCH_FRAMES > 0 or WGPU_PHASE_PROFILE=1) ----
        private struct WgpuPhaseSample
        {
            public float TotalMs;
            public float BeginSurfaceFrameMs;
            public float RenderViewportsMs;
            public float UiMs;
            public float FlushBatchQueueMs;
            public float EndBatchFrameMs;
            public float PresentSurfaceMs;
            public float PostProcessMs;
            public int FlushCount;
            public int DrawCount;
            public int RenderPassCount;
            public int InstancedSprites;
            public int InstancedDraws;
        }

        private bool _wgpuPhaseProfileEnabled;
        private WgpuPhaseSample[] _wgpuPhaseSamples = new WgpuPhaseSample[8192];
        private int _wgpuPhaseSampleCount;
        private float _wgpuPhaseBeginSurfaceMs;
        private float _wgpuPhaseRenderViewportsMs;
        private float _wgpuPhaseUiMs;
        private float _wgpuPhaseFlushMs;
        private float _wgpuPhaseEndBatchMs;
        private float _wgpuPhasePresentMs;
        private float _wgpuPhasePostProcessMs;
        private int _wgpuPhaseFlushCount;
        private int _wgpuPhaseDrawCount;
        private int _wgpuPhaseRenderPassCount;
        private int _wgpuPhaseInstancedSprites;
        private int _wgpuPhaseInstancedDraws;
        private long _wgpuUniformDedupSkipped;
        private long _wgpuUniformDedupBytesSaved;
        private long _wgpuUniformEmitCount;

        // Direct-indexed per-shader uniform dedup cache (keyed by backend shaderId, lazily grown).
        // Epoch stamping avoids clearing/allocating per flush and resets across ExecuteCommands
        // streams so opcode-8 SetUserUniforms is never skipped across segment boundaries.
        private int[] _wgpuLastShaderUniformOffset = Array.Empty<int>();
        private int[] _wgpuLastShaderUniformLen = Array.Empty<int>();
        private int[] _wgpuLastShaderUniformEpoch = Array.Empty<int>();
        private int _wgpuUniformCacheEpoch;

        // Hardware GPU sprite instancing (wgpu.instanced_sprites).
        private SpriteInstance2D[] _wgpuInstanceScratch = Array.Empty<SpriteInstance2D>();
        private readonly List<WgpuInstancedSpriteDraw> _wgpuInstancedDrawScratch = new(64);
        private int _wgpuPendingInstanceCount;
        private bool _wgpuStandardSegmentStarted;
        private uint _wgpuStandardSegmentDefaultRtId;
        private bool _wgpuStandardSegmentHasDraw;
        private bool _wgpuIndicesWidened;
        private uint _wgpuActiveStencilRef;

        private void ResetWgpuPhaseAccumulators()
        {
            _wgpuPhaseBeginSurfaceMs = 0;
            _wgpuPhaseRenderViewportsMs = 0;
            _wgpuPhaseUiMs = 0;
            _wgpuPhaseFlushMs = 0;
            _wgpuPhaseEndBatchMs = 0;
            _wgpuPhasePresentMs = 0;
            _wgpuPhasePostProcessMs = 0;
            _wgpuPhaseFlushCount = 0;
            _wgpuPhaseDrawCount = 0;
            _wgpuPhaseRenderPassCount = 0;
            _wgpuPhaseInstancedSprites = 0;
            _wgpuPhaseInstancedDraws = 0;
        }

        private void RecordWgpuPhaseSample(float totalMs)
        {
            if (_wgpuPhaseSampleCount >= _wgpuPhaseSamples.Length)
                Array.Resize(ref _wgpuPhaseSamples, _wgpuPhaseSamples.Length * 2);

            _wgpuPhaseSamples[_wgpuPhaseSampleCount++] = new WgpuPhaseSample
            {
                TotalMs = totalMs,
                BeginSurfaceFrameMs = _wgpuPhaseBeginSurfaceMs,
                RenderViewportsMs = _wgpuPhaseRenderViewportsMs,
                UiMs = _wgpuPhaseUiMs,
                FlushBatchQueueMs = _wgpuPhaseFlushMs,
                EndBatchFrameMs = _wgpuPhaseEndBatchMs,
                PresentSurfaceMs = _wgpuPhasePresentMs,
                PostProcessMs = _wgpuPhasePostProcessMs,
                FlushCount = _wgpuPhaseFlushCount,
                DrawCount = _wgpuPhaseDrawCount,
                RenderPassCount = _wgpuPhaseRenderPassCount,
                InstancedSprites = _wgpuPhaseInstancedSprites,
                InstancedDraws = _wgpuPhaseInstancedDraws,
            };

            if (_wgpuAutoBenchFrames <= 0 && _wgpuPhaseSampleCount >= 300)
            {
                LogWgpuPhaseSummary("phase-300");
                _wgpuPhaseSampleCount = 0;
            }
        }

        private void LogWgpuPhaseSummary(string context)
        {
            var sawmill = _clydeSawmill;
            if (!_wgpuPhaseProfileEnabled || sawmill == null)
                return;

            var count = _wgpuPhaseSampleCount;
            if (count == 0)
                return;

            var total = new float[count];
            var beginSurface = new float[count];
            var renderViewports = new float[count];
            var ui = new float[count];
            var flush = new float[count];
            var endBatch = new float[count];
            var present = new float[count];
            var postProcess = new float[count];
            double flushCountSum = 0;
            double drawCountSum = 0;
            double renderPassCountSum = 0;
            double instancedSpriteSum = 0;
            double instancedDrawSum = 0;

            for (var i = 0; i < count; i++)
            {
                var s = _wgpuPhaseSamples[i];
                total[i] = s.TotalMs;
                beginSurface[i] = s.BeginSurfaceFrameMs;
                renderViewports[i] = s.RenderViewportsMs;
                ui[i] = s.UiMs;
                flush[i] = s.FlushBatchQueueMs;
                endBatch[i] = s.EndBatchFrameMs;
                present[i] = s.PresentSurfaceMs;
                postProcess[i] = s.PostProcessMs;
                flushCountSum += s.FlushCount;
                drawCountSum += s.DrawCount;
                renderPassCountSum += s.RenderPassCount;
                instancedSpriteSum += s.InstancedSprites;
                instancedDrawSum += s.InstancedDraws;
            }

            void LogStat(string name, float[] values)
            {
                double sum = 0;
                for (var i = 0; i < values.Length; i++)
                    sum += values[i];
                var sorted = (float[]) values.Clone();
                Array.Sort(sorted);
                var mean = sum / values.Length;
                sawmill.Info(
                    "WebGPU phase ({Context}): phase={Phase}, frames={Frames}, ms_mean={Mean:F3}, ms_p50={P50:F3}, ms_p95={P95:F3}, ms_p99={P99:F3}",
                    context,
                    name,
                    values.Length,
                    mean,
                    GetPercentile(sorted, 0.50),
                    GetPercentile(sorted, 0.95),
                    GetPercentile(sorted, 0.99));
            }

            sawmill.Info(
                "WebGPU phase profile ({Context}): frames={Frames}, flushCount_mean={FlushMean:F2}, drawsPerFrame_mean={DrawsMean:F2}, renderPasses_mean={PassesMean:F2}, uniformDedupSkipped={DedupSkipped}, uniformDedupBytesSaved={DedupBytes}, uniformEmits={UniformEmits}, instancedSprites_mean={InstSprites:F2}, instancedDraws_mean={InstDraws:F2}",
                context,
                count,
                flushCountSum / count,
                drawCountSum / count,
                renderPassCountSum / count,
                Interlocked.Read(ref _wgpuUniformDedupSkipped),
                Interlocked.Read(ref _wgpuUniformDedupBytesSaved),
                Interlocked.Read(ref _wgpuUniformEmitCount),
                instancedSpriteSum / count,
                instancedDrawSum / count);
            LogStat("total", total);
            LogStat("BeginSurfaceFrame", beginSurface);
            LogStat("RenderViewports", renderViewports);
            LogStat("PostProcess", postProcess);
            LogStat("UI", ui);
            LogStat("FlushBatchQueueWebGpu", flush);
            LogStat("EndBatchFrame", endBatch);
            LogStat("PresentSurface", present);
        }

        private void TimeEndBatchFrame(IWgpuBackend backend)
        {
            if (!_wgpuPhaseProfileEnabled)
            {
                backend.EndBatchFrame();
                return;
            }

            var start = Stopwatch.GetTimestamp();
            backend.EndBatchFrame();
            _wgpuPhaseEndBatchMs += (float) Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }

        private void TimePresentSurface(IWgpuBackend backend)
        {
            if (!_wgpuPhaseProfileEnabled)
            {
                backend.PresentSurface();
                return;
            }

            var start = Stopwatch.GetTimestamp();
            backend.PresentSurface();
            _wgpuPhasePresentMs += (float) Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }

        private void InitWebGpuRendering()
        {
            _wgpuIndexScratch = new uint[MaxBatchQuads * 6];
            _wgpuInstanceScratch = new SpriteInstance2D[MaxBatchQuads];
            _wgpuProjViewScratch = new float[12 * 16];
            _wgpuUniformBlobScratch = new byte[64 * 1024];
            _wgpuCmdScratch.Clear();

            _wgpuStencilKeys.Clear();
            _wgpuStencilKeys[WgpuStencilState.Default] = WgpuDefaultStencilKey;
            _wgpuNextStencilKey = 1;
            _wgpuBackend!.RegisterStencilState(WgpuDefaultStencilKey, WgpuStencilState.Default);

            CompileBlitShaderWebGpu();
            InitWgpuPostProcess();
            if (_wgpuBackend is WebBridgeWgpuBackend webBridge)
                webBridge.SetBlitShader(_wgpuBlitShaderId, _wgpuBlitTexSlot > 0 ? _wgpuBlitTexSlot : 1);
            BuildWgpuBlitVertices();

            _wgpuActiveProj = Matrix3x2.Identity;
            _wgpuActiveView = Matrix3x2.Identity;
            _wgpuActiveScissor = null;
            if (_wgpuMainRtLoaded != null)
                _wgpuActiveViewport = Box2i.FromDimensions(Vector2i.Zero, _wgpuMainRtLoaded.Size);

            var screenshotPath = Environment.GetEnvironmentVariable("WGPU_AUTO_SCREENSHOT");
            if (!string.IsNullOrWhiteSpace(screenshotPath))
            {
                _wgpuAutoScreenshotPath = screenshotPath;
                var frameEnv = Environment.GetEnvironmentVariable("WGPU_AUTO_SCREENSHOT_FRAME");
                if (int.TryParse(frameEnv, out var frame) && frame >= 0)
                    _wgpuAutoScreenshotFrame = frame;
            }

            var blitPath = Environment.GetEnvironmentVariable("WGPU_AUTO_SCREENSHOT_BLIT");
            if (!string.IsNullOrWhiteSpace(blitPath))
                _wgpuAutoScreenshotBlitPath = blitPath;

            var exitEnv = Environment.GetEnvironmentVariable("WGPU_AUTO_EXIT_FRAMES");
            if (int.TryParse(exitEnv, out var exitFrames) && exitFrames > 0)
                _wgpuAutoExitFrames = exitFrames;

            var waitLightsEnv = Environment.GetEnvironmentVariable("WGPU_AUTO_WAIT_LIGHTS");
            _wgpuAutoWaitLights = waitLightsEnv == "1" ||
                                  string.Equals(waitLightsEnv, "true", StringComparison.OrdinalIgnoreCase);

            var benchEnv = Environment.GetEnvironmentVariable("WGPU_AUTO_BENCH_FRAMES");
            if (int.TryParse(benchEnv, out var benchFrames) && benchFrames > 0)
                _wgpuAutoBenchFrames = benchFrames;

            var phaseEnv = Environment.GetEnvironmentVariable("WGPU_PHASE_PROFILE");
            var phaseRequested = phaseEnv == "1" ||
                                 string.Equals(phaseEnv, "true", StringComparison.OrdinalIgnoreCase);
            _wgpuPhaseProfileEnabled = _wgpuAutoBenchFrames > 0 || phaseRequested;

            if (_wgpuAutoScreenshotPath != null || _wgpuAutoScreenshotBlitPath != null ||
                _wgpuAutoExitFrames > 0 || _wgpuAutoBenchFrames > 0 || _wgpuPhaseProfileEnabled)
            {
                _sawmillWin.Info(
                    "WebGPU automation hooks: screenshot={0} blit={1} frame={2}, exitFrames={3}, benchFrames={4}, waitLights={5}, phaseProfile={6}",
                    _wgpuAutoScreenshotPath ?? "(none)",
                    _wgpuAutoScreenshotBlitPath ?? "(none)",
                    _wgpuAutoScreenshotFrame,
                    _wgpuAutoExitFrames,
                    _wgpuAutoBenchFrames,
                    _wgpuAutoWaitLights,
                    _wgpuPhaseProfileEnabled);
            }
        }

        private void BuildWgpuBlitVertices()
        {
            _wgpuBlitVertices = new WgpuVertex[6];

            // Main target storage row 0 is the UI bottom row (standard Clyde projection, v=0 samples
            // that row). In this wgpu backend NDC y=-1 maps to framebuffer storage row 0, so the top
            // of the presented surface is clip y=-1 and samples v=1 (UI top).
            void Add(int i, float x, float y, float u, float v)
            {
                _wgpuBlitVertices[i] = new WgpuVertex(x, y, u, v, 0, 0, 1, 1, 1, 1);
            }

            Add(0, -1, -1, 0, 1);  // top-left
            Add(1, -1, 1, 0, 0);   // bottom-left
            Add(2, 1, -1, 1, 1);   // top-right
            Add(3, -1, 1, 0, 0);   // bottom-left
            Add(4, 1, -1, 1, 1);   // top-right
            Add(5, 1, 1, 1, 0);    // bottom-right
        }

        internal static void WidenIndicesSimd(ReadOnlySpan<ushort> src, Span<uint> dst)
        {
            if (dst.Length < src.Length)
                throw new ArgumentException("Destination span is shorter than source span.", nameof(dst));

            var i = 0;
            ref var srcRef = ref MemoryMarshal.GetReference(src);
            ref var dstRef = ref MemoryMarshal.GetReference(dst);
            for (; i + 8 <= src.Length; i += 8)
            {
                var packed = Vector128.LoadUnsafe(ref srcRef, (nuint) i);
                var (lo, hi) = Vector128.Widen(packed);
                Vector128.StoreUnsafe(lo, ref dstRef, (nuint) i);
                Vector128.StoreUnsafe(hi, ref dstRef, (nuint) (i + 4));
            }

            for (; i < src.Length; i++)
                dst[i] = src[i];
        }

        /// <summary>
        /// Hardware instancing encodes a quad as origin + basisX*x + basisY*y, which only
        /// reproduces the exact fourth vertex when the source quad is a parallelogram
        /// (p2 == p1 + p3 - p0). Non-parallelogram quads fall back to the standard path.
        /// </summary>
        internal static bool IsQuadParallelogram(in Vector2 p0, in Vector2 p1, in Vector2 p2, in Vector2 p3)
        {
            return MathF.Abs((p1.X + p3.X - p0.X) - p2.X) <= 1e-3f &&
                   MathF.Abs((p1.Y + p3.Y - p0.Y) - p2.Y) <= 1e-3f;
        }

        private void EnsureWgpuIndicesWidened(int indexCount)
        {
            if (_wgpuIndicesWidened)
                return;
            _wgpuIndicesWidened = true;
            if (indexCount > _wgpuIndexScratch.Length)
                _wgpuIndexScratch = new uint[Math.Max(indexCount, _wgpuIndexScratch.Length * 2)];
            if (indexCount > 0)
            {
                WidenIndicesSimd(
                    BatchIndexData.AsSpan(0, indexCount),
                    _wgpuIndexScratch.AsSpan(0, indexCount));
            }
            _wgpuIndexScratchUsed = indexCount;
        }

        private void EnsureWgpuUniformCacheCapacity(uint shaderId)
        {
            var required = (int) shaderId + 1;
            if (_wgpuLastShaderUniformOffset.Length >= required)
                return;

            var newSize = Math.Max(required, Math.Max(16, _wgpuLastShaderUniformOffset.Length * 2));
            Array.Resize(ref _wgpuLastShaderUniformOffset, newSize);
            Array.Resize(ref _wgpuLastShaderUniformLen, newSize);
            Array.Resize(ref _wgpuLastShaderUniformEpoch, newSize);
        }

        private uint ResolveWgpuLightMapTextureId(bool hasLighting)
        {
            if (hasLighting &&
                _lightingReady &&
                _currentViewport != null &&
                _currentViewport.LightRenderTarget != null &&
                _renderTargets.TryGetValue(_currentViewport.LightRenderTarget.Handle, out var lightRt) &&
                lightRt.WgpuRtId != 0)
            {
                return lightRt.WgpuRtId;
            }

            return uint.MaxValue;
        }

        private void EnsureWgpuStandardSegment()
        {
            if (_wgpuStandardSegmentStarted)
                return;

            _wgpuStandardSegmentStarted = true;
            _wgpuStandardSegmentDefaultRtId = (uint) _wgpuReplayRtId;
            _wgpuCmdScratch.Add(WgpuRenderCmd.ProjView((uint) _wgpuCurrentProjViewSlot));
            EmitWgpuViewport(_wgpuActiveViewport);
            EmitWgpuScissor(_wgpuActiveScissor, _wgpuReplayWidth, _wgpuReplayHeight, _wgpuReplayFlipY);
            if (_wgpuActiveStencilRef != 0)
                _wgpuCmdScratch.Add(WgpuRenderCmd.StencilRef(_wgpuActiveStencilRef));
        }

        private void FlushWgpuStandardSegment(IWgpuBackend backend, float timeSeconds)
        {
            if (_wgpuCmdScratch.Count == 0)
            {
                _wgpuStandardSegmentStarted = false;
                _wgpuStandardSegmentHasDraw = false;
                return;
            }

            _wgpuUniformCacheEpoch++;
            if (_wgpuUniformCacheEpoch == int.MaxValue)
            {
                Array.Fill(_wgpuLastShaderUniformEpoch, 0);
                _wgpuUniformCacheEpoch = 1;
            }

            var hasDraw = _wgpuStandardSegmentHasDraw;
            var vertexCount = hasDraw ? _wgpuCurrentVertexCount : 0;
            var vertices = vertexCount > 0
                ? MemoryMarshal.Cast<Clyde.Vertex2D, WgpuVertex>(BatchVertexData.AsSpan(0, vertexCount))
                : ReadOnlySpan<WgpuVertex>.Empty;
            var indices = hasDraw && _wgpuIndexScratchUsed > 0
                ? new ReadOnlySpan<uint>(_wgpuIndexScratch, 0, _wgpuIndexScratchUsed)
                : ReadOnlySpan<uint>.Empty;
            var projView = _wgpuProjViewFloatCount > 0
                ? _wgpuProjViewScratch.AsSpan(0, _wgpuProjViewFloatCount)
                : ReadOnlySpan<float>.Empty;
            var uniformBlob = _wgpuUniformBlobUsed > 0
                ? _wgpuUniformBlobScratch.AsSpan(0, _wgpuUniformBlobUsed)
                : ReadOnlySpan<byte>.Empty;

            backend.ExecuteCommands(
                vertices,
                indices,
                CollectionsMarshal.AsSpan(_wgpuCmdScratch),
                projView,
                uniformBlob,
                timeSeconds: timeSeconds,
                defaultRenderTargetId: _wgpuStandardSegmentDefaultRtId);

            _wgpuCmdScratch.Clear();
            _wgpuStandardSegmentStarted = false;
            _wgpuStandardSegmentHasDraw = false;
        }

        private void FlushWgpuPendingInstances(WgpuBackend? nativeBackend, float timeSeconds)
        {
            if (_wgpuPendingInstanceCount <= 0)
            {
                _wgpuInstancedDrawScratch.Clear();
                return;
            }

            if (nativeBackend == null)
            {
                _wgpuPendingInstanceCount = 0;
                _wgpuInstancedDrawScratch.Clear();
                return;
            }

            nativeBackend.ExecuteInstancedSprites(
                new ReadOnlySpan<SpriteInstance2D>(_wgpuInstanceScratch, 0, _wgpuPendingInstanceCount),
                CollectionsMarshal.AsSpan(_wgpuInstancedDrawScratch),
                ReadOnlySpan<float>.Empty,
                timeSeconds,
                (uint) _wgpuReplayRtId);

            _wgpuPendingInstanceCount = 0;
            _wgpuInstancedDrawScratch.Clear();
        }

        /// <summary>
        /// Converts a standard default-shader textured quad DrawBatch into compact
        /// <see cref="SpriteInstance2D"/> records. Returns false (without mutating pending state)
        /// when the command is not eligible, falling back to the traditional ExecuteCommands path.
        /// </summary>
        private bool TryEmitWgpuInstancedDraw(ref RenderCommandDrawBatch command, WgpuBackend nativeBackend, float timeSeconds)
        {
            if (!command.Indexed)
                return false;
            if (command.PrimitiveType != BatchPrimitiveType.TriangleList)
                return false;
            if (command.Count <= 0 || command.Count % 6 != 0)
                return false;
            if (command.ScreenUvRect != DefaultScreenUvRect)
                return false;
            if (command.ShaderInstance != _defaultShader.Handle)
                return false;
            if (!_shaderInstances.TryGetValue(command.ShaderInstance, out var instance))
                return false;
            if (instance.Parameters.Count != 0)
                return false;
            if (!_loadedShaders.TryGetValue(instance.ShaderHandle, out var shader))
                return false;
            if (shader.WgpuShaderId == 0 || shader.WgpuReflection == null || shader.WgpuPacker == null)
                return false;
            if (shader.WgpuLightMapSlot < 0 || shader.WgpuHasExtraTextureSlots)
                return false;
            if (!_loadedTextures.TryGetValue(command.TextureId, out var loadedTexture))
                return false;
            var backendTexId = loadedTexture.WgpuTextureId;
            if (backendTexId == 0 || _wgpuViewportRtIds.Contains(backendTexId))
                return false;

            var quads = command.Count / 6;
            if (quads <= 0 || command.StartIndex < 0)
                return false;
            if ((long) command.StartIndex + command.Count > BatchIndexIndex)
                return false;

            var vertexCount = _wgpuCurrentVertexCount;
            var startPending = _wgpuPendingInstanceCount;
            if (startPending + quads > _wgpuInstanceScratch.Length)
            {
                FlushWgpuPendingInstances(nativeBackend, timeSeconds);
                startPending = 0;
                if (quads > _wgpuInstanceScratch.Length)
                    return false;
            }

            var matrix = command.ModelMatrix;
            var identity = matrix.M11 == 1f && matrix.M12 == 0f &&
                           matrix.M21 == 0f && matrix.M22 == 1f &&
                           matrix.M31 == 0f && matrix.M32 == 0f;

            var lightMapCandidate = uint.MaxValue;
            if (instance.HasLighting &&
                _lightingReady &&
                _currentViewport != null &&
                _currentViewport.LightRenderTarget != null &&
                _renderTargets.TryGetValue(_currentViewport.LightRenderTarget.Handle, out var lightRt) &&
                lightRt.WgpuRtId != 0)
            {
                lightMapCandidate = lightRt.WgpuRtId;
            }

            var blend = MapWgpuBlendMode(instance.BlendMode);
            var stencilKey = GetOrRegisterWgpuStencilKey(instance.Stencil);
            var applyStencil = instance.Stencil.Enabled;
            var stencilRef = applyStencil ? (uint) (instance.Stencil.Ref & 0xFF) : 0u;

            var writeCount = startPending;
            var indexBase = command.StartIndex;
            var anyLit = false;

            for (var q = 0; q < quads; q++)
            {
                var pi = indexBase + q * 6;
                var i0 = (uint) BatchIndexData[pi];
                if ((uint) BatchIndexData[pi + 1] != i0 + 1u ||
                    (uint) BatchIndexData[pi + 2] != i0 + 2u ||
                    (uint) BatchIndexData[pi + 3] != i0 ||
                    (uint) BatchIndexData[pi + 4] != i0 + 2u ||
                    (uint) BatchIndexData[pi + 5] != i0 + 3u ||
                    i0 + 3u >= (uint) vertexCount)
                {
                    return false;
                }

                ref readonly var v0 = ref BatchVertexData[(int) i0];
                ref readonly var v1 = ref BatchVertexData[(int) i0 + 1];
                ref readonly var v2 = ref BatchVertexData[(int) i0 + 2];
                ref readonly var v3 = ref BatchVertexData[(int) i0 + 3];

                if (!IsQuadParallelogram(v0.Position, v1.Position, v2.Position, v3.Position))
                    return false;

                var uv0 = v0.TextureCoordinates;
                var uv1 = v1.TextureCoordinates;
                var uv2 = v2.TextureCoordinates;
                var uv3 = v3.TextureCoordinates;
                if (uv1.X != uv2.X || uv1.Y != uv0.Y || uv3.X != uv0.X || uv3.Y != uv2.Y)
                    return false;

                var mod = v0.Modulate;
                var mod1 = v1.Modulate;
                var mod2 = v2.Modulate;
                var mod3 = v3.Modulate;
                if (mod1.R != mod.R || mod1.G != mod.G || mod1.B != mod.B || mod1.A != mod.A ||
                    mod2.R != mod.R || mod2.G != mod.G || mod2.B != mod.B || mod2.A != mod.A ||
                    mod3.R != mod.R || mod3.G != mod.G || mod3.B != mod.B || mod3.A != mod.A)
                {
                    return false;
                }

                var origin = v0.Position;
                var basisX = v1.Position - v0.Position;
                var basisY = v3.Position - v0.Position;
                if (!identity)
                {
                    origin = Vector2.Transform(origin, matrix);
                    basisX = Vector2.TransformNormal(basisX, matrix);
                    basisY = Vector2.TransformNormal(basisY, matrix);
                }

                var lit = mod.R >= 0f;
                anyLit |= lit;
                _wgpuInstanceScratch[writeCount++] = new SpriteInstance2D
                {
                    OriginX = origin.X,
                    OriginY = origin.Y,
                    BasisXX = basisX.X,
                    BasisXY = basisX.Y,
                    BasisYX = basisY.X,
                    BasisYY = basisY.Y,
                    UvMinX = uv0.X,
                    UvMinY = uv0.Y,
                    UvMaxX = uv2.X,
                    UvMaxY = uv2.Y,
                    TexFlags = SpriteInstance2D.TexFlagPixelSnap | SpriteInstance2D.TexFlagClipYNegate |
                               (lit ? SpriteInstance2D.TexFlagLit : 0),
                    Reserved = 0f,
                    ModR = mod.R,
                    ModG = mod.G,
                    ModB = mod.B,
                    ModA = mod.A,
                };
            }

            // Ordering: any pending standard commands (e.g. the segment header) must reach the
            // backend before the instanced draws that follow them.
            if (_wgpuCmdScratch.Count > 0)
                FlushWgpuStandardSegment(_wgpuBackend!, timeSeconds);

            var lightMapId = anyLit ? lightMapCandidate : uint.MaxValue;
            if (_wgpuInstancedDrawScratch.Count > 0)
            {
                var last = _wgpuInstancedDrawScratch[^1];
                if (last.TextureId == backendTexId &&
                    last.LightMapTextureId == lightMapId &&
                    last.BlendMode == blend &&
                    last.StencilKey == stencilKey &&
                    last.ApplyStencilRef == applyStencil &&
                    (!applyStencil || last.StencilRef == stencilRef))
                {
                    last.InstanceCount += (uint) quads;
                    _wgpuInstancedDrawScratch[^1] = last;
                    _wgpuPendingInstanceCount = writeCount;
                    return true;
                }
            }

            _wgpuInstancedDrawScratch.Add(new WgpuInstancedSpriteDraw
            {
                TextureId = backendTexId,
                LightMapTextureId = lightMapId,
                BlendMode = blend,
                StencilKey = stencilKey,
                InstanceOffset = (uint) startPending,
                InstanceCount = (uint) quads,
                StencilRef = stencilRef,
                ApplyStencilRef = applyStencil,
            });
            _wgpuPendingInstanceCount = writeCount;
            return true;
        }

        private void FlushBatchQueueWebGpu()
        {
            var phaseTiming = _wgpuPhaseProfileEnabled;
            var phaseStart = phaseTiming ? Stopwatch.GetTimestamp() : 0;
            var phaseDraws = 0;
            _wgpuUniformCacheEpoch++;
            if (_wgpuUniformCacheEpoch == int.MaxValue)
            {
                Array.Fill(_wgpuLastShaderUniformEpoch, 0);
                _wgpuUniformCacheEpoch = 1;
            }

            _wgpuIndicesWidened = false;
            _wgpuStandardSegmentHasDraw = false;
            _wgpuIndexScratchUsed = 0;

            try
            {
                _debugStats.LargestBatchVertices = Math.Max(BatchVertexIndex, _debugStats.LargestBatchVertices);
                _debugStats.LargestBatchIndices = Math.Max(BatchIndexIndex, _debugStats.LargestBatchIndices);

                var indexCount = BatchIndexIndex;
                _wgpuCurrentVertexCount = BatchVertexIndex;

                if (_queuedRenderCommands.Count == 0)
                {
                    _queuedRenderCommands.Clear();
                    return;
                }

                var backend = _wgpuBackend;
                if (backend == null)
                {
                    _queuedRenderCommands.Clear();
                    return;
                }

                var initialTarget = _currentBoundRenderTarget;
                if (initialTarget == null)
                {
                    _queuedRenderCommands.Clear();
                    return;
                }

                var initialTargetId = initialTarget.IsWindow && initialTarget.WgpuRtId == 0
                    ? _wgpuMainRtId
                    : initialTarget.WgpuRtId;

                if (initialTargetId == 0)
                {
                    _queuedRenderCommands.Clear();
                    return;
                }

                _wgpuCmdScratch.Clear();
                _wgpuProjViewSlotCount = 0;
                _wgpuProjViewFloatCount = 0;
                _wgpuUniformBlobUsed = 0;
                _wgpuPendingInstanceCount = 0;
                _wgpuInstancedDrawScratch.Clear();
                _wgpuStandardSegmentStarted = false;
                _wgpuStandardSegmentDefaultRtId = 0;
                _wgpuActiveStencilRef = 0;

                var replayWidth = initialTarget.Size.X;
                var replayHeight = initialTarget.Size.Y;
                var replayFlipY = initialTarget.FlipY;
                _wgpuReplayRtId = (int) initialTargetId;
                _wgpuReplayWidth = replayWidth;
                _wgpuReplayHeight = replayHeight;
                _wgpuReplayFlipY = replayFlipY;
                Array.Clear(_wgpuReplayPassMaxUniform);

                EmitWgpuProjView(_wgpuActiveProj, _wgpuActiveView);
                _wgpuStandardSegmentStarted = true;
                _wgpuStandardSegmentDefaultRtId = initialTargetId;
                EmitWgpuViewport(_wgpuActiveViewport);
                EmitWgpuScissor(_wgpuActiveScissor, replayWidth, replayHeight, replayFlipY);

                var timeSeconds = (float) _gameTiming.RealTime.TotalSeconds;
                WgpuBackend? nativeBackend = _wgpuInstancedSprites && _wgpuBackend is WgpuBackend concrete
                    ? concrete
                    : null;

                foreach (ref var command in _queuedRenderCommands)
                {
                    switch (command.Type)
                    {
                        case RenderCommandType.DrawBatch:
                            phaseDraws++;
                            if (nativeBackend != null &&
                                TryEmitWgpuInstancedDraw(ref command.DrawBatch, nativeBackend, timeSeconds))
                            {
                                break;
                            }

                            FlushWgpuPendingInstances(nativeBackend, timeSeconds);
                            EnsureWgpuStandardSegment();
                            EnsureWgpuIndicesWidened(indexCount);
                            EmitWgpuDrawBatch(ref command.DrawBatch);
                            break;

                        case RenderCommandType.Scissor:
                            FlushWgpuPendingInstances(nativeBackend, timeSeconds);
                            EnsureWgpuStandardSegment();
                            _wgpuActiveScissor = command.Scissor.EnableScissor ? command.Scissor.Scissor : null;
                            EmitWgpuScissor(_wgpuActiveScissor, replayWidth, replayHeight, replayFlipY);
                            break;

                        case RenderCommandType.ProjViewMatrix:
                            FlushWgpuPendingInstances(nativeBackend, timeSeconds);
                            EnsureWgpuStandardSegment();
                            _wgpuActiveProj = command.ProjView.ProjMatrix;
                            _wgpuActiveView = command.ProjView.ViewMatrix;
                            EmitWgpuProjView(_wgpuActiveProj, _wgpuActiveView);
                            break;

                        case RenderCommandType.RenderTarget:
                        {
                            FlushWgpuPendingInstances(nativeBackend, timeSeconds);
                            EnsureWgpuStandardSegment();
                            var rt = _renderTargets[command.RenderTarget.RenderTarget];
                            var rtId = rt.IsWindow && rt.WgpuRtId == 0 ? _wgpuMainRtId : rt.WgpuRtId;
                            _currentBoundRenderTarget = rt;
                            replayWidth = rt.Size.X;
                            replayHeight = rt.Size.Y;
                            replayFlipY = rt.FlipY;
                            _wgpuActiveViewport = Box2i.FromDimensions(Vector2i.Zero, rt.Size);
                            _wgpuReplayRtId = (int) rtId;
                            _wgpuReplayWidth = replayWidth;
                            _wgpuReplayHeight = replayHeight;
                            _wgpuReplayFlipY = replayFlipY;
                            Array.Clear(_wgpuReplayPassMaxUniform);

                            _wgpuCmdScratch.Add(WgpuRenderCmd.RenderTarget(rtId));
                            // The backend resets viewport/scissor on RenderTarget; re-emit the active state.
                            EmitWgpuViewport(_wgpuActiveViewport);
                            EmitWgpuScissor(_wgpuActiveScissor, replayWidth, replayHeight, replayFlipY);
                            break;
                        }

                        case RenderCommandType.Viewport:
                        {
                            FlushWgpuPendingInstances(nativeBackend, timeSeconds);
                            EnsureWgpuStandardSegment();
                            var box = command.Viewport.Viewport;
                            _wgpuActiveViewport = box;
                            EmitWgpuViewport(box);
                            break;
                        }

                        case RenderCommandType.Clear:
                        {
                            FlushWgpuPendingInstances(nativeBackend, timeSeconds);
                            EnsureWgpuStandardSegment();
                            ref var clear = ref command.Clear;
                            var colorClear = (clear.Mask & ClearBufferMask.ColorBufferBit) != 0;
                            var stencilClear = (clear.Mask & ClearBufferMask.StencilBufferBit) != 0;
                            _wgpuCmdScratch.Add(WgpuRenderCmd.Clear(
                                colorClear,
                                stencilClear,
                                clear.Color.R,
                                clear.Color.G,
                                clear.Color.B,
                                clear.Color.A,
                                (uint) (clear.Stencil & 0xFF)));
                            break;
                        }

                        default:
                            throw new ArgumentOutOfRangeException();
                    }
                }

                _queuedRenderCommands.Clear();

                FlushWgpuPendingInstances(nativeBackend, timeSeconds);
                if (_wgpuCmdScratch.Count > 0)
                    FlushWgpuStandardSegment(backend, timeSeconds);
            }
            finally
            {
                BatchVertexIndex = 0;
                BatchIndexIndex = 0;
                _wgpuGridBatchIndex = -1;
                if (phaseTiming)
                {
                    _wgpuPhaseFlushMs += (float) Stopwatch.GetElapsedTime(phaseStart).TotalMilliseconds;
                    _wgpuPhaseFlushCount++;
                    _wgpuPhaseDrawCount += phaseDraws;
                }
            }
        }

        private void EmitWgpuProjView(in Matrix3x2 proj, in Matrix3x2 view)
        {
            var offset = _wgpuProjViewSlotCount * 12;
            if (offset + 12 > _wgpuProjViewScratch.Length)
            {
                var newSize = _wgpuProjViewScratch.Length == 0 ? 12 * 16 : _wgpuProjViewScratch.Length * 2;
                while (newSize < offset + 12)
                    newSize *= 2;
                Array.Resize(ref _wgpuProjViewScratch, newSize);
            }

            var table = _wgpuProjViewScratch;
            table[offset + 0] = proj.M11;
            table[offset + 1] = proj.M12;
            table[offset + 2] = proj.M21;
            table[offset + 3] = proj.M22;
            table[offset + 4] = proj.M31;
            table[offset + 5] = proj.M32;
            table[offset + 6] = view.M11;
            table[offset + 7] = view.M12;
            table[offset + 8] = view.M21;
            table[offset + 9] = view.M22;
            table[offset + 10] = view.M31;
            table[offset + 11] = view.M32;

            _wgpuCurrentProjViewSlot = _wgpuProjViewSlotCount;
            _wgpuCmdScratch.Add(WgpuRenderCmd.ProjView((uint) _wgpuProjViewSlotCount));
            _wgpuProjViewSlotCount++;
            _wgpuProjViewFloatCount = _wgpuProjViewSlotCount * 12;
        }

        private void EmitWgpuViewport(in Box2i box)
        {
            // Box2i viewport uses the same storage row indexing as GL (row 0 == framebuffer row 0),
            // which matches this backend's viewport row indexing.
            var x = (float) box.Left;
            var y = (float) box.Bottom;
            var w = (float) box.Width;
            var h = (float) box.Height;
            _wgpuCmdScratch.Add(WgpuRenderCmd.Viewport(x, y, w, h));
        }

        private void EmitWgpuScissor(UIBox2i? box, int rtWidth, int rtHeight, bool flipY)
        {
            if (!box.HasValue)
            {
                _wgpuCmdScratch.Add(WgpuRenderCmd.Scissor(false, 0, 0, 0, 0));
                return;
            }

            var b = box.Value;
            var x = b.Left;
            // Unflipped targets use GL FBO row layout (row 0 = bottom), so a top-left UI box maps
            // to framebuffer rows [rtHeight - Bottom, rtHeight - Top]. Flipped targets (if any) map
            // UI y directly to row index.
            var y = flipY ? b.Top : rtHeight - b.Bottom;
            var w = b.Width;
            var h = b.Height;

            if (x < 0)
            {
                w += x;
                x = 0;
            }

            if (y < 0)
            {
                h += y;
                y = 0;
            }

            if (x > rtWidth)
                x = rtWidth;
            if (y > rtHeight)
                y = rtHeight;
            if (x + w > rtWidth)
                w = rtWidth - x;
            if (y + h > rtHeight)
                h = rtHeight - y;
            if (w < 0)
                w = 0;
            if (h < 0)
                h = 0;

            _wgpuCmdScratch.Add(WgpuRenderCmd.Scissor(
                true,
                (uint) x,
                (uint) y,
                (uint) w,
                (uint) h));
        }

        private void EmitWgpuDrawBatch(ref RenderCommandDrawBatch command)
        {
            var instance = _shaderInstances[command.ShaderInstance];
            var loadedShader = _loadedShaders[instance.ShaderHandle];
            var loadedTexture = _loadedTextures[command.TextureId];

            var loadedShaderId = loadedShader.WgpuShaderId;
            var reflection = loadedShader.WgpuReflection;
            var packer = loadedShader.WgpuPacker;
            if (loadedShaderId == 0)
                return;

            var useSharpBilinear = false;
            if (_wgpuSharpBilinear &&
                _wgpuSharpBilinearShaderId != 0 &&
                loadedTexture.WgpuTextureId != 0 &&
                _wgpuViewportRtIds.Contains(loadedTexture.WgpuTextureId) &&
                _defaultShader != null &&
                _shaderInstances.TryGetValue(_defaultShader.Handle, out var defaultInstance) &&
                instance.ShaderHandle == defaultInstance.ShaderHandle)
            {
                useSharpBilinear = true;
            }

            if (!useSharpBilinear && (reflection == null || packer == null))
                return;

            _wgpuStandardSegmentHasDraw = true;

            var shaderId = useSharpBilinear ? _wgpuSharpBilinearShaderId : loadedShaderId;
            var uniformSize = useSharpBilinear
                ? WgpuPostShaders.SharpBilinearUniformSizeBytes
                : packer!.SizeBytes;
            var samplerCount = useSharpBilinear ? 1 : reflection!.SamplerCount;
            if (uniformSize > 0 &&
                samplerCount >= 0 &&
                samplerCount < _wgpuReplayPassMaxUniform.Length)
            {
                var passMax = _wgpuReplayPassMaxUniform[samplerCount];
                if (uniformSize < passMax)
                {
                    // wgpu keeps the shader's minimum binding size for a shared pipeline layout per
                    // render pass. Re-open the pass when switching to a smaller user uniform buffer
                    // so the next draw validates against its own shader size instead of the larger one.
                    _wgpuCmdScratch.Add(WgpuRenderCmd.RenderTarget((uint) _wgpuReplayRtId));
                    EmitWgpuViewport(_wgpuActiveViewport);
                    EmitWgpuScissor(_wgpuActiveScissor, _wgpuReplayWidth, _wgpuReplayHeight, _wgpuReplayFlipY);
                    Array.Clear(_wgpuReplayPassMaxUniform);
                    passMax = 0;
                }

                if (uniformSize > passMax)
                    _wgpuReplayPassMaxUniform[samplerCount] = uniformSize;
            }

            if (!useSharpBilinear)
            {
                if (!loadedShader.WgpuHasExtraTextureSlots && loadedShader.WgpuLightMapSlot < 0)
                {
                    // No extra texture slots and no lightMap: nothing to bind per draw.
                }
                else if (!loadedShader.WgpuHasExtraTextureSlots)
                {
                    var slot = loadedShader.WgpuLightMapSlot;
                    if (slot > 0 && slot < loadedShader.WgpuSlotState.Length)
                    {
                        var desired = ResolveWgpuLightMapTextureId(instance.HasLighting);
                        if (loadedShader.WgpuSlotState[slot] != desired)
                        {
                            loadedShader.WgpuSlotState[slot] = desired;
                            _wgpuCmdScratch.Add(WgpuRenderCmd.SetTextureSlot(shaderId, (uint) slot, desired));
                        }
                    }
                }
                else
                {
                    EmitWgpuTextureSlots(loadedShader, shaderId, reflection!, instance.Parameters, instance.HasLighting);
                }
            }

            if (uniformSize > 0)
            {
                var blobOffset = _wgpuUniformBlobUsed;
                EnsureWgpuUniformBlobCapacity(uniformSize);

                var span = new Span<byte>(_wgpuUniformBlobScratch, blobOffset, uniformSize);
                if (useSharpBilinear)
                {
                    Goob.WgpuBackend.WgpuPostShaders.WriteSharpBilinearUniforms(
                        span,
                        command.ModelMatrix,
                        _wgpuSharpBilinearSharpness);
                }
                else
                {
                    var defaults = loadedShader.WgpuUniformDefaults;
                    if (defaults.Length == uniformSize)
                    {
                        Buffer.BlockCopy(defaults, 0, _wgpuUniformBlobScratch, blobOffset, uniformSize);
                    }
                    else
                    {
                        Array.Clear(_wgpuUniformBlobScratch, blobOffset, uniformSize);
                    }

                    if (instance.Parameters.Count != 0)
                        ApplyWgpuInstanceParameters(span, packer!, instance.Parameters);

                    // Fixed per-draw uniforms override any instance parameters (matching OpenGL order);
                    // cached offsets write directly into the span with zero dictionary lookups.
                    if (loadedShader.WgpuModelMatrixOffset >= 0)
                        WriteWgpuModelMatrixAt(span, loadedShader.WgpuModelMatrixOffset, command.ModelMatrix);
                    if (loadedShader.WgpuModUvOffset >= 0)
                        WriteWgpuVector4At(span, loadedShader.WgpuModUvOffset, new Vector4(0, 0, 1, 1));
                    if (loadedShader.WgpuScreenUvRectOffset >= 0)
                        WriteWgpuVector4At(span, loadedShader.WgpuScreenUvRectOffset, command.ScreenUvRect);
                    if (loadedShader.WgpuTexturePixelSizeOffset >= 0)
                        WriteWgpuVector2At(span, loadedShader.WgpuTexturePixelSizeOffset, new Vector2(
                            loadedTexture.Width > 0 ? 1f / loadedTexture.Width : 0f,
                            loadedTexture.Height > 0 ? 1f / loadedTexture.Height : 0f));
                }

                // Dedup identical consecutive uniform slices for the same shader within this
                // ExecuteCommands stream. SetUserUniforms persists for the whole stream (including
                // across RenderTarget pass splits) in both WgpuBackend and wgpu_engine.mjs, so we
                // only need to emit it when the bytes differ from the last slice for this shader.
                EnsureWgpuUniformCacheCapacity(shaderId);
                var shaderIndex = (int) shaderId;
                var dedup = false;
                if (_wgpuLastShaderUniformEpoch[shaderIndex] == _wgpuUniformCacheEpoch &&
                    _wgpuLastShaderUniformLen[shaderIndex] == uniformSize)
                {
                    var prevOffset = _wgpuLastShaderUniformOffset[shaderIndex];
                    dedup = new ReadOnlySpan<byte>(_wgpuUniformBlobScratch, prevOffset, uniformSize)
                        .SequenceEqual(new ReadOnlySpan<byte>(_wgpuUniformBlobScratch, blobOffset, uniformSize));
                }

                if (dedup)
                {
                    Interlocked.Increment(ref _wgpuUniformDedupSkipped);
                    Interlocked.Add(ref _wgpuUniformDedupBytesSaved, uniformSize);
                }
                else
                {
                    _wgpuUniformBlobUsed = blobOffset + uniformSize;
                    _wgpuCmdScratch.Add(WgpuRenderCmd.SetUserUniforms(
                        shaderId,
                        (uint) blobOffset,
                        (uint) uniformSize));
                    _wgpuLastShaderUniformOffset[shaderIndex] = blobOffset;
                    _wgpuLastShaderUniformLen[shaderIndex] = uniformSize;
                    _wgpuLastShaderUniformEpoch[shaderIndex] = _wgpuUniformCacheEpoch;
                    Interlocked.Increment(ref _wgpuUniformEmitCount);
                }
            }

            if (instance.Stencil.Enabled)
            {
                _wgpuActiveStencilRef = (uint) (instance.Stencil.Ref & 0xFF);
                _wgpuCmdScratch.Add(WgpuRenderCmd.StencilRef(_wgpuActiveStencilRef));
            }

            var blend = MapWgpuBlendMode(instance.BlendMode);
            var stencilKey = GetOrRegisterWgpuStencilKey(instance.Stencil);
            var topology = MapWgpuTopology(command.PrimitiveType);
            var textureId = loadedTexture.WgpuTextureId;

            if (command.PrimitiveType is BatchPrimitiveType.TriangleFan or BatchPrimitiveType.LineLoop)
            {
                if (TryExpandWgpuPrimitiveIndices(
                        command.PrimitiveType,
                        command.StartIndex,
                        command.Count,
                        command.Indexed,
                        out var expandedOffset,
                        out var expandedCount))
                {
                    _wgpuCmdScratch.Add(WgpuRenderCmd.DrawBatch(
                        textureId,
                        shaderId,
                        blend,
                        stencilKey,
                        topology,
                        (uint) expandedOffset,
                        (uint) expandedCount,
                        0,
                        true));
                }

                return;
            }

            if (command.Indexed)
            {
                _wgpuCmdScratch.Add(WgpuRenderCmd.DrawBatch(
                    textureId,
                    shaderId,
                    blend,
                    stencilKey,
                    topology,
                    (uint) command.StartIndex,
                    (uint) command.Count,
                    0,
                    true));
            }
            else
            {
                _wgpuCmdScratch.Add(WgpuRenderCmd.DrawBatch(
                    textureId,
                    shaderId,
                    blend,
                    stencilKey,
                    topology,
                    0,
                    (uint) command.Count,
                    (uint) command.StartIndex,
                    false));
            }
        }

        private bool TryExpandWgpuPrimitiveIndices(
            BatchPrimitiveType type,
            int startIndex,
            int count,
            bool indexed,
            out int expandedOffset,
            out int expandedCount)
        {
            expandedOffset = 0;
            expandedCount = 0;

            if (startIndex < 0 || count < 0)
                return false;

            int required;
            if (type == BatchPrimitiveType.TriangleFan)
            {
                if (count < 3)
                    return false;
                required = (count - 2) * 3;
            }
            else if (type == BatchPrimitiveType.LineLoop)
            {
                if (count < 2)
                    return false;
                required = count * 2;
            }
            else
            {
                return false;
            }

            if (indexed)
            {
                if (startIndex + count > _wgpuIndexScratchUsed)
                    return false;
            }
            else if (startIndex + count > _wgpuCurrentVertexCount)
            {
                return false;
            }

            var offset = _wgpuIndexScratchUsed;
            var needed = offset + required;
            if (needed > _wgpuIndexScratch.Length)
            {
                var newSize = Math.Max(needed, _wgpuIndexScratch.Length == 0 ? 16 : _wgpuIndexScratch.Length * 2);
                Array.Resize(ref _wgpuIndexScratch, newSize);
            }

            var dst = _wgpuIndexScratch;
            uint SourceIndex(int i) => indexed ? dst[startIndex + i] : (uint) (startIndex + i);

            var write = offset;
            if (type == BatchPrimitiveType.TriangleFan)
            {
                var v0 = SourceIndex(0);
                for (var i = 1; i < count - 1; i++)
                {
                    dst[write++] = v0;
                    dst[write++] = SourceIndex(i);
                    dst[write++] = SourceIndex(i + 1);
                }
            }
            else
            {
                for (var i = 0; i < count - 1; i++)
                {
                    dst[write++] = SourceIndex(i);
                    dst[write++] = SourceIndex(i + 1);
                }

                dst[write++] = SourceIndex(count - 1);
                dst[write++] = SourceIndex(0);
            }

            expandedOffset = offset;
            expandedCount = write - offset;
            _wgpuIndexScratchUsed = write;
            return expandedCount > 0;
        }

        private void EmitWgpuTextureSlots(
            LoadedShader loadedShader,
            uint shaderId,
            WgslShaderReflection reflection,
            Dictionary<string, object> parameters,
            bool hasLighting)
        {
            var slots = reflection.TextureSlots;
            for (var i = 1; i < slots.Count; i++)
            {
                var slotInfo = slots[i];
                var slot = slotInfo.Slot;
                if (slot <= 0 || slot >= loadedShader.WgpuSlotState.Length)
                    continue;

                var desired = uint.MaxValue;
                if (slotInfo.Name == "lightMap")
                {
                    // Mirrors the OpenGL path: only light-aware shader instances sample the viewport's
                    // light map. Unshaded overlays and shaders drawn while lighting is inactive must
                    // sample white so the wrapper's LIGHT term is 1.
                    if (hasLighting &&
                        _lightingReady &&
                        _currentViewport != null &&
                        _currentViewport.LightRenderTarget != null &&
                        _renderTargets.TryGetValue(_currentViewport.LightRenderTarget.Handle, out var lightRt) &&
                        lightRt.WgpuRtId != 0)
                    {
                        desired = lightRt.WgpuRtId;
                    }
                }
                else if (parameters.TryGetValue(slotInfo.Name, out var value) &&
                    value is ClydeTexture clydeTexture &&
                    _loadedTextures.TryGetValue(clydeTexture.TextureId, out var loadedTexture) &&
                    loadedTexture.WgpuTextureId != 0)
                {
                    desired = loadedTexture.WgpuTextureId;
                }

                if (loadedShader.WgpuSlotState[slot] == desired)
                    continue;

                loadedShader.WgpuSlotState[slot] = desired;
                _wgpuCmdScratch.Add(WgpuRenderCmd.SetTextureSlot(shaderId, (uint) slot, desired));
            }
        }

        private static void ApplyWgpuInstanceParameters(
            Span<byte> span,
            WgslUniformPacker packer,
            Dictionary<string, object> parameters)
        {
            foreach (var (name, value) in parameters)
            {
                switch (value)
                {
                    case float f:
                        packer.TryWriteFloat(span, name, f);
                        break;
                    case float[] fArr:
                        packer.TryWriteFloatArray(span, name, fArr);
                        break;
                    case Vector2 v2:
                        packer.TryWriteVector2(span, name, v2);
                        break;
                    case Vector2[] v2Arr:
                        packer.TryWriteVector2Array(span, name, v2Arr);
                        break;
                    case Vector3 v3:
                        packer.TryWriteVector3(span, name, v3);
                        break;
                    case Vector4 v4:
                        packer.TryWriteVector4(span, name, v4);
                        break;
                    case Color color:
                    {
                        var linear = Color.FromSrgb(color);
                        packer.TryWriteVector4(span, name, new Vector4(linear.R, linear.G, linear.B, linear.A));
                        break;
                    }
                    case Color[] colorArr:
                    {
                        if (colorArr.Length == 0)
                            break;
                        var rented = ArrayPool<Vector4>.Shared.Rent(colorArr.Length);
                        for (var i = 0; i < colorArr.Length; i++)
                        {
                            var c = Color.FromSrgb(colorArr[i]);
                            rented[i] = new Vector4(c.R, c.G, c.B, c.A);
                        }

                        packer.TryWriteVector4Array(span, name, rented.AsSpan(0, colorArr.Length));
                        ArrayPool<Vector4>.Shared.Return(rented);
                        break;
                    }
                    case int i:
                        packer.TryWriteInt(span, name, i);
                        break;
                    case Vector2i vi:
                        packer.TryWriteVector2(span, name, new Vector2(vi.X, vi.Y));
                        break;
                    case bool b:
                        packer.TryWriteBool(span, name, b);
                        break;
                    case bool[] bArr:
                        packer.TryWriteBoolArray(span, name, bArr);
                        break;
                    case Matrix3x2 m32:
                        packer.TryWriteMatrix3x2(span, name, m32);
                        break;
                    case Matrix4x4 m44:
                        packer.TryWriteMatrix4x4(span, name, m44);
                        break;
                    case ClydeTexture:
                        // Texture parameters are bound through SetTextureSlot commands.
                        break;
                }
            }
        }

        private void EnsureWgpuUniformBlobCapacity(int additionalBytes)
        {
            var required = _wgpuUniformBlobUsed + additionalBytes;
            if (required <= _wgpuUniformBlobScratch.Length)
                return;

            var newSize = _wgpuUniformBlobScratch.Length == 0 ? 64 * 1024 : _wgpuUniformBlobScratch.Length * 2;
            while (newSize < required)
                newSize *= 2;
            Array.Resize(ref _wgpuUniformBlobScratch, newSize);
        }

        private uint GetOrRegisterWgpuStencilKey(in StencilParameters stencil)
        {
            WgpuStencilState state;
            if (!stencil.Enabled)
            {
                state = WgpuStencilState.Default;
            }
            else
            {
                // GL StencilOp(Keep, Keep, op) => fail=Keep, depthFail=Keep, pass=op.
                state = new WgpuStencilState(
                    ToWgpuStencilFunc(stencil.Func),
                    ToWgpuStencilOp(stencil.Op),
                    WgpuStencilOperation.Keep,
                    WgpuStencilOperation.Keep,
                    (byte) (stencil.ReadMask & 0xFF),
                    (byte) (stencil.WriteMask & 0xFF));
            }

            if (_wgpuStencilKeys.TryGetValue(state, out var key))
                return key;

            key = _wgpuNextStencilKey++;
            _wgpuStencilKeys.Add(state, key);
            _wgpuBackend!.RegisterStencilState(key, state);
            return key;
        }

        private static WgpuCompareFunction ToWgpuStencilFunc(StencilFunc fn)
        {
            return fn switch
            {
                StencilFunc.Never => WgpuCompareFunction.Never,
                StencilFunc.Always => WgpuCompareFunction.Always,
                StencilFunc.Less => WgpuCompareFunction.Less,
                StencilFunc.LessOrEqual => WgpuCompareFunction.LessEqual,
                StencilFunc.Greater => WgpuCompareFunction.Greater,
                StencilFunc.GreaterOrEqual => WgpuCompareFunction.GreaterEqual,
                StencilFunc.NotEqual => WgpuCompareFunction.NotEqual,
                StencilFunc.Equal => WgpuCompareFunction.Equal,
                _ => throw new NotSupportedException()
            };
        }

        private static WgpuStencilOperation ToWgpuStencilOp(StencilOp op)
        {
            return op switch
            {
                StencilOp.Keep => WgpuStencilOperation.Keep,
                StencilOp.Zero => WgpuStencilOperation.Zero,
                StencilOp.Replace => WgpuStencilOperation.Replace,
                StencilOp.IncrementClamp => WgpuStencilOperation.IncrementClamp,
                StencilOp.IncrementWrap => WgpuStencilOperation.IncrementWrap,
                StencilOp.DecrementClamp => WgpuStencilOperation.DecrementClamp,
                StencilOp.DecrementWrap => WgpuStencilOperation.DecrementWrap,
                StencilOp.Invert => WgpuStencilOperation.Invert,
                _ => throw new NotSupportedException()
            };
        }

        private static WgpuBlendMode MapWgpuBlendMode(ShaderBlendMode mode)
        {
            return mode switch
            {
                ShaderBlendMode.None => WgpuBlendMode.None,
                ShaderBlendMode.Normal => WgpuBlendMode.Normal,
                ShaderBlendMode.Mix => WgpuBlendMode.Mix,
                ShaderBlendMode.Add => WgpuBlendMode.Add,
                ShaderBlendMode.Subtract => WgpuBlendMode.Subtract,
                ShaderBlendMode.Multiply => WgpuBlendMode.Multiply,
                ShaderBlendMode.Premultiplied => WgpuBlendMode.Premultiplied,
                _ => WgpuBlendMode.Normal
            };
        }

        private static WgpuPrimitiveTopology MapWgpuTopology(BatchPrimitiveType type)
        {
            return type switch
            {
                BatchPrimitiveType.TriangleList => WgpuPrimitiveTopology.TriangleList,
                // WebGPU has no triangle fan topology.
                BatchPrimitiveType.TriangleFan => WgpuPrimitiveTopology.TriangleList,
                BatchPrimitiveType.TriangleStrip => WgpuPrimitiveTopology.TriangleStrip,
                BatchPrimitiveType.LineList => WgpuPrimitiveTopology.LineList,
                BatchPrimitiveType.LineStrip => WgpuPrimitiveTopology.LineStrip,
                BatchPrimitiveType.LineLoop => WgpuPrimitiveTopology.LineList,
                BatchPrimitiveType.PointList => WgpuPrimitiveTopology.PointList,
                _ => WgpuPrimitiveTopology.TriangleList
            };
        }

        private int BuildWgpuBlitCommands(Span<WgpuRenderCmd> commands)
        {
            var count = 0;
            if (_wgpuBlitTexSlot > 0)
            {
                if (!_wgpuBlitSlotBindLogged)
                {
                    _wgpuBlitSlotBindLogged = true;
                    _clydeSawmill.Info(
                        "WebGPU blit slot bound: shader=engine:winblit slot={0} texture={1} (_wgpuMainRtId={1})",
                        _wgpuBlitTexSlot,
                        _wgpuMainRtId);
                }

                commands[count++] = WgpuRenderCmd.SetTextureSlot(
                    _wgpuBlitShaderId,
                    (uint) _wgpuBlitTexSlot,
                    _wgpuMainRtId);
            }

            commands[count++] = WgpuRenderCmd.DrawBatch(
                _wgpuMainRtId,
                _wgpuBlitShaderId,
                WgpuBlendMode.None,
                WgpuDefaultStencilKey,
                WgpuPrimitiveTopology.TriangleList,
                0,
                6,
                0,
                false);
            return count;
        }

        private void SwapAllBuffersWebGpu()
        {
            var backend = _wgpuBackend;
            if (backend == null)
                return;

            // For native desktop surfaces BeginSurfaceFrame() is deferred until right before
            // winblit so the CAMetalLayer drawable is not held across offscreen CPU work.
            // It is idempotent when already acquired at the start of Render() (WebBridge/headless).
            var beginSurfaceStart = _wgpuPhaseProfileEnabled ? Stopwatch.GetTimestamp() : 0;
            if (!backend.BeginSurfaceFrame())
            {
                if (_wgpuPhaseProfileEnabled)
                    _wgpuPhaseBeginSurfaceMs += (float) Stopwatch.GetElapsedTime(beginSurfaceStart).TotalMilliseconds;

                if (backend.IsBatchFrameActive)
                    TimeEndBatchFrame(backend);
                _wgpuFrameTimingActive = false;

                if (!backend.IsHeadless)
                {
                    _wgpuSurfaceFailCount++;
                    if ((_wgpuSurfaceFailCount & 63) == 1)
                    {
                        _sawmillWin.Warning(
                            "WebGPU: BeginSurfaceFrame failed ({0} times); skipping frame.",
                            _wgpuSurfaceFailCount);
                    }
                }

                return;
            }

            if (_wgpuPhaseProfileEnabled)
                _wgpuPhaseBeginSurfaceMs += (float) Stopwatch.GetElapsedTime(beginSurfaceStart).TotalMilliseconds;

            Span<WgpuRenderCmd> commands = stackalloc WgpuRenderCmd[2];
            var commandCount = BuildWgpuBlitCommands(commands);

            // Encodes the winblit into the frame's active batch encoder. The whole frame
            // (lighting + wall-bleed + grids + entities + FOV + UI + winblit) is submitted
            // right below in exactly one QueueSubmit.
            backend.ExecuteCommands(
                _wgpuBlitVertices,
                ReadOnlySpan<uint>.Empty,
                commands[..commandCount],
                ReadOnlySpan<float>.Empty,
                ReadOnlySpan<byte>.Empty,
                timeSeconds: (float) _gameTiming.RealTime.TotalSeconds,
                defaultRenderTargetId: 0);

            if (backend.IsBatchFrameActive)
                TimeEndBatchFrame(backend);
            var nativePhaseBackend = backend as WgpuBackend;
            _wgpuPhaseRenderPassCount = nativePhaseBackend?.LastFrameRenderPassCount ?? 0;
            _wgpuPhaseInstancedSprites = nativePhaseBackend?.LastFrameInstancedSpriteCount ?? 0;
            _wgpuPhaseInstancedDraws = nativePhaseBackend?.LastFrameInstancedDrawCount ?? 0;

            // Loading-screen frames don't count toward the automation frame numbers; the
            // screenshot/exit hooks operate on actual game frames.
            var nextFrame = _wgpuFrameCounter + 1;
            var waitReady = true;
            if (_wgpuAutoWaitLights && !_drawingLoadingScreen)
            {
                if (_debugStats.TotalLights > 0 && _debugStats.Occluders > 0)
                    _wgpuAutoLightsSettleFrames++;
                else
                    _wgpuAutoLightsSettleFrames = 0;
                waitReady = _wgpuAutoLightsSettleFrames >= 30;
            }

            var screenshotFrameReached = _wgpuAutoWaitLights
                ? nextFrame >= _wgpuAutoScreenshotFrame
                : nextFrame == _wgpuAutoScreenshotFrame;
            var willCaptureScreenshot = !_drawingLoadingScreen &&
                                        !_wgpuScreenshotTaken &&
                                        _wgpuAutoScreenshotPath != null &&
                                        waitReady &&
                                        screenshotFrameReached;
            var willAutoExit = !_drawingLoadingScreen &&
                               !_wgpuAutoExitRequested &&
                               _wgpuAutoExitFrames > 0 &&
                               nextFrame >= _wgpuAutoExitFrames &&
                               waitReady;
            var willCaptureBlit = !_drawingLoadingScreen &&
                                  !_wgpuScreenshotBlitTaken &&
                                  _wgpuAutoScreenshotBlitPath != null &&
                                  waitReady &&
                                  (screenshotFrameReached || willAutoExit);

            // The blit probe executes its own standalone command list into a temporary probe
            // RT (not the surface) while the surface frame is still acquired and after the
            // frame batch was closed, so it neither joins nor auto-presents the surface frame.
            if (willCaptureBlit)
            {
                CaptureAutoScreenshotBlitWebGpu();
                _wgpuScreenshotBlitTaken = true;
            }

            TimePresentSurface(backend);
            var frameEndTimestamp = Stopwatch.GetTimestamp();

            if (_drawingLoadingScreen)
                return;

            _wgpuFrameCounter++;

            if (_wgpuFrameTimingActive)
            {
                var frameMs = (float) Stopwatch.GetElapsedTime(_wgpuFrameStartTimestamp, frameEndTimestamp).TotalMilliseconds;
                var submitsDelta = backend.QueueSubmitCount - _wgpuFrameSubmitsBefore;
                var steadyRecorded = RecordWgpuSteadyFrame(frameMs, submitsDelta, willCaptureScreenshot || willCaptureBlit);
                _wgpuFrameTimingActive = false;
                if (_wgpuPhaseProfileEnabled)
                {
                    var recordPhase = _wgpuAutoBenchFrames > 0 ? steadyRecorded : true;
                    if (recordPhase)
                        RecordWgpuPhaseSample(frameMs);
                }
            }

            if (willCaptureScreenshot && !_wgpuScreenshotTaken)
            {
                CaptureAutoScreenshotWebGpu();
                _wgpuScreenshotTaken = true;
            }

            var benchExit = _wgpuAutoBenchFrames > 0 &&
                            !_wgpuAutoBenchExitRequested &&
                            _wgpuSteadyFrameCount >= _wgpuAutoBenchFrames;
            if (benchExit || (willAutoExit && !_wgpuAutoExitRequested))
            {
                if (benchExit)
                {
                    _wgpuAutoBenchExitRequested = true;
                    if (!_wgpuScreenshotTaken && _wgpuAutoScreenshotPath != null)
                    {
                        CaptureAutoScreenshotWebGpu();
                        _wgpuScreenshotTaken = true;
                    }

                    LogWgpuDiagnostics("bench-exit");
                    LogWgpuBenchSummary("bench-exit");

                    try
                    {
                        _wgpuGameController ??= IoCManager.Resolve<IGameController>();
                        _wgpuGameController.Shutdown("WGPU_AUTO_BENCH_FRAMES");
                    }
                    catch (Exception e)
                    {
                        _sawmillWin.Error("WebGPU: failed to request automatic benchmark shutdown: {0}", e);
                    }
                }
                else
                {
                    _wgpuAutoExitRequested = true;

                    if (!_wgpuScreenshotTaken && _wgpuAutoScreenshotPath != null)
                    {
                        CaptureAutoScreenshotWebGpu();
                        _wgpuScreenshotTaken = true;
                    }

                    LogWgpuDiagnostics("auto-exit");
                    LogWgpuBenchSummary("auto-exit");

                    try
                    {
                        _wgpuGameController ??= IoCManager.Resolve<IGameController>();
                        _wgpuGameController.Shutdown("WGPU_AUTO_EXIT_FRAMES");
                    }
                    catch (Exception e)
                    {
                        _sawmillWin.Error("WebGPU: failed to request automatic shutdown: {0}", e);
                    }
                }
            }
        }

        private void CaptureAutoScreenshotWebGpu()
        {
            var path = _wgpuAutoScreenshotPath;
            if (string.IsNullOrEmpty(path))
                return;

            try
            {
                var backend = _wgpuBackend;
                if (backend == null || _wgpuMainRtId == 0 || _wgpuMainRtLoaded == null)
                    return;

                var size = _wgpuMainRtLoaded.Size;
                var width = size.X;
                var height = size.Y;
                var bytes = backend.CopyPixelsToMemory(_wgpuMainRtId);
                if (bytes.Length < width * height * 4)
                    throw new InvalidOperationException($"readback size {bytes.Length} smaller than expected {width}x{height}");

                using var image = new Image<Rgba32>(width, height);
                var destination = image.GetPixelSpan();
                var source = MemoryMarshal.Cast<byte, Rgba32>(bytes.AsSpan());

                // The main target has FlipY projection, so storage row 0 is the UI bottom row.
                for (var y = 0; y < height; y++)
                {
                    var srcStart = (height - 1 - y) * width;
                    source.Slice(srcStart, width).CopyTo(destination.Slice(y * width, width));
                }

                long nonBlack = 0;
                var total = (long) width * height;
                for (var i = 0; i < source.Length; i++)
                {
                    var px = source[i];
                    if ((px.R | px.G | px.B) != 0)
                        nonBlack++;
                }

                var directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                image.SaveAsPng(path);

                string sha256;
                using (var sha = SHA256.Create())
                using (var stream = File.OpenRead(path))
                {
                    sha256 = Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
                }

                var pct = total > 0 ? nonBlack * 100.0 / total : 0.0;
                _clydeSawmill.Info(
                    "WebGPU auto screenshot saved: path={Path} size={Width}x{Height} nonBlack={Pct:F2}% sha256={Sha}",
                    path,
                    width,
                    height,
                    pct,
                    sha256);

                LogWgpuShaderSummary("screenshot");
                LogWgpuDiagnostics("screenshot");
            }
            catch (Exception e)
            {
                _clydeSawmill.Error("WebGPU auto screenshot failed: {0}", e);
            }
        }

        private void CaptureAutoScreenshotBlitWebGpu()
        {
            var path = _wgpuAutoScreenshotBlitPath;
            if (string.IsNullOrEmpty(path))
                return;

            var backend = _wgpuBackend;
            if (backend == null || _wgpuMainRtId == 0 || _wgpuMainRtLoaded == null)
                return;

            var size = _wgpuMainRtLoaded.Size;
            var width = size.X;
            var height = size.Y;
            var probeRtId = 0u;

            try
            {
                probeRtId = backend.CreateRenderTarget(
                    width,
                    height,
                    WgpuRenderTargetFormat.Rgba8Srgb,
                    depthStencil: false);

                Span<WgpuRenderCmd> commands = stackalloc WgpuRenderCmd[2];
                var commandCount = BuildWgpuBlitCommands(commands);

                backend.ExecuteCommands(
                    _wgpuBlitVertices,
                    ReadOnlySpan<uint>.Empty,
                    commands[..commandCount],
                    ReadOnlySpan<float>.Empty,
                    ReadOnlySpan<byte>.Empty,
                    timeSeconds: (float) _gameTiming.RealTime.TotalSeconds,
                    defaultRenderTargetId: probeRtId);

                var bytes = backend.CopyPixelsToMemory(probeRtId);
                if (bytes.Length < width * height * 4)
                    throw new InvalidOperationException(
                        $"blit probe readback size {bytes.Length} smaller than expected {width}x{height}");

                using var image = new Image<Rgba32>(width, height);
                var destination = image.GetPixelSpan();
                var source = MemoryMarshal.Cast<byte, Rgba32>(bytes.AsSpan());

                // The blit target maps screen row 0 to storage row 0, so save WITHOUT a vertical flip.
                var pixelCount = width * height;
                source.Slice(0, pixelCount).CopyTo(destination);

                long nonBlack = 0;
                long pureWhite = 0;
                for (var i = 0; i < pixelCount; i++)
                {
                    var px = source[i];
                    if ((px.R | px.G | px.B) != 0)
                        nonBlack++;
                    if (px.R == 255 && px.G == 255 && px.B == 255)
                        pureWhite++;
                }

                var directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                image.SaveAsPng(path);

                string sha256;
                using (var sha = SHA256.Create())
                using (var stream = File.OpenRead(path))
                {
                    sha256 = Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
                }

                var total = (long) pixelCount;
                var nonBlackPct = total > 0 ? nonBlack * 100.0 / total : 0.0;
                var pureWhitePct = total > 0 ? pureWhite * 100.0 / total : 0.0;
                _clydeSawmill.Info(
                    "WebGPU auto blit probe saved: path={Path} size={Width}x{Height} nonBlack={Pct:F2}% pureWhite={WhitePct:F2}% sha256={Sha} blitSlot={Slot}",
                    path,
                    width,
                    height,
                    nonBlackPct,
                    pureWhitePct,
                    sha256,
                    _wgpuBlitTexSlot);
            }
            catch (Exception e)
            {
                _clydeSawmill.Error("WebGPU auto blit probe failed: {0}", e);
            }
            finally
            {
                if (probeRtId != 0)
                {
                    try
                    {
                        backend.DisposeRenderTarget(probeRtId);
                    }
                    catch (Exception e)
                    {
                        _clydeSawmill.Warning("WebGPU auto blit probe render target dispose failed: {0}", e);
                    }
                }
            }
        }

        private bool RecordWgpuSteadyFrame(float frameMs, long submitsDelta, bool skipSample)
        {
            if (skipSample)
                return false;

            if (_debugStats.TotalLights <= 0 || _debugStats.Occluders <= 0)
            {
                if (_wgpuSteadyFrameCount == 0)
                    _wgpuSteadyWarmup = 0;
                return false;
            }

            if (_wgpuSteadyFrameCount == 0 && _wgpuSteadyWarmup < WgpuSteadyWarmupFrames)
            {
                _wgpuSteadyWarmup++;
                return false;
            }

            if (_wgpuSteadyFrameCount >= _wgpuSteadyFrameMs.Length)
                Array.Resize(ref _wgpuSteadyFrameMs, _wgpuSteadyFrameMs.Length * 2);

            _wgpuSteadyFrameMs[_wgpuSteadyFrameCount++] = frameMs;
            _wgpuSteadySubmitCount += submitsDelta;
            return true;
        }

        private static double GetPercentile(float[] sorted, double percentile)
        {
            if (sorted.Length == 0)
                return 0;

            var rank = (int) Math.Ceiling(percentile * sorted.Length) - 1;
            rank = Math.Clamp(rank, 0, sorted.Length - 1);
            return sorted[rank];
        }

        private void LogWgpuBenchSummary(string context)
        {
            var backend = _wgpuBackend;
            var sawmill = _clydeSawmill;
            if (backend == null || sawmill == null)
                return;

            var frameCount = _wgpuSteadyFrameCount;
            if (frameCount == 0)
            {
                sawmill.Info(
                    "WebGPU bench summary ({Context}): steadyFrames=0, frames={Frames}, warmupFrames={Warmup}/{WarmupTotal}",
                    context,
                    _wgpuFrameCounter,
                    _wgpuSteadyWarmup,
                    WgpuSteadyWarmupFrames);
                LogWgpuPhaseSummary(context);
                return;
            }

            var samples = new float[frameCount];
            Array.Copy(_wgpuSteadyFrameMs, samples, frameCount);
            double sum = 0;
            for (var i = 0; i < frameCount; i++)
                sum += samples[i];
            Array.Sort(samples);

            var mean = sum / frameCount;
            var fps = mean > 0 ? 1000.0 / mean : 0;
            var submitsPerFrame = _wgpuSteadySubmitCount / (double) frameCount;

            sawmill.Info(
                "WebGPU bench summary ({Context}): steadyFrames={Frames}, fps={Fps:F2}, frameMs_mean={Mean:F3}, frameMs_p50={P50:F3}, frameMs_p95={P95:F3}, frameMs_p99={P99:F3}, frameMs_min={Min:F3}, frameMs_max={Max:F3}, submitsPerFrame={SubmitsPerFrame:F2}, totalSubmits={TotalSubmits}, presentMode={PresentMode}, vsync={Vsync}, validationScopes={ValidationScopes}, validationErrorCount={ValidationErrors}, glContextCreated={GlContext}, glBindingsLoaded={GlBindings}, totalLights={Lights}, shadowLights={ShadowLights}, occluders={Occluders}, entities={Entities}, drawCalls={DrawCalls}, batches={Batches}, uniformDedupSkipped={UniformDedupSkipped}, uniformDedupBytesSaved={UniformDedupBytesSaved}, uniformEmits={UniformEmits}",
                context,
                frameCount,
                fps,
                mean,
                GetPercentile(samples, 0.50),
                GetPercentile(samples, 0.95),
                GetPercentile(samples, 0.99),
                samples[0],
                samples[frameCount - 1],
                submitsPerFrame,
                _wgpuSteadySubmitCount,
                backend.ActivePresentMode,
                _vSync,
                backend.ValidationScopesEnabled,
                backend.ValidationErrorCount,
                _glContext != null,
                _glBindingsContext != null,
                _debugStats.TotalLights,
                _debugStats.ShadowLights,
                _debugStats.Occluders,
                _debugStats.Entities,
                _debugStats.LastClydeDrawCalls,
                _debugStats.LastBatches,
                Interlocked.Read(ref _wgpuUniformDedupSkipped),
                Interlocked.Read(ref _wgpuUniformDedupBytesSaved),
                Interlocked.Read(ref _wgpuUniformEmitCount));
            LogWgpuPhaseSummary(context);
        }

        private void LogWgpuDiagnostics(string context)
        {
            var backend = _wgpuBackend;
            if (backend == null || _clydeSawmill == null)
                return;

            var fallbacks = _wgpuShaderFallbacks.Count == 0
                ? "none"
                : string.Join(", ", _wgpuShaderFallbacks);

            _clydeSawmill.Info(
                "WebGPU diagnostics ({Context}): frames={Frames}, validationErrorCount={Errors}, pipelineCacheHits={Hits}, pipelineCacheMisses={Misses}, pipelineCacheCount={CacheCount}, glContextCreated={GlContext}, glBindingsLoaded={GlBindings}, shaderFailures={ShaderFailures}, fallbacks={FallbackCount} [{Fallbacks}]",
                context,
                _wgpuFrameCounter,
                backend.ValidationErrorCount,
                backend.PipelineCacheHits,
                backend.PipelineCacheMisses,
                backend.PipelineCacheCount,
                _glContext != null,
                _glBindingsContext != null,
                _wgpuShaderCompileFailures,
                _wgpuShaderFallbacks.Count,
                fallbacks);

            _clydeSawmill.Info(
                "WebGPU render stats ({Context}): totalLights={TotalLights}, shadowLights={ShadowLights}, occluders={Occluders}, entities={Entities}, drawCalls={DrawCalls}, batches={Batches}, largestBatchVertices={LargestBatchVertices}, largestBatchIndices={LargestBatchIndices}, drawnChunks={DrawnChunks}",
                context,
                _debugStats.TotalLights,
                _debugStats.ShadowLights,
                _debugStats.Occluders,
                _debugStats.Entities,
                _debugStats.LastClydeDrawCalls,
                _debugStats.LastBatches,
                _debugStats.LargestBatchVertices,
                _debugStats.LargestBatchIndices,
                _wgpuLastDrawnChunks);

            _clydeSawmill.Info(
                "WebGPU device: name={Name}, adapter={Adapter}, maxTexture2D={MaxTexture}, surfaceFormat={SurfaceFormat}",
                backend.Name,
                backend.AdapterDescription,
                _wgpuMaxTextureSize,
                backend is WgpuBackend concreteWgpu ? concreteWgpu.SurfaceFormat : 0u);

            var errors = backend.ValidationErrors;
            for (var i = 0; i < errors.Count; i++)
                _clydeSawmill.Error("WebGPU validation error [{Index}]: {Error}", i, errors[i]);
        }
    }
}
