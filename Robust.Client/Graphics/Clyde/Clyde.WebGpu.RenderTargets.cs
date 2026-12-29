using System;
using Goob.WgpuBackend;
using Robust.Shared.Graphics;
using Robust.Shared.Maths;
using SixLabors.ImageSharp.PixelFormats;

namespace Robust.Client.Graphics.Clyde
{
    internal sealed partial class Clyde
    {
        private RenderTexture CreateRenderTargetWebGpu(
            Vector2i size,
            RenderTargetFormatParameters format,
            TextureSampleParameters? sampleParameters,
            string? name)
        {
            var colorFormat = format.ColorFormat;
            if (!_hasGLSrgb && colorFormat == RenderTargetColorFormat.Rgba8Srgb)
                colorFormat = RenderTargetColorFormat.Rgba8;

            if (!_hasGLFloatFramebuffers)
            {
                switch (colorFormat)
                {
                    case RenderTargetColorFormat.R32F:
                    case RenderTargetColorFormat.RG32F:
                        _clydeSawmill.Warning(
                            "The framebuffer {0} [{1}] is trying to be floating-point when that's not supported. Forcing Rgba8.",
                            name ?? "[unnamed]",
                            size);
                        colorFormat = RenderTargetColorFormat.Rgba8;
                        break;
                    // Rgba16F / R11FG11FB10F are natively supported by the WebGPU HDR path:
                    // R11FG11FB10F is passed through to WgpuBackend so it enforces RGB-only
                    // write mask + alpha = 1.0 on top of hardware RGBA16Float; _hasGLFloatFramebuffers
                    // stays false so the RGBA8 shadow/FOV depth packing shaders remain untouched.
                }
            }

            WgpuRenderTargetFormat wgpuFormat = colorFormat switch
            {
                RenderTargetColorFormat.Rgba8 => WgpuRenderTargetFormat.Rgba8,
                RenderTargetColorFormat.Rgba8Srgb => WgpuRenderTargetFormat.Rgba8Srgb,
                RenderTargetColorFormat.Rgba16F => WgpuRenderTargetFormat.Rgba16F,
                RenderTargetColorFormat.R11FG11FB10F => WgpuRenderTargetFormat.R11FG11FB10F,
                RenderTargetColorFormat.R32F => WgpuRenderTargetFormat.R32F,
                RenderTargetColorFormat.RG32F => WgpuRenderTargetFormat.RG32F,
                RenderTargetColorFormat.R8 => WgpuRenderTargetFormat.R8,
                _ => throw new ArgumentOutOfRangeException(nameof(format.ColorFormat), format.ColorFormat, null)
            };

            var backend = _wgpuBackend!;
            var wgpuRtId = backend.CreateRenderTarget(size.X, size.Y, wgpuFormat, format.HasDepthStencil);
            if (sampleParameters.HasValue)
                backend.SetTextureSampleParams(wgpuRtId, MapWgpuSampleParams(sampleParameters.Value));

            var pressure = (long) size.X * size.Y * (format.HasDepthStencil ? 8 : 4);
            var isSrgb = colorFormat == RenderTargetColorFormat.Rgba8Srgb;

            // The render target color attachment is exposed as a ClydeTexture with the same backend
            // handle, so it can be sampled directly (RenderTarget textures share the handle space).
            var textureObject = GenTextureWebGpu(
                wgpuRtId,
                size,
                isSrgb,
                name == null ? null : $"{name}-color",
                TexturePixelType.RenderTarget,
                pressure);

            var handle = AllocRid();
            var renderTarget = new RenderTexture(size, textureObject, this, handle);
            var data = new LoadedRenderTarget
            {
                IsWindow = false,
                WgpuRtId = wgpuRtId,
                Size = size,
                IsSrgb = isSrgb,
                // Keep the standard Clyde/GL FBO convention: storage row 0 is the bottom row, and
                // WebGPU texture v=0 samples storage row 0, so shader UV math stays identical.
                FlipY = false,
                FramebufferHandle = default,
                DepthStencilHandle = default,
                TextureHandle = textureObject.TextureId,
                MemoryPressure = pressure,
                ColorFormat = colorFormat,
                SampleParameters = sampleParameters,
                Instance = new WeakReference<RenderTargetBase>(renderTarget),
                Name = name,
            };

            _renderTargets.Add(handle, data);
            return renderTarget;
        }

        private ClydeTexture? CopyScreenTextureWebGpu(RenderTexture source)
        {
            var backend = _wgpuBackend;
            if (backend == null)
                return null;

            var sourceLoaded = RtToLoaded(source);
            if (sourceLoaded.WgpuRtId == 0)
                return null;

            var screenFormat = sourceLoaded.ColorFormat switch
            {
                RenderTargetColorFormat.Rgba8Srgb => WgpuTextureFormat.Rgba32Srgb,
                RenderTargetColorFormat.Rgba16F => WgpuTextureFormat.Rgba16F,
                RenderTargetColorFormat.R11FG11FB10F => WgpuTextureFormat.Rgba16F,
                _ => WgpuTextureFormat.Rgba32,
            };
            var isSrgb = screenFormat == WgpuTextureFormat.Rgba32Srgb;
            if (_wgpuScreenBufferTexture == null ||
                _wgpuScreenBufferTexture.Size != source.Size ||
                _wgpuScreenBufferTexture.IsSrgb != isSrgb ||
                _wgpuScreenBufferFormat != screenFormat)
            {
                if (_wgpuScreenBufferTexture != null)
                {
                    DeleteTexture(_wgpuScreenBufferTexture.TextureId);
                    _wgpuScreenBufferTexture = null;
                }

                var texId = backend.CreateTexture(
                    source.Size.X,
                    source.Size.Y,
                    screenFormat,
                    new WgpuSampleParams(WgpuFilter.Linear, WgpuWrapMode.ClampToEdge));
                _wgpuScreenBufferFormat = screenFormat;

                _wgpuScreenBufferTexture = GenTextureWebGpu(
                    texId,
                    source.Size,
                    isSrgb,
                    "wgpu-screen-buffer",
                    TexturePixelType.Generic,
                    (long) source.Size.X * source.Size.Y * 4);
            }

            if (!_loadedTextures.TryGetValue(_wgpuScreenBufferTexture.TextureId, out var screenLoaded) ||
                screenLoaded.WgpuTextureId == 0)
            {
                return null;
            }

            try
            {
                backend.CopyTexture(sourceLoaded.WgpuRtId, screenLoaded.WgpuTextureId);
            }
            catch (Exception e)
            {
                _clydeSawmill.Warning("WebGPU CopyScreenTexture failed: {0}", e.Message);
                return null;
            }

            return _wgpuScreenBufferTexture;
        }

        private void CopyRenderTextureToTextureWebGpu(RenderTexture source, ClydeTexture target)
        {
            var backend = _wgpuBackend;
            if (backend == null)
                return;

            if (!_renderTargets.TryGetValue(source.Handle, out var sourceLoaded) ||
                sourceLoaded.WgpuRtId == 0)
            {
                _clydeSawmill.Warning("WebGPU CopyRenderTextureToTexture: invalid source render target");
                return;
            }

            if (!_loadedTextures.TryGetValue(target.TextureId, out var destinationLoaded) ||
                destinationLoaded.WgpuTextureId == 0)
            {
                _clydeSawmill.Warning("WebGPU CopyRenderTextureToTexture: invalid destination texture");
                return;
            }

            var sourceIsSrgb = sourceLoaded.ColorFormat == RenderTargetColorFormat.Rgba8Srgb;
            var sourceIsLinear = sourceLoaded.ColorFormat == RenderTargetColorFormat.Rgba8;
            if ((!sourceIsSrgb && !sourceIsLinear) ||
                sourceIsSrgb != destinationLoaded.IsSrgb ||
                destinationLoaded.TexturePixelType is not (TexturePixelType.Generic or TexturePixelType.Rgba32 or TexturePixelType.RenderTarget))
            {
                _clydeSawmill.Warning(
                    "WebGPU CopyRenderTextureToTexture: incompatible formats (source={0}, sourceSrgb={1}, destination={2}, destinationSrgb={3})",
                    sourceLoaded.ColorFormat,
                    sourceIsSrgb,
                    destinationLoaded.TexturePixelType,
                    destinationLoaded.IsSrgb);
                return;
            }

            try
            {
                backend.CopyTexture(sourceLoaded.WgpuRtId, destinationLoaded.WgpuTextureId);
            }
            catch (Exception e)
            {
                _clydeSawmill.Warning("WebGPU CopyRenderTextureToTexture failed: {0}", e.Message);
            }
        }

        private void DeleteRenderTextureWebGpu(ClydeHandle handle, LoadedRenderTarget renderTarget)
        {
            if (renderTarget.IsWindow)
                return;

            var rtId = renderTarget.WgpuRtId;
            _wgpuViewportRtIds.Remove(rtId);
            if (renderTarget.TextureHandle != default)
                _loadedTextures.Remove(renderTarget.TextureHandle);

            _renderTargets.Remove(handle);

            if (rtId != 0 && rtId != _wgpuMainRtId)
                _wgpuBackend?.DisposeRenderTarget(rtId);

            renderTarget.WgpuRtId = 0;
        }
    }
}
