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
        private uint _wgpuWallMaskShaderId;
        private uint _wgpuSeparableBlurShaderId;
        private uint _wgpuVolumetricShaftsShaderId;
        private uint _wgpuSceneEnhanceShaderId;
        private uint _wgpuAutoExposureShaderId;

        private RenderTexture? _wgpuFallbackOneRt;
        private uint _wgpuFallbackOneTex;
        private bool _wgpuFallbackOneCleared;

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
                3,
                WgpuPostShaders.HdrCompositeUniformSizeBytes);
            _wgpuSharpBilinearShaderId = backend.RegisterShader(
                WgpuPostShaders.SharpBilinearVert,
                WgpuPostShaders.SharpBilinearFrag,
                1,
                WgpuPostShaders.SharpBilinearUniformSizeBytes);
            _wgpuWallMaskShaderId = backend.RegisterShader(
                WgpuPostShaders.WallMaskVert,
                WgpuPostShaders.WallMaskFrag,
                0,
                0);
            _wgpuSeparableBlurShaderId = backend.RegisterShader(
                WgpuPostShaders.SeparableBlurVert,
                WgpuPostShaders.SeparableBlurFrag,
                1,
                WgpuPostShaders.SeparableBlurUniformSizeBytes);
            _wgpuVolumetricShaftsShaderId = backend.RegisterShader(
                WgpuPostShaders.VolumetricShaftsVert,
                WgpuPostShaders.VolumetricShaftsFrag,
                2,
                WgpuPostShaders.VolumetricShaftsUniformSizeBytes);
            _wgpuSceneEnhanceShaderId = backend.RegisterShader(
                WgpuPostShaders.SceneEnhanceVert,
                WgpuPostShaders.SceneEnhanceFrag,
                5,
                WgpuPostShaders.SceneEnhanceUniformSizeBytes);
            _wgpuAutoExposureShaderId = backend.RegisterShader(
                WgpuPostShaders.AutoExposureVert,
                WgpuPostShaders.AutoExposureFrag,
                2,
                WgpuPostShaders.AutoExposureUniformSizeBytes);

            _wgpuFallbackOneTex = 0;
            _wgpuFallbackOneCleared = false;
            EnsureWgpuFallbackOneTexture();

            _clydeSawmill.Info(
                "WebGPU post-process shaders registered: prefilter={Prefilter}, downsample={Downsample}, upsample={Upsample}, composite={Composite}, sharpBilinear={Sharp}, wallMask={WallMask}, separableBlur={Blur}, volumetricShafts={Vol}, sceneEnhance={Enhance}, autoExposure={AutoExposure}",
                _wgpuBloomPrefilterShaderId,
                _wgpuBloomDownsampleShaderId,
                _wgpuBloomUpsampleShaderId,
                _wgpuHdrCompositeShaderId,
                _wgpuSharpBilinearShaderId,
                _wgpuWallMaskShaderId,
                _wgpuSeparableBlurShaderId,
                _wgpuVolumetricShaftsShaderId,
                _wgpuSceneEnhanceShaderId,
                _wgpuAutoExposureShaderId);
        }

        private uint EnsureWgpuFallbackOneTexture()
        {
            if (_wgpuFallbackOneTex != 0)
                return _wgpuFallbackOneTex;

            if (_wgpuBackend == null)
                return 0;

            if (_wgpuFallbackOneRt == null)
            {
                _wgpuFallbackOneRt = CreateRenderTarget(
                    new Vector2i(1, 1),
                    new RenderTargetFormatParameters(RenderTargetColorFormat.Rgba16F),
                    new TextureSampleParameters { Filter = true },
                    "wgpu-fallback-one");
            }

            var loaded = RtToLoaded(_wgpuFallbackOneRt);
            _wgpuFallbackOneTex = loaded.WgpuRtId;
            _wgpuFallbackOneCleared = false;
            return _wgpuFallbackOneTex;
        }

        private void DisposeWgpuPostProcessGlobalResources()
        {
            if (_wgpuFallbackOneRt != null)
            {
                _wgpuFallbackOneRt.Dispose();
                _wgpuFallbackOneRt = null;
            }

            _wgpuFallbackOneTex = 0;
            _wgpuFallbackOneCleared = false;
        }

        private bool WgpuShouldUseHdr(Viewport viewport)
        {
            return _useWebGpu &&
                   _wgpuBackend != null &&
                   (_wgpuHdrLighting || _wgpuBloom || _wgpuContactAo || _wgpuVolumetrics ||
                    _wgpuRelief || _wgpuAutoExposure || _wgpuHeatShimmer ||
                    _wgpuColorGrade != 0 || _wgpuVignette > 0.001f) &&
                   viewport.Size.X >= WgpuPostProcessMinViewportSize &&
                   viewport.Size.Y >= WgpuPostProcessMinViewportSize;
        }

        private RenderTexture GetActiveViewportSceneRt(Viewport viewport)
        {
            if (viewport.WgpuHdrActive && viewport.WgpuHdrRenderTarget != null)
                return viewport.WgpuHdrRenderTarget;
            return viewport.RenderTarget;
        }

        private RenderTexture EnsureWgpuAuxRenderTarget(
            RenderTexture? existing,
            Vector2i size,
            RenderTargetColorFormat format,
            string name)
        {
            if (existing != null)
                return existing;

            return CreateRenderTarget(
                size,
                new RenderTargetFormatParameters(format),
                new TextureSampleParameters { Filter = true },
                name);
        }

        private static void DisposeWgpuAuxRenderTarget(ref RenderTexture? rt)
        {
            if (rt == null)
                return;
            rt.Dispose();
            rt = null;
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

            var size = viewport.Size;
            var halfSize = new Vector2i(Math.Max(1, size.X / 2), Math.Max(1, size.Y / 2));
            var quarterSize = new Vector2i(Math.Max(1, size.X / 4), Math.Max(1, size.Y / 4));
            var needsMask = _wgpuContactAo || _wgpuVolumetrics || _wgpuRelief;

            if (needsMask)
            {
                viewport.WgpuWallMaskRt = EnsureWgpuAuxRenderTarget(
                    viewport.WgpuWallMaskRt,
                    halfSize,
                    RenderTargetColorFormat.Rgba8,
                    $"{viewport.Name}-WgpuWallMask");
                viewport.WgpuEnhancedHdrRt = EnsureWgpuAuxRenderTarget(
                    viewport.WgpuEnhancedHdrRt,
                    size,
                    RenderTargetColorFormat.Rgba16F,
                    $"{viewport.Name}-WgpuEnhancedHdr");
            }
            else
            {
                DisposeWgpuAuxRenderTarget(ref viewport.WgpuWallMaskRt);
                DisposeWgpuAuxRenderTarget(ref viewport.WgpuEnhancedHdrRt);
            }

            if (_wgpuContactAo)
            {
                viewport.WgpuAoTempRt = EnsureWgpuAuxRenderTarget(
                    viewport.WgpuAoTempRt,
                    halfSize,
                    RenderTargetColorFormat.Rgba8,
                    $"{viewport.Name}-WgpuAoTemp");
                viewport.WgpuWallAoRt = EnsureWgpuAuxRenderTarget(
                    viewport.WgpuWallAoRt,
                    halfSize,
                    RenderTargetColorFormat.Rgba8,
                    $"{viewport.Name}-WgpuWallAo");
            }
            else
            {
                DisposeWgpuAuxRenderTarget(ref viewport.WgpuAoTempRt);
                DisposeWgpuAuxRenderTarget(ref viewport.WgpuWallAoRt);
            }

            if (_wgpuVolumetrics)
            {
                viewport.WgpuVolumetricRt = EnsureWgpuAuxRenderTarget(
                    viewport.WgpuVolumetricRt,
                    quarterSize,
                    RenderTargetColorFormat.Rgba16F,
                    $"{viewport.Name}-WgpuVolumetric");
            }
            else
            {
                DisposeWgpuAuxRenderTarget(ref viewport.WgpuVolumetricRt);
            }

            if (_wgpuAutoExposure)
            {
                viewport.WgpuExposureRt0 = EnsureWgpuAuxRenderTarget(
                    viewport.WgpuExposureRt0,
                    new Vector2i(1, 1),
                    RenderTargetColorFormat.Rgba16F,
                    $"{viewport.Name}-WgpuExposure0");
                viewport.WgpuExposureRt1 = EnsureWgpuAuxRenderTarget(
                    viewport.WgpuExposureRt1,
                    new Vector2i(1, 1),
                    RenderTargetColorFormat.Rgba16F,
                    $"{viewport.Name}-WgpuExposure1");
            }
            else if (viewport.WgpuExposureRt0 != null || viewport.WgpuExposureRt1 != null)
            {
                DisposeWgpuAuxRenderTarget(ref viewport.WgpuExposureRt0);
                DisposeWgpuAuxRenderTarget(ref viewport.WgpuExposureRt1);
                viewport.WgpuExposurePingPong = 0;
                viewport.WgpuExposureInitialized = false;
                viewport.WgpuLastFrameTimeSec = 0;
            }

            var needsBloomMips = _wgpuBloom || _wgpuAutoExposure || _wgpuHeatShimmer;
            if (needsBloomMips)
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
            viewport.WgpuLightingActiveThisFrame = false;
            DisposeWgpuBloomMips(viewport);
            DisposeWgpuAuxRenderTarget(ref viewport.WgpuHdrRenderTarget);
            DisposeWgpuAuxRenderTarget(ref viewport.WgpuWallMaskRt);
            DisposeWgpuAuxRenderTarget(ref viewport.WgpuAoTempRt);
            DisposeWgpuAuxRenderTarget(ref viewport.WgpuWallAoRt);
            DisposeWgpuAuxRenderTarget(ref viewport.WgpuVolumetricRt);
            DisposeWgpuAuxRenderTarget(ref viewport.WgpuEnhancedHdrRt);
            DisposeWgpuAuxRenderTarget(ref viewport.WgpuExposureRt0);
            DisposeWgpuAuxRenderTarget(ref viewport.WgpuExposureRt1);
            viewport.WgpuExposurePingPong = 0;
            viewport.WgpuExposureInitialized = false;
            viewport.WgpuLastFrameTimeSec = 0;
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

        private void OnWgpuPostProcessFeatureChanged()
        {
            if (!_useWebGpu || _wgpuBackend == null)
                return;

            UpdateAllWgpuPostProcessViewports();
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

        private void OnWgpuContactAoChanged(bool value)
        {
            _wgpuContactAo = value;
            OnWgpuPostProcessFeatureChanged();
        }

        private void OnWgpuVolumetricsChanged(bool value)
        {
            _wgpuVolumetrics = value;
            OnWgpuPostProcessFeatureChanged();
        }

        private void OnWgpuReliefChanged(bool value)
        {
            _wgpuRelief = value;
            OnWgpuPostProcessFeatureChanged();
        }

        private void OnWgpuAutoExposureChanged(bool value)
        {
            _wgpuAutoExposure = value;
            OnWgpuPostProcessFeatureChanged();
        }

        private void OnWgpuHeatShimmerChanged(bool value)
        {
            _wgpuHeatShimmer = value;
            OnWgpuPostProcessFeatureChanged();
        }

        private void OnWgpuColorGradeChanged(int value)
        {
            _wgpuColorGrade = Math.Clamp(value, 0, 3);
            OnWgpuPostProcessFeatureChanged();
        }

        private void OnWgpuVignetteChanged(float value)
        {
            _wgpuVignette = ClampWgpuCvarFloat(value, 0.0f, 1.0f, 0.12f);
            OnWgpuPostProcessFeatureChanged();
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
            int uniformSize,
            uint slot1 = uint.MaxValue,
            uint slot2 = uint.MaxValue,
            uint slot3 = uint.MaxValue,
            uint slot4 = uint.MaxValue)
        {
            _wgpuPostCmds.Add(WgpuRenderCmd.RenderTarget(targetRtId));
            _wgpuPostCmds.Add(WgpuRenderCmd.SetUserUniforms(
                shaderId,
                (uint) uniformOffset,
                (uint) uniformSize));
            if (slot1 != uint.MaxValue)
                _wgpuPostCmds.Add(WgpuRenderCmd.SetTextureSlot(shaderId, 1, slot1));
            if (slot2 != uint.MaxValue)
                _wgpuPostCmds.Add(WgpuRenderCmd.SetTextureSlot(shaderId, 2, slot2));
            if (slot3 != uint.MaxValue)
                _wgpuPostCmds.Add(WgpuRenderCmd.SetTextureSlot(shaderId, 3, slot3));
            if (slot4 != uint.MaxValue)
                _wgpuPostCmds.Add(WgpuRenderCmd.SetTextureSlot(shaderId, 4, slot4));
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

            var fallbackOneTex = _wgpuFallbackOneTex;
            if (fallbackOneTex == 0)
                fallbackOneTex = EnsureWgpuFallbackOneTexture();

            var lightLoaded = RtToLoaded(viewport.LightRenderTarget);
            var lightTexId = lightLoaded.WgpuRtId != 0 ? lightLoaded.WgpuRtId : fallbackOneTex;
            var lightWidth = Math.Max(1, lightLoaded.Size.X);
            var lightHeight = Math.Max(1, lightLoaded.Size.Y);

            _wgpuPostCmds.Clear();
            _wgpuPostUniformBlobUsed = 0;
            _wgpuPostCmds.Add(WgpuRenderCmd.ProjView(0));

            if (!_wgpuFallbackOneCleared && fallbackOneTex != 0)
            {
                _wgpuPostCmds.Add(WgpuRenderCmd.RenderTarget(fallbackOneTex));
                _wgpuPostCmds.Add(WgpuRenderCmd.Clear(true, false, 1f, 1f, 1f, 1f));
                _wgpuFallbackOneCleared = true;
            }

            var activeHdrRtId = sceneLoaded.WgpuRtId;
            var stage3AMaskActive = viewport.WgpuLightingActiveThisFrame &&
                                    (_wgpuContactAo || _wgpuVolumetrics || _wgpuRelief) &&
                                    viewport.WgpuWallMaskRt != null &&
                                    viewport.WgpuEnhancedHdrRt != null;
            if (stage3AMaskActive)
            {
                var maskLoaded = RtToLoaded(viewport.WgpuWallMaskRt!);
                if (maskLoaded.WgpuRtId != 0)
                {
                    // Contact AO: 2-pass separable Gaussian blur of the half-res wall mask.
                    if (_wgpuContactAo && _wgpuSeparableBlurShaderId != 0 &&
                        viewport.WgpuAoTempRt != null && viewport.WgpuWallAoRt != null)
                    {
                        var aoTempLoaded = RtToLoaded(viewport.WgpuAoTempRt);
                        var wallAoLoaded = RtToLoaded(viewport.WgpuWallAoRt);
                        if (aoTempLoaded.WgpuRtId != 0 && wallAoLoaded.WgpuRtId != 0)
                        {
                            var span = BeginWgpuPostUniform(
                                WgpuPostShaders.SeparableBlurUniformSizeBytes,
                                out var offset);
                            WgpuPostShaders.WriteSeparableBlurUniforms(
                                span,
                                new Vector2(1f / Math.Max(1, maskLoaded.Size.X), 0f),
                                _wgpuContactAoRadius);
                            AppendWgpuPostDraw(
                                _wgpuSeparableBlurShaderId,
                                aoTempLoaded.WgpuRtId,
                                maskLoaded.WgpuRtId,
                                WgpuBlendMode.None,
                                offset,
                                WgpuPostShaders.SeparableBlurUniformSizeBytes);

                            span = BeginWgpuPostUniform(
                                WgpuPostShaders.SeparableBlurUniformSizeBytes,
                                out offset);
                            WgpuPostShaders.WriteSeparableBlurUniforms(
                                span,
                                new Vector2(0f, 1f / Math.Max(1, maskLoaded.Size.Y)),
                                _wgpuContactAoRadius);
                            AppendWgpuPostDraw(
                                _wgpuSeparableBlurShaderId,
                                wallAoLoaded.WgpuRtId,
                                aoTempLoaded.WgpuRtId,
                                WgpuBlendMode.None,
                                offset,
                                WgpuPostShaders.SeparableBlurUniformSizeBytes);
                        }
                    }

                    // Volumetric shafts: quarter-res occluded multi-direction light scatter.
                    if (_wgpuVolumetrics && _wgpuVolumetricShaftsShaderId != 0 &&
                        viewport.WgpuVolumetricRt != null)
                    {
                        var volLoaded = RtToLoaded(viewport.WgpuVolumetricRt);
                        if (volLoaded.WgpuRtId != 0)
                        {
                            var span = BeginWgpuPostUniform(
                                WgpuPostShaders.VolumetricShaftsUniformSizeBytes,
                                out var offset);
                            WgpuPostShaders.WriteVolumetricShaftsUniforms(
                                span,
                                new Vector2(
                                    1f / Math.Max(1, volLoaded.Size.X),
                                    1f / Math.Max(1, volLoaded.Size.Y)),
                                1.0f,
                                0.62f);
                            AppendWgpuPostDraw(
                                _wgpuVolumetricShaftsShaderId,
                                volLoaded.WgpuRtId,
                                lightTexId,
                                WgpuBlendMode.None,
                                offset,
                                WgpuPostShaders.VolumetricShaftsUniformSizeBytes,
                                slot1: maskLoaded.WgpuRtId);
                        }
                    }

                    // SceneEnhance: AO + relief/specular + volumetric compositing in HDR.
                    var enhancedLoaded = RtToLoaded(viewport.WgpuEnhancedHdrRt!);
                    if (_wgpuSceneEnhanceShaderId != 0 && enhancedLoaded.WgpuRtId != 0)
                    {
                        var aoTexId = fallbackOneTex;
                        if (_wgpuContactAo && viewport.WgpuWallAoRt != null)
                        {
                            var wallAoLoaded = RtToLoaded(viewport.WgpuWallAoRt);
                            if (wallAoLoaded.WgpuRtId != 0)
                                aoTexId = wallAoLoaded.WgpuRtId;
                        }

                        var volTexId = fallbackOneTex;
                        if (_wgpuVolumetrics && viewport.WgpuVolumetricRt != null)
                        {
                            var volLoaded = RtToLoaded(viewport.WgpuVolumetricRt);
                            if (volLoaded.WgpuRtId != 0)
                                volTexId = volLoaded.WgpuRtId;
                        }

                        var span = BeginWgpuPostUniform(
                            WgpuPostShaders.SceneEnhanceUniformSizeBytes,
                            out var offset);
                        WgpuPostShaders.WriteSceneEnhanceUniforms(
                            span,
                            _wgpuContactAo ? _wgpuContactAoStrength : 0f,
                            _wgpuRelief ? _wgpuReliefStrength : 0f,
                            _wgpuRelief ? _wgpuSpecularStrength : 0f,
                            _wgpuVolumetrics ? _wgpuVolumetricsIntensity : 0f,
                            1f,
                            new Vector2(
                                1f / Math.Max(1, sceneLoaded.Size.X),
                                1f / Math.Max(1, sceneLoaded.Size.Y)),
                            new Vector2(1f / lightWidth, 1f / lightHeight));
                        AppendWgpuPostDraw(
                            _wgpuSceneEnhanceShaderId,
                            enhancedLoaded.WgpuRtId,
                            sceneLoaded.WgpuRtId,
                            WgpuBlendMode.None,
                            offset,
                            WgpuPostShaders.SceneEnhanceUniformSizeBytes,
                            slot1: lightTexId,
                            slot2: maskLoaded.WgpuRtId,
                            slot3: aoTexId,
                            slot4: volTexId);
                        activeHdrRtId = enhancedLoaded.WgpuRtId;
                    }
                }
            }

            var mips = viewport.WgpuBloomMips;
            var mipsAvailable = mips is { Length: WgpuBloomMipCount } &&
                                mips[0] != null &&
                                mips[WgpuBloomMipCount - 1] != null;
            var heatActive = _wgpuHeatShimmer && _wgpuHeatShimmerStrength > 0.001f;
            var bloomAddActive = _wgpuBloom && _wgpuBloomIntensity > 0.001f && mipsAvailable;
            var runPyramid = mipsAvailable && (_wgpuBloom || _wgpuAutoExposure || _wgpuHeatShimmer);
            var runUpsample = mipsAvailable && (bloomAddActive || _wgpuHeatShimmer);

            if (runPyramid)
            {
                var mipRtIds = _wgpuPostMipRtIds;
                var mipSizes = _wgpuPostMipSizes;
                for (var i = 0; i < WgpuBloomMipCount; i++)
                {
                    var loaded = RtToLoaded(mips![i]!);
                    mipRtIds[i] = loaded.WgpuRtId;
                    mipSizes[i] = loaded.Size;
                }

                // BloomPrefilter: 13-tap Karis-averaged downsample activeHdr -> mip0.
                {
                    var span = BeginWgpuPostUniform(WgpuPostShaders.PostUniformSizeBytes, out var offset);
                    WgpuPostShaders.WriteBloomPrefilterUniforms(
                        span,
                        new Vector2(
                            1f / Math.Max(1, sceneLoaded.Size.X),
                            1f / Math.Max(1, sceneLoaded.Size.Y)),
                        _wgpuBloomThreshold,
                        _wgpuBloomKnee);
                    AppendWgpuPostDraw(
                        _wgpuBloomPrefilterShaderId,
                        mipRtIds[0],
                        activeHdrRtId,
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
                        new Vector2(1f / Math.Max(1, size.X), 1f / Math.Max(1, size.Y)));
                    AppendWgpuPostDraw(
                        _wgpuBloomDownsampleShaderId,
                        mipRtIds[i + 1],
                        mipRtIds[i],
                        WgpuBlendMode.None,
                        offset,
                        WgpuPostShaders.PostUniformSizeBytes);
                }

                // BloomUpsample: 9-tap 3x3 tent filter mip[i+1] -> mip[i] with AddOne blend.
                if (runUpsample)
                {
                    for (var i = WgpuBloomMipCount - 2; i >= 0; i--)
                    {
                        var size = mipSizes[i + 1];
                        var span = BeginWgpuPostUniform(WgpuPostShaders.PostUniformSizeBytes, out var offset);
                        WgpuPostShaders.WriteBloomUpsampleUniforms(
                            span,
                            new Vector2(1f / Math.Max(1, size.X), 1f / Math.Max(1, size.Y)),
                            _wgpuBloomRadius);
                        AppendWgpuPostDraw(
                            _wgpuBloomUpsampleShaderId,
                            mipRtIds[i],
                            mipRtIds[i + 1],
                            WgpuBlendMode.AddOne,
                            offset,
                            WgpuPostShaders.PostUniformSizeBytes);
                    }
                }
            }

            var autoExposurePass = _wgpuAutoExposure &&
                                   mipsAvailable &&
                                   _wgpuAutoExposureShaderId != 0 &&
                                   viewport.WgpuExposureRt0 != null &&
                                   viewport.WgpuExposureRt1 != null;
            uint activeExposureTexId = fallbackOneTex;
            if (autoExposurePass)
            {
                var loaded0 = RtToLoaded(viewport.WgpuExposureRt0!);
                var loaded1 = RtToLoaded(viewport.WgpuExposureRt1!);
                if (loaded0.WgpuRtId != 0 && loaded1.WgpuRtId != 0)
                {
                    var nowSec = _gameTiming.RealTime.TotalSeconds;
                    float dt;
                    if (!viewport.WgpuExposureInitialized || viewport.WgpuLastFrameTimeSec <= 0.0)
                    {
                        dt = 1f / 60f;
                    }
                    else
                    {
                        dt = (float) Math.Clamp(nowSec - viewport.WgpuLastFrameTimeSec, 0.001, 0.25);
                    }
                    viewport.WgpuLastFrameTimeSec = nowSec;

                    var currIdx = viewport.WgpuExposurePingPong & 1;
                    var prevLoaded = currIdx == 0 ? loaded1 : loaded0;
                    var currLoaded = currIdx == 0 ? loaded0 : loaded1;

                    var span = BeginWgpuPostUniform(
                        WgpuPostShaders.AutoExposureUniformSizeBytes,
                        out var offset);
                    WgpuPostShaders.WriteAutoExposureUniforms(
                        span,
                        dt,
                        _wgpuExposureSpeed,
                        1f);
                    AppendWgpuPostDraw(
                        _wgpuAutoExposureShaderId,
                        currLoaded.WgpuRtId,
                        _wgpuPostMipRtIds[WgpuBloomMipCount - 1],
                        WgpuBlendMode.None,
                        offset,
                        WgpuPostShaders.AutoExposureUniformSizeBytes,
                        slot1: prevLoaded.WgpuRtId);
                    activeExposureTexId = currLoaded.WgpuRtId;
                    viewport.WgpuExposurePingPong ^= 1;
                    viewport.WgpuExposureInitialized = true;
                }
                else
                {
                    autoExposurePass = false;
                }
            }

            // HdrComposite: enhanced HDR (+ bloom + exposure) -> viewport.RenderTarget (Rgba8Srgb).
            {
                var bloomSampled = mipsAvailable && (bloomAddActive || heatActive);
                var timeSeconds = (float) _gameTiming.RealTime.TotalSeconds;
                var span = BeginWgpuPostUniform(
                    WgpuPostShaders.HdrCompositeUniformSizeBytes,
                    out var offset);
                WgpuPostShaders.WriteHdrCompositeUniforms(
                    span,
                    bloomAddActive ? _wgpuBloomIntensity : 0f,
                    _wgpuTonemap >= 0.5f ? 1f : 0f,
                    bloomSampled ? 1f : 0f,
                    autoExposurePass ? 1f : 0f,
                    heatActive ? _wgpuHeatShimmerStrength : 0f,
                    _wgpuColorGrade,
                    _wgpuVignette,
                    timeSeconds);
                AppendWgpuPostDraw(
                    _wgpuHdrCompositeShaderId,
                    outputLoaded.WgpuRtId,
                    activeHdrRtId,
                    WgpuBlendMode.None,
                    offset,
                    WgpuPostShaders.HdrCompositeUniformSizeBytes,
                    slot1: bloomSampled ? _wgpuPostMipRtIds[0] : fallbackOneTex,
                    slot2: activeExposureTexId);
            }

            var uniformBlob = _wgpuPostUniformBlob.AsSpan(0, _wgpuPostUniformBlobUsed);
            var timeNow = (float) _gameTiming.RealTime.TotalSeconds;
            backend.ExecuteCommands(
                WgpuPostQuadVertices,
                WgpuPostQuadIndices,
                CollectionsMarshal.AsSpan(_wgpuPostCmds),
                _wgpuPostProjView,
                uniformBlob,
                timeSeconds: timeNow,
                defaultRenderTargetId: outputLoaded.WgpuRtId);
        }
    }
}
