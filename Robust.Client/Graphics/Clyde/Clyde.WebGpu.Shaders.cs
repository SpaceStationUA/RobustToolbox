using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;
using Robust.Shared.ContentPack;
using Robust.Shared.Utility;
using SwslWgslCompiler;

namespace Robust.Client.Graphics.Clyde
{
    internal sealed partial class Clyde
    {
        private uint _wgpuBlitShaderId;
        private int _wgpuBlitSamplerCount;
        private int _wgpuBlitTexSlot = -1;

        private readonly List<string> _wgpuCompiledShaders = new();
        private readonly List<string> _wgpuUniformArrayDefaultShaders = new();
        private readonly List<string> _wgpuShaderFallbacks = new();
        private int _wgpuShaderCompileCount;
        private int _wgpuShaderCacheHits;
        private int _wgpuShaderCacheMisses;
        private int _wgpuShaderCompileFailures;
        private double _wgpuShaderTotalMs;
        private double _wgpuShaderMissMs;
        private double _wgpuShaderHitMs;

        private void InitWgslCompiler()
        {
            var cacheDir = Path.Combine(Path.GetTempPath(), "ss14-wgsl-cache");
            var bundleDir = ResolveWgslBundleDirectory(out var bundleSource);

            var existingEntries = 0;
            try
            {
                if (Directory.Exists(cacheDir))
                    existingEntries = Directory.GetFiles(cacheDir, "*.reflection.json").Length;
            }
            catch (Exception)
            {
                // best effort stats only
            }

            // WgslDiskCache and SwslToWgslCompiler read the read-only prewarmed bundle directly
            // (no temp copies, no shaderc, no naga on cold user caches).
            _wgslDiskCache = new WgslDiskCache(cacheDir, bundleCacheDirectory: bundleDir);
            _wgslCompiler = new SwslToWgslCompiler(
                ResolveWgpuShaderVfs,
                _wgslDiskCache,
                bundleCacheDirectory: bundleDir);

            _sawmillWin.Info(
                "WebGPU WGSL compiler ready (disk cache: {0}, existing entries: {1}, bundle: {2}, bundleSource: {3}, seededFiles: 0, shaderc: {4}, naga: {5})",
                cacheDir,
                existingEntries,
                bundleDir ?? "(none)",
                bundleSource,
                SwslToWgslCompiler.ShadercCompileCount,
                SwslToWgslCompiler.NagaInvocationCount);
        }

        private string? ResolveWgslBundleDirectory(out string source)
        {
            source = "none";

            var env = Environment.GetEnvironmentVariable("SS14_WGSL_BUNDLE_DIR");
            if (!string.IsNullOrWhiteSpace(env))
            {
                var envPath = env.Trim();
                if (Directory.Exists(envPath))
                {
                    source = "SS14_WGSL_BUNDLE_DIR";
                    return Path.GetFullPath(envPath);
                }

                _sawmillWin.Warning(
                    "WebGPU: SS14_WGSL_BUNDLE_DIR '{0}' does not exist; falling back to <AppContext.BaseDirectory>/wgsl-cache/.",
                    envPath);
            }

            try
            {
                var appDir = Path.Combine(AppContext.BaseDirectory, "wgsl-cache");
                if (Directory.Exists(appDir))
                {
                    source = "AppContext.BaseDirectory/wgsl-cache";
                    return Path.GetFullPath(appDir);
                }
            }
            catch (Exception e)
            {
                _sawmillWin.Warning("WebGPU: failed to probe prewarmed WGSL bundle directory: {0}", e.Message);
            }

            return null;
        }

        private string? ResolveWgpuShaderVfs(string key)
        {
            if (string.IsNullOrWhiteSpace(key))
                return null;

            var normalized = key.Replace('\\', '/').Trim();
            var trimmed = normalized.TrimStart('/');

            const string clydePrefix = "Clyde/Shaders/";
            const string robustPrefix = "Robust.Client/Graphics/Clyde/Shaders/";

            string? templateName = null;
            if (trimmed.StartsWith(clydePrefix, StringComparison.Ordinal))
                templateName = trimmed[clydePrefix.Length..];
            else if (trimmed.StartsWith(robustPrefix, StringComparison.Ordinal))
                templateName = trimmed[robustPrefix.Length..];

            if (templateName != null)
                return TryReadEmbeddedShaderWebGpu(templateName);

            if (TryReadVfsShaderText(normalized, out var text))
                return text;

            var toggled = normalized.StartsWith('/') ? normalized[1..] : "/" + normalized;
            if (TryReadVfsShaderText(toggled, out text))
                return text;

            return null;
        }

        private static string? TryReadEmbeddedShaderWebGpu(string fileName)
        {
            try
            {
                using var stream = typeof(Clyde).Assembly.GetManifestResourceStream(
                    $"Robust.Client.Graphics.Clyde.Shaders.{fileName}");
                if (stream == null)
                    return null;

                using var reader = new StreamReader(stream, EncodingHelpers.UTF8);
                return reader.ReadToEnd();
            }
            catch (Exception)
            {
                return null;
            }
        }

        private bool TryReadVfsShaderText(string path, out string? text)
        {
            text = null;
            try
            {
                var resPath = new ResPath(path);
                if (!resPath.IsRooted)
                    return false;

                if (!_resManager.TryContentFileRead(resPath, out var stream) || stream == null)
                    return false;

                using (stream)
                using (var reader = new StreamReader(stream, EncodingHelpers.UTF8))
                {
                    text = reader.ReadToEnd();
                    return true;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        private void CompileBlitShaderWebGpu()
        {
            var sw = Stopwatch.StartNew();
            var pair = _wgslCompiler!.CompileEngineTemplate(
                "winblit",
                new SwslCompileOptions { FloatTextures = false });
            sw.Stop();

            RecordWgpuCompile("engine:winblit", pair.CacheHit, sw.Elapsed.TotalMilliseconds,
                pair.Reflection.SamplerCount, pair.Reflection.UserUniformsSizeBytes);

            _wgpuBlitTexSlot = pair.Reflection.TryGetTextureSlot("tex", out var texSlot)
                ? texSlot.Slot
                : -1;
            _clydeSawmill.Info(
                "WebGPU blit shader: name=engine:winblit resolved 'tex' slot={0} (expected=1) samplers={1}",
                _wgpuBlitTexSlot,
                pair.Reflection.SamplerCount);

            _wgpuBlitSamplerCount = pair.Reflection.SamplerCount;
            _wgpuBlitShaderId = _wgpuBackend!.RegisterShader(
                pair.VertexWgsl,
                pair.FragmentWgsl,
                pair.Reflection.SamplerCount,
                pair.Reflection.UserUniformsSizeBytes,
                "main",
                "main");
        }

        private ClydeHandle LoadShaderWebGpu(ParsedShader shader, string? name, Dictionary<string, string>? defines)
        {
            var shaderName = name ?? "<anonymous>";
            var loaded = CompileLoadedShaderWebGpu(shader, shaderName, defines, allowFallback: true);
            if (loaded == null)
                throw new InvalidOperationException($"WebGPU shader '{shaderName}' failed to compile.");

            var handle = AllocRid();
            _loadedShaders.Add(handle, loaded);
            return handle;
        }

        private void ReloadShaderWebGpu(ClydeHandle handle, ParsedShader newShader)
        {
            var existing = _loadedShaders[handle];
            var shaderName = existing.Name ?? "<anonymous>";
            var compiled = CompileLoadedShaderWebGpu(newShader, shaderName, null, allowFallback: false);
            if (compiled == null)
                return;

            existing.Program = compiled.Program;
            existing.WgpuShaderId = compiled.WgpuShaderId;
            existing.WgpuReflection = compiled.WgpuReflection;
            existing.WgpuPacker = compiled.WgpuPacker;
            existing.WgpuUniformDefaults = compiled.WgpuUniformDefaults;
            existing.WgpuSlotState = compiled.WgpuSlotState;
            InitWgpuShaderCachedLayout(existing);
            existing.LastInstance = null;
        }

        private LoadedShader? CompileLoadedShaderWebGpu(
            ParsedShader shader,
            string shaderName,
            Dictionary<string, string>? defines,
            bool allowFallback)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                var options = new SwslCompileOptions
                {
                    FloatTextures = false,
                    Defines = defines,
                };

                var pair = _wgslCompiler!.CompileFromSwslText(shaderName, shader.RawSource, options);
                sw.Stop();

                var samplerCount = pair.Reflection.SamplerCount;
                var uniformSize = pair.Reflection.UserUniformsSizeBytes;

                RecordWgpuCompile(shaderName, pair.CacheHit, sw.Elapsed.TotalMilliseconds,
                    samplerCount, uniformSize);

                var shaderId = _wgpuBackend!.RegisterShader(
                    pair.VertexWgsl,
                    pair.FragmentWgsl,
                    samplerCount,
                    uniformSize,
                    "main",
                    "main");

                var packer = new WgslUniformPacker(pair.Reflection);
                var slotState = new uint[samplerCount];
                Array.Fill(slotState, uint.MaxValue);

                _wgpuCompiledShaders.Add(shaderName);

                var loadedShader = new LoadedShader
                {
                    Program = null!,
                    Name = shaderName,
                    WgpuShaderId = shaderId,
                    WgpuReflection = pair.Reflection,
                    WgpuPacker = packer,
                    WgpuUniformDefaults = BuildUniformDefaultsWebGpu(shader, shaderName, packer),
                    WgpuSlotState = slotState,
                };
                InitWgpuShaderCachedLayout(loadedShader);
                return loadedShader;
            }
            catch (Exception e)
            {
                sw.Stop();
                _wgpuShaderCompileFailures++;
                _wgpuShaderTotalMs += sw.Elapsed.TotalMilliseconds;

                LoadedShader? fallback = null;
                if (_defaultShader != null &&
                    _shaderInstances.TryGetValue(_defaultShader.Handle, out var defaultInstance) &&
                    _loadedShaders.TryGetValue(defaultInstance.ShaderHandle, out var defaultLoaded) &&
                    defaultLoaded.WgpuShaderId != 0)
                {
                    fallback = defaultLoaded;
                }

                if (allowFallback && fallback != null)
                {
                    _wgpuShaderFallbacks.Add(shaderName);
                    _clydeSawmill.Warning(
                        "WebGPU shader '{0}' failed to compile, falling back to default sprite shader: {1}",
                        shaderName,
                        e.Message);
                    _clydeSawmill.Debug("WebGPU shader '{0}' compile failure details: {1}", shaderName, e);

                    var slotState = new uint[fallback.WgpuSlotState.Length];
                    Array.Copy(fallback.WgpuSlotState, slotState, slotState.Length);

                    var fallbackLoaded = new LoadedShader
                    {
                        Program = null!,
                        Name = shaderName,
                        WgpuShaderId = fallback.WgpuShaderId,
                        WgpuReflection = fallback.WgpuReflection,
                        WgpuPacker = fallback.WgpuPacker,
                        WgpuUniformDefaults = fallback.WgpuUniformDefaults,
                        WgpuSlotState = slotState,
                    };
                    InitWgpuShaderCachedLayout(fallbackLoaded);
                    return fallbackLoaded;
                }

                _clydeSawmill.Error("WebGPU shader '{0}' failed to compile: {1}", shaderName, e);
                return null;
            }
        }

        /// <summary>
        /// Populates the cached UserUniforms field offsets and texture-slot flags used by the
        /// zero-dictionary WebGPU draw hot path. Offsets are validated against the reflected type
        /// and uniform buffer size so direct writes are bit-for-bit identical to WgslUniformPacker.
        /// </summary>
        private static void InitWgpuShaderCachedLayout(LoadedShader shader)
        {
            ComputeWgpuFixedUniformOffsets(
                shader.WgpuReflection,
                shader.WgpuPacker,
                out shader.WgpuModelMatrixOffset,
                out shader.WgpuModUvOffset,
                out shader.WgpuScreenUvRectOffset,
                out shader.WgpuTexturePixelSizeOffset);

            var lightMapSlot = -1;
            var hasExtra = false;
            var reflection = shader.WgpuReflection;
            if (reflection != null)
            {
                var slots = reflection.TextureSlots;
                for (var i = 0; i < slots.Count; i++)
                {
                    var slot = slots[i];
                    if (slot.Slot < 1)
                        continue;
                    if (string.Equals(slot.Name, "lightMap", StringComparison.Ordinal))
                        lightMapSlot = slot.Slot;
                    else
                        hasExtra = true;
                }
            }

            shader.WgpuLightMapSlot = lightMapSlot;
            shader.WgpuHasExtraTextureSlots = hasExtra;
        }

        internal static void ComputeWgpuFixedUniformOffsets(
            WgslShaderReflection? reflection,
            WgslUniformPacker? packer,
            out int modelMatrixOffset,
            out int modUvOffset,
            out int screenUvRectOffset,
            out int texturePixelSizeOffset)
        {
            modelMatrixOffset = FindWgpuUniformOffset(reflection, packer, UniModelMatrix, "mat3", 48);
            modUvOffset = FindWgpuUniformOffset(reflection, packer, UniModUV, "vec4", 16);
            screenUvRectOffset = FindWgpuUniformOffset(reflection, packer, UniScreenUvRect, "vec4", 16);
            texturePixelSizeOffset = FindWgpuUniformOffset(reflection, packer, UniTexturePixelSize, "vec2", 8);
        }

        private static int FindWgpuUniformOffset(
            WgslShaderReflection? reflection,
            WgslUniformPacker? packer,
            string name,
            string expectedType,
            int sizeBytes)
        {
            if (reflection == null || packer == null)
                return -1;
            if (!reflection.TryGetUniform(name, out var field))
                return -1;
            if (!string.Equals(field.Type, expectedType, StringComparison.Ordinal))
                return -1;
            if (field.ArrayLength > 0 || field.Offset < 0 || field.Offset + sizeBytes > packer.SizeBytes)
                return -1;
            return field.Offset;
        }

        /// <summary>Direct mat3x3 column-padded write; bit-identical to WgslUniformPacker.TryWriteMatrix3x2.</summary>
        internal static void WriteWgpuModelMatrixAt(Span<byte> destination, int offset, in Matrix3x2 value)
        {
            if (offset < 0 || offset + 48 > destination.Length)
                return;
            BinaryPrimitives.WriteSingleLittleEndian(destination.Slice(offset, 4), value.M11);
            BinaryPrimitives.WriteSingleLittleEndian(destination.Slice(offset + 4, 4), value.M12);
            BinaryPrimitives.WriteSingleLittleEndian(destination.Slice(offset + 8, 4), 0f);
            BinaryPrimitives.WriteSingleLittleEndian(destination.Slice(offset + 12, 4), 0f);
            BinaryPrimitives.WriteSingleLittleEndian(destination.Slice(offset + 16, 4), value.M21);
            BinaryPrimitives.WriteSingleLittleEndian(destination.Slice(offset + 20, 4), value.M22);
            BinaryPrimitives.WriteSingleLittleEndian(destination.Slice(offset + 24, 4), 0f);
            BinaryPrimitives.WriteSingleLittleEndian(destination.Slice(offset + 28, 4), 0f);
            BinaryPrimitives.WriteSingleLittleEndian(destination.Slice(offset + 32, 4), value.M31);
            BinaryPrimitives.WriteSingleLittleEndian(destination.Slice(offset + 36, 4), value.M32);
            BinaryPrimitives.WriteSingleLittleEndian(destination.Slice(offset + 40, 4), 1f);
            BinaryPrimitives.WriteSingleLittleEndian(destination.Slice(offset + 44, 4), 0f);
        }

        /// <summary>Direct vec4 write; bit-identical to WgslUniformPacker.TryWriteVector4.</summary>
        internal static void WriteWgpuVector4At(Span<byte> destination, int offset, in Vector4 value)
        {
            if (offset < 0 || offset + 16 > destination.Length)
                return;
            BinaryPrimitives.WriteSingleLittleEndian(destination.Slice(offset, 4), value.X);
            BinaryPrimitives.WriteSingleLittleEndian(destination.Slice(offset + 4, 4), value.Y);
            BinaryPrimitives.WriteSingleLittleEndian(destination.Slice(offset + 8, 4), value.Z);
            BinaryPrimitives.WriteSingleLittleEndian(destination.Slice(offset + 12, 4), value.W);
        }

        /// <summary>Direct vec2 write; bit-identical to WgslUniformPacker.TryWriteVector2.</summary>
        internal static void WriteWgpuVector2At(Span<byte> destination, int offset, in Vector2 value)
        {
            if (offset < 0 || offset + 8 > destination.Length)
                return;
            BinaryPrimitives.WriteSingleLittleEndian(destination.Slice(offset, 4), value.X);
            BinaryPrimitives.WriteSingleLittleEndian(destination.Slice(offset + 4, 4), value.Y);
        }

        private void RecordWgpuCompile(
            string name,
            bool cacheHit,
            double ms,
            int samplerCount = 0,
            int userUniformBytes = 0)
        {
            _wgpuShaderCompileCount++;
            _wgpuShaderTotalMs += ms;
            if (cacheHit)
            {
                _wgpuShaderCacheHits++;
                _wgpuShaderHitMs += ms;
            }
            else
            {
                _wgpuShaderCacheMisses++;
                _wgpuShaderMissMs += ms;
            }

            _clydeSawmill.Info(
                "wgpu.shader: name={0} cacheHit={1} ms={2:F1} samplers={3} userUniforms={4}B",
                name,
                cacheHit,
                ms,
                samplerCount,
                userUniformBytes);
        }

        private byte[] BuildUniformDefaultsWebGpu(ParsedShader shader, string shaderName, WgslUniformPacker packer)
        {
            var size = packer.SizeBytes;
            if (size <= 0)
                return Array.Empty<byte>();

            var data = new byte[size];
            var span = data.AsSpan();
            Span<float> vecBuffer = stackalloc float[4];

            foreach (var (name, uniform) in shader.Uniforms)
            {
                if (string.IsNullOrWhiteSpace(uniform.DefaultValue))
                    continue;

                if (uniform.Type.Type is ShaderDataType.Sampler2D
                    or ShaderDataType.ISampler2D
                    or ShaderDataType.USampler2D)
                {
                    continue;
                }

                var raw = uniform.DefaultValue!.Trim();

                if (uniform.Type.IsArray)
                {
                    if (TryApplyUniformArrayDefaultWebGpu(name, uniform, raw, span, packer))
                    {
                        _wgpuUniformArrayDefaultShaders.Add($"{shaderName}:{name}");
                        _clydeSawmill.Info(
                            "WebGPU uniform array default applied: shader={0} uniform={1} type={2}[{3}]",
                            shaderName,
                            name,
                            uniform.Type.Type,
                            uniform.Type.Count);
                    }
                    else
                    {
                        _clydeSawmill.Warning(
                            "WebGPU uniform array default could not be applied: shader={0} uniform={1} type={2}[{3}] default='{4}'",
                            shaderName,
                            name,
                            uniform.Type.Type,
                            uniform.Type.Count,
                            raw);
                    }

                    continue;
                }

                switch (uniform.Type.Type)
                {
                    case ShaderDataType.Float:
                        if (float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var f))
                            packer.TryWriteFloat(span, name, f);
                        break;
                    case ShaderDataType.Int:
                        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i))
                            packer.TryWriteInt(span, name, i);
                        break;
                    case ShaderDataType.Bool:
                        if (bool.TryParse(raw, out var b))
                            packer.TryWriteBool(span, name, b);
                        else if (raw == "1" || raw == "0")
                            packer.TryWriteBool(span, name, raw == "1");
                        break;
                    case ShaderDataType.Vec2:
                    {
                        var v2 = vecBuffer[..2];
                        if (TryParseDefaultFloats(raw, v2))
                            packer.TryWriteVector2(span, name, new Vector2(v2[0], v2[1]));
                        break;
                    }
                    case ShaderDataType.Vec3:
                    {
                        var v3 = vecBuffer[..3];
                        if (TryParseDefaultFloats(raw, v3))
                            packer.TryWriteVector3(span, name, new Vector3(v3[0], v3[1], v3[2]));
                        break;
                    }
                    case ShaderDataType.Vec4:
                    {
                        var v4 = vecBuffer;
                        if (TryParseDefaultFloats(raw, v4))
                            packer.TryWriteVector4(span, name, new Vector4(v4[0], v4[1], v4[2], v4[3]));
                        break;
                    }
                }
            }

            return data;
        }

        private static bool TryApplyUniformArrayDefaultWebGpu(
            string name,
            ShaderUniformDefinition uniform,
            string raw,
            Span<byte> span,
            WgslUniformPacker packer)
        {
            var elements = SplitDefaultArrayElements(raw);
            if (elements == null || elements.Count == 0)
                return false;

            var declaredCount = uniform.Type.Count ?? 0;
            if (declaredCount > 0 && elements.Count > declaredCount)
                return false;

            switch (uniform.Type.Type)
            {
                case ShaderDataType.Float:
                {
                    var values = new float[elements.Count];
                    for (var i = 0; i < elements.Count; i++)
                    {
                        if (!TryParseDefaultFloatScalar(elements[i], out values[i]))
                            return false;
                    }

                    return packer.TryWriteFloatArray(span, name, values);
                }
                case ShaderDataType.Vec2:
                {
                    var values = new Vector2[elements.Count];
                    for (var i = 0; i < elements.Count; i++)
                    {
                        if (!TryParseDefaultElementFloats(elements[i], 2, out var parsed))
                            return false;
                        values[i] = new Vector2(parsed[0], parsed[1]);
                    }

                    return packer.TryWriteVector2Array(span, name, values);
                }
                case ShaderDataType.Vec4:
                {
                    var values = new Vector4[elements.Count];
                    for (var i = 0; i < elements.Count; i++)
                    {
                        if (!TryParseDefaultElementFloats(elements[i], 4, out var parsed))
                            return false;
                        values[i] = new Vector4(parsed[0], parsed[1], parsed[2], parsed[3]);
                    }

                    return packer.TryWriteVector4Array(span, name, values);
                }
                case ShaderDataType.Bool:
                {
                    var values = new bool[elements.Count];
                    for (var i = 0; i < elements.Count; i++)
                    {
                        if (!TryParseDefaultBool(elements[i], out values[i]))
                            return false;
                    }

                    return packer.TryWriteBoolArray(span, name, values);
                }
                case ShaderDataType.Int:
                {
                    if (!packer.TryGetField(name, out var field) || field.ArrayLength <= 0)
                        return false;

                    var offset = field.Offset;
                    for (var i = 0; i < elements.Count; i++)
                    {
                        if (!TryParseDefaultIntScalar(elements[i], out var value))
                            return false;
                        if (offset + i * 16 + 4 > span.Length)
                            return false;
                        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset + i * 16, 4), value);
                    }

                    return true;
                }
                case ShaderDataType.Vec3:
                {
                    if (!packer.TryGetField(name, out var field) || field.ArrayLength <= 0)
                        return false;

                    var offset = field.Offset;
                    for (var i = 0; i < elements.Count; i++)
                    {
                        if (!TryParseDefaultElementFloats(elements[i], 3, out var parsed))
                            return false;
                        if (offset + i * 16 + 12 > span.Length)
                            return false;
                        BinaryPrimitives.WriteSingleLittleEndian(span.Slice(offset + i * 16, 4), parsed[0]);
                        BinaryPrimitives.WriteSingleLittleEndian(span.Slice(offset + i * 16 + 4, 4), parsed[1]);
                        BinaryPrimitives.WriteSingleLittleEndian(span.Slice(offset + i * 16 + 8, 4), parsed[2]);
                    }

                    return true;
                }
                default:
                    return false;
            }
        }

        private static string RemoveWhitespace(string value)
        {
            var builder = new StringBuilder(value.Length);
            foreach (var ch in value)
            {
                if (!char.IsWhiteSpace(ch))
                    builder.Append(ch);
            }

            return builder.ToString();
        }

        private static List<string>? SplitDefaultArrayElements(string raw)
        {
            var compact = RemoveWhitespace(raw);
            if (compact.Length == 0)
                return null;

            var open = compact.IndexOf('(');
            if (open < 0 || compact[^1] != ')')
                return null;

            if (open > 0)
            {
                var prefix = compact[..open];
                // Accept initializer prefixes like float[4](...), float[](...), vec2[4](...).
                if (!prefix.EndsWith("]", StringComparison.Ordinal) || prefix.IndexOf('[') < 0)
                    return null;
            }

            var inner = compact[(open + 1)..^1];
            var elements = new List<string>();
            if (inner.Length == 0)
                return elements;

            var depth = 0;
            var start = 0;
            for (var i = 0; i < inner.Length; i++)
            {
                var c = inner[i];
                if (c == '(')
                    depth++;
                else if (c == ')')
                {
                    depth--;
                    if (depth < 0)
                        return null;
                }
                else if (c == ',' && depth == 0)
                {
                    elements.Add(inner[start..i]);
                    start = i + 1;
                }
            }

            if (depth != 0)
                return null;

            elements.Add(inner[start..]);
            return elements;
        }

        private static string StripDefaultConstructor(string value, int expectedCount, out bool broadcastSingle)
        {
            var compact = value;
            var open = compact.IndexOf('(');
            if (open >= 0 && compact[^1] == ')')
                compact = compact[(open + 1)..^1];
            else if (compact.Length >= 2 && compact[0] == '(' && compact[^1] == ')')
                compact = compact[1..^1];

            broadcastSingle = expectedCount > 1 && compact.IndexOf(',') < 0;
            return compact;
        }

        private static bool TryParseDefaultFloatScalar(string element, out float value)
        {
            var compact = StripDefaultConstructor(element, 1, out _);
            return float.TryParse(compact, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        private static bool TryParseDefaultIntScalar(string element, out int value)
        {
            var compact = StripDefaultConstructor(element, 1, out _);
            return int.TryParse(compact, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }

        private static bool TryParseDefaultBool(string element, out bool value)
        {
            var compact = StripDefaultConstructor(element, 1, out _);
            if (bool.TryParse(compact, out value))
                return true;
            if (compact == "1")
            {
                value = true;
                return true;
            }
            if (compact == "0")
            {
                value = false;
                return true;
            }

            value = false;
            return false;
        }

        private static bool TryParseDefaultElementFloats(string element, int expectedCount, out float[] values)
        {
            var compact = StripDefaultConstructor(element, expectedCount, out var broadcastSingle);
            values = new float[expectedCount];

            if (broadcastSingle)
            {
                if (!float.TryParse(compact, NumberStyles.Float, CultureInfo.InvariantCulture, out var single))
                    return false;
                for (var i = 0; i < expectedCount; i++)
                    values[i] = single;
                return true;
            }

            var parts = compact.Split(',', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != expectedCount)
                return false;
            for (var i = 0; i < expectedCount; i++)
            {
                if (!float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]))
                    return false;
            }

            return true;
        }

        private static bool TryParseDefaultFloats(string raw, Span<float> values)
        {
            var trimmed = raw.Trim();
            if (trimmed.Length >= 2 && trimmed[0] == '(' && trimmed[^1] == ')')
                trimmed = trimmed[1..^1];

            var parts = trimmed.Split(
                new[] { ',', ' ', '\t', '\r', '\n' },
                StringSplitOptions.RemoveEmptyEntries);

            if (parts.Length == 0)
                return false;

            if (parts.Length == 1)
            {
                if (!float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var single))
                    return false;

                for (var i = 0; i < values.Length; i++)
                    values[i] = single;
                return true;
            }

            if (parts.Length != values.Length)
                return false;

            for (var i = 0; i < values.Length; i++)
            {
                if (!float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                    return false;
                values[i] = value;
            }

            return true;
        }

        private void LogWgpuShaderSummary(string context)
        {
            if (_clydeSawmill == null)
                return;

            var fallbackList = _wgpuShaderFallbacks.Count == 0
                ? "none"
                : string.Join(", ", _wgpuShaderFallbacks);

            _clydeSawmill.Info(
                "WebGPU WGSL summary ({0}): compileRequests={1}, cacheHits={2}, cacheMisses={3}, totalMs={4:F1}, missMs={5:F1}, hitMs={6:F1}, failures={7}, fallbacks={8} [{9}], seededFiles=0, shaderc={10}, naga={11}",
                context,
                _wgpuShaderCompileCount,
                _wgpuShaderCacheHits,
                _wgpuShaderCacheMisses,
                _wgpuShaderTotalMs,
                _wgpuShaderMissMs,
                _wgpuShaderHitMs,
                _wgpuShaderCompileFailures,
                _wgpuShaderFallbacks.Count,
                fallbackList,
                SwslToWgslCompiler.ShadercCompileCount,
                SwslToWgslCompiler.NagaInvocationCount);
        }
    }
}
