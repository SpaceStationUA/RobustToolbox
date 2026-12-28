using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using OpenToolkit.Graphics.OpenGL4;
using Robust.Client.Utility;
using Robust.Shared.Log;
using Robust.Shared.Maths;
using Robust.Shared.Utility;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using PF = OpenToolkit.Graphics.OpenGL4.PixelFormat;
using PT = OpenToolkit.Graphics.OpenGL4.PixelType;

namespace Robust.Client.Graphics.Clyde
{
    // Contains primary screenshot and pixel-copying logic.

    internal sealed partial class Clyde
    {
        // Full-framebuffer screenshots undergo the following sequence of events:
        // 1. Screenshots are queued by content or whatever.
        // 2. When the rendering code reaches the screenshot type,
        //    we instruct the GPU driver to copy the framebuffer and asynchronously transfer it to host memory.
        // 3. Transfer finished asynchronously, we invoke the callback.
        //
        // On RAW GLES2, we cannot do this asynchronously due to lacking GL features,
        // and the game will stutter as a result. This is sadly unavoidable.
        //
        // For CopyPixels on render targets, the copy and transfer is started immediately when the function is called.

        private readonly List<QueuedScreenshot> _queuedScreenshots = new();
        private readonly List<TransferringPixelCopy> _transferringPixelCopies = new();

        public void Screenshot(ScreenshotType type, CopyPixelsDelegate<Rgb24> callback, UIBox2i? subRegion = null)
        {
            _queuedScreenshots.Add(new QueuedScreenshot(type, callback, subRegion));
        }

        private void TakeScreenshot(ScreenshotType type)
        {
            if (_queuedScreenshots.Count == 0)
            {
                return;
            }

            if (_useWebGpu)
            {
                TakeScreenshotWebGpu(type);
                return;
            }

            GL.PixelStore(PixelStoreParameter.PackAlignment, 1);
            CheckGlError();

            for (var i = 0; i < _queuedScreenshots.Count; i++)
            {
                var (qType, callback, subRegion) = _queuedScreenshots[i];
                if (qType != type)
                    continue;

                DoCopyPixels(ScreenSize, subRegion, callback);
                _queuedScreenshots.RemoveSwap(i--);
            }
        }

        private void TakeScreenshotWebGpu(ScreenshotType type)
        {
            var size = ScreenSize;
            for (var i = 0; i < _queuedScreenshots.Count; i++)
            {
                var (qType, callback, subRegion) = _queuedScreenshots[i];
                if (qType != type)
                    continue;

                CopyPixelsWebGpu(_wgpuMainRtId, size, subRegion, callback);
                _queuedScreenshots.RemoveSwap(i--);
            }
        }

        private void CopyRenderTargetPixels<T>(
            ClydeHandle renderTarget,
            UIBox2i? subRegion,
            CopyPixelsDelegate<T> callback)
            where T : unmanaged, IPixel<T>
        {
            var loaded = _renderTargets[renderTarget];

            if (_useWebGpu)
            {
                var rtId = loaded.WgpuRtId;
                if (rtId == 0 && loaded.IsWindow)
                    rtId = _wgpuMainRtId;

                CopyPixelsWebGpu(rtId, loaded.Size, subRegion, callback);
                return;
            }

            var original = GL.GetInteger(GetPName.ReadFramebufferBinding);

            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, loaded.FramebufferHandle.Handle);

            DoCopyPixels(loaded.Size, subRegion, callback);

            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, original);
        }

        private unsafe void DoCopyPixels<T>(
            Vector2i fbSize,
            UIBox2i? subRegion,
            CopyPixelsDelegate<T> callback)
            where T : unmanaged, IPixel<T>
        {
            var (pf, pt) = default(T) switch
            {
                Rgba32 => (PF.Rgba, PT.UnsignedByte),
                Rgb24 => (PF.Rgb, PT.UnsignedByte),
                _ => throw new ArgumentException("Unsupported pixel type.")
            };

            var size = ClydeBase.ClampSubRegion(fbSize, subRegion);

            var bufferLength = size.X * size.Y;
            if (!(_hasGLFenceSync && HasGLAnyMapBuffer && _hasGLPixelBufferObjects))
            {
                _sawmillOgl.Debug("clyde.ogl",
                    "Necessary features for async screenshots not available, falling back to blocking path.");

                // We need these 3 features to be able to do asynchronous screenshots, if we don't have them,
                // we'll have to fall back to a crappy synchronous stalling method of glReadnPixels().

                var buffer = new T[bufferLength];
                fixed (T* ptr = buffer)
                {
                    var bufSize = sizeof(T) * bufferLength;
                    GL.ReadnPixels(
                        0, 0,
                        size.X, size.Y,
                        pf, pt,
                        bufSize,
                        (nint) ptr);

                    CheckGlError();
                }

                var image = new Image<T>(size.X, size.Y);
                var imageSpan = image.GetPixelSpan();

                FlipCopy(buffer, imageSpan, size.X, size.Y);

                callback(image);
                return;
            }

            GL.GenBuffers(1, out uint pbo);
            CheckGlError();

            GL.BindBuffer(BufferTarget.PixelPackBuffer, pbo);
            CheckGlError();

            GL.BufferData(
                BufferTarget.PixelPackBuffer,
                bufferLength * sizeof(Rgba32), IntPtr.Zero,
                BufferUsageHint.StreamRead);
            CheckGlError();

            GL.ReadPixels(0, 0, size.X, size.Y, pf, pt, IntPtr.Zero);
            CheckGlError();

            var fence = GL.FenceSync(SyncCondition.SyncGpuCommandsComplete, WaitSyncFlags.None);
            CheckGlError();

            GL.BindBuffer(BufferTarget.PixelPackBuffer, 0);
            CheckGlError();

            var transferring = new TransferringPixelCopy(pbo, fence, size, FinishPixelTransfer<T>, callback);
            _transferringPixelCopies.Add(transferring);
        }

        private void CopyPixelsWebGpu<T>(
            uint rtId,
            Vector2i fbSize,
            UIBox2i? subRegion,
            CopyPixelsDelegate<T> callback)
            where T : unmanaged, IPixel<T>
        {
            var backend = _wgpuBackend;
            if (backend == null || rtId == 0 || fbSize.X <= 0 || fbSize.Y <= 0)
            {
                callback(new Image<T>(1, 1));
                return;
            }

            var full = UIBox2i.FromDimensions(Vector2i.Zero, fbSize);
            var region = full;
            if (subRegion.HasValue)
            {
                var intersection = full.Intersection(subRegion.Value);
                if (intersection == null)
                {
                    callback(new Image<T>(1, 1));
                    return;
                }

                region = intersection.Value;
            }

            var width = region.Width;
            var height = region.Height;
            if (width <= 0 || height <= 0)
            {
                callback(new Image<T>(1, 1));
                return;
            }

            var bytes = backend.CopyPixelsToMemory(rtId);
            if (bytes.Length < fbSize.X * fbSize.Y * 4)
            {
                _sawmillWin.Error(
                    "WebGPU screenshot readback too small: got {Got} bytes for {Width}x{Height}",
                    bytes.Length,
                    fbSize.X,
                    fbSize.Y);
                callback(new Image<T>(1, 1));
                return;
            }

            var image = new Image<T>(width, height);
            var destination = image.GetPixelSpan();
            var originX = region.Left;
            var originY = region.Top;

            if (typeof(T) == typeof(Rgba32))
            {
                var dest = MemoryMarshal.Cast<T, Rgba32>(destination);
                for (var y = 0; y < height; y++)
                {
                    var uiRow = originY + y;
                    // FlipY targets store UI bottom at storage row 0; image row 0 is UI top.
                    var srcRow = fbSize.Y - 1 - uiRow;
                    var srcBase = srcRow * fbSize.X * 4;
                    var dstBase = y * width;
                    for (var x = 0; x < width; x++)
                    {
                        var si = srcBase + (originX + x) * 4;
                        dest[dstBase + x] = new Rgba32(bytes[si], bytes[si + 1], bytes[si + 2], bytes[si + 3]);
                    }
                }
            }
            else if (typeof(T) == typeof(Rgb24))
            {
                var dest = MemoryMarshal.Cast<T, Rgb24>(destination);
                for (var y = 0; y < height; y++)
                {
                    var uiRow = originY + y;
                    var srcRow = fbSize.Y - 1 - uiRow;
                    var srcBase = srcRow * fbSize.X * 4;
                    var dstBase = y * width;
                    for (var x = 0; x < width; x++)
                    {
                        var si = srcBase + (originX + x) * 4;
                        dest[dstBase + x] = new Rgb24(bytes[si], bytes[si + 1], bytes[si + 2]);
                    }
                }
            }
            else
            {
                throw new ArgumentException("Unsupported pixel type.");
            }

            callback(image);
        }

        private unsafe void CheckTransferringScreenshots()
        {
            if (_useWebGpu)
                return;

            if (_transferringPixelCopies.Count == 0)
            {
                return;
            }

            for (var i = 0; i < _transferringPixelCopies.Count; i++)
            {
                var transferring = _transferringPixelCopies[i];

                // Check if transfer done (sync signalled)
                int status;
                GL.GetSync(transferring.Sync, SyncParameterName.SyncStatus, sizeof(int), null, &status);
                CheckGlError();

                if (status != (int) All.Signaled)
                    continue;

                transferring.TransferContinue(transferring);
                _transferringPixelCopies.RemoveSwap(i--);
            }
        }

        private unsafe void FinishPixelTransfer<T>(TransferringPixelCopy transferring) where T : unmanaged, IPixel<T>
        {
            var (pbo, fence, (width, height), _, callback) = transferring;

            var bufLen = width * height;
            var bufSize = sizeof(T) * bufLen;

            GL.BindBuffer(BufferTarget.PixelPackBuffer, pbo);
            CheckGlError();

            var ptr = MapFullBuffer(
                BufferTarget.PixelPackBuffer,
                bufSize,
                BufferAccess.ReadOnly,
                BufferAccessMask.MapReadBit);

            var packSpan = new ReadOnlySpan<T>(ptr, width * height);

            var image = new Image<T>(width, height);
            var imageSpan = image.GetPixelSpan();

            FlipCopy(packSpan, imageSpan, width, height);

            UnmapBuffer(BufferTarget.PixelPackBuffer);

            GL.BindBuffer(BufferTarget.PixelPackBuffer, 0);
            CheckGlError();

            GL.DeleteBuffer(pbo);
            CheckGlError();

            GL.DeleteSync(fence);
            CheckGlError();

            var castCallback = (CopyPixelsDelegate<T>) callback;
            castCallback(image);
        }

        private sealed record QueuedScreenshot(
            ScreenshotType Type,
            CopyPixelsDelegate<Rgb24> Callback,
            UIBox2i? SubRegion);

        private sealed record TransferringPixelCopy(
            uint Pbo,
            nint Sync,
            Vector2i Size,
            // Funny callback dance to handle the generics.
            Action<TransferringPixelCopy> TransferContinue,
            Delegate Callback);
    }
}
