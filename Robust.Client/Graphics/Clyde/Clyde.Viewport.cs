using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using Robust.Client.UserInterface.CustomControls;
using Robust.Shared.Enums;
using Robust.Shared.Graphics;
using Robust.Shared.Map;
using Robust.Shared.Maths;

namespace Robust.Client.Graphics.Clyde
{
    internal sealed partial class Clyde
    {
        // Use WeakReference here instead of a separate Loaded* object since these only contain managed objects.
        private readonly Dictionary<ClydeHandle, WeakReference<Viewport>> _viewports =
            new();

        private long _nextViewportId = 1;

        private readonly ConcurrentQueue<(string? name, ViewportDisposeData data)> _viewportDisposeQueue = new();

        private Viewport CreateViewport(Vector2i size, TextureSampleParameters? sampleParameters = default, string? name = null)
        {
            var handle = AllocRid();
            var viewport = new Viewport(_nextViewportId++, handle, name, this)
            {
                Size = size,
                RenderTarget = CreateRenderTarget(size,
                    new RenderTargetFormatParameters(RenderTargetColorFormat.Rgba8Srgb, true),
                    sampleParameters: sampleParameters,
                    name: $"{name}-MainRenderTarget")
            };

            RegenLightRts(viewport);

            _viewports.Add(handle, new WeakReference<Viewport>(viewport));
            OnWgpuViewportCreated(viewport);

            return viewport;
        }

        IClydeViewport IClyde.CreateViewport(Vector2i size, TextureSampleParameters? sampleParameters, string? name)
        {
            return CreateViewport(size, sampleParameters, name);
        }

        private static Vector2 ScreenToMap(Vector2 point, Viewport vp)
        {
            if (vp.Eye == null)
            {
                return Vector2.Zero;
            }

            // (inlined version of UiProjMatrix^-1)
            point -= vp.Size / 2f;
            point *= new Vector2(1, -1) / EyeManager.PixelsPerMeter;

            // view matrix
            vp.Eye.GetViewMatrixInv(out var viewMatrixInv, vp.RenderScale);
            point = Vector2.Transform(point, viewMatrixInv);

            return point;
        }

        private void FlushViewportDispose()
        {
            while (_viewportDisposeQueue.TryDequeue(out var data))
            {
                DisposeViewport(data.data, data.name, wasLeaked: true);
            }
        }

        private void DisposeViewport(ViewportDisposeData disposeData, string? name = null, bool wasLeaked = false)
        {
            if (wasLeaked)
                _clydeSawmill.Warning($"Viewport {disposeData.Id} ({name ?? "null"}) got leaked");

            _viewports.Remove(disposeData.Handle);
            if (disposeData.ClearEvent is not { } clearEvent)
                return;

            try
            {
                clearEvent(disposeData.ClearEventData);
            }
            catch (Exception ex)
            {
                _clydeSawmill.Error($"Caught exception while disposing viewport: {ex}");
            }
        }

#if TOOLS
        public void ViewportsClearAllCached()
        {
            foreach (var vpRef in _viewports.Values)
            {
                if (!vpRef.TryGetTarget(out var vp))
                    continue;

                vp.FireClear();
            }
        }
#endif // TOOLS

        private sealed class Viewport : IClydeViewport
        {
            private readonly ClydeHandle _handle;
            private readonly Clyde _clyde;

            // Primary render target.
            public RenderTexture RenderTarget = default!;

            // Various render targets used in the light rendering process.

            // Lighting is drawn into this. This then gets sampled later while rendering world-space stuff.
            public RenderTexture LightRenderTarget = default!;

            public RenderTexture LightBlurTarget = default!;

            // Unused, to be removed.
            public RenderTexture WallMaskRenderTarget = default!;

            // Two render targets used to apply gaussian blur to the _lightRenderTarget so it bleeds "into" walls.
            // We need two of them because efficient blur works in two stages and also we're doing multiple iterations.
            public RenderTexture WallBleedIntermediateRenderTarget1 = default!;
            public RenderTexture WallBleedIntermediateRenderTarget2 = default!;

            // WebGPU Stage 2 HDR scene target + multi-mip bloom pyramid (lazy, per-viewport).
            public RenderTexture? WgpuHdrRenderTarget;
            public RenderTexture?[]? WgpuBloomMips;
            public Vector2i WgpuHdrSize;
            public Vector2i WgpuHdrSourceViewportSize;
            public bool WgpuHdrActive;

            // WebGPU Stage 3A auxiliary targets (lazy, per-viewport).
            public RenderTexture? WgpuWallMaskRt;
            public RenderTexture? WgpuAoTempRt;
            public RenderTexture? WgpuWallAoRt;
            public RenderTexture? WgpuVolumetricRt;
            public RenderTexture? WgpuEnhancedHdrRt;
            public RenderTexture? WgpuExposureRt0;
            public RenderTexture? WgpuExposureRt1;
            public int WgpuExposurePingPong;
            public bool WgpuExposureInitialized;
            public bool WgpuLightingActiveThisFrame;
            public double WgpuLastFrameTimeSec;

            // WebGPU Stage 3B GI storage textures (2D JFA SDF + 4-cascade radiance cascades).
            public uint WgpuGiEmitterTex;
            public uint WgpuJfaTex0;
            public uint WgpuJfaTex1;
            public uint WgpuSdfTex;
            public uint WgpuGiCascadeTex0;
            public uint WgpuGiCascadeTex1;
            public uint WgpuGiFinalTex;
            public Vector2i WgpuGiSize;
            public int WgpuGiQualityAllocated = -1;

            // WebGPU Stage 3C temporal GI ping-pong history + reprojection matrices.
            public uint WgpuGiHistoryTex0;
            public uint WgpuGiHistoryTex1;
            public int WgpuGiHistoryPingPong;
            public bool WgpuGiHistoryValid;
            public uint WgpuGiFrameIndex;
            public Matrix3x2 WgpuActiveWorldProj;
            public Matrix3x2 WgpuActiveWorldView;
            public MapId WgpuActiveMapId;
            public Matrix3x2 WgpuPrevWorldProj;
            public Matrix3x2 WgpuPrevWorldView;
            public MapId WgpuPrevMapId;
            public bool WgpuPrevWorldValid;

            // Static cache keys for Stage 3A/3B auxiliary renders (WallMask -> AO blur -> JFA SDF).
            // Invalidated whenever the target/texture is disposed or recreated; the keys themselves
            // also mix the target/texture ids + sizes + all contributing inputs.
            public ulong WgpuWallMaskCacheKey;
            public bool WgpuWallMaskCacheValid;
            public uint WgpuWallMaskCacheRtId;
            public bool WgpuWallMaskChangedThisFrame;
            public ulong WgpuWallAoCacheKey;
            public bool WgpuWallAoCacheValid;
            public uint WgpuWallAoCacheRtId;
            public ulong WgpuSdfCacheKey;
            public bool WgpuSdfCacheValid;
            public uint WgpuSdfCacheTexId;

            public string? Name { get; }

            public Viewport(long id, ClydeHandle handle, string? name, Clyde clyde)
            {
                Name = name;
                _handle = handle;
                _clyde = clyde;
                Id = id;
            }

            public Vector2i Size { get; set; }
            public event Action<ClearCachedViewportResourcesEvent>? ClearCachedResources;
            public Color? ClearColor { get; set; } = Color.Black;
            public bool ClearWhenMissingEye { get; set; }
            public Vector2 RenderScale { get; set; } = Vector2.One;
            public bool AutomaticRender { get; set; }
            public long Id { get; }

            void IClydeViewport.Render()
            {
                _clyde.RenderViewport(this);
            }

            public MapCoordinates LocalToWorld(Vector2 point)
            {
                if (Eye == null)
                    return default;

                var newPoint = point;

                // (inlined version of UiProjMatrix^-1)
                newPoint -= Size / 2f;
                newPoint *= new Vector2(1, -1) / EyeManager.PixelsPerMeter;

                // view matrix
                Eye.GetViewMatrixInv(out var viewMatrixInv, RenderScale);
                newPoint = Vector2.Transform(newPoint, viewMatrixInv);

                return new MapCoordinates(newPoint, Eye.Position.MapId);
            }

            public Vector2 WorldToLocal(Vector2 point)
            {
                if (Eye == null)
                    return default;

                var eye = Eye;
                var newPoint = point;

                eye.GetViewMatrix(out var viewMatrix, RenderScale);
                newPoint = Vector2.Transform(newPoint, viewMatrix);

                // (inlined version of UiProjMatrix)
                newPoint *= new Vector2(1, -1) * EyeManager.PixelsPerMeter;
                newPoint += Size / 2f;

                return newPoint;
            }

            public Matrix3x2 GetWorldToLocalMatrix()
            {
                if (Eye == null)
                    return Matrix3x2.Identity;

                Eye.GetViewMatrix(out var viewMatrix, RenderScale * new Vector2(EyeManager.PixelsPerMeter, -EyeManager.PixelsPerMeter));
                viewMatrix.M31 += Size.X / 2f;
                viewMatrix.M32 += Size.Y / 2f;
                return viewMatrix;
            }

            public void RenderScreenOverlaysBelow(
                IRenderHandle handle,
                IViewportControl control,
                in UIBox2i viewportBounds)
            {
                _clyde.RenderOverlaysDirect(this, control, handle, OverlaySpace.ScreenSpaceBelowWorld, viewportBounds);
            }

            public void RenderScreenOverlaysAbove(
                IRenderHandle handle,
                IViewportControl control,
                in UIBox2i viewportBounds)
            {
                _clyde.RenderOverlaysDirect(this, control, handle, OverlaySpace.ScreenSpace, viewportBounds);
            }

            ~Viewport()
            {
                _clyde._viewportDisposeQueue.Enqueue((Name, DisposeData(referenceSelf: false)));
            }

            public void Dispose()
            {
                GC.SuppressFinalize(this);

                _clyde.DisposeWgpuPostProcessResources(this);
                RenderTarget.Dispose();
                LightRenderTarget.Dispose();
                LightBlurTarget.Dispose();
                WallMaskRenderTarget.Dispose();
                WallBleedIntermediateRenderTarget1.Dispose();
                WallBleedIntermediateRenderTarget2.Dispose();

                _clyde.DisposeViewport(DisposeData(referenceSelf: false), Name);
            }

            private ViewportDisposeData DisposeData(bool referenceSelf)
            {
                return new ViewportDisposeData
                {
                    Handle = _handle,
                    Id = Id,
                    ClearEvent = ClearCachedResources,
                    ClearEventData = MakeClearEvent(referenceSelf)
                };
            }

            private ClearCachedViewportResourcesEvent MakeClearEvent(bool referenceSelf)
            {
                return new ClearCachedViewportResourcesEvent(Id, referenceSelf ? this : null);
            }

            public void FireClear()
            {
                ClearCachedResources?.Invoke(MakeClearEvent(referenceSelf: true));
            }

            IRenderTexture IClydeViewport.RenderTarget => _clyde.GetActiveViewportSceneRt(this);
            IRenderTexture IClydeViewport.LightRenderTarget => LightRenderTarget;
            IRenderTexture IClydeViewport.FovRenderTarget => _clyde._fovRenderTarget;
            public IEye? Eye { get; set; }
        }

        private sealed class ViewportDisposeData
        {
            public ClydeHandle Handle;
            public long Id;
            public Action<ClearCachedViewportResourcesEvent>? ClearEvent;
            public ClearCachedViewportResourcesEvent ClearEventData;
        }
    }
}
