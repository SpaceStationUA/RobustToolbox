using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using Robust.Client.Utility;
using Goob.WgpuBackend;
using Robust.Shared.Log;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;

namespace Robust.Client.Graphics.Clyde
{
    /// <summary>
    /// GWGP v1 WebBridge implementation of <see cref="IWgpuBackend"/>.
    /// It owns canonical live resources and streams frozen wire messages to the browser;
    /// no wgpu-native, OpenGL, SDL or OpenAL code is touched.
    /// </summary>
    internal sealed class WebBridgeWgpuBackend : IWgpuBackend
    {
        // Reserved handle that never collides with IDs returned to Clyde.
        private const uint PresentRenderTargetId = 0x80000000u;
        private const int MaxSamplerCount = 16;
        private const uint MaxTextureDimension = 8192;
        private const int DefaultMaxInFlight = 2;
        private const int MinMaxInFlight = 1;
        private const int MaxMaxInFlight = 4;
        private const int DefaultMaxInFlightBytes = 262144;
        private const int MinMaxInFlightBytes = 65536;
        private const int MaxMaxInFlightBytes = 2097152;
        private const int GeomCacheSlotCount = 255;
        private const long GeomCacheMinBytes = 1024;
        private const long GeomCacheMaxBytes = 8L * 1024 * 1024;
        private const int GeomSeenTableSize = 1024;
        private const int DeflateAutoOptimalMaxBytes = 1_048_576;
        private const long MaxCdnWebpSourceBytes = 268_435_456L; // 8192 * 8192 * 4

        private struct GeomSeenEntry
        {
            public ulong Hash;
            public int VertCount;
            public int IdxCount;
            public bool Valid;
        }

        private readonly GeomSeenEntry[] _geomSeenTable = new GeomSeenEntry[GeomSeenTableSize];
        // Chrome rejects large bursts of parallel fetches (ERR_INSUFFICIENT_RESOURCES), so the
        // reconnect snapshot is streamed as paced definition bundles instead of one giant burst.
        private const int SnapshotChunkMessages = 120;
        private const double SnapshotChunkIntervalMs = 200;

        private readonly WebBridgeServer _server;
        private readonly ISawmill _sawmill;
        private readonly Dictionary<uint, TextureResource> _textures = new();
        private readonly Dictionary<uint, RenderTargetResource> _renderTargets = new();
        private readonly Dictionary<uint, ShaderResource> _shaders = new();
        private readonly Dictionary<uint, StencilResource> _stencils = new();
        private readonly List<byte[]> _pendingChanges = new();
        private readonly List<byte[]> _tailChanges = new();
        private readonly List<byte[]> _frameCommands = new();
        private readonly List<byte[]> _audioMessages = new();
        private readonly Dictionary<uint, uint[]> _observedShaderSlots = new();
        private readonly RenderTargetResource _presentRt;

        private uint _nextResourceId = 1;
        private ulong _activeGeneration;
        private bool _inSurfaceFrame;
        private bool _inBatchFrame;
        private bool _replayShaderSlots;
        private bool _vsync;
        private bool _validationScopes;
        private bool _disposed;
        private uint _frameSeq;
        private float _frameTimeSeconds;
        private long _frameRawCmdBytes;
        private long _frameDeflatedCmdBytes;
        private long _queueSubmitCount;
        private uint _blitShaderId;
        private int _blitTexSlot = 1;
        private List<List<byte[]>>? _snapshotChunks;
        private int _snapshotChunkIndex;
        private long _snapshotLastSendTimestamp;
        private long _snapshotStartedTimestamp;
        private int _snapshotMessageCount;
        private long _snapshotSentBytes;
        private readonly int _targetFps;
        private readonly long _targetFrameIntervalTicks;
        private long _nextFrameDeadlineTimestamp;
        private readonly int _maxInFlight;
        private readonly int _maxInFlightBytes;
        private readonly string _deflateLevel;
        private int _inFlightLimit;
        private readonly GeomCacheSlot[] _geomCacheSlots = CreateGeomCacheSlots();
        private long _geomCacheClock;
        private long _freedLargeBackingBytes;
        // Textures referenced by the current frame's commands but not yet defined on the active
        // snapshot generation. Flushed into _pendingChanges before FRAME_BEGIN in PresentSurface().
        private readonly List<TextureResource> _newlyReferencedTextures = new();

        public WebBridgeWgpuBackend(WebBridgeServer server, int width, int height, ISawmill sawmill)
        {
            _server = server;
            _sawmill = sawmill;
            width = Math.Max(1, width);
            height = Math.Max(1, height);
            _presentRt = new RenderTargetResource
            {
                Id = PresentRenderTargetId,
                Width = width,
                Height = height,
                Format = WgpuRenderTargetFormat.Rgba8Srgb,
                DepthStencil = false,
                Sample = new WgpuSampleParams(WgpuFilter.Nearest, WgpuWrapMode.ClampToEdge),
            };
            _renderTargets.Add(PresentRenderTargetId, _presentRt);
            _server.SetCanvasSize(width, height);
            _server.Stats.Renderer = 3;
            _server.SetLegacyFlags(false, false, false, false);

            var targetFps = 60;
            var fpsEnv = Environment.GetEnvironmentVariable("WEB_BRIDGE_TARGET_FPS");
            if (!string.IsNullOrWhiteSpace(fpsEnv) &&
                int.TryParse(fpsEnv.Trim(), out var parsedFps) &&
                parsedFps > 0)
            {
                targetFps = parsedFps;
            }

            _targetFps = Math.Clamp(targetFps, 15, 120);
            _targetFrameIntervalTicks = Math.Max(1, (long) (Stopwatch.Frequency / (double) _targetFps));

            var maxInFlight = DefaultMaxInFlight;
            var maxInFlightEnv = Environment.GetEnvironmentVariable("WEB_BRIDGE_MAX_INFLIGHT");
            if (!string.IsNullOrWhiteSpace(maxInFlightEnv) &&
                int.TryParse(maxInFlightEnv.Trim(), out var parsedMaxInFlight))
            {
                maxInFlight = parsedMaxInFlight;
            }

            maxInFlight = Math.Clamp(maxInFlight, MinMaxInFlight, MaxMaxInFlight);
            _maxInFlight = maxInFlight;

            var maxInFlightBytes = DefaultMaxInFlightBytes;
            var maxInFlightBytesEnv = Environment.GetEnvironmentVariable("WEB_BRIDGE_MAX_INFLIGHT_BYTES");
            if (!string.IsNullOrWhiteSpace(maxInFlightBytesEnv) &&
                int.TryParse(maxInFlightBytesEnv.Trim(), out var parsedMaxInFlightBytes))
            {
                maxInFlightBytes = parsedMaxInFlightBytes;
            }

            maxInFlightBytes = Math.Clamp(maxInFlightBytes, MinMaxInFlightBytes, MaxMaxInFlightBytes);
            _maxInFlightBytes = maxInFlightBytes;
            _inFlightLimit = _maxInFlight;

            var deflateLevel = "auto";
            var deflateEnv = Environment.GetEnvironmentVariable("WEB_BRIDGE_DEFLATE_LEVEL");
            if (!string.IsNullOrWhiteSpace(deflateEnv))
            {
                var normalized = deflateEnv.Trim().ToLowerInvariant();
                if (normalized is "auto" or "optimal" or "fastest")
                    deflateLevel = normalized;
            }

            _deflateLevel = deflateLevel;

            _server.SetTargetFps(_targetFps);
            _server.SetInFlightLimit(_maxInFlight);
            _sawmill.Info("WebBridge pacing: targetFps={Fps}, maxInFlight={Limit}, maxInFlightBytes={Bytes}, deflateLevel={Mode}",
                _targetFps,
                _maxInFlight,
                _maxInFlightBytes,
                _deflateLevel);
        }

        public void SetBlitShader(uint shaderId, int texSlot)
        {
            _blitShaderId = shaderId;
            _blitTexSlot = texSlot > 0 ? texSlot : 1;
        }

        /// <summary>
        /// Optional debug/asset name for a texture (resource path, atlas label, ...).
        /// Used to pick lossless vs lossy WebP encoding for large standalone illustrations.
        /// </summary>
        public void SetTextureDebugName(uint textureId, string? name)
        {
            if (_textures.TryGetValue(textureId, out var tex))
                tex.DebugName = name;
        }

        public string Name => "web-bridge";
        public string AdapterDescription => "Chrome WebGPU via GWGP v1 WebBridge";
        public int Width => _presentRt.Width;
        public int Height => _presentRt.Height;
        public bool IsHeadless => true;
        public bool HasFloat32Filterable => true;
        public int ValidationErrorCount => 0;
        public IReadOnlyList<string> ValidationErrors => Array.Empty<string>();
        public long PipelineCacheHits => 0;
        public long PipelineCacheMisses => 0;
        public int PipelineCacheCount => _shaders.Count;
        public WgpuFrameRing FrameRing => null!;

        public uint GetMaxTextureDimension2D() => MaxTextureDimension;

        public uint CreateTexture(
            int width,
            int height,
            WgpuTextureFormat format = WgpuTextureFormat.Rgba32,
            WgpuSampleParams sampleParams = default)
        {
            if (width <= 0 || height <= 0)
                throw new ArgumentOutOfRangeException(nameof(width), "Texture dimensions must be positive.");

            var id = AllocResourceId();
            var resource = new TextureResource
            {
                Id = id,
                Width = width,
                Height = height,
                Format = format,
                Sample = sampleParams,
            };
            _textures.Add(id, resource);
            return id;
        }

        public void SetSubImage(
            uint textureId,
            int x,
            int y,
            int width,
            int height,
            ReadOnlySpan<byte> pixels,
            int rowPitchBytes = 0)
        {
            if (!_textures.TryGetValue(textureId, out var tex))
                return;

            if (x < 0 || y < 0 || width <= 0 || height <= 0 ||
                x + width > tex.Width || y + height > tex.Height)
            {
                return;
            }

            var bpp = BytesPerPixel(tex.Format);
            var rowBytes = width * bpp;
            var pitch = rowPitchBytes > 0 ? rowPitchBytes : rowBytes;
            if (pitch < rowBytes || pixels.Length < pitch * (height - 1) + rowBytes)
                return;

            var tight = pitch == rowBytes
                ? pixels[..(rowBytes * height)]
                : ExtractRows(pixels, pitch, rowBytes, height);

            var isFull = x == 0 && y == 0 && width == tex.Width && height == tex.Height;

            if (isFull && IsLargeRgba(tex))
            {
                if (!tex.HasDigest && !tex.InlineOnly)
                {
                    // Resolve an already-encoded CDN WebP from .src-index before allocating a
                    // full raw RGBA backing, so warm starts / extra players never keep it in RAM.
                    if (TryResolveCachedCdnWebp(tex, tight, out _))
                        return;

                    // Defer lossless WebP encoding until the texture must actually be sent on the wire
                    // (snapshot/first present). Preload updates the same atlas backing many times.
                    SetBacking(tex, tight);
                    tex.PendingCdnEncode = true;
                    tex.BackingDiverged = false;
                    tex.HasLastFullHash = false;
                    return;
                }

                var hash = SHA256.HashData(tight);
                if (tex.HasLastFullHash && CryptographicOperations.FixedTimeEquals(tex.LastFullHash, hash))
                    return;

                tex.LastFullHash = hash;
                tex.HasLastFullHash = true;

                if (tex.InlineOnly)
                {
                    // Dynamic large texture already switched to the synchronous BLANK + deflate
                    // update path (for example the 2048x2 lighting FOV rows). Keep it inline and
                    // stream full-rect sub updates; never mint new CDN WebP hashes on updates.
                    SetBacking(tex, tight);
                    tex.BackingDiverged = true;
                    if (tex.IsDefinedOn(_activeGeneration) && !tex.NeedsRedefine)
                        AppendTextureSubUpdate(tex, 0, 0, tex.Width, tex.Height, tight);
                    return;
                }

                var fullBytes = tex.Width * tex.Height * bpp;
                if (tex.IsDefinedOn(_activeGeneration) && !tex.NeedsRedefine)
                {
                    if (tight.Length == fullBytes)
                    {
                        // A CDN texture changed after its snapshot define. Switch it permanently
                        // to the synchronous BLANK + deflate sub-update path before sending any
                        // sub update, so updates never race the browser's async WebP decode on the
                        // 1x1 placeholder (dynamic FOV/shadow textures).
                        tex.HasDigest = false;
                        tex.Digest = null;
                        tex.PendingCdnEncode = false;
                        tex.InlineOnly = true;
                        tex.NeedsRedefine = true;
                        SetBacking(tex, tight);
                        tex.BackingDiverged = true;
                    }

                    return;
                }

                // The texture has no live generation yet (or needs redefine): keep the latest
                // content as a full-rect delta to send after the CDN define / on snapshot.
                SetBacking(tex, tight);
                tex.BackingDiverged = true;
                return;
            }

            if (isFull)
            {
                var fullHash = SHA256.HashData(tight);
                if (tex.HasLastFullHash && CryptographicOperations.FixedTimeEquals(tex.LastFullHash, fullHash))
                    return;

                tex.LastFullHash = fullHash;
                tex.HasLastFullHash = true;
                SetBacking(tex, tight);
                tex.BackingDiverged = true;
                if (tex.IsDefinedOn(_activeGeneration) && !tex.NeedsRedefine)
                    AppendTextureSubUpdate(tex, 0, 0, tex.Width, tex.Height, tight);
                return;
            }

            // Partial sub-rectangle update on the compact CPU backing.
            var current = EnsureBackingForUpdate(tex);
            if (current == null)
                return;

            var backingRowBytes = tex.Width * bpp;
            var minChanged = -1;
            var maxChanged = -1;
            for (var row = 0; row < height; row++)
            {
                var src = tight.Slice(row * rowBytes, rowBytes);
                var dst = current.AsSpan((y + row) * backingRowBytes + x * bpp, rowBytes);
                if (!src.SequenceEqual(dst))
                {
                    if (minChanged < 0)
                        minChanged = row;
                    maxChanged = row;
                }
            }

            if (minChanged < 0)
            {
                _server.Stats.AddSubImageSkippedUnchanged();
                return;
            }

            for (var row = minChanged; row <= maxChanged; row++)
            {
                var src = tight.Slice(row * rowBytes, rowBytes);
                var dst = current.AsSpan((y + row) * backingRowBytes + x * bpp, rowBytes);
                if (!src.SequenceEqual(dst))
                    src.CopyTo(dst);
            }

            var dirtyHeight = maxChanged - minChanged + 1;
            tex.BackingDiverged = true;
            tex.HasLastFullHash = false;
            if (tex.IsDefinedOn(_activeGeneration) && !tex.NeedsRedefine)
            {
                _server.Stats.AddSubImageDirtyRowsSent(dirtyHeight);
                AppendTextureSubUpdate(
                    tex,
                    x,
                    y + minChanged,
                    width,
                    dirtyHeight,
                    tight.Slice(minChanged * rowBytes, dirtyHeight * rowBytes));
            }
        }

        public void SetTextureSampleParams(uint textureId, WgpuSampleParams sampleParams)
        {
            if (_textures.TryGetValue(textureId, out var tex))
            {
                if (tex.Sample.Equals(sampleParams))
                    return;
                tex.Sample = sampleParams;
                if (tex.IsDefinedOn(_activeGeneration))
                    tex.NeedsRedefine = true;
                return;
            }

            if (_renderTargets.TryGetValue(textureId, out var rt))
            {
                if (rt.Sample.Equals(sampleParams))
                    return;
                rt.Sample = sampleParams;
                if (rt.IsDefinedOn(_activeGeneration))
                    rt.NeedsRedefine = true;
            }
        }

        public void DisposeTexture(uint textureId)
        {
            if (!_textures.Remove(textureId, out var tex))
                return;

            SetTextureBacking(tex, null);
            if (tex.IsDefinedOn(_activeGeneration))
                _tailChanges.Add(MakeDisposeTexture(textureId));
        }

        public uint CreateStorageTexture(
            int width,
            int height,
            WgpuRenderTargetFormat format = WgpuRenderTargetFormat.Rgba16F,
            WgpuSampleParams sampleParams = default)
        {
            // GWGP v1 has no compute/storage texture wire opcode; report unavailable (0).
            return 0;
        }

        public void CopyTexture(uint srcResourceId, uint dstResourceId)
        {
            if (!_inSurfaceFrame)
                return;
            EnsureRtDefinedById(srcResourceId);
            EnsureRtDefinedById(dstResourceId);
            MarkTextureReferenced(srcResourceId);
            MarkTextureReferenced(dstResourceId);
            _frameCommands.Add(MakeCopyTexture(srcResourceId, dstResourceId));
        }

        public uint CreateRenderTarget(
            int width,
            int height,
            WgpuRenderTargetFormat format = WgpuRenderTargetFormat.Rgba8,
            bool depthStencil = false)
        {
            if (width <= 0 || height <= 0)
                throw new ArgumentOutOfRangeException(nameof(width), "Render target dimensions must be positive.");

            var id = AllocResourceId();
            var resource = new RenderTargetResource
            {
                Id = id,
                Width = width,
                Height = height,
                Format = format,
                DepthStencil = depthStencil,
                Sample = new WgpuSampleParams(WgpuFilter.Nearest, WgpuWrapMode.ClampToEdge),
            };
            _renderTargets.Add(id, resource);
            return id;
        }

        public void ResizeRenderTarget(uint renderTargetId, int width, int height)
        {
            if (width <= 0 || height <= 0)
                return;

            if (renderTargetId == PresentRenderTargetId)
            {
                ResizePresentRenderTarget(width, height);
                return;
            }

            if (!_renderTargets.TryGetValue(renderTargetId, out var rt))
                return;
            if (rt.Width == width && rt.Height == height)
                return;

            rt.Width = width;
            rt.Height = height;
            if (rt.IsDefinedOn(_activeGeneration))
                _pendingChanges.Add(MakeResizeRt(renderTargetId, width, height));
        }

        public void DisposeRenderTarget(uint renderTargetId)
        {
            if (renderTargetId == PresentRenderTargetId)
                return;
            if (!_renderTargets.Remove(renderTargetId, out var rt))
                return;

            if (rt.IsDefinedOn(_activeGeneration))
                _tailChanges.Add(MakeDisposeRt(renderTargetId));
        }

        public byte[] CopyPixelsToMemory(uint resourceId)
        {
            if (_textures.TryGetValue(resourceId, out var tex))
            {
                var result = new byte[tex.Width * tex.Height * 4];
                if (tex.Backing == null || tex.Backing.Length < tex.Width * tex.Height * BytesPerPixel(tex.Format))
                    return result;

                if (tex.Format is WgpuTextureFormat.Rgba32 or WgpuTextureFormat.Rgba32Srgb)
                {
                    Buffer.BlockCopy(tex.Backing, 0, result, 0, result.Length);
                }
                else
                {
                    var count = tex.Width * tex.Height;
                    for (var i = 0; i < count; i++)
                    {
                        var v = tex.Backing[i];
                        var o = i * 4;
                        switch (tex.Format)
                        {
                            case WgpuTextureFormat.A8:
                                result[o] = 255;
                                result[o + 1] = 255;
                                result[o + 2] = 255;
                                result[o + 3] = v;
                                break;
                            case WgpuTextureFormat.L8:
                                result[o] = v;
                                result[o + 1] = v;
                                result[o + 2] = v;
                                result[o + 3] = 255;
                                break;
                            case WgpuTextureFormat.R8:
                                result[o] = v;
                                result[o + 3] = 255;
                                break;
                        }
                    }
                }

                return result;
            }

            if (_renderTargets.TryGetValue(resourceId, out var rt))
                return new byte[rt.Width * rt.Height * 4];

            return Array.Empty<byte>();
        }

        public uint ResolveRenderTargetFormat(WgpuRenderTargetFormat format) => (uint) format;

        public uint RegisterShader(
            string wgslVert,
            string wgslFrag,
            int samplerCount,
            int userUniformSize,
            string vertEntryPoint = "main",
            string fragEntryPoint = "main")
        {
            var vertBytes = System.Text.Encoding.UTF8.GetBytes(wgslVert ?? string.Empty);
            var fragBytes = System.Text.Encoding.UTF8.GetBytes(wgslFrag ?? string.Empty);
            var blob = new byte[4 + vertBytes.Length + 4 + fragBytes.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(blob, (uint) vertBytes.Length);
            Buffer.BlockCopy(vertBytes, 0, blob, 4, vertBytes.Length);
            var fragLenOffset = 4 + vertBytes.Length;
            BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(fragLenOffset), (uint) fragBytes.Length);
            Buffer.BlockCopy(fragBytes, 0, blob, fragLenOffset + 4, fragBytes.Length);

            var (hash, _) = _server.WriteAsset("shader", "wgsl", blob);
            var id = AllocResourceId();
            var shader = new ShaderResource
            {
                Id = id,
                SamplerCount = Math.Clamp(samplerCount, 0, 255),
                UserUniformSize = Math.Clamp(userUniformSize, 0, ushort.MaxValue),
                Digest = hash,
                PersistentUniform = new byte[Math.Max(16, userUniformSize)],
            };
            _shaders.Add(id, shader);
            return id;
        }

        public void SetUserUniforms(uint shaderId, ReadOnlySpan<byte> data)
        {
            if (_shaders.TryGetValue(shaderId, out var shader))
            {
                var count = Math.Min(data.Length, shader.PersistentUniform.Length);
                data[..count].CopyTo(shader.PersistentUniform);
            }
        }

        public void SetShaderTextureSlot(uint shaderId, int slot, uint textureId)
        {
            if (!_shaders.ContainsKey(shaderId) || slot <= 0 || slot >= MaxSamplerCount)
                return;
            if (textureId != uint.MaxValue)
            {
                EnsureRtDefinedById(textureId);
                MarkTextureReferenced(textureId);
            }
        }

        public uint RegisterComputeShader(
            string wgslCompute,
            int sampledTextureCount,
            int storageTextureCount,
            int uniformSizeBytes,
            string entryPoint = "main")
        {
            // GWGP v1 browser protocol has no compute pipeline opcode; GI stays disabled.
            return 0;
        }

        public void DispatchCompute(
            uint computeShaderId,
            ReadOnlySpan<uint> sampledTextureIds,
            ReadOnlySpan<uint> storageTextureIds,
            ReadOnlySpan<byte> uniformData,
            uint workgroupsX,
            uint workgroupsY,
            uint workgroupsZ = 1)
        {
            // No-op stub: WebBridge does not encode compute passes.
        }

        public void RegisterStencilState(uint stencilKey, WgpuStencilState state)
        {
            if (_stencils.TryGetValue(stencilKey, out var existing))
            {
                if (existing.State.Equals(state))
                    return;
                existing.State = state;
                if (existing.IsDefinedOn(_activeGeneration))
                    _pendingChanges.Add(MakeRegisterStencil(stencilKey, state));
                return;
            }

            _stencils.Add(stencilKey, new StencilResource
            {
                Key = stencilKey,
                State = state,
            });
        }

        public void ExecuteCommands(
            ReadOnlySpan<Vertex2D> vertices,
            ReadOnlySpan<uint> indices,
            ReadOnlySpan<WgpuRenderCmd> cmds,
            ReadOnlySpan<float> projViewTable,
            float timeSeconds = 0f,
            uint defaultRenderTargetId = 0)
        {
            ExecuteCommands(
                vertices,
                indices,
                cmds,
                projViewTable,
                ReadOnlySpan<byte>.Empty,
                timeSeconds,
                defaultRenderTargetId);
        }

        public void ExecuteCommands(
            ReadOnlySpan<Vertex2D> vertices,
            ReadOnlySpan<uint> indices,
            ReadOnlySpan<WgpuRenderCmd> cmds,
            ReadOnlySpan<float> projViewTable,
            ReadOnlySpan<byte> perDrawUniformBlob,
            float timeSeconds = 0f,
            uint defaultRenderTargetId = 0)
        {
            if (!_inSurfaceFrame)
                return;

            _frameTimeSeconds = timeSeconds;
            var rewrittenDefault = RewriteRenderTargetHandle(defaultRenderTargetId);
            EnsureRtDefinedById(rewrittenDefault);
            EnsureReferencedRenderTargets(cmds);

            // A reconnecting browser engine has a fresh per-shader texture-slot table with every
            // secondary slot unbound (1x1 white fallback). Clyde caches WgpuSlotState across
            // generations, so unchanged bindings (SCREEN_TEXTURE/LIGHT_TEXTURE/BLOOM_TEXTURE, ...)
            // would never be re-emitted. Replay the last observed bindings once per snapshot.
            var replayCommands = _replayShaderSlots ? BuildShaderSlotReplay() : null;
            _replayShaderSlots = false;
            var replayCount = replayCommands?.Length ?? 0;

            for (var i = 0; i < cmds.Length; i++)
            {
                var opcode = cmds[i].Opcode;
                if (opcode == (uint) WgpuOpcode.SetTextureSlot)
                {
                    RecordShaderSlot(cmds[i].w1, cmds[i].w2, cmds[i].w3);
                    MarkTextureReferenced(cmds[i].w3);
                }
                else if (opcode == (uint) WgpuOpcode.DrawBatch)
                {
                    MarkTextureReferenced(cmds[i].w1);
                }
            }

            if (replayCommands != null)
            {
                for (var i = 0; i < replayCommands.Length; i++)
                {
                    if (replayCommands[i].Opcode == (uint) WgpuOpcode.SetTextureSlot)
                        MarkTextureReferenced(replayCommands[i].w3);
                }
            }

            var totalCommands = replayCount + cmds.Length;
            var vertexBytes = vertices.Length * Vertex2D.SizeInBytes;
            var indexBytes = indices.Length * sizeof(uint);
            var commandBytes = totalCommands * WgpuRenderCmd.SizeInBytes;
            var projViewBytes = projViewTable.Length * sizeof(float);
            var geomBytes = (long) vertexBytes + indexBytes;

            var commandBuffer = BuildCommandBuffer(replayCommands, replayCount, cmds);

            if (_server.SupportsGeomCache && geomBytes >= GeomCacheMinBytes && geomBytes <= GeomCacheMaxBytes)
            {
                if (TryEmitGeomCachedCommands(
                        vertices,
                        indices,
                        commandBuffer,
                        totalCommands,
                        projViewTable,
                        perDrawUniformBlob,
                        rewrittenDefault))
                {
                    return;
                }
            }

            var totalBytes = 24 + vertexBytes + indexBytes + commandBytes + projViewBytes + perDrawUniformBlob.Length;
            var raw = new byte[totalBytes];

            var offset = 0;
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(offset), rewrittenDefault);
            offset += 4;
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(offset), (uint) vertices.Length);
            offset += 4;
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(offset), (uint) indices.Length);
            offset += 4;
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(offset), (uint) totalCommands);
            offset += 4;
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(offset), (uint) projViewTable.Length);
            offset += 4;
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(offset), (uint) perDrawUniformBlob.Length);
            offset += 4;

            if (vertexBytes > 0)
            {
                MemoryMarshal.AsBytes(vertices).CopyTo(raw.AsSpan(offset));
                offset += vertexBytes;
            }

            if (indexBytes > 0)
            {
                MemoryMarshal.AsBytes(indices).CopyTo(raw.AsSpan(offset));
                offset += indexBytes;
            }

            if (commandBytes > 0)
            {
                commandBuffer.CopyTo(raw.AsSpan(offset, commandBytes));
                offset += commandBytes;
            }

            if (projViewBytes > 0)
            {
                MemoryMarshal.AsBytes(projViewTable).CopyTo(raw.AsSpan(offset));
                offset += projViewBytes;
            }

            if (perDrawUniformBlob.Length > 0)
            {
                perDrawUniformBlob.CopyTo(raw.AsSpan(offset));
            }

            if (_server.SupportsBundleDeflate)
            {
                // Outer 0x1D BUNDLE_DEFLATE compresses the whole frame in one pass.
                var plain = new WireWriter(1 + raw.Length);
                plain.U8(WebBridgeMsg.ExecCommands);
                plain.Bytes(raw);
                _frameCommands.Add(plain.ToArray());
                return;
            }

            var compressed = WebBridgeWireUtil.DeflateRaw(raw);
            var packet = new WireWriter(5 + compressed.Length);
            packet.U8(WebBridgeMsg.ExecCommandsDeflate);
            packet.U32((uint) raw.Length);
            packet.Bytes(compressed);
            _frameCommands.Add(packet.ToArray());
            _frameRawCmdBytes += raw.Length;
            _frameDeflatedCmdBytes += compressed.Length;
        }

        private static byte[] BuildCommandBuffer(
            WgpuRenderCmd[]? replayCommands,
            int replayCount,
            ReadOnlySpan<WgpuRenderCmd> cmds)
        {
            var totalCommands = replayCount + cmds.Length;
            var bytes = new byte[totalCommands * WgpuRenderCmd.SizeInBytes];
            var offset = 0;
            if (replayCommands != null && replayCount > 0)
            {
                MemoryMarshal.AsBytes(replayCommands.AsSpan(0, replayCount)).CopyTo(bytes);
                offset += replayCount * WgpuRenderCmd.SizeInBytes;
            }

            if (cmds.Length > 0)
            {
                MemoryMarshal.AsBytes(cmds).CopyTo(bytes.AsSpan(offset));
                for (var i = 0; i < cmds.Length; i++)
                {
                    var baseOffset = offset + i * WgpuRenderCmd.SizeInBytes;
                    var w0 = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(baseOffset));
                    var w1 = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(baseOffset + 4));
                    if (w0 == (uint) WgpuOpcode.RenderTarget && w1 == 0)
                        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(baseOffset + 4), PresentRenderTargetId);
                }
            }

            return bytes;
        }

        private bool TryEmitGeomCachedCommands(
            ReadOnlySpan<Vertex2D> vertices,
            ReadOnlySpan<uint> indices,
            byte[] commandBuffer,
            int totalCommands,
            ReadOnlySpan<float> projViewTable,
            ReadOnlySpan<byte> perDrawUniformBlob,
            uint rewrittenDefault)
        {
            var vertexSpan = MemoryMarshal.AsBytes(vertices);
            var indexSpan = MemoryMarshal.AsBytes(indices);
            var geomBytes = (long) vertexSpan.Length + indexSpan.Length;
            var hash = ComputeGeometryHash(vertexSpan, indexSpan, vertices.Length, indices.Length);

            GeomCacheSlot? match = null;
            for (var i = 1; i <= GeomCacheSlotCount; i++)
            {
                var slot = _geomCacheSlots[i];
                if (!slot.Used)
                    continue;
                if (slot.Hash != hash || slot.VertCount != vertices.Length || slot.IdxCount != indices.Length)
                    continue;
                if (slot.Vertices.Length != vertexSpan.Length || slot.Indices.Length != indexSpan.Length)
                    continue;
                if (vertexSpan.Length > 0 && !vertexSpan.SequenceEqual(slot.Vertices))
                    continue;
                if (indexSpan.Length > 0 && !indexSpan.SequenceEqual(slot.Indices))
                    continue;
                match = slot;
                break;
            }

            if (match != null)
            {
                match.LastUse = ++_geomCacheClock;
                _server.Stats.AddGeomCacheHit(geomBytes);
            }
            else
            {
                // Two-hit admission: one-shot moving geometry is bypassed so it never evicts
                // reusable entries from the 255-slot LRU cache.
                ref var seen = ref _geomSeenTable[(int) (hash & (GeomSeenTableSize - 1))];
                if (!(seen.Valid && seen.Hash == hash && seen.VertCount == vertices.Length && seen.IdxCount == indices.Length))
                {
                    seen.Hash = hash;
                    seen.VertCount = vertices.Length;
                    seen.IdxCount = indices.Length;
                    seen.Valid = true;
                    _server.Stats.AddGeomCacheBypassedOneShot();
                    return false;
                }

                GeomCacheSlot? target = null;
                for (var i = 1; i <= GeomCacheSlotCount; i++)
                {
                    var slot = _geomCacheSlots[i];
                    if (!slot.Used)
                    {
                        target = slot;
                        break;
                    }

                    if (target == null || slot.LastUse < target.LastUse)
                        target = slot;
                }

                target ??= _geomCacheSlots[1];
                if (target.Vertices.Length != vertexSpan.Length)
                    target.Vertices = vertexSpan.Length == 0 ? Array.Empty<byte>() : new byte[vertexSpan.Length];
                if (target.Indices.Length != indexSpan.Length)
                    target.Indices = indexSpan.Length == 0 ? Array.Empty<byte>() : new byte[indexSpan.Length];
                vertexSpan.CopyTo(target.Vertices);
                indexSpan.CopyTo(target.Indices);
                target.Hash = hash;
                target.VertCount = vertices.Length;
                target.IdxCount = indices.Length;
                target.Used = true;
                target.LastUse = ++_geomCacheClock;
                match = target;
                _server.Stats.AddGeomCacheMiss();

                var define = new WireWriter(1 + 2 + 4 + 4 + vertexSpan.Length + indexSpan.Length);
                define.U8(WebBridgeMsg.DefineGeomCache);
                define.U16(target.Slot);
                define.U32((uint) vertices.Length);
                define.U32((uint) indices.Length);
                define.Bytes(vertexSpan);
                define.Bytes(indexSpan);
                var definePacket = define.ToArray();
                _frameCommands.Add(definePacket);
                if (!_server.SupportsBundleDeflate)
                {
                    _frameRawCmdBytes += definePacket.Length;
                    _frameDeflatedCmdBytes += definePacket.Length;
                }
            }

            var cached = new WireWriter(1 + 2 + 16 + commandBuffer.Length + projViewTable.Length * sizeof(float) + perDrawUniformBlob.Length);
            cached.U8(WebBridgeMsg.ExecCommandsCached);
            cached.U16(match.Slot);
            cached.U32(rewrittenDefault);
            cached.U32((uint) totalCommands);
            cached.U32((uint) projViewTable.Length);
            cached.U32((uint) perDrawUniformBlob.Length);
            cached.Bytes(commandBuffer);
            if (projViewTable.Length > 0)
                cached.Bytes(MemoryMarshal.AsBytes(projViewTable));
            if (perDrawUniformBlob.Length > 0)
                cached.Bytes(perDrawUniformBlob);
            var cachedPacket = cached.ToArray();
            _frameCommands.Add(cachedPacket);
            if (!_server.SupportsBundleDeflate)
            {
                _frameRawCmdBytes += cachedPacket.Length;
                _frameDeflatedCmdBytes += cachedPacket.Length;
            }

            return true;
        }

        private static ulong ComputeGeometryHash(
            ReadOnlySpan<byte> vertexBytes,
            ReadOnlySpan<byte> indexBytes,
            int vertCount,
            int idxCount)
        {
            const ulong offsetBasis = 14695981039346656037UL;
            const ulong prime = 1099511628211UL;
            var hash = offsetBasis;
            hash = MixFnvU32(hash, (uint) vertCount, prime);
            hash = MixFnvU32(hash, (uint) idxCount, prime);
            for (var i = 0; i < vertexBytes.Length; i++)
            {
                hash ^= vertexBytes[i];
                hash *= prime;
            }

            for (var i = 0; i < indexBytes.Length; i++)
            {
                hash ^= indexBytes[i];
                hash *= prime;
            }

            return hash;
        }

        private static ulong MixFnvU32(ulong hash, uint value, ulong prime)
        {
            hash ^= (byte) (value & 0xFF);
            hash *= prime;
            hash ^= (byte) ((value >> 8) & 0xFF);
            hash *= prime;
            hash ^= (byte) ((value >> 16) & 0xFF);
            hash *= prime;
            hash ^= (byte) ((value >> 24) & 0xFF);
            hash *= prime;
            return hash;
        }

        private static GeomCacheSlot[] CreateGeomCacheSlots()
        {
            var slots = new GeomCacheSlot[GeomCacheSlotCount + 1];
            for (var i = 1; i <= GeomCacheSlotCount; i++)
                slots[i] = new GeomCacheSlot { Slot = (ushort) i };
            return slots;
        }

        private void ClearGeomCache()
        {
            for (var i = 1; i <= GeomCacheSlotCount; i++)
            {
                var slot = _geomCacheSlots[i];
                slot.Used = false;
                slot.Hash = 0;
                slot.VertCount = 0;
                slot.IdxCount = 0;
                slot.LastUse = 0;
                if (slot.Vertices.Length > 0)
                    slot.Vertices = Array.Empty<byte>();
                if (slot.Indices.Length > 0)
                    slot.Indices = Array.Empty<byte>();
            }

            Array.Clear(_geomSeenTable);
            _geomCacheClock = 0;
        }

        private void RecordShaderSlot(uint shaderId, uint slot, uint textureId)
        {
            if (slot == 0 || slot >= MaxSamplerCount || !_shaders.ContainsKey(shaderId))
                return;
            if (!_observedShaderSlots.TryGetValue(shaderId, out var slots))
            {
                slots = new uint[MaxSamplerCount];
                _observedShaderSlots.Add(shaderId, slots);
            }

            slots[slot] = textureId;
        }

        private WgpuRenderCmd[]? BuildShaderSlotReplay()
        {
            List<WgpuRenderCmd>? replay = null;
            foreach (var (shaderId, slots) in _observedShaderSlots)
            {
                if (!_shaders.ContainsKey(shaderId))
                    continue;
                for (var slot = 1; slot < slots.Length; slot++)
                {
                    var textureId = slots[slot];
                    if (textureId == 0)
                        continue;
                    if (textureId != uint.MaxValue &&
                        !_textures.ContainsKey(textureId) &&
                        !_renderTargets.ContainsKey(textureId))
                    {
                        continue;
                    }

                    replay ??= new List<WgpuRenderCmd>();
                    replay.Add(WgpuRenderCmd.SetTextureSlot(shaderId, (uint) slot, textureId));
                }
            }

            return replay?.ToArray();
        }

        public bool ValidationScopesEnabled
        {
            get => _validationScopes;
            set => _validationScopes = value;
        }

        public void BeginBatchFrame()
        {
            _inBatchFrame = true;
        }

        public void EndBatchFrame()
        {
            _inBatchFrame = false;
        }

        public bool IsBatchFrameActive => _inBatchFrame;
        public long QueueSubmitCount => Interlocked.Read(ref _queueSubmitCount);

        public void PushErrorScope(uint errorFilter = 1)
        {
        }

        public string? PopErrorScope(out uint errorType)
        {
            errorType = 0;
            return null;
        }

        public string? PopErrorScope() => null;
        public void ClearValidationErrors()
        {
        }

        public void CreateSurfaceFromWindowsHwnd(IntPtr hinstance, IntPtr hwnd, uint width, uint height, bool vsync = true)
        {
            if (hwnd == IntPtr.Zero)
                throw new ArgumentException("hwnd must not be zero", nameof(hwnd));
            throw new PlatformNotSupportedException(
                "WebBridge backend does not support native Windows HWND surfaces; use display.renderer=2 for native WebGPU.");
        }

        public void Resize(int width, int height)
        {
            ResizePresentRenderTarget(width, height);
        }

        private void ResizePresentRenderTarget(int width, int height)
        {
            if (width <= 0 || height <= 0)
                return;
            if (_presentRt.Width == width && _presentRt.Height == height)
                return;

            _presentRt.Width = width;
            _presentRt.Height = height;
            _server.SetCanvasSize(width, height);
            if (_presentRt.IsDefinedOn(_activeGeneration))
                _pendingChanges.Add(MakeResizeRt(PresentRenderTargetId, width, height));
        }

        public void SetVSync(bool enabled)
        {
            _vsync = enabled;
        }

        public uint ActivePresentMode => _vsync ? 1u : 3u;

        public bool BeginSurfaceFrame()
        {
            if (_disposed)
                return false;
            if (_inSurfaceFrame)
                return true;
            if (!_server.IsClientReady)
            {
                // Disconnected idle sessions: stay near 0% CPU while waiting for a browser client.
                _server.WaitForWake(50);
                return false;
            }

            if (_server.TryConsumeSnapshotRequest(out var generation))
                SendSnapshot(generation);

            if (_snapshotChunks != null)
            {
                if (!AdvanceSnapshot())
                {
                    _server.WaitForWake(4);
                    return false;
                }
            }

            // Timestamp-based cadence: when ahead of the target interval, wait for the remaining
            // time (or an ACK/input wake) instead of spinning the game loop at ~500 FPS.
            var now = Stopwatch.GetTimestamp();
            if (_nextFrameDeadlineTimestamp != 0 && now < _nextFrameDeadlineTimestamp)
            {
                _server.AddSkippedPacingFrame();
                var remainingMs = (_nextFrameDeadlineTimestamp - now) * 1000.0 / Stopwatch.Frequency;
                _server.WaitForWake(Math.Clamp((int) Math.Ceiling(remainingMs), 1, 16));
                return false;
            }

            // Strict anti-bufferbloat window: cap both frames and bytes in flight so stale
            // frames cannot pile up on a slow tunnel. Always allow sending when nothing is in
            // flight so a single large frame can never deadlock.
            _inFlightLimit = _maxInFlight;
            _server.SetInFlightLimit(_maxInFlight);

            var nextSeq = _frameSeq + 1;
            var framesInFlight = _frameSeq - _server.LastAckedFrameSeq;
            if (framesInFlight >= _maxInFlight ||
                (framesInFlight > 0 && _server.BytesInFlight >= _maxInFlightBytes))
            {
                _server.AddSkippedPacingFrame();
                var waitMs = _server.MsSinceLastAck >= 500.0 ? 50 : 16;
                _server.WaitForWake(waitMs);
                return false;
            }

            _frameSeq = nextSeq;
            _inSurfaceFrame = true;
            _inBatchFrame = false;
            _frameTimeSeconds = 0f;
            _frameRawCmdBytes = 0;
            _frameDeflatedCmdBytes = 0;
            _frameCommands.Clear();
            _nextFrameDeadlineTimestamp = Stopwatch.GetTimestamp() + _targetFrameIntervalTicks;
            return true;
        }

        public void PresentSurface()
        {
            if (!_inSurfaceFrame)
                return;
            _inSurfaceFrame = false;
            _inBatchFrame = false;

            if (!_server.IsClientReady)
            {
                _pendingChanges.Clear();
                _frameCommands.Clear();
                _tailChanges.Clear();
                ClearQueuedTextureDefinitions();
                return;
            }

            FlushUndefinedResources();
            if (_freedLargeBackingBytes >= 32L * 1024 * 1024)
            {
                _freedLargeBackingBytes = 0;
                var wsBefore = Environment.WorkingSet;
                SixLabors.ImageSharp.Configuration.Default.MemoryAllocator.ReleaseRetainedResources();
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                _sawmill.Info(
                    "WebBridge LOH compact after CDN flush: workingSetMb={Before:F1}->{After:F1}",
                    wsBefore / 1048576.0,
                    Environment.WorkingSet / 1048576.0);
            }
            if (_server.ConsumeCursorUpdate(out var cursorShape))
                _pendingChanges.Add(WebBridgeWireUtil.MakeCursorSet((byte) cursorShape));

            var messages = new List<byte[]>(_pendingChanges.Count + _frameCommands.Count + 16);
            messages.AddRange(_pendingChanges);
            _pendingChanges.Clear();

            messages.Add(MakeFrameBegin(_frameSeq, _frameTimeSeconds, _presentRt.Width, _presentRt.Height));
            messages.AddRange(_frameCommands);

            _audioMessages.Clear();
            _server.DrainAudioMessages(_audioMessages);
            messages.AddRange(_audioMessages);

            messages.Add(MakeFramePresent(_frameSeq, PresentRenderTargetId, _blitShaderId, (byte) Math.Clamp(_blitTexSlot, 1, 15)));
            messages.AddRange(_tailChanges);
            _tailChanges.Clear();
            var bundle = WebBridgeWireUtil.BuildBundle(messages);
            if (_server.SupportsBundleDeflate)
            {
                var compressed = CompressBundle(bundle);
                var packet = new byte[5 + compressed.Length];
                packet[0] = WebBridgeMsg.BundleDeflate;
                BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(1), (uint) bundle.Length);
                compressed.CopyTo(packet.AsSpan(5));

                _server.MarkFrameSent(_frameSeq, packet.Length);
                _server.SendPacket(packet);
                _server.Stats.AddFrameSent();
                _server.Stats.AddBundleDeflateFrame();
                _server.Stats.AddCmdBytes(bundle.Length, packet.Length);
            }
            else
            {
                _server.MarkFrameSent(_frameSeq, bundle.Length);
                _server.SendPacket(bundle);
                _server.Stats.AddFrameSent();
                _server.Stats.AddCmdBytes(_frameRawCmdBytes, _frameDeflatedCmdBytes);
            }

            _frameCommands.Clear();
            _audioMessages.Clear();
            Interlocked.Increment(ref _queueSubmitCount);
        }

        private byte[] CompressBundle(byte[] bundle)
        {
            switch (_deflateLevel)
            {
                case "optimal":
                    return WebBridgeWireUtil.DeflateRawOptimal(bundle);
                case "fastest":
                    return WebBridgeWireUtil.DeflateRawFast(bundle);
                default:
                    return bundle.Length <= DeflateAutoOptimalMaxBytes
                        ? WebBridgeWireUtil.DeflateRawOptimal(bundle)
                        : WebBridgeWireUtil.DeflateRawFast(bundle);
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _textures.Clear();
            _server.ResetTexBackingBytes();
            _renderTargets.Clear();
            _shaders.Clear();
            _stencils.Clear();
            _pendingChanges.Clear();
            _tailChanges.Clear();
            _frameCommands.Clear();
            _snapshotChunks = null;
            _sawmill.Debug("WebBridge backend disposed (frames={Frames}, tex={Tex}, shaders={Shaders})",
                _server.Stats.FramesSent, _server.Stats.TexAssets, _server.Stats.ShaderAssets);
        }

        private uint AllocResourceId()
        {
            while (true)
            {
                var id = _nextResourceId++;
                if (id == 0 || id == uint.MaxValue || id == PresentRenderTargetId)
                    continue;
                if (_textures.ContainsKey(id) || _renderTargets.ContainsKey(id) || _shaders.ContainsKey(id))
                    continue;
                return id;
            }
        }

        private uint RewriteRenderTargetHandle(uint handle)
        {
            return handle == 0 ? PresentRenderTargetId : handle;
        }

        private void EnsureReferencedRenderTargets(ReadOnlySpan<WgpuRenderCmd> cmds)
        {
            for (var i = 0; i < cmds.Length; i++)
            {
                var cmd = cmds[i];
                switch (cmd.Opcode)
                {
                    case (uint) WgpuOpcode.RenderTarget:
                        EnsureRtDefinedById(RewriteRenderTargetHandle(cmd.w1));
                        break;
                    case (uint) WgpuOpcode.DrawBatch:
                        EnsureRtDefinedById(cmd.w1);
                        break;
                    case (uint) WgpuOpcode.SetTextureSlot:
                        if (cmd.w3 != uint.MaxValue)
                            EnsureRtDefinedById(cmd.w3);
                        break;
                }
            }
        }

        private void EnsureRtDefinedById(uint id)
        {
            if (!_renderTargets.TryGetValue(id, out var rt))
                return;
            EnsureRtDefined(rt);
        }

        private void MarkTextureReferenced(uint id)
        {
            if (_activeGeneration == 0)
                return;
            if (!_textures.TryGetValue(id, out var tex))
                return;
            if (tex.IsDefinedOn(_activeGeneration) && !tex.NeedsRedefine)
                return;
            if (tex.QueuedForDefine)
                return;
            tex.QueuedForDefine = true;
            _newlyReferencedTextures.Add(tex);
        }

        private void EnsureRtDefined(RenderTargetResource rt)
        {
            if (_activeGeneration == 0)
                return;
            if (rt.IsDefinedOn(_activeGeneration) && !rt.NeedsRedefine)
                return;

            _pendingChanges.Add(MakeDefineRt(rt));
            rt.DefinedGeneration = _activeGeneration;
            rt.NeedsRedefine = false;
            rt.SentWidth = rt.Width;
            rt.SentHeight = rt.Height;
            rt.SentSample = rt.Sample;
        }

        private void FlushUndefinedResources()
        {
            if (_activeGeneration == 0)
                return;

            // Only textures actually referenced by the current frame are defined. Large atlases
            // and lobby art are streamed on demand instead of eagerly in the snapshot.
            FlushQueuedTextureDefinitions(_pendingChanges);

            foreach (var shader in _shaders.Values)
            {
                if (shader.IsDefinedOn(_activeGeneration))
                    continue;
                _pendingChanges.Add(MakeDefineShader(shader));
                shader.DefinedGeneration = _activeGeneration;
            }

            foreach (var stencil in _stencils.Values)
            {
                if (stencil.IsDefinedOn(_activeGeneration))
                    continue;
                _pendingChanges.Add(MakeRegisterStencil(stencil.Key, stencil.State));
                stencil.DefinedGeneration = _activeGeneration;
            }
        }

        private void FlushQueuedTextureDefinitions(List<byte[]> destination)
        {
            if (_newlyReferencedTextures.Count == 0)
                return;

            for (var i = 0; i < _newlyReferencedTextures.Count; i++)
            {
                var tex = _newlyReferencedTextures[i];
                tex.QueuedForDefine = false;
                if (tex.IsDefinedOn(_activeGeneration) && !tex.NeedsRedefine)
                    continue;
                AppendTextureDefinition(destination, tex);
                tex.DefinedGeneration = _activeGeneration;
                tex.NeedsRedefine = false;
                _server.Stats.AddLazyTextureDefined();
            }

            _newlyReferencedTextures.Clear();
        }

        private void ClearQueuedTextureDefinitions()
        {
            for (var i = 0; i < _newlyReferencedTextures.Count; i++)
                _newlyReferencedTextures[i].QueuedForDefine = false;
            _newlyReferencedTextures.Clear();
        }

        private void SendSnapshot(ulong generation)
        {
            _activeGeneration = generation;
            _replayShaderSlots = true;
            _pendingChanges.Clear();
            _tailChanges.Clear();
            _frameCommands.Clear();
            ClearQueuedTextureDefinitions();
            ClearGeomCache();
            _server.ClearAudioMessages();

            var messages = new List<byte[]>(
                _renderTargets.Count + _shaders.Count + _stencils.Count + 8);

            // Textures are intentionally NOT emitted here: they are lazily defined in
            // PresentSurface() when a frame first references them, keeping the cold-join snapshot
            // small (no eager encode/transfer of thousands of atlases and lobby illustrations).
            foreach (var rt in _renderTargets.Values)
            {
                messages.Add(MakeDefineRt(rt));
                rt.DefinedGeneration = generation;
                rt.NeedsRedefine = false;
            }

            foreach (var shader in _shaders.Values)
            {
                messages.Add(MakeDefineShader(shader));
                shader.DefinedGeneration = generation;
            }

            foreach (var stencil in _stencils.Values)
            {
                messages.Add(MakeRegisterStencil(stencil.Key, stencil.State));
                stencil.DefinedGeneration = generation;
            }

            var audioProvider = _server.AudioSnapshotProvider;
            if (audioProvider != null)
            {
                var audioPackets = audioProvider();
                for (var i = 0; i < audioPackets.Count; i++)
                    messages.Add(audioPackets[i]);
            }

            messages.Add(WebBridgeWireUtil.MakeCursorSet((byte) _server.CurrentCursorShape));
            _server.ConsumeCursorUpdate(out _);

            _snapshotChunks = new List<List<byte[]>>((messages.Count + SnapshotChunkMessages - 1) / SnapshotChunkMessages);
            for (var offset = 0; offset < messages.Count; offset += SnapshotChunkMessages)
            {
                var count = Math.Min(SnapshotChunkMessages, messages.Count - offset);
                _snapshotChunks.Add(messages.GetRange(offset, count));
            }

            if (_snapshotChunks.Count == 0)
                _snapshotChunks.Add(new List<byte[]>());

            _snapshotChunkIndex = 0;
            _snapshotLastSendTimestamp = 0;
            _snapshotStartedTimestamp = Stopwatch.GetTimestamp();
            _snapshotMessageCount = messages.Count;
            _snapshotSentBytes = 0;
            _server.ResetAckBaseline(_frameSeq);

            _sawmill.Info(
                "WebBridge snapshot started: generation={Generation}, textures={Textures} (lazy), rts={Rts}, shaders={Shaders}, stencils={Stencils}, messages={Messages}, chunks={Chunks}",
                generation,
                _textures.Count,
                _renderTargets.Count,
                _shaders.Count,
                _stencils.Count,
                messages.Count,
                _snapshotChunks.Count);
        }

        private bool AdvanceSnapshot()
        {
            var chunks = _snapshotChunks;
            if (chunks == null)
                return true;

            if (_snapshotChunkIndex >= chunks.Count)
            {
                FinishSnapshot();
                return true;
            }

            if (_snapshotLastSendTimestamp != 0 &&
                Stopwatch.GetElapsedTime(_snapshotLastSendTimestamp).TotalMilliseconds < SnapshotChunkIntervalMs)
            {
                return false;
            }

            var chunk = chunks[_snapshotChunkIndex++];
            var bundle = WebBridgeWireUtil.BuildBundle(chunk);
            _server.SendPacket(bundle);
            _snapshotSentBytes += bundle.Length;
            _snapshotLastSendTimestamp = Stopwatch.GetTimestamp();

            if (_snapshotChunkIndex >= chunks.Count)
            {
                FinishSnapshot();
                return true;
            }

            return false;
        }

        private void FinishSnapshot()
        {
            var chunks = _snapshotChunks;
            _snapshotChunks = null;
            _snapshotChunkIndex = 0;
            if (chunks == null)
                return;

            var elapsedMs = Stopwatch.GetElapsedTime(_snapshotStartedTimestamp).TotalMilliseconds;
            _sawmill.Info(
                "WebBridge snapshot sent: messages={Messages}, chunks={Chunks}, bytes={Bytes}, elapsedMs={ElapsedMs:F0}",
                _snapshotMessageCount,
                chunks.Count,
                _snapshotSentBytes,
                elapsedMs);
        }

        private static bool IsLowerHex64(string? text)
        {
            if (text == null || text.Length != 64)
                return false;
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (c is >= '0' and <= '9')
                    continue;
                if (c is >= 'a' and <= 'f')
                    continue;
                return false;
            }

            return true;
        }

        private static bool ShouldEncodeLossy(TextureResource tex)
        {
            var name = tex.DebugName;
            if (!string.IsNullOrEmpty(name) &&
                (name.Contains("atlas", StringComparison.OrdinalIgnoreCase) ||
                 name.Contains("rsi", StringComparison.OrdinalIgnoreCase) ||
                 name.Contains("font", StringComparison.OrdinalIgnoreCase) ||
                 name.Contains("tile", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            return tex.Width >= 640 && tex.Height >= 480 &&
                   tex.Width <= 4096 && tex.Height <= 4096;
        }

        private string TexIndexPath(string mode, string rawHashHex)
        {
            var directory = Path.Combine(_server.AssetDir, "tex", ".src-index");
            return Path.Combine(directory, $"{mode}-{rawHashHex}.sha256");
        }

        private static string? TryReadIndexHex(string path)
        {
            try
            {
                if (!File.Exists(path))
                    return null;
                var text = File.ReadAllText(path).Trim();
                return text.Length == 64 ? text : null;
            }
            catch
            {
                return null;
            }
        }

        private static void TryWriteIndexFile(string path, string hex)
        {
            try
            {
                var directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);
                var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
                try
                {
                    File.WriteAllText(temp, hex);
                    File.Move(temp, path, overwrite: true);
                }
                finally
                {
                    try
                    {
                        if (File.Exists(temp))
                            File.Delete(temp);
                    }
                    catch
                    {
                        // Best-effort cleanup.
                    }
                }
            }
            catch
            {
                // The index is a performance optimization only.
            }
        }

        private bool TryResolveCachedCdnWebp(TextureResource tex, ReadOnlySpan<byte> rawRgba, out byte[] rawHash)
        {
            rawHash = SHA256.HashData(rawRgba);
            var rawHex = Convert.ToHexString(rawHash).ToLowerInvariant();
            var lossy = ShouldEncodeLossy(tex);
            var mode = lossy ? "q82" : "l";
            var indexPath = TexIndexPath(mode, rawHex);
            var cachedHex = TryReadIndexHex(indexPath);
            if (!IsLowerHex64(cachedHex))
                return false;
            var cachedPath = Path.Combine(_server.AssetDir, "tex", cachedHex! + ".webp");
            if (!File.Exists(cachedPath))
                return false;

            tex.HasDigest = true;
            tex.Digest = Convert.FromHexString(cachedHex!);
            SetTextureBacking(tex, null);
            tex.BackingIsFull = false;
            tex.BackingDiverged = false;
            tex.PendingCdnEncode = false;
            tex.LastFullHash = rawHash;
            tex.HasLastFullHash = true;
            if (tex.IsDefinedOn(_activeGeneration))
                tex.NeedsRedefine = true;
            _server.Stats.AddTexIndexHit();
            return true;
        }

        private void EncodeCdnWebp(TextureResource tex, ReadOnlySpan<byte> rawRgba)
        {
            var expectedBytes = (long) tex.Width * tex.Height * 4;
            if ((long) rawRgba.Length != expectedBytes || expectedBytes > MaxCdnWebpSourceBytes)
            {
                // Refuse unsafe allocations; fall through to Blank + deflated raw upload.
                tex.PendingCdnEncode = false;
                return;
            }

            if (TryResolveCachedCdnWebp(tex, rawRgba, out var rawHash))
                return;

            var rawHex = Convert.ToHexString(rawHash).ToLowerInvariant();
            var lossy = ShouldEncodeLossy(tex);
            var mode = lossy ? "q82" : "l";
            var indexPath = TexIndexPath(mode, rawHex);

            byte[] webp;
            try
            {
                using var image = Image.LoadPixelData<Rgba32>(rawRgba, tex.Width, tex.Height);
                using var stream = new MemoryStream();
                image.Save(stream, new WebpEncoder
                {
                    FileFormat = lossy ? WebpFileFormatType.Lossy : WebpFileFormatType.Lossless,
                    Quality = lossy ? 82 : 0,
                    Method = WebpEncodingMethod.Fastest,
                });
                webp = stream.ToArray();
            }
            catch (Exception e)
            {
                _sawmill.Warning(
                    "WebBridge: WebP encode failed for {Name} ({Width}x{Height}, lossy={Lossy}): {Error}",
                    tex.DebugName ?? "(unnamed)",
                    tex.Width,
                    tex.Height,
                    lossy,
                    e.Message);
                tex.PendingCdnEncode = false;
                return;
            }

            var (hash, hex) = _server.WriteAsset("tex", "webp", webp);
            TryWriteIndexFile(indexPath, hex);
            if (lossy)
                _server.Stats.AddLossyTextureEncoded();
            else
                _server.Stats.AddLosslessTextureEncoded();

            tex.HasDigest = true;
            tex.Digest = hash;
            SetTextureBacking(tex, null);
            tex.BackingIsFull = false;
            tex.BackingDiverged = false;
            tex.PendingCdnEncode = false;
            tex.LastFullHash = rawHash;
            tex.HasLastFullHash = true;
            if (tex.IsDefinedOn(_activeGeneration))
                tex.NeedsRedefine = true;
        }

        private void AppendTextureSubUpdate(
            TextureResource tex,
            int x,
            int y,
            int width,
            int height,
            ReadOnlySpan<byte> rawTight)
        {
            var rawEncoding = _server.SupportsBundleDeflate && _inSurfaceFrame;
            var message = MakeUpdateTextureSub(tex.Id, x, y, width, height, (byte) tex.Format, rawTight, rawEncoding);
            if (_inSurfaceFrame)
                _frameCommands.Add(message);
            else
                _pendingChanges.Add(message);
        }

        private static byte[] ExtractRows(ReadOnlySpan<byte> pixels, int pitch, int rowBytes, int height)
        {
            var result = new byte[rowBytes * height];
            for (var row = 0; row < height; row++)
            {
                pixels.Slice(row * pitch, rowBytes).CopyTo(result.AsSpan(row * rowBytes, rowBytes));
            }

            return result;
        }

        private static int BytesPerPixel(WgpuTextureFormat format)
        {
            return format switch
            {
                WgpuTextureFormat.Rgba32 or WgpuTextureFormat.Rgba32Srgb => 4,
                WgpuTextureFormat.Rgba16F => 8,
                _ => 1,
            };
        }

        private static bool IsLargeRgba(TextureResource tex)
        {
            return tex.Format is WgpuTextureFormat.Rgba32 or WgpuTextureFormat.Rgba32Srgb &&
                   (long) tex.Width * tex.Height >= 256;
        }

        private void SetTextureBacking(TextureResource tex, byte[]? next)
        {
            var previous = tex.Backing?.Length ?? 0;
            var updated = next?.Length ?? 0;
            tex.Backing = next;
            if (next == null && previous >= 4 * 1024 * 1024)
                _freedLargeBackingBytes += previous;
            if (updated != previous)
                _server.AddTexBackingBytes(updated - previous);
        }

        private void SetBacking(TextureResource tex, ReadOnlySpan<byte> raw)
        {
            var needed = tex.Width * tex.Height * BytesPerPixel(tex.Format);
            if (tex.Backing == null || tex.Backing.Length != needed)
                SetTextureBacking(tex, new byte[needed]);
            if (raw.Length <= needed)
                raw.CopyTo(tex.Backing);
            tex.BackingIsFull = true;
        }

        private byte[]? EnsureBackingForUpdate(TextureResource tex)
        {
            var needed = tex.Width * tex.Height * BytesPerPixel(tex.Format);
            if (tex.Backing != null && tex.Backing.Length == needed && tex.BackingIsFull)
                return tex.Backing;

            byte[] backing;
            if (tex.HasDigest && tex.Format is WgpuTextureFormat.Rgba32 or WgpuTextureFormat.Rgba32Srgb)
            {
                backing = new byte[needed];
                try
                {
                    var path = Path.Combine(_server.AssetDir, "tex", Convert.ToHexString(tex.Digest!).ToLowerInvariant() + ".webp");
                    using var image = Image.Load<Rgba32>(path);
                    if (image.Width == tex.Width && image.Height == tex.Height)
                    {
                        var pixels = image.GetPixelSpan();
                        MemoryMarshal.AsBytes(pixels).CopyTo(backing);
                    }
                }
                catch
                {
                    // If the asset cannot be decoded, zero backing is still a valid blank base.
                }
            }
            else
            {
                backing = new byte[needed];
            }

            SetTextureBacking(tex, backing);
            tex.BackingIsFull = true;
            return backing;
        }

        private void AppendTextureDefinition(List<byte[]> destination, TextureResource tex)
        {
            var filter = (byte) tex.Sample.Filter;
            var wrap = (byte) tex.Sample.WrapMode;
            var format = (byte) tex.Format;

            if (tex.InlineOnly)
            {
                var blank = new WireWriter(4 + 2 + 2 + 1 + 1 + 1 + 1);
                blank.U8(WebBridgeMsg.DefineTexture);
                blank.U32(tex.Id);
                blank.U16((ushort) tex.Width);
                blank.U16((ushort) tex.Height);
                blank.U8(format);
                blank.U8(filter);
                blank.U8(wrap);
                blank.U8(WebBridgeTextureDelivery.Blank);
                destination.Add(blank.ToArray());

                tex.PendingCdnEncode = false;
                tex.BackingDiverged = true;
                if (tex.Backing != null && tex.BackingIsFull &&
                    tex.Backing.Length == tex.Width * tex.Height * BytesPerPixel(tex.Format))
                {
                    destination.Add(MakeUpdateTextureSub(
                        tex.Id,
                        0,
                        0,
                        tex.Width,
                        tex.Height,
                        format,
                        tex.Backing));
                }

                return;
            }

            if (tex.PendingCdnEncode && tex.Backing != null && tex.BackingIsFull &&
                tex.Backing.Length == tex.Width * tex.Height * BytesPerPixel(tex.Format))
            {
                EncodeCdnWebp(tex, tex.Backing);
            }

            if (tex.HasDigest && tex.Digest != null)
            {
                var writer = new WireWriter(4 + 2 + 2 + 1 + 1 + 1 + 1 + 32);
                writer.U8(WebBridgeMsg.DefineTexture);
                writer.U32(tex.Id);
                writer.U16((ushort) tex.Width);
                writer.U16((ushort) tex.Height);
                writer.U8(format);
                writer.U8(filter);
                writer.U8(wrap);
                writer.U8(WebBridgeTextureDelivery.CdnWebp);
                writer.Bytes(tex.Digest);
                destination.Add(writer.ToArray());

                if (tex.BackingDiverged && tex.Backing != null &&
                    tex.Backing.Length == tex.Width * tex.Height * BytesPerPixel(tex.Format))
                {
                    destination.Add(MakeUpdateTextureSub(
                        tex.Id,
                        0,
                        0,
                        tex.Width,
                        tex.Height,
                        format,
                        tex.Backing));
                }

                return;
            }

            if (tex.Backing != null && tex.BackingIsFull &&
                tex.Backing.Length == tex.Width * tex.Height * BytesPerPixel(tex.Format))
            {
                if (IsLargeRgba(tex))
                {
                    var blank = new WireWriter(4 + 2 + 2 + 1 + 1 + 1 + 1);
                    blank.U8(WebBridgeMsg.DefineTexture);
                    blank.U32(tex.Id);
                    blank.U16((ushort) tex.Width);
                    blank.U16((ushort) tex.Height);
                    blank.U8(format);
                    blank.U8(filter);
                    blank.U8(wrap);
                    blank.U8(WebBridgeTextureDelivery.Blank);
                    destination.Add(blank.ToArray());

                    destination.Add(MakeUpdateTextureSub(
                        tex.Id,
                        0,
                        0,
                        tex.Width,
                        tex.Height,
                        format,
                        tex.Backing));
                    return;
                }

                var writer = new WireWriter(4 + 2 + 2 + 1 + 1 + 1 + 1 + 4 + tex.Backing.Length);
                writer.U8(WebBridgeMsg.DefineTexture);
                writer.U32(tex.Id);
                writer.U16((ushort) tex.Width);
                writer.U16((ushort) tex.Height);
                writer.U8(format);
                writer.U8(filter);
                writer.U8(wrap);
                writer.U8(WebBridgeTextureDelivery.InlineRaw);
                writer.U32((uint) tex.Backing.Length);
                writer.Bytes(tex.Backing);
                destination.Add(writer.ToArray());
                return;
            }

            var blankWriter = new WireWriter(4 + 2 + 2 + 1 + 1 + 1 + 1);
            blankWriter.U8(WebBridgeMsg.DefineTexture);
            blankWriter.U32(tex.Id);
            blankWriter.U16((ushort) tex.Width);
            blankWriter.U16((ushort) tex.Height);
            blankWriter.U8(format);
            blankWriter.U8(filter);
            blankWriter.U8(wrap);
            blankWriter.U8(WebBridgeTextureDelivery.Blank);
            destination.Add(blankWriter.ToArray());
        }

        private byte[] MakeDefineRt(RenderTargetResource rt)
        {
            var writer = new WireWriter(4 + 2 + 2 + 6);
            writer.U8(WebBridgeMsg.DefineRt);
            writer.U32(rt.Id);
            writer.U16((ushort) rt.Width);
            writer.U16((ushort) rt.Height);
            writer.U8((byte) rt.Format);
            writer.U8(rt.DepthStencil ? (byte) 1 : (byte) 0);
            writer.U8((byte) rt.Sample.Filter);
            writer.U8((byte) rt.Sample.WrapMode);
            return writer.ToArray();
        }

        private static byte[] MakeResizeRt(uint rtId, int width, int height)
        {
            var writer = new WireWriter(12);
            writer.U8(WebBridgeMsg.ResizeRt);
            writer.U32(rtId);
            writer.U16((ushort) width);
            writer.U16((ushort) height);
            return writer.ToArray();
        }

        private static byte[] MakeDisposeRt(uint rtId)
        {
            var writer = new WireWriter(5);
            writer.U8(WebBridgeMsg.DisposeRt);
            writer.U32(rtId);
            return writer.ToArray();
        }

        private static byte[] MakeDisposeTexture(uint texId)
        {
            var writer = new WireWriter(5);
            writer.U8(WebBridgeMsg.DisposeTexture);
            writer.U32(texId);
            return writer.ToArray();
        }

        private static byte[] MakeDefineShader(ShaderResource shader)
        {
            var writer = new WireWriter(4 + 1 + 2 + 1 + 32);
            writer.U8(WebBridgeMsg.DefineShader);
            writer.U32(shader.Id);
            writer.U8((byte) shader.SamplerCount);
            writer.U16((ushort) shader.UserUniformSize);
            writer.U8(WebBridgeShaderDelivery.CdnWgsl);
            writer.Bytes(shader.Digest);
            return writer.ToArray();
        }

        private static byte[] MakeRegisterStencil(uint stencilKey, WgpuStencilState state)
        {
            var writer = new WireWriter(4 + 6);
            writer.U8(WebBridgeMsg.RegisterStencil);
            writer.U32(stencilKey);
            writer.U8((byte) state.Compare);
            writer.U8((byte) state.PassOp);
            writer.U8((byte) state.FailOp);
            writer.U8((byte) state.DepthFailOp);
            writer.U8(state.ReadMask);
            writer.U8(state.WriteMask);
            return writer.ToArray();
        }

        private static byte[] MakeUpdateTextureSub(
            uint texId,
            int x,
            int y,
            int width,
            int height,
            byte format,
            ReadOnlySpan<byte> raw,
            bool rawEncoding = false)
        {
            if (rawEncoding)
            {
                var plain = new WireWriter(4 + 2 + 2 + 2 + 2 + 1 + 1 + 4 + raw.Length);
                plain.U8(WebBridgeMsg.UpdateTextureSub);
                plain.U32(texId);
                plain.U16((ushort) x);
                plain.U16((ushort) y);
                plain.U16((ushort) width);
                plain.U16((ushort) height);
                plain.U8(format);
                plain.U8(0); // raw encoding (outer 0x1D bundle deflate compresses the frame)
                plain.U32((uint) raw.Length);
                plain.Bytes(raw);
                return plain.ToArray();
            }

            var compressed = WebBridgeWireUtil.DeflateRaw(raw);
            var writer = new WireWriter(4 + 2 + 2 + 2 + 2 + 1 + 1 + 4 + compressed.Length);
            writer.U8(WebBridgeMsg.UpdateTextureSub);
            writer.U32(texId);
            writer.U16((ushort) x);
            writer.U16((ushort) y);
            writer.U16((ushort) width);
            writer.U16((ushort) height);
            writer.U8(format);
            writer.U8(2); // deflate-raw encoding
            writer.U32((uint) compressed.Length);
            writer.Bytes(compressed);
            return writer.ToArray();
        }

        private static byte[] MakeCopyTexture(uint srcId, uint dstId)
        {
            var writer = new WireWriter(9);
            writer.U8(WebBridgeMsg.CopyTexture);
            writer.U32(srcId);
            writer.U32(dstId);
            return writer.ToArray();
        }

        private static byte[] MakeFrameBegin(uint frameSeq, float timeSeconds, int canvasW, int canvasH)
        {
            var writer = new WireWriter(13);
            writer.U8(WebBridgeMsg.FrameBegin);
            writer.U32(frameSeq);
            writer.F32(timeSeconds);
            writer.U16((ushort) Math.Clamp(canvasW, 1, ushort.MaxValue));
            writer.U16((ushort) Math.Clamp(canvasH, 1, ushort.MaxValue));
            return writer.ToArray();
        }

        private static byte[] MakeFramePresent(uint frameSeq, uint mainRtId, uint blitShaderId, byte blitTexSlot)
        {
            var writer = new WireWriter(14);
            writer.U8(WebBridgeMsg.FramePresent);
            writer.U32(frameSeq);
            writer.U32(mainRtId);
            writer.U32(blitShaderId);
            writer.U8(blitTexSlot);
            return writer.ToArray();
        }

        private sealed class TextureResource
        {
            public uint Id;
            public int Width;
            public int Height;
            public WgpuTextureFormat Format;
            public WgpuSampleParams Sample;
            public ulong DefinedGeneration;
            public bool NeedsRedefine;
            public bool HasDigest;
            public byte[]? Digest;
            public byte[]? Backing;
            public bool BackingIsFull;
            public bool BackingDiverged;
            public bool PendingCdnEncode;
            public bool InlineOnly;
            public bool QueuedForDefine;
            public string? DebugName;
            public byte[]? LastFullHash;
            public bool HasLastFullHash;

            public bool IsDefinedOn(ulong generation)
            {
                return generation != 0 && DefinedGeneration == generation;
            }
        }

        private sealed class RenderTargetResource
        {
            public uint Id;
            public int Width;
            public int Height;
            public WgpuRenderTargetFormat Format;
            public bool DepthStencil;
            public WgpuSampleParams Sample;
            public ulong DefinedGeneration;
            public bool NeedsRedefine;
            public int SentWidth;
            public int SentHeight;
            public WgpuSampleParams SentSample;

            public bool IsDefinedOn(ulong generation)
            {
                return generation != 0 && DefinedGeneration == generation;
            }
        }

        private sealed class ShaderResource
        {
            public uint Id;
            public int SamplerCount;
            public int UserUniformSize;
            public byte[] Digest = Array.Empty<byte>();
            public byte[] PersistentUniform = Array.Empty<byte>();
            public ulong DefinedGeneration;

            public bool IsDefinedOn(ulong generation)
            {
                return generation != 0 && DefinedGeneration == generation;
            }
        }

        private sealed class StencilResource
        {
            public uint Key;
            public WgpuStencilState State;
            public ulong DefinedGeneration;

            public bool IsDefinedOn(ulong generation)
            {
                return generation != 0 && DefinedGeneration == generation;
            }
        }

        private sealed class GeomCacheSlot
        {
            public ushort Slot;
            public bool Used;
            public ulong Hash;
            public int VertCount;
            public int IdxCount;
            public byte[] Vertices = Array.Empty<byte>();
            public byte[] Indices = Array.Empty<byte>();
            public long LastUse;
        }
    }
}
