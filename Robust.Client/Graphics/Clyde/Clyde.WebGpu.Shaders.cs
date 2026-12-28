using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Reflection;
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
            var seededEntries = SeedUserWgslCacheFromBundle(cacheDir, bundleDir);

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

            _wgslDiskCache = CreateWgslDiskCache(cacheDir, bundleDir);
            _wgslCompiler = CreateSwslToWgslCompiler(ResolveWgpuShaderVfs, _wgslDiskCache, bundleDir);

            _sawmillWin.Info(
                "WebGPU WGSL compiler ready (disk cache: {0}, existing entries: {1}, bundle: {2}, bundleSource: {3}, seededFiles: {4})",
                cacheDir,
                existingEntries,
                bundleDir ?? "(none)",
                bundleSource,
                seededEntries);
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

        /// <summary>
        /// Seeds the writable user cache from a read-only prewarmed WGSL bundle. This makes
        /// warm cache hits work on the current goob-blood-client main compiler (which only reads
        /// one WgslDiskCache directory), so end-user builds without shaderc/naga work offline.
        /// </summary>
        private int SeedUserWgslCacheFromBundle(string userCacheDir, string? bundleDir)
        {
            if (string.IsNullOrWhiteSpace(bundleDir))
                return 0;

            try
            {
                var bundleFull = Path.GetFullPath(bundleDir);
                var cacheFull = Path.GetFullPath(userCacheDir);
                if (!Directory.Exists(bundleFull) || string.Equals(bundleFull, cacheFull, StringComparison.Ordinal))
                    return 0;

                Directory.CreateDirectory(cacheFull);
                var copiedFiles = 0;

                foreach (var reflectionPath in Directory.EnumerateFiles(bundleFull, "*.reflection.json"))
                {
                    var key = Path.GetFileName(reflectionPath);
                    key = key[..^".reflection.json".Length];
                    if (key.Length != 64)
                        continue;

                    var vertSrc = Path.Combine(bundleFull, key + ".vert.wgsl");
                    var fragSrc = Path.Combine(bundleFull, key + ".frag.wgsl");
                    if (!File.Exists(vertSrc) || !File.Exists(fragSrc))
                        continue;

                    foreach (var src in new[] { vertSrc, fragSrc, reflectionPath })
                    {
                        var dst = Path.Combine(cacheFull, Path.GetFileName(src));
                        if (File.Exists(dst))
                            continue;

                        try
                        {
                            File.Copy(src, dst, overwrite: false);
                            copiedFiles++;
                        }
                        catch (IOException) when (File.Exists(dst))
                        {
                            // Another process populated the same cache entry concurrently.
                        }
                    }
                }

                return copiedFiles;
            }
            catch (Exception e)
            {
                _sawmillWin.Warning(
                    "WebGPU: failed to seed writable WGSL cache from bundle '{0}': {1}",
                    bundleDir,
                    e.Message);
                return 0;
            }
        }

        private static bool IsBundleCacheParameter(ParameterInfo parameter)
        {
            if (parameter.ParameterType != typeof(string))
                return false;

            var name = parameter.Name ?? string.Empty;
            return name.Contains("bundle", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("prewarm", StringComparison.OrdinalIgnoreCase);
        }

        private static WgslDiskCache CreateWgslDiskCache(string userCacheDir, string? bundleDir)
        {
            if (!string.IsNullOrWhiteSpace(bundleDir))
            {
                foreach (var ctor in typeof(WgslDiskCache).GetConstructors(BindingFlags.Instance | BindingFlags.Public))
                {
                    var ps = ctor.GetParameters();
                    if (ps.Length < 2)
                        continue;

                    var hasBundle = false;
                    foreach (var p in ps)
                    {
                        if (IsBundleCacheParameter(p))
                        {
                            hasBundle = true;
                            break;
                        }
                    }

                    if (!hasBundle)
                        continue;

                    var args = new object?[ps.Length];
                    var valid = true;
                    for (var i = 0; i < ps.Length; i++)
                    {
                        var p = ps[i];
                        var name = p.Name ?? string.Empty;
                        if (IsBundleCacheParameter(p))
                            args[i] = bundleDir;
                        else if (name.Contains("version", StringComparison.OrdinalIgnoreCase))
                            args[i] = null;
                        else if (i == 0 && p.ParameterType == typeof(string))
                            args[i] = userCacheDir;
                        else if (p.HasDefaultValue)
                            args[i] = p.DefaultValue;
                        else
                        {
                            valid = false;
                            break;
                        }
                    }

                    if (!valid)
                        continue;

                    try
                    {
                        var cache = (WgslDiskCache) ctor.Invoke(args);
                        return TrySetBundleProperty(cache, bundleDir);
                    }
                    catch (Exception)
                    {
                        // Fall back to the standard constructor below.
                    }
                }
            }

            var standard = new WgslDiskCache(userCacheDir);
            return string.IsNullOrWhiteSpace(bundleDir) ? standard : TrySetBundleProperty(standard, bundleDir);
        }

        private static WgslDiskCache TrySetBundleProperty(WgslDiskCache cache, string bundleDir)
        {
            if (string.IsNullOrWhiteSpace(bundleDir))
                return cache;

            foreach (var propName in new[] { "BundleCacheDirectory", "BundleDirectory", "PrewarmedBundleDirectory" })
            {
                var prop = typeof(WgslDiskCache).GetProperty(propName, BindingFlags.Instance | BindingFlags.Public);
                if (prop == null || prop.PropertyType != typeof(string))
                    continue;

                var setter = prop.GetSetMethod(nonPublic: true);
                if (setter == null)
                    continue;

                try
                {
                    setter.Invoke(cache, new object?[] { bundleDir });
                    break;
                }
                catch (Exception)
                {
                    // Best effort; seeded user cache still provides bundle hits.
                }
            }

            return cache;
        }

        private SwslToWgslCompiler CreateSwslToWgslCompiler(
            Func<string, string?> vfsReadText,
            WgslDiskCache cache,
            string? bundleDir)
        {
            if (!string.IsNullOrWhiteSpace(bundleDir))
            {
                foreach (var ctor in typeof(SwslToWgslCompiler).GetConstructors(BindingFlags.Instance | BindingFlags.Public))
                {
                    var ps = ctor.GetParameters();
                    if (ps.Length < 4 || ps[0].ParameterType != typeof(Func<string, string?>))
                        continue;

                    var hasBundle = false;
                    foreach (var p in ps)
                    {
                        if (IsBundleCacheParameter(p))
                        {
                            hasBundle = true;
                            break;
                        }
                    }

                    if (!hasBundle)
                        continue;

                    var args = new object?[ps.Length];
                    var valid = true;
                    for (var i = 0; i < ps.Length; i++)
                    {
                        var p = ps[i];
                        var name = p.Name ?? string.Empty;
                        if (i == 0)
                            args[i] = vfsReadText;
                        else if (IsBundleCacheParameter(p))
                            args[i] = bundleDir;
                        else if (p.ParameterType == typeof(WgslDiskCache))
                            args[i] = cache;
                        else if (p.ParameterType == typeof(string) && name.Contains("naga", StringComparison.OrdinalIgnoreCase))
                            args[i] = null;
                        else if (p.ParameterType == typeof(string))
                            args[i] = null;
                        else if (p.HasDefaultValue)
                            args[i] = p.DefaultValue;
                        else
                        {
                            valid = false;
                            break;
                        }
                    }

                    if (!valid)
                        continue;

                    try
                    {
                        return (SwslToWgslCompiler) ctor.Invoke(args);
                    }
                    catch (Exception e)
                    {
                        _sawmillWin.Warning(
                            "WebGPU: W23 SwslToWgslCompiler bundle constructor failed ({0}); using standard constructor plus seeded bundle cache.",
                            e.Message);
                    }
                }
            }

            return new SwslToWgslCompiler(vfsReadText, cache);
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

                return new LoadedShader
                {
                    Program = null!,
                    Name = shaderName,
                    WgpuShaderId = shaderId,
                    WgpuReflection = pair.Reflection,
                    WgpuPacker = packer,
                    WgpuUniformDefaults = BuildUniformDefaultsWebGpu(shader, shaderName, packer),
                    WgpuSlotState = slotState,
                };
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

                    return new LoadedShader
                    {
                        Program = null!,
                        Name = shaderName,
                        WgpuShaderId = fallback.WgpuShaderId,
                        WgpuReflection = fallback.WgpuReflection,
                        WgpuPacker = fallback.WgpuPacker,
                        WgpuUniformDefaults = fallback.WgpuUniformDefaults,
                        WgpuSlotState = slotState,
                    };
                }

                _clydeSawmill.Error("WebGPU shader '{0}' failed to compile: {1}", shaderName, e);
                return null;
            }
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
                "WebGPU WGSL summary ({0}): compileRequests={1}, cacheHits={2}, cacheMisses={3}, totalMs={4:F1}, missMs={5:F1}, hitMs={6:F1}, failures={7}, fallbacks={8} [{9}]",
                context,
                _wgpuShaderCompileCount,
                _wgpuShaderCacheHits,
                _wgpuShaderCacheMisses,
                _wgpuShaderTotalMs,
                _wgpuShaderMissMs,
                _wgpuShaderHitMs,
                _wgpuShaderCompileFailures,
                _wgpuShaderFallbacks.Count,
                fallbackList);
        }
    }
}
