using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Goob.WgpuBackend;
using Robust.Shared.Configuration;
using Robust.Shared.Graphics;
using Robust.Shared.Maths;
using WgpuVertex = Goob.WgpuBackend.Vertex2D;

namespace Robust.Client.Graphics.Clyde
{
    internal sealed partial class Clyde
    {
        private const int WgpuBloomMipCount = 5;
        private const int WgpuPostProcessMinViewportSize = 128;

        private uint _wgpuBloomPrefilterShaderId;
        private uint _wgpuBloomDownsampleShaderId;
        private uint _wgpuBloomUpsampleShaderId;
        private uint _wgpuHdrCompositeShaderId;
        private uint _wgpuSharpBilinearShaderId;

        private readonly HashSet<uint> _wgpuViewportRtIds = new();
        private readonly List<WgpuRenderCmd> _wgpuPostCmds = new(64);
        private float[] _wgpuPostProjView = new float[12];
        private byte[] _wgpuPostUniformBlob = new byte[512];
        private int _wgpuPostUniformBlobUsed;
        private readonly uint[] _wgpuPostMipRtIds = new uint[WgpuBloomMipCount];
        private readonly Vector2i[] _wgpuPostMipSizes = new Vector2i[WgpuBloomMipCount];

        private static readonly WgpuVertex[] WgpuPostQuadVertices =
        {
            new(-1f, 1f, 0f, 0f, 0f, 0f, 1f, 1f, 1f, 1f),
            new(1f, 1f, 1f, 0f, 0f, 0f, 1f, 1f, 1f, 1f),
            new(1f, -1f, 1f, 1f, 0f, 0f, 1f, 1f, 1f, 1f),
            new(-1f, -1f, 0f, 1f, 0f, 0f, 1f, 1f, 1f, 1f),
        };

        private static readonly uint[] WgpuPostQuadIndices = { 0u, 1u, 2u, 2u, 3u, 0u };

        private void InitWgpuPostProcess()
        {
            var backend = _wgpuBackend;
            if (backend == null)
                return;

            _wgpuPostProjView = new float[12]
            {
                1f, 0f, 0f, 1f, 0f, 0f,
                1f, 0f, 0f, 1f, 0f, 0f,
            };

            _wgpuBloomPrefilterShaderId = backend.RegisterShader(
                WgpuPostShaders.BloomPrefilterVert,
                WgpuPostShaders.BloomPrefilterFrag,
                1,
                WgpuPostShaders.PostUniformSizeBytes);
            _wgpuBloomDownsampleShaderId = backend.RegisterShader(
                WgpuPostShaders.BloomDownsampleVert,
                WgpuPostShaders.BloomDownsampleFrag,
                1,
                WgpuPostShaders.PostUniformSizeBytes);
            _wgpuBloomUpsampleShaderId = backend.RegisterShader(
                WgpuPostShaders.BloomUpsampleVert,
                WgpuPostShaders.BloomUpsampleFrag,
                1,
                WgpuPostShaders.PostUniformSizeBytes);
            _wgpuHdrCompositeShaderId = backend.RegisterShader(
                WgpuPostShaders.HdrCompositeVert,
                WgpuPostShaders.HdrCompositeFrag,
                2,
                WgpuPostShaders.PostUniformSizeBytes);
            _wgpuSharpBilinearShaderId = backend.RegisterShader(
                WgpuPostShaders.SharpBilinearVert,
                WgpuPostShaders.SharpBilinearFrag,
                1,
                WgpuPostShaders.SharpBilinearUniformSizeBytes);

            _clydeSawmill.Info(
                "WebGPU post-process shaders registered: prefilter={Prefilter}, downsample={Downsample}, upsample={Upsample}, composite={Composite}, sharpBilinear={Sharp}",
                _wgpuBloomPrefilterShaderId,
                _wgpuBloomDownsampleShaderId,
                _wgpuBloomUpsampleShaderId,
                _wgpuHdrCompositeShaderId,
                _wgpuSharpBilinearShaderId);
        }

        private bool WgpuShouldUseHdr(Viewport viewport)
        {
            return _useWebGpu &&
                   _wgpuBackend != null &&
                   (_wgpuHdrLighting || _wgpuBloom) &&
                   viewport.Size.X >= WgpuPostProcessMinViewportSize &&
                   viewport.Size.Y >= WgpuPostProcessMinViewportSize;
        }

        private RenderTexture GetActiveViewportSceneRt(Viewport viewport)
        {
            if (viewport.WgpuHdrActive && viewport.WgpuHdrRenderTarget != null)
                return viewport.WgpuHdrRenderTarget;
            return viewport.RenderTarget;
        }

        private RenderTexture? EnsureWgpuHdrRenderTarget(Viewport viewport)
        {
            if (!WgpuShouldUseHdr(viewport))
            {
                DisposeWgpuPostProcessResources(viewport);
                return null;
            }

            if (viewport.WgpuHdrRenderTarget != null && viewport.WgpuHdrSize != viewport.Size)
                DisposeWgpuPostProcessResources(viewport);

            if (viewport.WgpuHdrRenderTarget == null)
            {
                viewport.WgpuHdrRenderTarget = CreateRenderTarget(
                    viewport.Size,
                    new RenderTargetFormatParameters(RenderTargetColorFormat.Rgba16F, hasDepthStencil: true),
                    new TextureSampleParameters { Filter = true },
                    $"{viewport.Name}-WgpuHdrScene");
                viewport.WgpuHdrSize = viewport.Size;
            }

            var bloomActive = _wgpuBloom && _wgpuBloomIntensity > 0.001f;
            if (bloomActive)
                EnsureWgpuBloomMips(viewport);
            else
                DisposeWgpuBloomMips(viewport);

            return viewport.WgpuHdrRenderTarget;
        }

        private void EnsureWgpuBloomMips(Viewport viewport)
        {
            if (viewport.WgpuBloomMips is { Length: WgpuBloomMipCount } existing)
            {
                var complete = true;
                for (var i = 0; i < WgpuBloomMipCount; i++)
                {
                    if (existing[i] == null)
                    {
                        complete = false;
                        break;
                    }
                }

                if (complete)
                    return;
            }

            DisposeWgpuBloomMips(viewport);

            var mips = new RenderTexture?[WgpuBloomMipCount];
            var width = viewport.Size.X;
            var height = viewport.Size.Y;
            for (var i = 0; i < WgpuBloomMipCount; i++)
            {
                width = Math.Max(1, width / 2);
                height = Math.Max(1, height / 2);
                mips[i] = CreateRenderTarget(
                    new Vector2i(width, height),
                    new RenderTargetFormatParameters(RenderTargetColorFormat.Rgba16F),
                    new TextureSampleParameters { Filter = true },
                    $"{viewport.Name}-WgpuBloomMip{i}");
            }

            viewport.WgpuBloomMips = mips;
        }

        private void DisposeWgpuBloomMips(Viewport viewport)
        {
            var mips = viewport.WgpuBloomMips;
            if (mips == null)
                return;

            for (var i = 0; i < mips.Length; i++)
            {
                mips[i]?.Dispose();
                mips[i] = null;
            }

            viewport.WgpuBloomMips = null;
        }

        private void DisposeWgpuPostProcessResources(Viewport viewport)
        {
            viewport.WgpuHdrActive = false;
            DisposeWgpuBloomMips(viewport);
            if (viewport.WgpuHdrRenderTarget != null)
            {
                viewport.WgpuHdrRenderTarget.Dispose();
                viewport.WgpuHdrRenderTarget = null;
            }

            viewport.WgpuHdrSize = default;
        }

        private void UpdateAllWgpuPostProcessViewports()
        {
            if (!_useWebGpu || _wgpuBackend == null)
                return;

            foreach (var weak in _viewports.Values)
            {
                if (!weak.TryGetTarget(out var viewport))
                    continue;

                if (WgpuShouldUseHdr(viewport))
                    EnsureWgpuHdrRenderTarget(viewport);
                else
                    DisposeWgpuPostProcessResources(viewport);
            }
        }

        private void OnWgpuHdrLightingChanged(bool value)
        {
            _wgpuHdrLighting = value;
            if (!_useWebGpu || _wgpuBackend == null)
                return;

            RegenAllLightRts();
            UpdateAllWgpuPostProcessViewports();
        }

        private void OnWgpuBloomChanged(bool value)
        {
            _wgpuBloom = value;
            if (!_useWebGpu || _wgpuBackend == null)
                return;

            UpdateAllWgpuPostProcessViewports();
        }

        private void OnWgpuSharpBilinearChanged(bool value)
        {
            _wgpuSharpBilinear = value;
            if (!_useWebGpu || _wgpuBackend == null)
                return;

            UpdateAllWgpuSharpBilinearSampling();
        }

        private void OnWgpuViewportCreated(Viewport viewport)
        {
            if (!_useWebGpu || _wgpuBackend == null)
                return;

            if (viewport.Size.X < WgpuPostProcessMinViewportSize ||
                viewport.Size.Y < WgpuPostProcessMinViewportSize)
            {
                return;
            }

            if (!_renderTargets.TryGetValue(viewport.RenderTarget.Handle, out var loaded) ||
                loaded.WgpuRtId == 0)
            {
                return;
            }

            _wgpuViewportRtIds.Add(loaded.WgpuRtId);
            ApplyWgpuSharpBilinearSampling(viewport);
        }

        private void UpdateAllWgpuSharpBilinearSampling()
        {
            if (!_useWebGpu || _wgpuBackend == null)
                return;

            foreach (var weak in _viewports.Values)
            {
                if (!weak.TryGetTarget(out var viewport))
                    continue;

                if (viewport.Size.X < WgpuPostProcessMinViewportSize ||
                    viewport.Size.Y < WgpuPostProcessMinViewportSize)
                {
                    continue;
                }

                if (!_renderTargets.TryGetValue(viewport.RenderTarget.Handle, out var loaded) ||
                    loaded.WgpuRtId == 0)
                {
                    continue;
                }

                _wgpuViewportRtIds.Add(loaded.WgpuRtId);
                ApplyWgpuSharpBilinearSampling(viewport);
            }
        }

        private void ApplyWgpuSharpBilinearSampling(Viewport viewport)
        {
            var backend = _wgpuBackend;
            if (backend == null)
                return;

            if (!_renderTargets.TryGetValue(viewport.RenderTarget.Handle, out var loaded) ||
                loaded.WgpuRtId == 0)
            {
                return;
            }

            var original = loaded.SampleParameters.HasValue
                ? MapWgpuSampleParams(loaded.SampleParameters.Value)
                : new WgpuSampleParams(WgpuFilter.Nearest, WgpuWrapMode.ClampToEdge);

            var target = _wgpuSharpBilinear
                ? new WgpuSampleParams(WgpuFilter.Linear, original.WrapMode)
                : original;

            backend.SetTextureSampleParams(loaded.WgpuRtId, target);
        }

        private Span<byte> BeginWgpuPostUniform(int size, out int offset)
        {
            offset = _wgpuPostUniformBlobUsed;
            var aligned = (size + 15) & ~15;
            var next = offset + aligned;
            if (next > _wgpuPostUniformBlob.Length)
            {
                var newSize = _wgpuPostUniformBlob.Length == 0 ? 512 : _wgpuPostUniformBlob.Length * 2;
                while (newSize < next)
                    newSize *= 2;
                Array.Resize(ref _wgpuPostUniformBlob, newSize);
            }

            var span = _wgpuPostUniformBlob.AsSpan(offset, size);
            span.Clear();
            _wgpuPostUniformBlobUsed = next;
            return span;
        }

        private void AppendWgpuPostDraw(
            uint shaderId,
            uint targetRtId,
            uint sourceTextureId,
            WgpuBlendMode blendMode,
            int uniformOffset,
            int uniformSize)
        {
            _wgpuPostCmds.Add(WgpuRenderCmd.RenderTarget(targetRtId));
            _wgpuPostCmds.Add(WgpuRenderCmd.SetUserUniforms(
                shaderId,
                (uint) uniformOffset,
                (uint) uniformSize));
            _wgpuPostCmds.Add(WgpuRenderCmd.DrawBatch(
                sourceTextureId,
                shaderId,
                blendMode,
                WgpuDefaultStencilKey,
                WgpuPrimitiveTopology.TriangleList,
                0,
                6,
                0,
                true));
        }

        private void ExecuteWgpuHdrAndBloomPass(Viewport viewport, RenderTexture hdrScene)
        {
            var backend = _wgpuBackend;
            if (backend == null)
                return;

            var sceneLoaded = RtToLoaded(hdrScene);
            var outputLoaded = RtToLoaded(viewport.RenderTarget);
            if (sceneLoaded.WgpuRtId == 0 || outputLoaded.WgpuRtId == 0 ||
                _wgpuHdrCompositeShaderId == 0)
            {
                return;
            }

            var bloomActive = _wgpuBloom && _wgpuBloomIntensity > 0.001f &&
                              viewport.WgpuBloomMips is { Length: WgpuBloomMipCount } mips &&
                              mips[WgpuBloomMipCount - 1] != null;

            _wgpuPostCmds.Clear();
            _wgpuPostUniformBlobUsed = 0;
            _wgpuPostCmds.Add(WgpuRenderCmd.ProjView(0));

            if (bloomActive)
            {
                var mipRtIds = _wgpuPostMipRtIds;
                var mipSizes = _wgpuPostMipSizes;
                for (var i = 0; i < WgpuBloomMipCount; i++)
                {
                    var loaded = RtToLoaded(viewport.WgpuBloomMips![i]!);
                    mipRtIds[i] = loaded.WgpuRtId;
                    mipSizes[i] = loaded.Size;
                }

                // BloomPrefilter: 13-tap Karis-averaged downsample scene -> mip0.
                {
                    var span = BeginWgpuPostUniform(WgpuPostShaders.PostUniformSizeBytes, out var offset);
                    WgpuPostShaders.WriteBloomPrefilterUniforms(
                        span,
                        new Vector2(1f / sceneLoaded.Size.X, 1f / sceneLoaded.Size.Y),
                        _wgpuBloomThreshold,
                        _wgpuBloomKnee);
                    AppendWgpuPostDraw(
                        _wgpuBloomPrefilterShaderId,
                        mipRtIds[0],
                        sceneLoaded.WgpuRtId,
                        WgpuBlendMode.None,
                        offset,
                        WgpuPostShaders.PostUniformSizeBytes);
                }

                // BloomDownsample: 13-tap Jimenez downsample mip[i] -> mip[i+1].
                for (var i = 0; i < WgpuBloomMipCount - 1; i++)
                {
                    var size = mipSizes[i];
                    var span = BeginWgpuPostUniform(WgpuPostShaders.PostUniformSizeBytes, out var offset);
                    WgpuPostShaders.WriteBloomDownsampleUniforms(
                        span,
                        new Vector2(1f / size.X, 1f / size.Y));
                    AppendWgpuPostDraw(
                        _wgpuBloomDownsampleShaderId,
                        mipRtIds[i + 1],
                        mipRtIds[i],
                        WgpuBlendMode.None,
                        offset,
                        WgpuPostShaders.PostUniformSizeBytes);
                }

                // BloomUpsample: 9-tap 3x3 tent filter mip[i+1] -> mip[i] with AddOne blend.
                for (var i = WgpuBloomMipCount - 2; i >= 0; i--)
                {
                    var size = mipSizes[i + 1];
                    var span = BeginWgpuPostUniform(WgpuPostShaders.PostUniformSizeBytes, out var offset);
                    WgpuPostShaders.WriteBloomUpsampleUniforms(
                        span,
                        new Vector2(1f / size.X, 1f / size.Y),
                        _wgpuBloomRadius);
                    AppendWgpuPostDraw(
                        _wgpuBloomUpsampleShaderId,
                        mipRtIds[i],
                        mipRtIds[i + 1],
                        WgpuBlendMode.AddOne,
                        offset,
                        WgpuPostShaders.PostUniformSizeBytes);
                }

                _wgpuPostCmds.Add(WgpuRenderCmd.SetTextureSlot(
                    _wgpuHdrCompositeShaderId,
                    1,
                    mipRtIds[0]));
            }

            // HdrComposite: scene (+ optional bloom) -> viewport.RenderTarget (Rgba8Srgb).
            {
                var span = BeginWgpuPostUniform(WgpuPostShaders.PostUniformSizeBytes, out var offset);
                WgpuPostShaders.WriteHdrCompositeUniforms(
                    span,
                    bloomActive ? _wgpuBloomIntensity : 0f,
                    _wgpuTonemap >= 0.5f ? 1f : 0f,
                    bloomActive ? 1f : 0f);
                AppendWgpuPostDraw(
                    _wgpuHdrCompositeShaderId,
                    outputLoaded.WgpuRtId,
                    sceneLoaded.WgpuRtId,
                    WgpuBlendMode.None,
                    offset,
                    WgpuPostShaders.PostUniformSizeBytes);
            }

            var uniformBlob = _wgpuPostUniformBlob.AsSpan(0, _wgpuPostUniformBlobUsed);
            backend.ExecuteCommands(
                WgpuPostQuadVertices,
                WgpuPostQuadIndices,
                CollectionsMarshal.AsSpan(_wgpuPostCmds),
                _wgpuPostProjView,
                uniformBlob,
                timeSeconds: (float) _gameTiming.RealTime.TotalSeconds,
                defaultRenderTargetId: outputLoaded.WgpuRtId);
        }
    }
}
