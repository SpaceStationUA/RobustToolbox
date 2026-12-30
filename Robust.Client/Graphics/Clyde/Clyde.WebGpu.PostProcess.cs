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

        // Stage 3B compute pipelines (0 = compute unavailable, e.g. WebBridge stub).
        private uint _wgpuGiPrepShaderId;
        private uint _wgpuJfaSeedShaderId;
        private uint _wgpuJfaStepShaderId;
        private uint _wgpuJfaToSdfShaderId;
        private uint _wgpuRadianceCascadeShaderId;
        private uint _wgpuGiTemporalShaderId;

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
                6,
                WgpuPostShaders.SceneEnhanceUniformSizeBytes);
            _wgpuAutoExposureShaderId = backend.RegisterShader(
                WgpuPostShaders.AutoExposureVert,
                WgpuPostShaders.AutoExposureFrag,
                2,
                WgpuPostShaders.AutoExposureUniformSizeBytes);

            // Stage 3B compute pipelines: 2D JFA SDF + 4-cascade Radiance Cascades GI.
            _wgpuGiPrepShaderId = backend.RegisterComputeShader(
                WgpuGiShaders.GiPrepCompute,
                2,
                1,
                WgpuGiShaders.GiPrepUniformSizeBytes);
            _wgpuJfaSeedShaderId = backend.RegisterComputeShader(
                WgpuGiShaders.JfaSeedCompute,
                1,
                1,
                WgpuGiShaders.JfaSeedUniformSizeBytes);
            _wgpuJfaStepShaderId = backend.RegisterComputeShader(
                WgpuGiShaders.JfaStepCompute,
                1,
                1,
                WgpuGiShaders.JfaStepUniformSizeBytes);
            _wgpuJfaToSdfShaderId = backend.RegisterComputeShader(
                WgpuGiShaders.JfaToSdfCompute,
                1,
                1,
                WgpuGiShaders.JfaToSdfUniformSizeBytes);
            _wgpuRadianceCascadeShaderId = backend.RegisterComputeShader(
                WgpuGiShaders.RadianceCascadeCompute,
                3,
                2,
                WgpuGiShaders.RadianceCascadeUniformSizeBytes);
            _wgpuGiTemporalShaderId = backend.RegisterComputeShader(
                WgpuGiShaders.GiTemporalCompute,
                3,
                1,
                WgpuGiShaders.GiTemporalUniformSizeBytes);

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
            _clydeSawmill.Info(
                "WebGPU Stage 3B GI compute shaders registered: prep={Prep}, jfaSeed={Seed}, jfaStep={Step}, jfaToSdf={Sdf}, radianceCascade={Cascade}, temporal={Temporal}",
                _wgpuGiPrepShaderId,
                _wgpuJfaSeedShaderId,
                _wgpuJfaStepShaderId,
                _wgpuJfaToSdfShaderId,
                _wgpuRadianceCascadeShaderId,
                _wgpuGiTemporalShaderId);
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
            foreach (var weak in _viewports.Values)
            {
                if (weak.TryGetTarget(out var viewport))
                    DisposeWgpuGiResources(viewport);
            }

            if (_wgpuFallbackOneRt != null)
            {
                _wgpuFallbackOneRt.Dispose();
                _wgpuFallbackOneRt = null;
            }

            _wgpuFallbackOneTex = 0;
            _wgpuFallbackOneCleared = false;

            _wgpuGiPrepShaderId = 0;
            _wgpuJfaSeedShaderId = 0;
            _wgpuJfaStepShaderId = 0;
            _wgpuJfaToSdfShaderId = 0;
            _wgpuRadianceCascadeShaderId = 0;
            _wgpuGiTemporalShaderId = 0;
        }

        private bool WgpuShouldUseHdr(Viewport viewport)
        {
            return _useWebGpu &&
                   _wgpuBackend != null &&
                   (_wgpuHdrLighting || _wgpuBloom || _wgpuContactAo || _wgpuVolumetrics ||
                    _wgpuRelief || _wgpuAutoExposure || _wgpuHeatShimmer ||
                    _wgpuColorGrade != 0 || _wgpuVignette > 0.001f || _wgpuGi ||
                    _wgpuRenderScale < 0.999f || _wgpuCasSharpness > 0.001f ||
                    _wgpuRimLight || _wgpuDither) &&
                   viewport.Size.X >= WgpuPostProcessMinViewportSize &&
                   viewport.Size.Y >= WgpuPostProcessMinViewportSize;
        }

        internal static Vector2i ComputeWgpuScaledSize(Vector2i viewportSize, float renderScale)
        {
            if (!float.IsFinite(renderScale) || renderScale >= 0.999f)
                return viewportSize;

            var scale = Math.Clamp(renderScale, 0.50f, 1.00f);
            if (viewportSize.X < 128 || viewportSize.Y < 128)
                return viewportSize;

            var maxEvenX = viewportSize.X & ~1;
            var maxEvenY = viewportSize.Y & ~1;
            var evenX = (int) Math.Round(viewportSize.X * (double) scale * 0.5, MidpointRounding.AwayFromZero) * 2;
            var evenY = (int) Math.Round(viewportSize.Y * (double) scale * 0.5, MidpointRounding.AwayFromZero) * 2;
            evenX = Math.Clamp(evenX, 128, maxEvenX);
            evenY = Math.Clamp(evenY, 128, maxEvenY);
            return new Vector2i(evenX, evenY);
        }

        internal static Vector2 GetWgpuEffectiveRenderScale(
            Vector2i viewportSize,
            Vector2 viewportRenderScale,
            Vector2i targetSize)
        {
            if (targetSize == viewportSize || viewportSize.X <= 0 || viewportSize.Y <= 0)
                return viewportRenderScale;
            return new Vector2(
                viewportRenderScale.X * targetSize.X / viewportSize.X,
                viewportRenderScale.Y * targetSize.Y / viewportSize.Y);
        }

        private static Vector2 GetWgpuEffectiveRenderScale(Viewport viewport, Vector2i targetSize)
        {
            return GetWgpuEffectiveRenderScale(viewport.Size, viewport.RenderScale, targetSize);
        }

        internal static Matrix3x2 GetWgpuWorldToSceneLocalMatrix(
            IEye? eye,
            Vector2i viewportSize,
            Vector2 viewportRenderScale,
            Vector2i sceneTargetSize)
        {
            if (eye == null)
                return Matrix3x2.Identity;

            var effectiveRenderScale = GetWgpuEffectiveRenderScale(viewportSize, viewportRenderScale, sceneTargetSize);
            eye.GetViewMatrix(
                out var viewMatrix,
                effectiveRenderScale * new Vector2(EyeManager.PixelsPerMeter, -EyeManager.PixelsPerMeter));
            viewMatrix.M31 += sceneTargetSize.X / 2f;
            viewMatrix.M32 += sceneTargetSize.Y / 2f;
            return viewMatrix;
        }

        internal static bool ComputeWgpuGiReprojMatrix(
            in Matrix3x2 prevProj,
            in Matrix3x2 prevView,
            in Matrix3x2 currProj,
            in Matrix3x2 currView,
            out Matrix3x2 reprojection)
        {
            reprojection = Matrix3x2.Identity;
            var prevClip = prevView * prevProj;
            var currClip = currView * currProj;
            if (!IsFinite(prevClip) || !IsFinite(currClip))
                return false;
            if (!Matrix3x2.Invert(currClip, out var invCurr) || !IsFinite(invCurr))
                return false;

            // Clyde's clip Y maps directly into scene-UV Y: UV = p * (0.5,0.5) + (0.5,0.5)
            // (the Naga-compiled SWSL world vertex shaders negate gl_Position.y, which is
            // already accounted for by CalcWorldMatrices' clip space).
            var clipFromUv = new Matrix3x2(2f, 0f, 0f, 2f, -1f, -1f);
            var uvFromClip = new Matrix3x2(0.5f, 0f, 0f, 0.5f, 0.5f, 0.5f);
            var m = clipFromUv * invCurr * prevClip * uvFromClip;
            if (!IsFinite(m))
                return false;

            var det = m.M11 * m.M22 - m.M12 * m.M21;
            if (!(det > 0f))
                return false;
            var scale = MathF.Sqrt(det);
            if (!float.IsFinite(scale) || scale < 0.8f || scale > 1.25f)
                return false;
            if (new Vector2(m.M31, m.M32).Length() > 0.35f)
                return false;

            reprojection = m;
            return true;
        }

        private static bool IsFinite(in Matrix3x2 m)
        {
            return float.IsFinite(m.M11) && float.IsFinite(m.M12) &&
                   float.IsFinite(m.M21) && float.IsFinite(m.M22) &&
                   float.IsFinite(m.M31) && float.IsFinite(m.M32);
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

        private bool WgpuGiComputeAvailable =>
            _wgpuGi &&
            _wgpuBackend != null &&
            _wgpuGiPrepShaderId != 0 &&
            _wgpuJfaSeedShaderId != 0 &&
            _wgpuJfaStepShaderId != 0 &&
            _wgpuJfaToSdfShaderId != 0 &&
            _wgpuRadianceCascadeShaderId != 0;

        private void EnsureWgpuGiResources(Viewport viewport)
        {
            var backend = _wgpuBackend;
            if (backend == null)
                return;

            var quality = Math.Clamp(_wgpuGiQuality, 0, 2);
            var divisor = quality switch
            {
                0 => 8,
                1 => 4,
                _ => 2,
            };
            var sourceSize = viewport.WgpuHdrSize;
            if (sourceSize.X <= 0 || sourceSize.Y <= 0)
                sourceSize = viewport.Size;
            var rawW = Math.Max(16, (sourceSize.X + divisor - 1) / divisor);
            var rawH = Math.Max(16, (sourceSize.Y + divisor - 1) / divisor);
            var giW = ((rawW + 15) / 16) * 16;
            var giH = ((rawH + 15) / 16) * 16;
            var size = new Vector2i(giW, giH);

            if (viewport.WgpuGiSize == size &&
                viewport.WgpuGiQualityAllocated == quality &&
                viewport.WgpuGiEmitterTex != 0 &&
                viewport.WgpuJfaTex0 != 0 &&
                viewport.WgpuJfaTex1 != 0 &&
                viewport.WgpuSdfTex != 0 &&
                viewport.WgpuGiCascadeTex0 != 0 &&
                viewport.WgpuGiCascadeTex1 != 0 &&
                viewport.WgpuGiFinalTex != 0 &&
                viewport.WgpuGiHistoryTex0 != 0 &&
                viewport.WgpuGiHistoryTex1 != 0)
            {
                return;
            }

            DisposeWgpuGiResources(viewport);

            viewport.WgpuGiEmitterTex = backend.CreateStorageTexture(giW, giH, WgpuRenderTargetFormat.Rgba16F);
            viewport.WgpuJfaTex0 = backend.CreateStorageTexture(giW, giH, WgpuRenderTargetFormat.Rgba16F);
            viewport.WgpuJfaTex1 = backend.CreateStorageTexture(giW, giH, WgpuRenderTargetFormat.Rgba16F);
            viewport.WgpuSdfTex = backend.CreateStorageTexture(giW, giH, WgpuRenderTargetFormat.Rgba16F);
            viewport.WgpuGiCascadeTex0 = backend.CreateStorageTexture(giW, giH, WgpuRenderTargetFormat.Rgba16F);
            viewport.WgpuGiCascadeTex1 = backend.CreateStorageTexture(giW, giH, WgpuRenderTargetFormat.Rgba16F);
            viewport.WgpuGiFinalTex = backend.CreateStorageTexture(
                giW,
                giH,
                WgpuRenderTargetFormat.Rgba16F,
                new WgpuSampleParams(WgpuFilter.Linear, WgpuWrapMode.ClampToEdge));
            var historySampleParams = new WgpuSampleParams(WgpuFilter.Linear, WgpuWrapMode.ClampToEdge);
            viewport.WgpuGiHistoryTex0 = backend.CreateStorageTexture(
                giW,
                giH,
                WgpuRenderTargetFormat.Rgba16F,
                historySampleParams);
            viewport.WgpuGiHistoryTex1 = backend.CreateStorageTexture(
                giW,
                giH,
                WgpuRenderTargetFormat.Rgba16F,
                historySampleParams);

            if (viewport.WgpuGiEmitterTex == 0 ||
                viewport.WgpuJfaTex0 == 0 ||
                viewport.WgpuJfaTex1 == 0 ||
                viewport.WgpuSdfTex == 0 ||
                viewport.WgpuGiCascadeTex0 == 0 ||
                viewport.WgpuGiCascadeTex1 == 0 ||
                viewport.WgpuGiFinalTex == 0 ||
                viewport.WgpuGiHistoryTex0 == 0 ||
                viewport.WgpuGiHistoryTex1 == 0)
            {
                DisposeWgpuGiResources(viewport);
                return;
            }

            viewport.WgpuGiSize = size;
            viewport.WgpuGiQualityAllocated = quality;
        }

        private void DisposeWgpuGiResources(Viewport viewport)
        {
            var backend = _wgpuBackend;
            if (viewport.WgpuGiEmitterTex != 0)
            {
                backend?.DisposeTexture(viewport.WgpuGiEmitterTex);
                viewport.WgpuGiEmitterTex = 0;
            }
            if (viewport.WgpuJfaTex0 != 0)
            {
                backend?.DisposeTexture(viewport.WgpuJfaTex0);
                viewport.WgpuJfaTex0 = 0;
            }
            if (viewport.WgpuJfaTex1 != 0)
            {
                backend?.DisposeTexture(viewport.WgpuJfaTex1);
                viewport.WgpuJfaTex1 = 0;
            }
            if (viewport.WgpuSdfTex != 0)
            {
                backend?.DisposeTexture(viewport.WgpuSdfTex);
                viewport.WgpuSdfTex = 0;
            }
            if (viewport.WgpuGiCascadeTex0 != 0)
            {
                backend?.DisposeTexture(viewport.WgpuGiCascadeTex0);
                viewport.WgpuGiCascadeTex0 = 0;
            }
            if (viewport.WgpuGiCascadeTex1 != 0)
            {
                backend?.DisposeTexture(viewport.WgpuGiCascadeTex1);
                viewport.WgpuGiCascadeTex1 = 0;
            }
            if (viewport.WgpuGiFinalTex != 0)
            {
                backend?.DisposeTexture(viewport.WgpuGiFinalTex);
                viewport.WgpuGiFinalTex = 0;
            }
            if (viewport.WgpuGiHistoryTex0 != 0)
            {
                backend?.DisposeTexture(viewport.WgpuGiHistoryTex0);
                viewport.WgpuGiHistoryTex0 = 0;
            }
            if (viewport.WgpuGiHistoryTex1 != 0)
            {
                backend?.DisposeTexture(viewport.WgpuGiHistoryTex1);
                viewport.WgpuGiHistoryTex1 = 0;
            }
            viewport.WgpuGiSize = default;
            viewport.WgpuGiQualityAllocated = -1;
            viewport.WgpuSdfCacheValid = false;
            viewport.WgpuSdfCacheTexId = 0;
            viewport.WgpuGiHistoryPingPong = 0;
            viewport.WgpuGiHistoryValid = false;
            viewport.WgpuPrevWorldValid = false;
        }

        private static int WgpuGiWorkgroups(int size, int workgroup) => (size + workgroup - 1) / workgroup;

        /// <summary>
        /// Runs GiPrep -> JfaSeed -> JfaStep (log2 steps) -> JfaToSdf -> 4 radiance cascades
        /// (3,2,1,0) directly into the active batch command encoder (0 extra QueueSubmits).
        /// </summary>
        private bool RunWgpuGiCompute(
            Viewport viewport,
            LoadedRenderTarget sceneLoaded,
            LoadedRenderTarget maskLoaded,
            out uint giTexId)
        {
            giTexId = 0;
            var backend = _wgpuBackend;
            if (backend == null || !WgpuGiComputeAvailable)
                return false;

            EnsureWgpuGiResources(viewport);
            var size = viewport.WgpuGiSize;
            if (size.X <= 0 || size.Y <= 0)
                return false;

            var emitter = viewport.WgpuGiEmitterTex;
            var jfa0 = viewport.WgpuJfaTex0;
            var jfa1 = viewport.WgpuJfaTex1;
            var sdf = viewport.WgpuSdfTex;
            var cascade0 = viewport.WgpuGiCascadeTex0;
            var cascade1 = viewport.WgpuGiCascadeTex1;
            var finalTex = viewport.WgpuGiFinalTex;
            if (emitter == 0 || jfa0 == 0 || jfa1 == 0 || sdf == 0 ||
                cascade0 == 0 || cascade1 == 0 || finalTex == 0 ||
                sceneLoaded.WgpuRtId == 0 || maskLoaded.WgpuRtId == 0)
            {
                return false;
            }

            var giW = size.X;
            var giH = size.Y;
            var wgX = (uint)WgpuGiWorkgroups(giW, WgpuGiShaders.WorkgroupSize);
            var wgY = (uint)WgpuGiWorkgroups(giH, WgpuGiShaders.WorkgroupSize);

            Span<byte> u = stackalloc byte[WgpuGiShaders.RadianceCascadeUniformSizeBytes];
            Span<uint> sampled1 = stackalloc uint[1];
            Span<uint> sampled2 = stackalloc uint[2];
            Span<uint> sampled3 = stackalloc uint[3];
            Span<uint> storage1 = stackalloc uint[1];
            Span<uint> storage2 = stackalloc uint[2];

            // 1. Downsample sceneHdr + wallMask into giEmitterTex. Always runs: scene emitters
            // (dynamic lights, fires, explosions, glowing sprites) change every frame.
            sampled2[0] = sceneLoaded.WgpuRtId;
            sampled2[1] = maskLoaded.WgpuRtId;
            storage1[0] = emitter;
            WgpuGiShaders.WriteGiPrepUniforms(u[..WgpuGiShaders.GiPrepUniformSizeBytes], giW, giH);
            backend.DispatchCompute(_wgpuGiPrepShaderId, sampled2, storage1, u[..WgpuGiShaders.GiPrepUniformSizeBytes], wgX, wgY);

            // Steps 2-4 (JFA seed + JFA steps + JfaToSdf) depend only on the static wall mask and
            // GI dimensions/quality. Skip them when the wall mask and SDF texture are unchanged.
            var wallMaskReady = viewport.WgpuWallMaskCacheValid &&
                                viewport.WgpuWallMaskCacheRtId == maskLoaded.WgpuRtId;
            var sdfKey = ComputeWgpuSdfCacheKey(
                viewport.WgpuWallMaskCacheKey,
                sdf,
                giW,
                giH,
                viewport.WgpuGiQualityAllocated);
            var sdfHit = wallMaskReady &&
                         viewport.WgpuSdfCacheValid &&
                         viewport.WgpuSdfCacheTexId == sdf &&
                         viewport.WgpuSdfCacheKey == sdfKey;
            if (sdfHit)
            {
                // WgpuSdfTex keeps its contents across frames (only written by JfaToSdf).
            }
            else
            {
                // 2. JFA seed from wallMask.
                sampled1[0] = maskLoaded.WgpuRtId;
                storage1[0] = jfa0;
                WgpuGiShaders.WriteJfaSeedUniforms(u[..WgpuGiShaders.JfaSeedUniformSizeBytes], giW, giH);
                backend.DispatchCompute(_wgpuJfaSeedShaderId, sampled1, storage1, u[..WgpuGiShaders.JfaSeedUniformSizeBytes], wgX, wgY);

                // 3. JFA steps: powers of two from maxDim/2 down to 1, ping-pong jfa0 <-> jfa1.
                uint jfaSrc = jfa0;
                uint jfaDst = jfa1;
                var maxDim = Math.Max(giW, giH);
                var step = 1;
                while (step * 2 <= maxDim)
                    step *= 2;
                while (step >= 1)
                {
                    sampled1[0] = jfaSrc;
                    storage1[0] = jfaDst;
                    WgpuGiShaders.WriteJfaStepUniforms(u[..WgpuGiShaders.JfaStepUniformSizeBytes], giW, giH, step);
                    backend.DispatchCompute(_wgpuJfaStepShaderId, sampled1, storage1, u[..WgpuGiShaders.JfaStepUniformSizeBytes], wgX, wgY);
                    (jfaSrc, jfaDst) = (jfaDst, jfaSrc);
                    step >>= 1;
                }

                // 4. Nearest wall coordinate -> Euclidean SDF (0 inside walls, texels outside).
                sampled1[0] = jfaSrc;
                storage1[0] = sdf;
                WgpuGiShaders.WriteJfaToSdfUniforms(u[..WgpuGiShaders.JfaToSdfUniformSizeBytes], giW, giH);
                backend.DispatchCompute(_wgpuJfaToSdfShaderId, sampled1, storage1, u[..WgpuGiShaders.JfaToSdfUniformSizeBytes], wgX, wgY);

                if (wallMaskReady)
                {
                    viewport.WgpuSdfCacheKey = sdfKey;
                    viewport.WgpuSdfCacheValid = true;
                    viewport.WgpuSdfCacheTexId = sdf;
                }
                else
                {
                    viewport.WgpuSdfCacheValid = false;
                }
            }

            // 5. 4-cascade 2D Radiance Cascades back-to-front (3,2,1,0).
            var anglePhase = _wgpuGiTemporal ? ((viewport.WgpuGiFrameIndex & 3) * 0.25f) : 0f;
            for (var cascade = WgpuGiShaders.CascadeCount - 1; cascade >= 0; cascade--)
            {
                sampled3[0] = sdf;
                sampled3[1] = emitter;
                uint outCascade;
                switch (cascade)
                {
                    case 3:
                        sampled3[2] = jfa0; // unused prev placeholder for the farthest cascade
                        outCascade = cascade0;
                        break;
                    case 2:
                        sampled3[2] = cascade0;
                        outCascade = cascade1;
                        break;
                    case 1:
                        sampled3[2] = cascade1;
                        outCascade = cascade0;
                        break;
                    default:
                        sampled3[2] = cascade0; // cascade 1 wrote its packed rays into cascade0
                        outCascade = cascade1;  // unused dummy; cascade 0 writes finalTex
                        break;
                }
                storage2[0] = outCascade;
                storage2[1] = finalTex;
                WgpuGiShaders.GetCascadeInterval(cascade, _wgpuGiRange, out var tMin, out var tMax);
                WgpuGiShaders.WriteRadianceCascadeUniforms(u, giW, giH, cascade, tMin, tMax, anglePhase);
                backend.DispatchCompute(
                    _wgpuRadianceCascadeShaderId,
                    sampled3,
                    storage2,
                    u,
                    wgX,
                    wgY);
            }
            viewport.WgpuGiFrameIndex++;

            giTexId = finalTex;

            // 6. Stage 3C temporal GI reprojection + 3x3 neighborhood-clamped history.
            if (_wgpuGiTemporal && _wgpuGiTemporalShaderId != 0 &&
                viewport.WgpuGiHistoryTex0 != 0 && viewport.WgpuGiHistoryTex1 != 0)
            {
                var historyValid = viewport.WgpuGiHistoryValid &&
                                    viewport.WgpuPrevWorldValid &&
                                    viewport.WgpuPrevMapId == viewport.WgpuActiveMapId;
                var reprojection = Matrix3x2.Identity;
                if (historyValid)
                {
                    historyValid = ComputeWgpuGiReprojMatrix(
                        viewport.WgpuPrevWorldProj,
                        viewport.WgpuPrevWorldView,
                        viewport.WgpuActiveWorldProj,
                        viewport.WgpuActiveWorldView,
                        out reprojection);
                }

                uint prevHistoryTex;
                uint currHistoryTex;
                if ((viewport.WgpuGiHistoryPingPong & 1) == 0)
                {
                    prevHistoryTex = viewport.WgpuGiHistoryTex0;
                    currHistoryTex = viewport.WgpuGiHistoryTex1;
                }
                else
                {
                    prevHistoryTex = viewport.WgpuGiHistoryTex1;
                    currHistoryTex = viewport.WgpuGiHistoryTex0;
                }

                Span<byte> temporalUniform = stackalloc byte[WgpuGiShaders.GiTemporalUniformSizeBytes];
                WgpuGiShaders.WriteGiTemporalUniforms(
                    temporalUniform,
                    giW,
                    giH,
                    _wgpuGiTemporalBlend,
                    historyValid,
                    reprojection);

                Span<uint> temporalSampled = stackalloc uint[3];
                temporalSampled[0] = finalTex;
                temporalSampled[1] = prevHistoryTex;
                temporalSampled[2] = sdf;
                Span<uint> temporalStorage = stackalloc uint[1];
                temporalStorage[0] = currHistoryTex;
                backend.DispatchCompute(
                    _wgpuGiTemporalShaderId,
                    temporalSampled,
                    temporalStorage,
                    temporalUniform,
                    wgX,
                    wgY);

                viewport.WgpuGiHistoryPingPong ^= 1;
                viewport.WgpuGiHistoryValid = true;
                viewport.WgpuPrevWorldProj = viewport.WgpuActiveWorldProj;
                viewport.WgpuPrevWorldView = viewport.WgpuActiveWorldView;
                viewport.WgpuPrevMapId = viewport.WgpuActiveMapId;
                viewport.WgpuPrevWorldValid = true;
                giTexId = currHistoryTex;
            }
            else
            {
                viewport.WgpuGiHistoryValid = false;
                viewport.WgpuPrevWorldValid = false;
            }

            return true;
        }

        private RenderTexture? EnsureWgpuHdrRenderTarget(Viewport viewport)
        {
            if (!WgpuShouldUseHdr(viewport))
            {
                DisposeWgpuPostProcessResources(viewport);
                return null;
            }

            var scaledSize = ComputeWgpuScaledSize(viewport.Size, _wgpuRenderScale);
            if (viewport.WgpuHdrRenderTarget != null &&
                (viewport.WgpuHdrSize != scaledSize || viewport.WgpuHdrSourceViewportSize != viewport.Size))
            {
                DisposeWgpuPostProcessResources(viewport);
            }

            if (viewport.WgpuHdrRenderTarget == null)
            {
                viewport.WgpuHdrRenderTarget = CreateRenderTarget(
                    scaledSize,
                    new RenderTargetFormatParameters(RenderTargetColorFormat.Rgba16F, hasDepthStencil: true),
                    new TextureSampleParameters { Filter = true },
                    $"{viewport.Name}-WgpuHdrScene");
                viewport.WgpuHdrSize = scaledSize;
                viewport.WgpuHdrSourceViewportSize = viewport.Size;
            }

            var size = scaledSize;
            var halfSize = new Vector2i(Math.Max(1, size.X / 2), Math.Max(1, size.Y / 2));
            var quarterSize = new Vector2i(Math.Max(1, size.X / 4), Math.Max(1, size.Y / 4));
            var needsMask = _wgpuContactAo || _wgpuVolumetrics || _wgpuRelief || _wgpuGi || _wgpuRimLight;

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
                viewport.WgpuWallMaskCacheValid = false;
                viewport.WgpuWallMaskCacheRtId = 0;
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
                viewport.WgpuWallAoCacheValid = false;
                viewport.WgpuWallAoCacheRtId = 0;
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

            var needsBloomMips = _wgpuBloom || _wgpuHeatShimmer;
            if (needsBloomMips)
                EnsureWgpuBloomMips(viewport);
            else
                DisposeWgpuBloomMips(viewport);

            if (WgpuGiComputeAvailable)
                EnsureWgpuGiResources(viewport);
            else
                DisposeWgpuGiResources(viewport);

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
            var sourceSize = viewport.WgpuHdrSize;
            if (sourceSize.X <= 0 || sourceSize.Y <= 0)
                sourceSize = viewport.Size;
            var width = sourceSize.X;
            var height = sourceSize.Y;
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
            viewport.WgpuWallMaskCacheValid = false;
            viewport.WgpuWallMaskCacheRtId = 0;
            viewport.WgpuWallAoCacheValid = false;
            viewport.WgpuWallAoCacheRtId = 0;
            viewport.WgpuSdfCacheValid = false;
            viewport.WgpuSdfCacheTexId = 0;
            DisposeWgpuGiResources(viewport);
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
            viewport.WgpuHdrSourceViewportSize = default;
            viewport.WgpuGiHistoryValid = false;
            viewport.WgpuPrevWorldValid = false;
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

        private void OnWgpuGiChanged(bool value)
        {
            _wgpuGi = value;
            if (!_useWebGpu || _wgpuBackend == null)
                return;

            UpdateAllWgpuPostProcessViewports();
        }

        private void OnWgpuGiQualityChanged(int value)
        {
            _wgpuGiQuality = Math.Clamp(value, 0, 2);
            if (!_useWebGpu || _wgpuBackend == null)
                return;

            UpdateAllWgpuPostProcessViewports();
        }

        private void OnWgpuRenderScaleChanged(float value)
        {
            _wgpuRenderScale = ClampWgpuCvarFloat(value, 0.50f, 1.00f, 1.0f);
            if (!_useWebGpu || _wgpuBackend == null)
                return;

            UpdateAllWgpuPostProcessViewports();
        }

        private void OnWgpuCasSharpnessChanged(float value)
        {
            _wgpuCasSharpness = ClampWgpuCvarFloat(value, 0.0f, 1.0f, 0.35f);
            OnWgpuPostProcessFeatureChanged();
        }

        private void OnWgpuDitherChanged(bool value)
        {
            _wgpuDither = value;
            OnWgpuPostProcessFeatureChanged();
        }

        private void OnWgpuRimLightChanged(bool value)
        {
            _wgpuRimLight = value;
            OnWgpuPostProcessFeatureChanged();
        }

        private void OnWgpuRimLightStrengthChanged(float value)
        {
            _wgpuRimLightStrength = ClampWgpuCvarFloat(value, 0.0f, 1.5f, 0.35f);
        }

        private void OnWgpuGiTemporalChanged(bool value)
        {
            _wgpuGiTemporal = value;
            if (!_useWebGpu || _wgpuBackend == null)
                return;

            foreach (var weak in _viewports.Values)
            {
                if (weak.TryGetTarget(out var viewport))
                {
                    viewport.WgpuGiHistoryValid = false;
                    viewport.WgpuPrevWorldValid = false;
                }
            }
        }

        private void OnWgpuGiTemporalBlendChanged(float value)
        {
            _wgpuGiTemporalBlend = ClampWgpuCvarFloat(value, 0.0f, 0.95f, 0.75f);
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
            uint slot4 = uint.MaxValue,
            uint slot5 = uint.MaxValue)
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
            if (slot5 != uint.MaxValue)
                _wgpuPostCmds.Add(WgpuRenderCmd.SetTextureSlot(shaderId, 5, slot5));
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
            var timeNow = (float) _gameTiming.RealTime.TotalSeconds;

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
                                    (_wgpuContactAo || _wgpuVolumetrics || _wgpuRelief || _wgpuGi || _wgpuRimLight) &&
                                    viewport.WgpuWallMaskRt != null &&
                                    viewport.WgpuEnhancedHdrRt != null;
            if (stage3AMaskActive)
            {
                var maskLoaded = RtToLoaded(viewport.WgpuWallMaskRt!);
                if (maskLoaded.WgpuRtId != 0)
                {
                    // Contact AO: 2-pass separable Gaussian blur of the half-res wall mask.
                    // Skipped entirely when the wall mask and blur parameters are unchanged
                    // (WgpuWallAoRt retains its pixels across frames).
                    if (_wgpuContactAo && _wgpuSeparableBlurShaderId != 0 &&
                        viewport.WgpuAoTempRt != null && viewport.WgpuWallAoRt != null)
                    {
                        var aoTempLoaded = RtToLoaded(viewport.WgpuAoTempRt);
                        var wallAoLoaded = RtToLoaded(viewport.WgpuWallAoRt);
                        if (aoTempLoaded.WgpuRtId != 0 && wallAoLoaded.WgpuRtId != 0)
                        {
                            var wallMaskReady = viewport.WgpuWallMaskCacheValid &&
                                                viewport.WgpuWallMaskCacheRtId == maskLoaded.WgpuRtId;
                            var aoKey = ComputeWgpuWallAoCacheKey(
                                viewport.WgpuWallMaskCacheKey,
                                wallAoLoaded.WgpuRtId,
                                wallAoLoaded.Size.X,
                                wallAoLoaded.Size.Y,
                                _wgpuContactAoRadius);
                            var aoHit = wallMaskReady &&
                                        viewport.WgpuWallAoCacheValid &&
                                        viewport.WgpuWallAoCacheRtId == wallAoLoaded.WgpuRtId &&
                                        viewport.WgpuWallAoCacheKey == aoKey;
                            if (!aoHit)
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

                                if (wallMaskReady)
                                {
                                    viewport.WgpuWallAoCacheKey = aoKey;
                                    viewport.WgpuWallAoCacheValid = true;
                                    viewport.WgpuWallAoCacheRtId = wallAoLoaded.WgpuRtId;
                                }
                                else
                                {
                                    viewport.WgpuWallAoCacheValid = false;
                                }
                            }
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

                    // Flush the AO + volumetric post commands into the active batch encoder
                    // before compute passes (still zero extra QueueSubmits).
                    if (_wgpuPostCmds.Count > 1)
                    {
                        var prefixBlob = _wgpuPostUniformBlob.AsSpan(0, _wgpuPostUniformBlobUsed);
                        backend.ExecuteCommands(
                            WgpuPostQuadVertices,
                            WgpuPostQuadIndices,
                            CollectionsMarshal.AsSpan(_wgpuPostCmds),
                            _wgpuPostProjView,
                            prefixBlob,
                            timeSeconds: timeNow,
                            defaultRenderTargetId: outputLoaded.WgpuRtId);
                    }
                    _wgpuPostCmds.Clear();
                    _wgpuPostUniformBlobUsed = 0;
                    _wgpuPostCmds.Add(WgpuRenderCmd.ProjView(0));

                    // Stage 3B: 2D JFA SDF -> 4-cascade Radiance Cascades GI compute passes,
                    // encoded directly into the single batch encoder.
                    uint giTexId = fallbackOneTex;
                    var giActive = false;
                    if (WgpuGiComputeAvailable &&
                        RunWgpuGiCompute(viewport, sceneLoaded, maskLoaded, out var temporalGiTexId))
                    {
                        giActive = true;
                        giTexId = temporalGiTexId;
                    }

                    // SceneEnhance: AO + relief/specular/rim + volumetric + GI compositing in HDR.
                    // Skip the full-screen pass entirely when none of its consumers are active;
                    // the scene HDR target is then composited directly.
                    var enhancedLoaded = RtToLoaded(viewport.WgpuEnhancedHdrRt!);
                    var enhanceActive = _wgpuContactAo || _wgpuVolumetrics || _wgpuRelief || _wgpuRimLight || giActive;
                    if (enhanceActive && _wgpuSceneEnhanceShaderId != 0 && enhancedLoaded.WgpuRtId != 0)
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
                            new Vector2(1f / lightWidth, 1f / lightHeight),
                            giActive ? _wgpuGiIntensity : 0f,
                            _wgpuRimLight ? _wgpuRimLightStrength : 0f);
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
                            slot4: volTexId,
                            slot5: giTexId);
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
            var runPyramid = mipsAvailable && (_wgpuBloom || _wgpuHeatShimmer);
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
                        activeHdrRtId,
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
                var timeSeconds = timeNow;
                var sharpUpscale = sceneLoaded.Size != outputLoaded.Size && _wgpuSharpBilinear ? 1f : 0f;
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
                    timeSeconds,
                    _wgpuCasSharpness,
                    _wgpuDither ? 1f : 0f,
                    sharpUpscale,
                    _wgpuSharpBilinearSharpness);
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
