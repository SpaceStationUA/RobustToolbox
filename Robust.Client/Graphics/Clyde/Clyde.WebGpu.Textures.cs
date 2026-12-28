using System;
using System.Runtime.InteropServices;
using Goob.WgpuBackend;
using Robust.Client.Utility;
using Robust.Shared.Graphics;
using Robust.Shared.Maths;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Color = Robust.Shared.Maths.Color;
using TextureWrapMode = Robust.Shared.Graphics.TextureWrapMode;

namespace Robust.Client.Graphics.Clyde
{
    internal sealed partial class Clyde
    {
        private static (WgpuTextureFormat format, bool isSrgb) MapWgpuTextureFormat<T>(bool srgb)
            where T : unmanaged, IPixel<T>
        {
            return default(T) switch
            {
                Rgba32 => (srgb ? WgpuTextureFormat.Rgba32Srgb : WgpuTextureFormat.Rgba32, srgb),
                A8 => (WgpuTextureFormat.A8, false),
                L8 => (WgpuTextureFormat.L8, false),
                _ => throw new NotSupportedException($"Unsupported pixel type '{typeof(T).Name}'.")
            };
        }

        private static WgpuSampleParams MapWgpuSampleParams(in TextureSampleParameters parameters)
        {
            var filter = parameters.Filter ? WgpuFilter.Linear : WgpuFilter.Nearest;
            var wrap = parameters.WrapMode switch
            {
                TextureWrapMode.None => WgpuWrapMode.ClampToEdge,
                TextureWrapMode.Repeat => WgpuWrapMode.Repeat,
                TextureWrapMode.MirroredRepeat => WgpuWrapMode.MirrorRepeat,
                _ => throw new ArgumentOutOfRangeException(nameof(parameters.WrapMode), parameters.WrapMode, null)
            };
            return new WgpuSampleParams(filter, wrap);
        }

        private OwnedTexture LoadTextureFromImageWebGpu<T>(
            Image<T> image,
            in TextureLoadParameters actualParams,
            string? name)
            where T : unmanaged, IPixel<T>
        {
            var (format, isSrgb) = MapWgpuTextureFormat<T>(actualParams.Srgb);

            var backend = _wgpuBackend!;
            var wgpuId = backend.CreateTexture(
                image.Width,
                image.Height,
                format,
                MapWgpuSampleParams(actualParams.SampleParameters));

            if (backend is WebBridgeWgpuBackend wb)
                wb.SetTextureDebugName(wgpuId, name);

            using (var copy = FlipClone(image))
            {
                var span = copy.GetPixelSpan();
                var bytes = MemoryMarshal.AsBytes(span);
                backend.SetSubImage(wgpuId, 0, 0, copy.Width, copy.Height, bytes);
            }

            if ((long) image.Width * image.Height * 4 >= 16L * 1024 * 1024)
                SixLabors.ImageSharp.Configuration.Default.MemoryAllocator.ReleaseRetainedResources();

            var pressure = (long) image.Width * image.Height * 4;
            return GenTextureWebGpu(wgpuId, new Vector2i(image.Width, image.Height), isSrgb, name,
                GetTexturePixelType<T>(), pressure);
        }

        private OwnedTexture CreateBlankTextureWebGpu<T>(
            Vector2i size,
            in TextureLoadParameters actualParams,
            string? name)
            where T : unmanaged, IPixel<T>
        {
            var (format, isSrgb) = MapWgpuTextureFormat<T>(actualParams.Srgb);
            var backend = _wgpuBackend!;
            var wgpuId = backend.CreateTexture(
                size.X,
                size.Y,
                format,
                MapWgpuSampleParams(actualParams.SampleParameters));

            // WebGPU guarantees zero-initialized textures, matching "blank" semantics.
            var pressure = (long) size.X * size.Y * 4;
            return GenTextureWebGpu(wgpuId, size, isSrgb, name, GetTexturePixelType<T>(), pressure);
        }

        private unsafe void SetSubImageWebGpu<T>(
            LoadedTexture loaded,
            Vector2i dstTl,
            Vector2i size,
            ReadOnlySpan<T> buf)
            where T : unmanaged, IPixel<T>
        {
            var dstY = loaded.Height - dstTl.Y - size.Y;
            var bytes = MemoryMarshal.AsBytes(buf);
            _wgpuBackend!.SetSubImage(loaded.WgpuTextureId, dstTl.X, dstY, size.X, size.Y, bytes);
        }

        private ClydeTexture GenTextureWebGpu(
            uint wgpuTextureId,
            Vector2i size,
            bool srgb,
            string? name,
            TexturePixelType pixType,
            long memoryPressure = 0)
        {
            var id = AllocRid();
            var instance = new ClydeTexture(id, size, srgb, this);
            var loaded = new LoadedTexture
            {
                OpenGLObject = default,
                WgpuTextureId = wgpuTextureId,
                Width = size.X,
                Height = size.Y,
                IsSrgb = srgb,
                Name = name,
                MemoryPressure = memoryPressure,
                TexturePixelType = pixType,
                TextureInstance = new WeakReference<ClydeTexture>(instance)
            };

            _loadedTextures.Add(id, loaded);
            if (_wgpuBackend is WebBridgeWgpuBackend webBridge)
                webBridge.SetTextureDebugName(wgpuTextureId, name);
            return instance;
        }

        private void DeleteTextureWebGpu(ClydeHandle textureHandle, LoadedTexture loadedTexture)
        {
            _loadedTextures.Remove(textureHandle);

            // Render target color attachments share their handle with the render target resource and
            // are released by DeleteRenderTexture.
            if (loadedTexture.TexturePixelType != TexturePixelType.RenderTarget &&
                loadedTexture.WgpuTextureId != 0)
            {
                _wgpuBackend?.DisposeTexture(loadedTexture.WgpuTextureId);
            }
        }

        private Color GetPixelWebGpu(LoadedTexture loaded, int x, int y)
        {
            var buffer = _wgpuBackend!.CopyPixelsToMemory(loaded.WgpuTextureId);
            var pixelPos = (loaded.Size.X * (loaded.Size.Y - y - 1) + x) * 4;
            return new Color(buffer[pixelPos + 0], buffer[pixelPos + 1], buffer[pixelPos + 2], buffer[pixelPos + 3]);
        }
    }
}
