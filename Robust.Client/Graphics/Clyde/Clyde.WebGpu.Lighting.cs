using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using Goob.WgpuBackend;
using Robust.Client.GameObjects;
using Robust.Client.ResourceManagement;
using Robust.Shared;
using Robust.Shared.Enums;
using Robust.Shared.GameObjects;
using Robust.Shared.Graphics;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Utility;
using WgpuVertex = Goob.WgpuBackend.Vertex2D;
using ClearBufferMask = OpenToolkit.Graphics.OpenGL4.ClearBufferMask;
using Color = Robust.Shared.Maths.Color;

namespace Robust.Client.Graphics.Clyde
{
    internal sealed partial class Clyde
    {
        private const int WgpuLitQuadVertexCount = 4;
        private const int WgpuLitQuadIndexCount = 6;

        private static readonly WgpuVertex[] WgpuLitQuadVertices =
        {
            new(1f, 0f, 1f, 1f, 0f, 0f, 1f, 1f, 1f, 1f),
            new(0f, 0f, 0f, 1f, 0f, 0f, 1f, 1f, 1f, 1f),
            new(1f, 1f, 1f, 0f, 0f, 0f, 1f, 1f, 1f, 1f),
            new(0f, 1f, 0f, 0f, 0f, 0f, 1f, 1f, 1f, 1f),
        };

        private static readonly uint[] WgpuLitQuadIndices = { 0, 1, 2, 2, 1, 3 };

        private Goob.Lighting.LightingCoreNative? _lightingCore;
        private uint _wgpuFovTextureNearest;
        private uint _wgpuFovTextureLinear;
        private uint _wgpuShadowTexture;
        private int _wgpuShadowTextureHeight;
        private ClydeTexture? _wgpuFovDebugTexture;
        private byte[] _wgpuFovClearBytes = Array.Empty<byte>();

        private float[] _wgpuSegmentScratch = Array.Empty<float>();
        private WgpuVertex[] _wgpuWallMaskVertices = Array.Empty<WgpuVertex>();
        private uint[] _wgpuWallMaskIndices = Array.Empty<uint>();
        private int _wgpuWallMaskVertexCount;
        private int _wgpuWallMaskIndexCount;
        private ulong _wgpuWallMaskGeomHash;
        private bool _wgpuWallMaskGeomHashValid;

        private readonly List<WgpuVertex> _wgpuLightVertices = new(1024);
        private readonly List<uint> _wgpuLightIndices = new(2048);
        private readonly List<WgpuRenderCmd> _wgpuLightCmds = new(128);
        private readonly List<float> _wgpuLightProjView = new(48);
        private byte[] _wgpuLightUniformBlob = new byte[64 * 1024];
        private int _wgpuLightUniformBlobUsed;

        private const long WgpuLightingWarnIntervalMs = 5000;

        // Occluder segment hash of the active WebGPU segment table (0 B/frame).
        private ulong _wgpuOccluderHash;
        private bool _wgpuOccluderHashValid;

        // FOV row cache: skip both rasterization and GPU uploads when unchanged.
        private ulong _wgpuFovCacheOccluderHash;
        private int _wgpuFovCacheEyeXBits;
        private int _wgpuFovCacheEyeYBits;
        private int _wgpuFovCacheMaxDistBits;
        private bool _wgpuFovCacheValid;
        private bool _wgpuFovClearUploaded;
        private long _wgpuFovWarnLastTick;
        private int _wgpuFovWarnLastRc;
        private int _wgpuFovWarnSuppressed;

        // Shadow atlas row cache: reuse unchanged RGBA8 rows and upload only dirty lights.
        private float[] _wgpuShadowLightCache = Array.Empty<float>();
        private byte[] _wgpuShadowAtlasCache = Array.Empty<byte>();
        private ulong[] _wgpuShadowRowKeys = Array.Empty<ulong>();
        private bool[] _wgpuShadowRowValid = Array.Empty<bool>();
        private bool[] _wgpuShadowRowDirty = Array.Empty<bool>();
        private long _wgpuShadowWarnLastTick;
        private int _wgpuShadowWarnLastRc;
        private int _wgpuShadowWarnSuppressed;

        private void InitLightingWebGpu()
        {
            if (_wgpuBackend == null)
                return;

            _cfg.OnValueChanged(CVars.MaxLightRadius, val => { _maxLightRadius = val; }, true);

            try
            {
                LoadWgpuLightingShaders();
                EnsureLightingCoreLibraryPath();

                _lightingCore = new Goob.Lighting.LightingCoreNative(
                    maskCapacity: 16,
                    segmentCapacity: Math.Max(4096, _maxOccluders * 8),
                    lightCapacity: Math.Max(64, _maxShadowcastingLights),
                    mapWidth: ShadowMapSize,
                    fovMapWidth: FovMapSize);

                var backend = _wgpuBackend;
                _wgpuFovTextureNearest = backend.CreateTexture(
                    FovMapSize,
                    2,
                    WgpuTextureFormat.Rgba32,
                    new WgpuSampleParams(WgpuFilter.Nearest, WgpuWrapMode.Repeat));
                _wgpuFovTextureLinear = backend.CreateTexture(
                    FovMapSize,
                    2,
                    WgpuTextureFormat.Rgba32,
                    new WgpuSampleParams(WgpuFilter.Linear, WgpuWrapMode.Repeat));
                _wgpuFovClearBytes = new byte[FovMapSize * 2 * 4];
                Array.Fill(_wgpuFovClearBytes, (byte) 255);
                backend.SetSubImage(_wgpuFovTextureNearest, 0, 0, FovMapSize, 2, _wgpuFovClearBytes);
                backend.SetSubImage(_wgpuFovTextureLinear, 0, 0, FovMapSize, 2, _wgpuFovClearBytes);
                _wgpuFovClearUploaded = true;
                _wgpuFovCacheValid = false;
                _wgpuOccluderHashValid = false;
                InvalidateWgpuShadowRowCache();

                _wgpuFovDebugTexture = GenTextureWebGpu(
                    _wgpuFovTextureNearest,
                    new Vector2i(FovMapSize, 2),
                    false,
                    "wgpu-fov-nearest",
                    TexturePixelType.Generic,
                    (long) FovMapSize * 2 * 4);

                // Publish IClydeViewport.FovRenderTarget in WebGPU: a RenderTexture backed by the
                // already-created FOV texture handle (nostage GL framebuffer needed). Registered in
                // _renderTargets so RtToLoaded/overlays see a complete target. Teardown is handled
                // once by _wgpuFovDebugTexture/_wgpuFovTextureNearest in DisposeWgpuLightingResources.
                var fovSize = new Vector2i(FovMapSize, 2);
                var fovHandle = AllocRid();
                var fovRenderTarget = new RenderTexture(fovSize, _wgpuFovDebugTexture, this, fovHandle);
                _renderTargets[fovHandle] = new LoadedRenderTarget
                {
                    IsWindow = false,
                    WgpuRtId = _wgpuFovTextureNearest,
                    Size = fovSize,
                    IsSrgb = false,
                    FlipY = false,
                    FramebufferHandle = default,
                    DepthStencilHandle = default,
                    TextureHandle = _wgpuFovDebugTexture.TextureId,
                    MemoryPressure = (long) FovMapSize * 2 * 4,
                    ColorFormat = RenderTargetColorFormat.Rgba8,
                    SampleParameters = new TextureSampleParameters { WrapMode = TextureWrapMode.Repeat },
                    Instance = new WeakReference<RenderTargetBase>(fovRenderTarget),
                    Name = nameof(_fovRenderTarget),
                };
                _fovRenderTarget = fovRenderTarget;

                _wgpuShadowTextureHeight = Math.Max(1, _maxShadowcastingLights);
                _wgpuShadowTexture = backend.CreateTexture(
                    ShadowMapSize,
                    _wgpuShadowTextureHeight,
                    WgpuTextureFormat.Rgba32,
                    new WgpuSampleParams(WgpuFilter.Linear, WgpuWrapMode.Repeat));

                _wgpuSegmentScratch = new float[Math.Max(4096, _maxOccluders * 8) * 4];
                _wgpuWallMaskVertices = Array.Empty<WgpuVertex>();
                _wgpuWallMaskIndices = Array.Empty<uint>();
                _wgpuWallMaskVertexCount = 0;
                _wgpuWallMaskIndexCount = 0;
                _wgpuWallMaskGeomHash = 0;
                _wgpuWallMaskGeomHashValid = false;

                _shadowRenderTargetCanInitializeSafely = true;

                _clydeSawmill.Info(
                    "WebGPU lighting initialized: abi={AbiVersion}, segmentCapacity={SegmentCapacity}, lightCapacity={LightCapacity}, shadowMap={ShadowMap}x{ShadowHeight}, fovMap={FovMap}x2, softShadows={SoftShadows}",
                    _lightingCore.AbiVersion,
                    _lightingCore.SegmentCapacity,
                    _lightingCore.LightCapacity,
                    ShadowMapSize,
                    _wgpuShadowTextureHeight,
                    FovMapSize,
                    _enableSoftShadows);
            }
            catch (Exception e)
            {
                _clydeSawmill.Error("WebGPU lighting initialization failed: {0}", e);
                DisposeWgpuLightingResources();
            }
        }

        private static void EnsureLightingCoreLibraryPath()
        {
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LIGHTING_CORE_LIB")))
                return;

            if (File.Exists(DefaultLightingCoreLibraryPath))
                Environment.SetEnvironmentVariable("LIGHTING_CORE_LIB", DefaultLightingCoreLibraryPath);
        }

        private void LoadWgpuLightingShaders()
        {
            var debugShader = _resourceCache.GetResource<ShaderSourceResource>("/Shaders/Internal/depth-debug.swsl");
            _fovDebugShaderInstance = (ClydeShaderInstance) InstanceShader(debugShader);

            ClydeHandle LoadShaderHandle(string path)
            {
                return _resourceCache.GetResource<ShaderSourceResource>(path).ClydeHandle;
            }

            _lightSoftShaderHandle = LoadShaderHandle("/Shaders/Internal/light-soft.swsl");
            _lightHardShaderHandle = LoadShaderHandle("/Shaders/Internal/light-hard.swsl");
            _fovShaderHandle = LoadShaderHandle("/Shaders/Internal/fov.swsl");
            _fovLightShaderHandle = LoadShaderHandle("/Shaders/Internal/fov-lighting.swsl");
            _wallBleedBlurShaderHandle = LoadShaderHandle("/Shaders/Internal/wall-bleed-blur.swsl");
            _lightBlurShaderHandle = LoadShaderHandle("/Shaders/Internal/light-blur.swsl");
            _mergeWallLayerShaderHandle = LoadShaderHandle("/Shaders/Internal/wall-merge.swsl");

        }

        private void DisposeWgpuLightingResources()
        {
            _lightingCore?.Dispose();
            _lightingCore = null;

            // Drop the FOV RenderTexture registration before the underlying texture teardown;
            // do NOT call Dispose()/DeleteRenderTexture (it would try to release the shared
            // texture handle as a render target and double-dispose it).
            if (_fovRenderTarget != null)
            {
                _renderTargets.Remove(_fovRenderTarget.Handle);
                _fovRenderTarget = null!;
            }

            if (_wgpuFovDebugTexture != null)
            {
                DeleteTexture(_wgpuFovDebugTexture.TextureId);
                _wgpuFovDebugTexture = null;
                _wgpuFovTextureNearest = 0;
            }
            else if (_wgpuFovTextureNearest != 0)
            {
                _wgpuBackend?.DisposeTexture(_wgpuFovTextureNearest);
                _wgpuFovTextureNearest = 0;
            }

            if (_wgpuFovTextureLinear != 0)
            {
                _wgpuBackend?.DisposeTexture(_wgpuFovTextureLinear);
                _wgpuFovTextureLinear = 0;
            }

            if (_wgpuShadowTexture != 0)
            {
                _wgpuBackend?.DisposeTexture(_wgpuShadowTexture);
                _wgpuShadowTexture = 0;
            }

            _wgpuShadowTextureHeight = 0;
            _wgpuWallMaskVertexCount = 0;
            _wgpuWallMaskIndexCount = 0;
            _wgpuWallMaskGeomHash = 0;
            _wgpuWallMaskGeomHashValid = false;
            _wgpuFovCacheValid = false;
            _wgpuFovClearUploaded = false;
            _wgpuOccluderHashValid = false;
            InvalidateWgpuShadowRowCache();
        }

        private void RegenWgpuShadowTexture(int newHeight)
        {
            var backend = _wgpuBackend;
            if (backend == null)
                return;

            var height = Math.Max(1, newHeight);
            if (_wgpuShadowTextureHeight == height && _wgpuShadowTexture != 0)
            {
                _lightingCore?.EnsureLightCapacity(height);
                return;
            }

            if (_wgpuShadowTexture != 0)
            {
                backend.DisposeTexture(_wgpuShadowTexture);
                _wgpuShadowTexture = 0;
            }

            _wgpuShadowTextureHeight = height;
            _wgpuShadowTexture = backend.CreateTexture(
                ShadowMapSize,
                height,
                WgpuTextureFormat.Rgba32,
                new WgpuSampleParams(WgpuFilter.Linear, WgpuWrapMode.Repeat));
            InvalidateWgpuShadowRowCache();
            _lightingCore?.EnsureLightCapacity(height);
        }

        private void EnsureWgpuShadowCacheCapacity(int rows)
        {
            if (_wgpuShadowRowKeys.Length >= rows)
                return;

            var newCapacity = Math.Max(Math.Max(rows, 64), _wgpuShadowRowKeys.Length * 2);
            _wgpuShadowLightCache = new float[newCapacity * 3];
            _wgpuShadowAtlasCache = new byte[newCapacity * ShadowMapSize * 4];
            _wgpuShadowRowKeys = new ulong[newCapacity];
            _wgpuShadowRowValid = new bool[newCapacity];
            _wgpuShadowRowDirty = new bool[newCapacity];
        }

        private void InvalidateWgpuShadowRowCache()
        {
            if (_wgpuShadowRowValid.Length > 0)
                Array.Clear(_wgpuShadowRowValid, 0, _wgpuShadowRowValid.Length);
            if (_wgpuShadowRowKeys.Length > 0)
                Array.Clear(_wgpuShadowRowKeys, 0, _wgpuShadowRowKeys.Length);
        }

        private static ulong HashWgpuFloats(ReadOnlySpan<float> data)
        {
            ReadOnlySpan<uint> bits = MemoryMarshal.Cast<float, uint>(data);
            ulong h = 14695981039346656037UL;
            for (var i = 0; i < bits.Length; i++)
            {
                h ^= bits[i];
                h *= 1099511628211UL;
                h ^= h >> 32;
            }
            h ^= (ulong) data.Length;
            h *= 1099511628211UL;
            return h;
        }

        private static ulong HashWgpuLightKey(ulong occlusionHash, float cx, float cy, float radius)
        {
            ulong h = occlusionHash;
            h = (h ^ (uint) BitConverter.SingleToInt32Bits(cx)) * 1099511628211UL;
            h = (h ^ (uint) BitConverter.SingleToInt32Bits(cy)) * 1099511628211UL;
            h = (h ^ (uint) BitConverter.SingleToInt32Bits(radius)) * 1099511628211UL;
            return h ^ (h >> 32);
        }

        private void WarnWgpuFovFailure(int rc)
        {
            var now = Environment.TickCount64;
            if (_wgpuFovWarnLastTick != 0 &&
                _wgpuFovWarnLastRc == rc &&
                now - _wgpuFovWarnLastTick < WgpuLightingWarnIntervalMs)
            {
                _wgpuFovWarnSuppressed++;
                return;
            }

            var suppressed = _wgpuFovWarnSuppressed;
            _wgpuFovWarnLastTick = now;
            _wgpuFovWarnLastRc = rc;
            _wgpuFovWarnSuppressed = 0;
            if (_clydeSawmill != null)
            {
                _clydeSawmill.Warning(
                    "WebGPU lighting: RasterizeFovDualRow failed rc={0} (suppressed {1} repeats)",
                    rc,
                    suppressed);
            }
        }

        private void WarnWgpuShadowAtlasFailure(int rc)
        {
            var now = Environment.TickCount64;
            if (_wgpuShadowWarnLastTick != 0 &&
                _wgpuShadowWarnLastRc == rc &&
                now - _wgpuShadowWarnLastTick < WgpuLightingWarnIntervalMs)
            {
                _wgpuShadowWarnSuppressed++;
                return;
            }

            var suppressed = _wgpuShadowWarnSuppressed;
            _wgpuShadowWarnLastTick = now;
            _wgpuShadowWarnLastRc = rc;
            _wgpuShadowWarnSuppressed = 0;
            if (_clydeSawmill != null)
            {
                _clydeSawmill.Warning(
                    "WebGPU lighting: RasterizeShadowAtlasCulled failed rc={0} (suppressed {1} repeats)",
                    rc,
                    suppressed);
            }
        }

        private void FlushRenderQueueIfNeeded()
        {
            if (_queuedRenderCommands.Count != 0 || BatchVertexIndex != 0 || _batchMetaData.HasValue)
            {
                FlushRenderQueue();
                return;
            }

            DrawSetModelTransform(Matrix3x2.Identity);
            _queuedShaderInstance = _defaultShader;
            _queuedScreenUvRect = DefaultScreenUvRect;
            SetScissorFull(null);
        }

        private void CaptureWgpuWallMask(ReadOnlySpan<Vector2> vertices, ReadOnlySpan<ushort> indices)
        {
            _wgpuWallMaskVertexCount = vertices.Length;
            _wgpuWallMaskIndexCount = indices.Length;

            if (_wgpuWallMaskVertices.Length < vertices.Length)
                _wgpuWallMaskVertices = new WgpuVertex[vertices.Length];
            if (_wgpuWallMaskIndices.Length < indices.Length)
                _wgpuWallMaskIndices = new uint[indices.Length];

            var geomHash = 0xCBF29CE484222325UL;
            for (var i = 0; i < vertices.Length; i++)
            {
                var v = vertices[i];
                _wgpuWallMaskVertices[i] = new WgpuVertex(v.X, v.Y, 0f, 0f, 0f, 0f, 1f, 1f, 1f, 1f);
                var xy = ((ulong) BitConverter.SingleToUInt32Bits(v.X) << 32) |
                         BitConverter.SingleToUInt32Bits(v.Y);
                geomHash = WgpuCacheMix(geomHash, xy);
            }

            for (var i = 0; i < indices.Length; i++)
            {
                _wgpuWallMaskIndices[i] = indices[i];
                geomHash = WgpuCacheMix(geomHash, indices[i]);
            }

            geomHash = WgpuCacheMix(
                geomHash,
                ((ulong) (uint) vertices.Length << 32) | (uint) indices.Length);
            _wgpuWallMaskGeomHash = geomHash;
            _wgpuWallMaskGeomHashValid = true;
        }

        private static ulong WgpuCacheMix(ulong hash, ulong value)
        {
            unchecked
            {
                hash ^= value;
                hash *= 0xBF58476D1CE4E5B9UL;
                hash ^= hash >> 27;
                hash *= 0x94D049BB133111EBUL;
                hash ^= hash >> 31;
                return hash;
            }
        }

        private static ulong ComputeWgpuWallMaskCacheKey(
            ulong occluderHash,
            bool occluderHashValid,
            int vertexCount,
            int indexCount,
            ulong geomHash,
            bool geomHashValid,
            in Matrix3x2 proj,
            in Matrix3x2 view,
            uint targetRtId,
            int targetWidth,
            int targetHeight,
            uint shaderId)
        {
            var h = 0xCBF29CE484222325UL;
            h = WgpuCacheMix(h, occluderHash);
            h = WgpuCacheMix(h, occluderHashValid ? 1UL : 0UL);
            h = WgpuCacheMix(h, ((ulong) (uint) vertexCount << 32) | (uint) indexCount);
            h = WgpuCacheMix(h, geomHash);
            h = WgpuCacheMix(h, geomHashValid ? 1UL : 0UL);
            h = WgpuCacheMix(h,
                ((ulong) BitConverter.SingleToUInt32Bits(proj.M11) << 32) |
                BitConverter.SingleToUInt32Bits(proj.M12));
            h = WgpuCacheMix(h,
                ((ulong) BitConverter.SingleToUInt32Bits(proj.M21) << 32) |
                BitConverter.SingleToUInt32Bits(proj.M22));
            h = WgpuCacheMix(h,
                ((ulong) BitConverter.SingleToUInt32Bits(proj.M31) << 32) |
                BitConverter.SingleToUInt32Bits(proj.M32));
            h = WgpuCacheMix(h,
                ((ulong) BitConverter.SingleToUInt32Bits(view.M11) << 32) |
                BitConverter.SingleToUInt32Bits(view.M12));
            h = WgpuCacheMix(h,
                ((ulong) BitConverter.SingleToUInt32Bits(view.M21) << 32) |
                BitConverter.SingleToUInt32Bits(view.M22));
            h = WgpuCacheMix(h,
                ((ulong) BitConverter.SingleToUInt32Bits(view.M31) << 32) |
                BitConverter.SingleToUInt32Bits(view.M32));
            h = WgpuCacheMix(h, targetRtId);
            h = WgpuCacheMix(h, ((ulong) (uint) targetWidth << 32) | (uint) targetHeight);
            h = WgpuCacheMix(h, shaderId);
            return h;
        }

        private static ulong ComputeWgpuWallAoCacheKey(
            ulong wallMaskKey,
            uint aoRtId,
            int aoWidth,
            int aoHeight,
            float radius)
        {
            var h = 0xCBF29CE484222325UL;
            h = WgpuCacheMix(h, wallMaskKey);
            h = WgpuCacheMix(h, aoRtId);
            h = WgpuCacheMix(h, ((ulong) (uint) aoWidth << 32) | (uint) aoHeight);
            h = WgpuCacheMix(h, (uint) BitConverter.SingleToInt32Bits(radius));
            return h;
        }

        private static ulong ComputeWgpuSdfCacheKey(
            ulong wallMaskKey,
            uint sdfTexId,
            int giWidth,
            int giHeight,
            int qualityAllocated)
        {
            var h = 0xCBF29CE484222325UL;
            h = WgpuCacheMix(h, wallMaskKey);
            h = WgpuCacheMix(h, sdfTexId);
            h = WgpuCacheMix(h, ((ulong) (uint) giWidth << 32) | (uint) giHeight);
            h = WgpuCacheMix(h, (uint) qualityAllocated);
            return h;
        }

        private void EnsureWgpuSegmentScratch(int floatCount)
        {
            if (_wgpuSegmentScratch.Length >= floatCount)
                return;

            var newSize = Math.Max(floatCount, Math.Max(64, _wgpuSegmentScratch.Length * 2));
            _wgpuSegmentScratch = new float[newSize];
        }

        private void UploadSourceOcclusionDepthGeometryWebGpu(Vector2 sourcePosition)
        {
            var sharedBoundaryEdges = _occluderSharedBoundaryEdges;
            var boundarySegments = _occluderBoundarySegments;
            var visibleBoundaryVertices = _occluderVisibleBoundaryVertices;
            var convexBoundaryVertices = _occluderConvexBoundaryVertices;
            var sharedVertexEdges = _occluderSharedVertexEdges;

            BuildVisibleBoundaryVertices(
                boundarySegments,
                sharedBoundaryEdges,
                sourcePosition,
                visibleBoundaryVertices);

            var renderEdges = CollectionsMarshal.AsSpan(_occluderRenderEdges);
            var renderSharedEdges = CollectionsMarshal.AsSpan(_occluderRenderSharedEdges);
            var maxSegments = _occluderRenderEdges.Count;
            EnsureWgpuSegmentScratch(maxSegments * 4);

            var segmentCount = 0;
            var scratch = _wgpuSegmentScratch;
            foreach (var entry in _occluderRenderEntries)
            {
                if (segmentCount >= maxSegments)
                    break;

                var activeEdges = renderEdges.Slice(entry.EdgeOffset, entry.EdgeCount);
                var activeSharedEdges = renderSharedEdges.Slice(entry.EdgeOffset, entry.EdgeCount);
                for (var i = 0; i < activeEdges.Length; i++)
                {
                    var edge = activeEdges[i];
                    var suppressSharedEdge = ShouldSuppressSharedOccluderEdge(
                        i,
                        activeEdges,
                        activeSharedEdges,
                        visibleBoundaryVertices,
                        convexBoundaryVertices,
                        sharedVertexEdges,
                        sourcePosition);

                    if (suppressSharedEdge)
                        continue;

                    var offset = segmentCount * 4;
                    scratch[offset + 0] = edge.X;
                    scratch[offset + 1] = edge.Y;
                    scratch[offset + 2] = edge.Z;
                    scratch[offset + 3] = edge.W;
                    segmentCount++;
                }
            }

            _occlusionDataLength = 0;

            var segmentSpan = scratch.AsSpan(0, segmentCount * 4);
            var hash = HashWgpuFloats(segmentSpan);
            if (_lightingCore != null && (!_wgpuOccluderHashValid || hash != _wgpuOccluderHash))
            {
                _lightingCore.SetSegments(segmentSpan, segmentCount);
                _wgpuOccluderHash = hash;
                _wgpuOccluderHashValid = true;
            }
        }

        private void UploadWgpuFovAndShadowDepths(Viewport viewport, IEye eye, int lightCount)
        {
            var backend = _wgpuBackend;
            var lightingCore = _lightingCore;
            if (backend == null || lightingCore == null)
                return;

            var occluderHash = _wgpuOccluderHashValid ? _wgpuOccluderHash : 0UL;
            if (eye.DrawFov)
            {
                var screenSizeCut = viewport.Size / (float) EyeManager.PixelsPerMeter;
                // Radius culling in the lighting kernel only keeps occluders whose closest
                // point lies within this distance. The farthest visible pixel from the eye
                // center is the viewport half-diagonal; keep a margin on top of it.
                var halfDiagonal = Math.Sqrt(
                    (double) screenSizeCut.X * screenSizeCut.X +
                    (double) screenSizeCut.Y * screenSizeCut.Y) * 0.5;
                var maxDist = (float) Math.Max(
                    Math.Max(screenSizeCut.X, screenSizeCut.Y),
                    halfDiagonal + 2.0);
                var eyeX = eye.Position.Position.X;
                var eyeY = eye.Position.Position.Y;
                var eyeXBits = BitConverter.SingleToInt32Bits(eyeX);
                var eyeYBits = BitConverter.SingleToInt32Bits(eyeY);
                var maxDistBits = BitConverter.SingleToInt32Bits(maxDist);

                var fovCacheHit = _wgpuFovCacheValid &&
                                  _wgpuOccluderHashValid &&
                                  _wgpuFovCacheOccluderHash == occluderHash &&
                                  _wgpuFovCacheEyeXBits == eyeXBits &&
                                  _wgpuFovCacheEyeYBits == eyeYBits &&
                                  _wgpuFovCacheMaxDistBits == maxDistBits;

                if (!fovCacheHit)
                {
                    var rc = lightingCore.RasterizeFovDualRow(eyeX, eyeY, maxDist);
                    if (rc != 0)
                    {
                        WarnWgpuFovFailure(rc);
                        if (!_wgpuFovClearUploaded)
                        {
                            backend.SetSubImage(_wgpuFovTextureNearest, 0, 0, FovMapSize, 2, _wgpuFovClearBytes);
                            backend.SetSubImage(_wgpuFovTextureLinear, 0, 0, FovMapSize, 2, _wgpuFovClearBytes);
                            _wgpuFovClearUploaded = true;
                        }
                        _wgpuFovCacheValid = false;
                    }
                    else
                    {
                        var fovBytes = lightingCore.FovDualRowBytes;
                        backend.SetSubImage(_wgpuFovTextureNearest, 0, 0, FovMapSize, 2, fovBytes);
                        backend.SetSubImage(_wgpuFovTextureLinear, 0, 0, FovMapSize, 2, fovBytes);
                        _wgpuFovCacheOccluderHash = occluderHash;
                        _wgpuFovCacheEyeXBits = eyeXBits;
                        _wgpuFovCacheEyeYBits = eyeYBits;
                        _wgpuFovCacheMaxDistBits = maxDistBits;
                        _wgpuFovCacheValid = _wgpuOccluderHashValid;
                        _wgpuFovClearUploaded = false;
                    }
                }
            }
            else
            {
                if (!_wgpuFovClearUploaded)
                {
                    backend.SetSubImage(_wgpuFovTextureNearest, 0, 0, FovMapSize, 2, _wgpuFovClearBytes);
                    backend.SetSubImage(_wgpuFovTextureLinear, 0, 0, FovMapSize, 2, _wgpuFovClearBytes);
                    _wgpuFovClearUploaded = true;
                }
                _wgpuFovCacheValid = false;
            }

            // Compact valid shadow-casting lights into dense rows 0..shadowCount-1.
            // The ABI v1 kernel rejects the whole atlas with ERR_INPUT when any light row
            // has a non-positive or non-finite radius, so sanitize before packing and
            // clear the row index for rejected lights so shaders disable their shadows.
            var shadowCount = 0;
            for (var i = 0; i < lightCount; i++)
            {
                ref var lightData = ref _lightsToRenderList[i];
                if (lightData.ShadowMapIndex < 0)
                    continue;

                var radius = lightData.Light.Radius;
                if (!Goob.Lighting.LightingCoreNative.IsValidShadowLight(
                        lightData.Position.X,
                        lightData.Position.Y,
                        radius))
                {
                    lightData.ShadowMapIndex = -1;
                    continue;
                }

                lightData.ShadowMapIndex = shadowCount++;
            }

            if (shadowCount <= 0 || !_lightManager.DrawShadows)
                return;

            if (shadowCount > _wgpuShadowTextureHeight || _wgpuShadowTexture == 0)
                RegenWgpuShadowTexture(shadowCount);

            lightingCore.EnsureLightCapacity(shadowCount);
            EnsureWgpuShadowCacheCapacity(shadowCount);

            var lightCache = _wgpuShadowLightCache;
            var rowKeys = _wgpuShadowRowKeys;
            var rowValid = _wgpuShadowRowValid;
            var rowDirty = _wgpuShadowRowDirty;
            var dirtyCount = 0;
            for (var i = 0; i < lightCount; i++)
            {
                ref var lightData = ref _lightsToRenderList[i];
                var row = lightData.ShadowMapIndex;
                if (row < 0)
                    continue;

                var cx = lightData.Position.X;
                var cy = lightData.Position.Y;
                var radius = lightData.Light.Radius;
                lightCache[row * 3 + 0] = cx;
                lightCache[row * 3 + 1] = cy;
                lightCache[row * 3 + 2] = radius;

                var key = HashWgpuLightKey(occluderHash, cx, cy, radius);
                var dirty = !_wgpuOccluderHashValid || !rowValid[row] || rowKeys[row] != key;
                rowDirty[row] = dirty;
                rowKeys[row] = key;
                if (dirty)
                    dirtyCount++;
            }

            if (dirtyCount == 0)
                return;

            var lightTable = lightingCore.LightsSpan;
            var atlasBytes = _wgpuShadowAtlasCache;
            var rowByteCount = ShadowMapSize * 4;

            if (dirtyCount * 2 >= shadowCount)
            {
                lightCache.AsSpan(0, shadowCount * 3).CopyTo(lightTable);
                var shadowRc = lightingCore.RasterizeShadowAtlasCulled(shadowCount, cullMode: 1);
                if (shadowRc != 0)
                {
                    WarnWgpuShadowAtlasFailure(shadowRc);
                    for (var i = 0; i < shadowCount; i++)
                        rowValid[i] = false;
                    return;
                }

                var bytes = lightingCore.ShadowAtlasBytes(ShadowMapSize, shadowCount);
                bytes.CopyTo(atlasBytes.AsSpan(0, shadowCount * rowByteCount));
                backend.SetSubImage(
                    _wgpuShadowTexture,
                    0,
                    0,
                    ShadowMapSize,
                    shadowCount,
                    atlasBytes.AsSpan(0, shadowCount * rowByteCount));
                for (var i = 0; i < shadowCount; i++)
                    rowValid[i] = true;
                return;
            }

            for (var row = 0; row < shadowCount; row++)
            {
                if (!rowDirty[row])
                    continue;

                lightTable[0] = lightCache[row * 3 + 0];
                lightTable[1] = lightCache[row * 3 + 1];
                lightTable[2] = lightCache[row * 3 + 2];

                var shadowRc = lightingCore.RasterizeShadowAtlasCulled(1, cullMode: 1);
                if (shadowRc != 0)
                {
                    WarnWgpuShadowAtlasFailure(shadowRc);
                    rowValid[row] = false;
                    return;
                }

                var bytes = lightingCore.ShadowAtlasBytes(ShadowMapSize, 1);
                var rowSpan = atlasBytes.AsSpan(row * rowByteCount, rowByteCount);
                bytes.CopyTo(rowSpan);
                backend.SetSubImage(
                    _wgpuShadowTexture,
                    0,
                    row,
                    ShadowMapSize,
                    1,
                    rowSpan);
                rowValid[row] = true;
            }
        }

        private void DrawLightsAndFovWebGpu(Viewport viewport, Box2Rotated worldBounds, Box2 worldAABB, IEye eye)
        {
            if (_wgpuBackend == null ||
                _lightingCore == null ||
                _wgpuFovTextureNearest == 0 ||
                _wgpuFovTextureLinear == 0 ||
                _wgpuShadowTexture == 0)
            {
                return;
            }

            if (!_lightManager.Enabled || !eye.DrawLight)
                return;

            var mapId = eye.Position.MapId;
            if (mapId == MapId.Nullspace)
                return;

            var mapUid = _mapSystem.GetMapOrInvalid(mapId);
            if (!_entityManager.TryGetComponent<MapComponent>(mapUid, out var map) || !map.LightingEnabled)
                return;

            int count;
            Box2 expandedBounds;
            using (_prof.Group("LightsToRender"))
            {
                (count, expandedBounds) = GetLightsToRender(mapId, worldBounds, worldAABB);
            }

            UpdateOcclusionGeometry(mapId, expandedBounds, eye.Position.Position);
            UploadWgpuFovAndShadowDepths(viewport, eye, count);

            if (!_lightManager.DrawLighting)
            {
                BindRenderTargetFull(RtToLoaded(GetActiveViewportSceneRt(viewport)));
                SetViewportImmediate(Box2i.FromDimensions(Vector2i.Zero, GetActiveViewportSceneRt(viewport).Size));
                return;
            }

            var worldProj = _currentMatrixProj;
            var worldView = _currentMatrixView;
            var screenProj = Matrix3x2.Identity;
            var screenView = Matrix3x2.Identity;
            CalcScreenMatrices(viewport.Size, out screenProj, out screenView);

            var lightTarget = RtToLoaded(viewport.LightRenderTarget);
            if (lightTarget.WgpuRtId == 0)
                return;

            var clearEv = new GetClearColorEvent();
            _entityManager.EventBus.RaiseEvent(EventSource.Local, ref clearEv);
            var clearColor = clearEv.Color ?? GetClearColor(mapUid);

            FlushRenderQueueIfNeeded();
            BindRenderTargetImmediate(lightTarget);
            SetViewportImmediate(Box2i.FromDimensions(Vector2i.Zero, lightTarget.Size));
            DrawClear(clearColor, 0xFF, ClearBufferMask.ColorBufferBit | ClearBufferMask.StencilBufferBit);

            var state = PushRenderStateFull();
            RenderOverlays(viewport, OverlaySpace.BeforeLighting, worldAABB, worldBounds);
            PopRenderStateFull(state);

            FlushRenderQueueIfNeeded();

            BuildAndExecuteWgpuLighting(viewport, eye, count, worldProj, worldView, screenProj, screenView, lightTarget);

            BindRenderTargetFull(RtToLoaded(GetActiveViewportSceneRt(viewport)));
            SetViewportImmediate(Box2i.FromDimensions(Vector2i.Zero, GetActiveViewportSceneRt(viewport).Size));
            SetProjViewFull(worldProj, worldView);
            _lightingReady = true;
            Array.Clear(_lightsToRenderList, 0, count);
        }

        private void BuildAndExecuteWgpuLighting(
            Viewport viewport,
            IEye eye,
            int lightCount,
            in Matrix3x2 worldProj,
            in Matrix3x2 worldView,
            in Matrix3x2 screenProj,
            in Matrix3x2 screenView,
            LoadedRenderTarget lightTarget)
        {
            viewport.WgpuLightingActiveThisFrame = true;
            BeginWgpuDirectBatch();

            var worldPvSlot = AddWgpuDirectProjView(worldProj, worldView);
            var screenPvSlot = AddWgpuDirectProjView(screenProj, screenView);

            _wgpuLightCmds.Add(WgpuRenderCmd.RenderTarget(lightTarget.WgpuRtId));

            // FOV lighting (VSM) pass.
            var fovLightShader = _loadedShaders[_fovLightShaderHandle];
            {
                var span = BeginWgpuDirectUniforms(fovLightShader, out var offset);
                PackWgpuCommonUniforms(fovLightShader, span, Matrix3x2.Identity, FovMapSize, 2);
                if (fovLightShader.WgpuPacker != null)
                {
                    fovLightShader.WgpuPacker.TryWriteMatrix3x2(
                        span,
                        "clipToDiff",
                        BuildWgpuFovClipToDiff(viewport, eye.Position.Position));
                    fovLightShader.WgpuPacker.TryWriteVector4(span, "occludeColor", new Vector4(0f, 0f, 0f, 1f));
                }

                FinishWgpuDirectUniforms(fovLightShader, offset);
            }

            AppendWgpuDirectDraw(
                fovLightShader,
                _wgpuFovTextureLinear,
                WgpuBlendMode.Normal,
                new WgpuStencilState(
                    WgpuCompareFunction.Always,
                    WgpuStencilOperation.Replace,
                    WgpuStencilOperation.Keep,
                    WgpuStencilOperation.Keep,
                    readMask: 0x00,
                    writeMask: 0xFF),
                stencilRef: 0,
                indexOffset: 0,
                indexCount: WgpuLitQuadIndexCount);

            // Point lights pass.
            var lightShaderHandle = _enableSoftShadows ? _lightSoftShaderHandle : _lightHardShaderHandle;
            var lightShader = _loadedShaders[lightShaderHandle];
            var shadowSlot = GetWgpuTextureSlotSlot(lightShader, "shadowMap");
            if (shadowSlot > 0)
            {
                _wgpuLightCmds.Add(WgpuRenderCmd.SetTextureSlot(
                    lightShader.WgpuShaderId,
                    (uint) shadowSlot,
                    _wgpuShadowTexture));
            }

            _wgpuLightCmds.Add(WgpuRenderCmd.ProjView((uint) worldPvSlot));

            var lightStencil = new WgpuStencilState(
                WgpuCompareFunction.Equal,
                WgpuStencilOperation.Keep,
                WgpuStencilOperation.Keep,
                WgpuStencilOperation.Keep,
                readMask: 0xFF,
                writeMask: 0x00);

            var whiteLoaded = _loadedTextures[_stockTextureWhite.TextureId];
            for (var i = 0; i < lightCount; i++)
            {
                ref var lightData = ref _lightsToRenderList[i];
                var component = lightData.Light;
                var lightPos = lightData.Position;
                var rot = lightData.Rotation;

                var maskTexture = component.Mask;
                Angle rotation = Angle.Zero;
                if (maskTexture != null)
                    rotation = SharedPointLightSystem.GetMaskWorldRotation(component, rot);

                uint maskTextureId;
                float maskWidth;
                float maskHeight;
                if (maskTexture is ClydeTexture maskClyde &&
                    _loadedTextures.TryGetValue(maskClyde.TextureId, out var maskLoaded) &&
                    maskLoaded.WgpuTextureId != 0)
                {
                    maskTextureId = maskLoaded.WgpuTextureId;
                    maskWidth = maskLoaded.Width;
                    maskHeight = maskLoaded.Height;
                }
                else
                {
                    maskTextureId = whiteLoaded.WgpuTextureId;
                    maskWidth = whiteLoaded.Width;
                    maskHeight = whiteLoaded.Height;
                }

                var matrix = maskTexture == null
                    ? Matrix3x2.Identity
                    : Matrix3Helpers.CreateRotation(rotation);
                matrix.M31 = lightPos.X;
                matrix.M32 = lightPos.Y;

                var offset = new Vector2(component.Radius, component.Radius);
                var rectTransform = new Matrix3x2(
                    offset.X * 2f, 0f,
                    0f, offset.Y * 2f,
                    -offset.X, -offset.Y);
                var combined = rectTransform * matrix;

                var span = BeginWgpuDirectUniforms(lightShader, out var uniformOffset);
                PackWgpuCommonUniforms(lightShader, span, combined, maskWidth, maskHeight);
                var packer = lightShader.WgpuPacker;
                if (packer != null)
                {
                    var color = Color.FromSrgb(component.Color);
                    packer.TryWriteVector4(span, "lightColor", new Vector4(color.R, color.G, color.B, color.A));
                    packer.TryWriteVector2(span, "lightCenter", lightPos);
                    packer.TryWriteFloat(span, "lightRange", component.Radius);
                    packer.TryWriteFloat(span, "lightPower", component.Energy);
                    packer.TryWriteFloat(span, "lightSoftness", component.Softness);
                    packer.TryWriteFloat(span, "lightFalloff", component.Falloff);
                    packer.TryWriteFloat(span, "lightCurveFactor", component.CurveFactor);
                    packer.TryWriteFloat(
                        span,
                        "lightIndex",
                        lightData.ShadowMapIndex >= 0
                            ? (lightData.ShadowMapIndex + 0.5f) / _wgpuShadowTextureHeight
                            : -1f);
                }

                FinishWgpuDirectUniforms(lightShader, uniformOffset);

                AppendWgpuDirectDraw(
                    lightShader,
                    maskTextureId,
                    WgpuBlendMode.AddOne,
                    lightStencil,
                    stencilRef: 0xFF,
                    indexOffset: 0,
                    indexCount: WgpuLitQuadIndexCount);
            }

            var viewportSizeVector = new Vector2(viewport.Size.X, viewport.Size.Y);
            var quadModel = Matrix3x2.CreateScale(viewportSizeVector);

            // Optional light blur. With no lights the lighting target is a constant clear
            // color, so blurring cannot change the result; skip the extra passes.
            if (_cfg.GetCVar(CVars.LightBlur) && lightCount > 0)
            {
                var blurTarget = RtToLoaded(viewport.LightBlurTarget);
                if (blurTarget.WgpuRtId != 0)
                {
                    var blurShader = _loadedShaders[_lightBlurShaderHandle];
                    var facBase = _cfg.GetCVar(CVars.LightBlurFactor);
                    var cameraSize = eye.Zoom.Y * viewport.Size.Y * (1 / viewport.RenderScale.Y) / EyeManager.PixelsPerMeter;
                    var factor = facBase * (14f / cameraSize);
                    var sizeVector = new Vector2(lightTarget.Size.X, lightTarget.Size.Y);
                    var sourceRtId = lightTarget.WgpuRtId;

                    if (float.IsFinite(factor) && factor > 0f)
                    {
                        for (var i = 3; i > 0; i--)
                        {
                            var scale = (i + 1) * factor;
                            AppendWgpuBlurSingle(
                                blurShader,
                                blurTarget.WgpuRtId,
                                sourceRtId,
                                quadModel,
                                sizeVector,
                                scale,
                                Vector2.UnitX,
                                screenPvSlot);
                            sourceRtId = blurTarget.WgpuRtId;

                            AppendWgpuBlurSingle(
                                blurShader,
                                lightTarget.WgpuRtId,
                                blurTarget.WgpuRtId,
                                quadModel,
                                sizeVector,
                                scale,
                                Vector2.UnitY,
                                screenPvSlot);
                            sourceRtId = lightTarget.WgpuRtId;
                        }
                    }
                }
            }

            // Wall bleed blur.
            var wallIntermediate1 = RtToLoaded(viewport.WallBleedIntermediateRenderTarget1);
            var wallIntermediate2 = RtToLoaded(viewport.WallBleedIntermediateRenderTarget2);
            if (wallIntermediate1.WgpuRtId != 0 && wallIntermediate2.WgpuRtId != 0)
            {
                var wallShader = _loadedShaders[_wallBleedBlurShaderHandle];
                const float refCameraHeight = 14f;
                var cameraSize = eye.Zoom.Y * viewport.Size.Y * (1 / viewport.RenderScale.Y) / EyeManager.PixelsPerMeter;
                var factor = 7e-3f * (refCameraHeight / cameraSize);
                var sizeVector = new Vector2(wallIntermediate1.Size.X, wallIntermediate1.Size.Y);
                var wallSourceRtId = lightTarget.WgpuRtId;

                for (var i = 3; i > 0; i--)
                {
                    var scale = (i + 1) * factor;
                    AppendWgpuBlurSingle(
                        wallShader,
                        wallIntermediate1.WgpuRtId,
                        wallSourceRtId,
                        quadModel,
                        sizeVector,
                        scale,
                        Vector2.UnitX,
                        screenPvSlot);
                    wallSourceRtId = wallIntermediate1.WgpuRtId;

                    AppendWgpuBlurSingle(
                        wallShader,
                        wallIntermediate2.WgpuRtId,
                        wallIntermediate1.WgpuRtId,
                        quadModel,
                        sizeVector,
                        scale,
                        Vector2.UnitY,
                        screenPvSlot);
                    wallSourceRtId = wallIntermediate2.WgpuRtId;
                }

                if (_wgpuWallMaskIndexCount > 0)
                {
                    var mergeShader = _loadedShaders[_mergeWallLayerShaderHandle];
                    _wgpuLightCmds.Add(WgpuRenderCmd.RenderTarget(lightTarget.WgpuRtId));
                    _wgpuLightCmds.Add(WgpuRenderCmd.ProjView((uint) worldPvSlot));

                    var uniformSpan = BeginWgpuDirectUniforms(mergeShader, out var uniformOffset);
                    PackWgpuCommonUniforms(
                        mergeShader,
                        uniformSpan,
                        Matrix3x2.Identity,
                        wallIntermediate2.Size.X,
                        wallIntermediate2.Size.Y);
                    FinishWgpuDirectUniforms(mergeShader, uniformOffset);

                    var indexStart = (uint) _wgpuLightIndices.Count;
                    var vertexStart = (uint) _wgpuLightVertices.Count;
                    for (var i = 0; i < _wgpuWallMaskVertexCount; i++)
                        _wgpuLightVertices.Add(_wgpuWallMaskVertices[i]);
                    for (var i = 0; i < _wgpuWallMaskIndexCount; i++)
                        _wgpuLightIndices.Add(vertexStart + _wgpuWallMaskIndices[i]);

                    AppendWgpuDirectDraw(
                        mergeShader,
                        wallIntermediate2.WgpuRtId,
                        WgpuBlendMode.None,
                        WgpuStencilState.Default,
                        stencilRef: 0,
                        indexOffset: indexStart,
                        indexCount: (uint) _wgpuWallMaskIndexCount);
                }
            }

            // Stage 3A/3B half-res wall mask rasterization (same command batch, 0 extra submits).
            // The mask depends only on the occluder geometry + world PV + target id/size; skip the
            // RenderTarget/Clear/Draw entirely when none of those changed (the RT keeps its pixels).
            if (_wgpuWallMaskShaderId != 0 &&
                (_wgpuContactAo || _wgpuVolumetrics || _wgpuRelief || _wgpuGi || _wgpuRimLight) &&
                viewport.Size.X >= WgpuPostProcessMinViewportSize &&
                viewport.Size.Y >= WgpuPostProcessMinViewportSize &&
                viewport.WgpuWallMaskRt != null)
            {
                var wallMaskTarget = RtToLoaded(viewport.WgpuWallMaskRt);
                if (wallMaskTarget.WgpuRtId != 0)
                {
                    var wallMaskKey = ComputeWgpuWallMaskCacheKey(
                        _wgpuOccluderHash,
                        _wgpuOccluderHashValid,
                        _wgpuWallMaskVertexCount,
                        _wgpuWallMaskIndexCount,
                        _wgpuWallMaskGeomHash,
                        _wgpuWallMaskGeomHashValid,
                        worldProj,
                        worldView,
                        wallMaskTarget.WgpuRtId,
                        wallMaskTarget.Size.X,
                        wallMaskTarget.Size.Y,
                        _wgpuWallMaskShaderId);
                    var wallMaskHit = viewport.WgpuWallMaskCacheValid &&
                                      viewport.WgpuWallMaskCacheRtId == wallMaskTarget.WgpuRtId &&
                                      viewport.WgpuWallMaskCacheKey == wallMaskKey;
                    viewport.WgpuWallMaskCacheKey = wallMaskKey;
                    viewport.WgpuWallMaskCacheValid = true;
                    viewport.WgpuWallMaskCacheRtId = wallMaskTarget.WgpuRtId;
                    viewport.WgpuWallMaskChangedThisFrame = !wallMaskHit;

                    if (!wallMaskHit)
                    {
                        _wgpuLightCmds.Add(WgpuRenderCmd.RenderTarget(wallMaskTarget.WgpuRtId));
                        _wgpuLightCmds.Add(WgpuRenderCmd.Clear(true, false, 0f, 0f, 0f, 0f));
                        if (_wgpuWallMaskIndexCount > 0 && _wgpuWallMaskVertexCount > 0)
                        {
                            _wgpuLightCmds.Add(WgpuRenderCmd.ProjView((uint) worldPvSlot));
                            var maskVertexStart = (uint) _wgpuLightVertices.Count;
                            var maskIndexStart = (uint) _wgpuLightIndices.Count;
                            for (var i = 0; i < _wgpuWallMaskVertexCount; i++)
                                _wgpuLightVertices.Add(_wgpuWallMaskVertices[i]);
                            for (var i = 0; i < _wgpuWallMaskIndexCount; i++)
                                _wgpuLightIndices.Add(maskVertexStart + _wgpuWallMaskIndices[i]);

                            _wgpuLightCmds.Add(WgpuRenderCmd.StencilRef(0));
                            _wgpuLightCmds.Add(WgpuRenderCmd.DrawBatch(
                                lightTarget.WgpuRtId,
                                _wgpuWallMaskShaderId,
                                WgpuBlendMode.None,
                                WgpuDefaultStencilKey,
                                WgpuPrimitiveTopology.TriangleList,
                                maskIndexStart,
                                (uint) _wgpuWallMaskIndexCount,
                                0,
                                true));
                        }
                    }
                }
                else
                {
                    viewport.WgpuWallMaskCacheValid = false;
                }
            }
            else
            {
                viewport.WgpuWallMaskCacheValid = false;
            }

            ExecuteWgpuDirectBatch(lightTarget.WgpuRtId);
        }

        private void ApplyFovToBufferWebGpu(Viewport viewport, IEye eye)
        {
            var backend = _wgpuBackend;
            if (backend == null || _lightingCore == null ||
                _wgpuFovTextureNearest == 0 || _fovShaderHandle == default)
            {
                return;
            }

            FlushRenderQueueIfNeeded();

            var target = RtToLoaded(GetActiveViewportSceneRt(viewport));
            if (target.WgpuRtId == 0)
                return;

            BindRenderTargetFull(target);
            SetViewportImmediate(Box2i.FromDimensions(Vector2i.Zero, GetActiveViewportSceneRt(viewport).Size));

            var worldProj = _currentMatrixProj;
            var worldView = _currentMatrixView;
            if (!Color.TryParse(_cfg.GetCVar(CVars.RenderFOVColor), out var color))
                color = Color.Black;

            BeginWgpuDirectBatch();
            var worldPvSlot = AddWgpuDirectProjView(worldProj, worldView);
            _wgpuLightCmds.Add(WgpuRenderCmd.RenderTarget(target.WgpuRtId));
            _wgpuLightCmds.Add(WgpuRenderCmd.Clear(false, true, 0f, 0f, 0f, 0f, 0));
            _wgpuLightCmds.Add(WgpuRenderCmd.ProjView((uint) worldPvSlot));

            var fovShader = _loadedShaders[_fovShaderHandle];
            var span = BeginWgpuDirectUniforms(fovShader, out var uniformOffset);
            PackWgpuCommonUniforms(fovShader, span, Matrix3x2.Identity, FovMapSize, 2);
            if (fovShader.WgpuPacker != null)
            {
                fovShader.WgpuPacker.TryWriteMatrix3x2(
                    span,
                    "clipToDiff",
                    BuildWgpuFovClipToDiff(viewport, eye.Position.Position));
                var linearColor = Color.FromSrgb(color);
                fovShader.WgpuPacker.TryWriteVector4(
                    span,
                    "occludeColor",
                    new Vector4(linearColor.R, linearColor.G, linearColor.B, linearColor.A));
            }

            FinishWgpuDirectUniforms(fovShader, uniformOffset);

            AppendWgpuDirectDraw(
                fovShader,
                _wgpuFovTextureNearest,
                WgpuBlendMode.Normal,
                new WgpuStencilState(
                    WgpuCompareFunction.Always,
                    WgpuStencilOperation.Replace,
                    WgpuStencilOperation.Keep,
                    WgpuStencilOperation.Keep,
                    readMask: 0xFF,
                    writeMask: 0xFF),
                stencilRef: 1,
                indexOffset: 0,
                indexCount: WgpuLitQuadIndexCount);

            ExecuteWgpuDirectBatch(target.WgpuRtId);
        }

        private void BlurRenderTargetWebGpu(
            Viewport viewport,
            RenderTexture target,
            RenderTexture blurBuffer,
            IEye eye,
            float multiplier)
        {
            var backend = _wgpuBackend;
            if (backend == null || _lightBlurShaderHandle == default)
                return;

            var targetLoaded = RtToLoaded(target);
            var blurLoaded = RtToLoaded(blurBuffer);
            if (targetLoaded.WgpuRtId == 0 || blurLoaded.WgpuRtId == 0)
                return;

            FlushRenderQueueIfNeeded();
            var state = PushRenderStateFull();

            CalcScreenMatrices(viewport.Size, out var proj, out var view);
            var facBase = _cfg.GetCVar(CVars.LightBlurFactor);
            var cameraSize = eye.Zoom.Y * viewport.Size.Y * (1 / viewport.RenderScale.Y) / EyeManager.PixelsPerMeter;
            var factor = facBase * (multiplier / cameraSize);
            var sizeVector = new Vector2(target.Size.X, target.Size.Y);
            var model = Matrix3x2.CreateScale(viewport.Size.X, viewport.Size.Y);

            BeginWgpuDirectBatch();
            var pvSlot = AddWgpuDirectProjView(proj, view);
            var shader = _loadedShaders[_lightBlurShaderHandle];
            var sourceRtId = targetLoaded.WgpuRtId;

            for (var i = 3; i > 0; i--)
            {
                var scale = (i + 1) * factor;
                AppendWgpuBlurSingle(
                    shader,
                    blurLoaded.WgpuRtId,
                    sourceRtId,
                    model,
                    sizeVector,
                    scale,
                    Vector2.UnitX,
                    pvSlot);
                sourceRtId = blurLoaded.WgpuRtId;

                AppendWgpuBlurSingle(
                    shader,
                    targetLoaded.WgpuRtId,
                    blurLoaded.WgpuRtId,
                    model,
                    sizeVector,
                    scale,
                    Vector2.UnitY,
                    pvSlot);
                sourceRtId = targetLoaded.WgpuRtId;
            }

            ExecuteWgpuDirectBatch(targetLoaded.WgpuRtId);
            PopRenderStateFull(state);
        }

        private void AppendWgpuBlurSingle(
            LoadedShader shader,
            uint targetRtId,
            uint sourceTextureId,
            in Matrix3x2 modelMatrix,
            Vector2 size,
            float radius,
            Vector2 direction,
            int pvSlot)
        {
            _wgpuLightCmds.Add(WgpuRenderCmd.ProjView((uint) pvSlot));
            _wgpuLightCmds.Add(WgpuRenderCmd.RenderTarget(targetRtId));

            var span = BeginWgpuDirectUniforms(shader, out var offset);
            PackWgpuCommonUniforms(shader, span, modelMatrix, 1f, 1f);
            var packer = shader.WgpuPacker;
            if (packer != null)
            {
                packer.TryWriteVector2(span, "size", size);
                packer.TryWriteFloat(span, "radius", radius);
                packer.TryWriteVector2(span, "direction", direction);
            }

            FinishWgpuDirectUniforms(shader, offset);
            AppendWgpuDirectDraw(
                shader,
                sourceTextureId,
                WgpuBlendMode.None,
                WgpuStencilState.Default,
                stencilRef: 0,
                indexOffset: 0,
                indexCount: WgpuLitQuadIndexCount);
        }

        private void BeginWgpuDirectBatch()
        {
            _wgpuLightVertices.Clear();
            _wgpuLightIndices.Clear();
            _wgpuLightCmds.Clear();
            _wgpuLightProjView.Clear();
            _wgpuLightUniformBlobUsed = 0;

            for (var i = 0; i < WgpuLitQuadVertexCount; i++)
                _wgpuLightVertices.Add(WgpuLitQuadVertices[i]);
            for (var i = 0; i < WgpuLitQuadIndexCount; i++)
                _wgpuLightIndices.Add(WgpuLitQuadIndices[i]);
        }

        private int AddWgpuDirectProjView(in Matrix3x2 proj, in Matrix3x2 view)
        {
            var slot = _wgpuLightProjView.Count / 12;
            _wgpuLightProjView.Add(proj.M11);
            _wgpuLightProjView.Add(proj.M12);
            _wgpuLightProjView.Add(proj.M21);
            _wgpuLightProjView.Add(proj.M22);
            _wgpuLightProjView.Add(proj.M31);
            _wgpuLightProjView.Add(proj.M32);
            _wgpuLightProjView.Add(view.M11);
            _wgpuLightProjView.Add(view.M12);
            _wgpuLightProjView.Add(view.M21);
            _wgpuLightProjView.Add(view.M22);
            _wgpuLightProjView.Add(view.M31);
            _wgpuLightProjView.Add(view.M32);
            return slot;
        }

        private Span<byte> BeginWgpuDirectUniforms(LoadedShader loaded, out int offset)
        {
            var packer = loaded.WgpuPacker;
            if (packer == null || packer.SizeBytes <= 0)
            {
                offset = -1;
                return Span<byte>.Empty;
            }

            var size = packer.SizeBytes;
            offset = _wgpuLightUniformBlobUsed;
            var next = offset + ((size + 15) & ~15);
            if (next > _wgpuLightUniformBlob.Length)
            {
                var newSize = _wgpuLightUniformBlob.Length == 0 ? 64 * 1024 : _wgpuLightUniformBlob.Length * 2;
                while (newSize < next)
                    newSize *= 2;
                Array.Resize(ref _wgpuLightUniformBlob, newSize);
            }

            var span = _wgpuLightUniformBlob.AsSpan(offset, size);
            if (loaded.WgpuUniformDefaults.Length == size)
                loaded.WgpuUniformDefaults.AsSpan().CopyTo(span);
            else
                span.Clear();
            _wgpuLightUniformBlobUsed = next;
            return span;
        }

        private void FinishWgpuDirectUniforms(LoadedShader loaded, int offset)
        {
            var packer = loaded.WgpuPacker;
            if (packer == null || offset < 0 || packer.SizeBytes <= 0)
                return;

            _wgpuLightCmds.Add(WgpuRenderCmd.SetUserUniforms(
                loaded.WgpuShaderId,
                (uint) offset,
                (uint) packer.SizeBytes));
        }

        private void PackWgpuCommonUniforms(
            LoadedShader loaded,
            Span<byte> span,
            in Matrix3x2 modelMatrix,
            float textureWidth,
            float textureHeight)
        {
            var packer = loaded.WgpuPacker;
            if (packer == null || span.Length == 0)
                return;

            if (packer.TryGetField("TEXTURE_PIXEL_SIZE", out _))
            {
                packer.TryWriteVector2(
                    span,
                    "TEXTURE_PIXEL_SIZE",
                    new Vector2(
                        textureWidth > 0f ? 1f / textureWidth : 0f,
                        textureHeight > 0f ? 1f / textureHeight : 0f));
            }

            if (packer.TryGetField("SRGB_EMU_CONFIG", out _))
                packer.TryWriteVector2(span, "SRGB_EMU_CONFIG", Vector2.Zero);

            if (packer.TryGetField("modelMatrix", out _))
                packer.TryWriteMatrix3x2(span, "modelMatrix", modelMatrix);

            if (packer.TryGetField("modifyUV", out _))
                packer.TryWriteVector4(span, "modifyUV", new Vector4(0f, 0f, 1f, 1f));

            if (packer.TryGetField("SCREEN_UV_RECT", out _))
                packer.TryWriteVector4(span, "SCREEN_UV_RECT", _queuedScreenUvRect);
        }

        private void AppendWgpuDirectDraw(
            LoadedShader loaded,
            uint textureId,
            WgpuBlendMode blendMode,
            in WgpuStencilState stencilState,
            uint stencilRef,
            uint indexOffset,
            uint indexCount)
        {
            var stencilKey = EnsureWgpuStencilKey(stencilState);
            _wgpuLightCmds.Add(WgpuRenderCmd.StencilRef(stencilRef));
            _wgpuLightCmds.Add(WgpuRenderCmd.DrawBatch(
                textureId,
                loaded.WgpuShaderId,
                blendMode,
                stencilKey,
                WgpuPrimitiveTopology.TriangleList,
                indexOffset,
                indexCount,
                0,
                true));
        }

        private uint EnsureWgpuStencilKey(in WgpuStencilState state)
        {
            if (_wgpuStencilKeys.TryGetValue(state, out var key))
                return key;

            key = _wgpuNextStencilKey++;
            _wgpuStencilKeys.Add(state, key);
            _wgpuBackend!.RegisterStencilState(key, state);
            return key;
        }

        private static int GetWgpuTextureSlotSlot(LoadedShader loaded, string name)
        {
            if (loaded.WgpuReflection == null || !loaded.WgpuReflection.TryGetTextureSlot(name, out var slot))
                return -1;

            return slot.Slot;
        }

        private static Matrix3x2 BuildWgpuFovClipToDiff(Viewport vp, Vector2 fovCentre)
        {
            var halfSize = vp.Size / 2.0f;
            var uZero = vp.LocalToWorld(halfSize).Position;
            var uX = vp.LocalToWorld(halfSize + (Vector2.UnitX * halfSize.X)).Position - uZero;
            var uY = vp.LocalToWorld(halfSize - (Vector2.UnitY * halfSize.Y)).Position - uZero;
            uZero -= fovCentre;
            return new Matrix3x2(uX.X, uX.Y, uY.X, uY.Y, uZero.X, uZero.Y);
        }

        private void ExecuteWgpuDirectBatch(uint defaultRenderTargetId)
        {
            var backend = _wgpuBackend;
            if (backend == null || _wgpuLightCmds.Count == 0)
                return;

            backend.ExecuteCommands(
                CollectionsMarshal.AsSpan(_wgpuLightVertices),
                CollectionsMarshal.AsSpan(_wgpuLightIndices),
                CollectionsMarshal.AsSpan(_wgpuLightCmds),
                CollectionsMarshal.AsSpan(_wgpuLightProjView),
                _wgpuLightUniformBlob.AsSpan(0, _wgpuLightUniformBlobUsed),
                timeSeconds: (float) _gameTiming.RealTime.TotalSeconds,
                defaultRenderTargetId: defaultRenderTargetId);

        }
    }
}
