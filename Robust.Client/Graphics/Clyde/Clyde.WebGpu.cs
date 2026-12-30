using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.Log;
using Robust.Shared.Utility;
using SwslWgslCompiler;

namespace Robust.Client.Graphics.Clyde
{
    // WebGPU renderer (display.renderer = 2) backed by goob-blood-client's WgpuBackend.
    // This partial wires the native resolver, SDL3 Metal main window, WgpuBackend, WGSL compiler
    // and stock resources; resource/rendering logic lives in Clyde.WebGpu.{Textures,RenderTargets,Shaders,Rendering}.cs.
    internal sealed partial class Clyde
    {
        private const string DefaultWgpuNativeLibraryPath =
            "/Users/daniilmiroshnykov/Library/Application Support/orca/chat-scratch/2e4637ee99e93bf7440934eeadc739a1/nextgen-client-poc/m2-webgpu-blood-window/native/libwgpu_native.dylib";

        private const string DefaultLightingCoreLibraryPath =
            "/Users/daniilmiroshnykov/code/station/goob-blood-client/lighting/lighting-core/liblighting_core.dylib";

        private bool _useWebGpu;
        private bool _useWebBridge;
        private int _wgpuMaxTextureSize = 8192;
        private Goob.WgpuBackend.IWgpuBackend? _wgpuBackend;
        private SwslWgslCompiler.SwslToWgslCompiler? _wgslCompiler;
        private WgslDiskCache? _wgslDiskCache;
        private ClydeTexture? _wgpuScreenBufferTexture;
        private Goob.WgpuBackend.WgpuTextureFormat _wgpuScreenBufferFormat = Goob.WgpuBackend.WgpuTextureFormat.Rgba32;

        // Client-only live Stage 2 graphics settings (registered in RegisterWebGpuCvars).
        private bool _wgpuHdrLighting = true;
        private bool _wgpuBloom = true;
        private float _wgpuBloomIntensity = 0.12f;
        private float _wgpuBloomThreshold = 0.95f;
        private float _wgpuBloomKnee = 0.35f;
        private float _wgpuBloomRadius = 1.0f;
        private int _wgpuTonemap = 1;
        private bool _wgpuSharpBilinear = true;
        private float _wgpuSharpBilinearSharpness = 1.0f;

        // Client-only live Stage 3A graphics settings (registered in RegisterWebGpuCvars).
        private bool _wgpuContactAo = true;
        private float _wgpuContactAoStrength = 0.42f;
        private float _wgpuContactAoRadius = 1.5f;
        private bool _wgpuVolumetrics = true;
        private float _wgpuVolumetricsIntensity = 0.14f;
        private bool _wgpuRelief = true;
        private float _wgpuReliefStrength = 0.32f;
        private float _wgpuSpecularStrength = 0.35f;
        private bool _wgpuAutoExposure = true;
        private float _wgpuExposureSpeed = 2.5f;
        private bool _wgpuHeatShimmer = false;
        private float _wgpuHeatShimmerStrength = 1.0f;
        private int _wgpuColorGrade = 0;
        private float _wgpuVignette = 0.12f;

        // Client-only live Stage 3B global illumination settings (registered in RegisterWebGpuCvars).
        private bool _wgpuGi = true;
        private float _wgpuGiIntensity = 0.38f;
        private float _wgpuGiRange = 1.0f;
        private int _wgpuGiQuality = 1;

        // Client-only live Stage 3C render-scale + post/temporal GI settings (registered in RegisterWebGpuCvars).
        private float _wgpuRenderScale = 1.0f;
        private float _wgpuCasSharpness = 0.35f;
        private bool _wgpuDither = true;
        private bool _wgpuRimLight = true;
        private float _wgpuRimLightStrength = 0.35f;
        private bool _wgpuGiTemporal = true;
        private float _wgpuGiTemporalBlend = 0.75f;

        // Client-only live WebGPU hardware sprite instancing switch (Stage 3D / W38).
        private bool _wgpuInstancedSprites = true;

        // Main window render target lives in the backend render-target handle space; handle 0 is
        // the swapchain surface itself and cannot be used as a sampled/rendered-offscreen target.
        private uint _wgpuMainRtId;
        private LoadedRenderTarget? _wgpuMainRtLoaded;

        private static int _wgpuNativeResolverInstalled;

        private static float ClampWgpuCvarFloat(float value, float min, float max, float fallback)
        {
            return float.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
        }

        private void RegisterWebGpuCvars()
        {
            const CVar flags = CVar.CLIENTONLY | CVar.ARCHIVE;

            _cfg.RegisterCVar("wgpu.hdr_lighting", true, flags);
            _cfg.OnValueChanged<bool>("wgpu.hdr_lighting", OnWgpuHdrLightingChanged, true);

            _cfg.RegisterCVar("wgpu.bloom", true, flags);
            _cfg.OnValueChanged<bool>("wgpu.bloom", OnWgpuBloomChanged, true);

            _cfg.RegisterCVar("wgpu.bloom_intensity", 0.12f, flags);
            _cfg.OnValueChanged<float>(
                "wgpu.bloom_intensity",
                value => _wgpuBloomIntensity = ClampWgpuCvarFloat(value, 0.0f, 2.0f, 0.12f),
                true);

            _cfg.RegisterCVar("wgpu.bloom_threshold", 0.95f, flags);
            _cfg.OnValueChanged<float>(
                "wgpu.bloom_threshold",
                value => _wgpuBloomThreshold = ClampWgpuCvarFloat(value, 0.0f, 4.0f, 0.95f),
                true);

            _cfg.RegisterCVar("wgpu.bloom_knee", 0.35f, flags);
            _cfg.OnValueChanged<float>(
                "wgpu.bloom_knee",
                value => _wgpuBloomKnee = ClampWgpuCvarFloat(value, 0.0f, 1.0f, 0.35f),
                true);

            _cfg.RegisterCVar("wgpu.bloom_radius", 1.0f, flags);
            _cfg.OnValueChanged<float>(
                "wgpu.bloom_radius",
                value => _wgpuBloomRadius = ClampWgpuCvarFloat(value, 0.25f, 3.0f, 1.0f),
                true);

            _cfg.RegisterCVar("wgpu.tonemap", 1, flags);
            _cfg.OnValueChanged<int>("wgpu.tonemap", value => _wgpuTonemap = Math.Clamp(value, 0, 1), true);

            _cfg.RegisterCVar("wgpu.sharp_bilinear", true, flags);
            _cfg.OnValueChanged<bool>("wgpu.sharp_bilinear", OnWgpuSharpBilinearChanged, true);

            _cfg.RegisterCVar("wgpu.sharp_bilinear_sharpness", 1.0f, flags);
            _cfg.OnValueChanged<float>(
                "wgpu.sharp_bilinear_sharpness",
                value => _wgpuSharpBilinearSharpness = ClampWgpuCvarFloat(value, 0.0f, 2.0f, 1.0f),
                true);

            _cfg.RegisterCVar("wgpu.contact_ao", true, flags);
            _cfg.OnValueChanged<bool>("wgpu.contact_ao", OnWgpuContactAoChanged, true);

            _cfg.RegisterCVar("wgpu.contact_ao_strength", 0.42f, flags);
            _cfg.OnValueChanged<float>(
                "wgpu.contact_ao_strength",
                value => _wgpuContactAoStrength = ClampWgpuCvarFloat(value, 0.0f, 1.0f, 0.42f),
                true);

            _cfg.RegisterCVar("wgpu.contact_ao_radius", 1.5f, flags);
            _cfg.OnValueChanged<float>(
                "wgpu.contact_ao_radius",
                value => _wgpuContactAoRadius = ClampWgpuCvarFloat(value, 0.25f, 4.0f, 1.5f),
                true);

            _cfg.RegisterCVar("wgpu.volumetrics", true, flags);
            _cfg.OnValueChanged<bool>("wgpu.volumetrics", OnWgpuVolumetricsChanged, true);

            _cfg.RegisterCVar("wgpu.volumetrics_intensity", 0.14f, flags);
            _cfg.OnValueChanged<float>(
                "wgpu.volumetrics_intensity",
                value => _wgpuVolumetricsIntensity = ClampWgpuCvarFloat(value, 0.0f, 1.5f, 0.14f),
                true);

            _cfg.RegisterCVar("wgpu.relief", true, flags);
            _cfg.OnValueChanged<bool>("wgpu.relief", OnWgpuReliefChanged, true);

            _cfg.RegisterCVar("wgpu.relief_strength", 0.32f, flags);
            _cfg.OnValueChanged<float>(
                "wgpu.relief_strength",
                value => _wgpuReliefStrength = ClampWgpuCvarFloat(value, 0.0f, 1.5f, 0.32f),
                true);

            _cfg.RegisterCVar("wgpu.specular_strength", 0.35f, flags);
            _cfg.OnValueChanged<float>(
                "wgpu.specular_strength",
                value => _wgpuSpecularStrength = ClampWgpuCvarFloat(value, 0.0f, 2.0f, 0.35f),
                true);

            _cfg.RegisterCVar("wgpu.auto_exposure", true, flags);
            _cfg.OnValueChanged<bool>("wgpu.auto_exposure", OnWgpuAutoExposureChanged, true);

            _cfg.RegisterCVar("wgpu.exposure_speed", 2.5f, flags);
            _cfg.OnValueChanged<float>(
                "wgpu.exposure_speed",
                value => _wgpuExposureSpeed = ClampWgpuCvarFloat(value, 0.2f, 12.0f, 2.5f),
                true);

            _cfg.RegisterCVar("wgpu.heat_shimmer", false, flags);
            _cfg.OnValueChanged<bool>("wgpu.heat_shimmer", OnWgpuHeatShimmerChanged, true);

            _cfg.RegisterCVar("wgpu.heat_shimmer_strength", 1.0f, flags);
            _cfg.OnValueChanged<float>(
                "wgpu.heat_shimmer_strength",
                value => _wgpuHeatShimmerStrength = ClampWgpuCvarFloat(value, 0.0f, 3.0f, 1.0f),
                true);

            _cfg.RegisterCVar("wgpu.color_grade", 0, flags);
            _cfg.OnValueChanged<int>("wgpu.color_grade", OnWgpuColorGradeChanged, true);

            _cfg.RegisterCVar("wgpu.vignette", 0.12f, flags);
            _cfg.OnValueChanged<float>("wgpu.vignette", OnWgpuVignetteChanged, true);

            _cfg.RegisterCVar("wgpu.gi", true, flags);
            _cfg.OnValueChanged<bool>("wgpu.gi", OnWgpuGiChanged, true);

            _cfg.RegisterCVar("wgpu.gi_intensity", 0.38f, flags);
            _cfg.OnValueChanged<float>(
                "wgpu.gi_intensity",
                value => _wgpuGiIntensity = ClampWgpuCvarFloat(value, 0.0f, 2.0f, 0.38f),
                true);

            _cfg.RegisterCVar("wgpu.gi_range", 1.0f, flags);
            _cfg.OnValueChanged<float>(
                "wgpu.gi_range",
                value => _wgpuGiRange = ClampWgpuCvarFloat(value, 0.25f, 3.0f, 1.0f),
                true);

            _cfg.RegisterCVar("wgpu.gi_quality", 1, flags);
            _cfg.OnValueChanged<int>("wgpu.gi_quality", OnWgpuGiQualityChanged, true);

            _cfg.RegisterCVar("wgpu.render_scale", 1.0f, flags);
            _cfg.OnValueChanged<float>("wgpu.render_scale", OnWgpuRenderScaleChanged, true);

            _cfg.RegisterCVar("wgpu.cas_sharpness", 0.35f, flags);
            _cfg.OnValueChanged<float>("wgpu.cas_sharpness", OnWgpuCasSharpnessChanged, true);

            _cfg.RegisterCVar("wgpu.dither", true, flags);
            _cfg.OnValueChanged<bool>("wgpu.dither", OnWgpuDitherChanged, true);

            _cfg.RegisterCVar("wgpu.rim_light", true, flags);
            _cfg.OnValueChanged<bool>("wgpu.rim_light", OnWgpuRimLightChanged, true);

            _cfg.RegisterCVar("wgpu.rim_light_strength", 0.35f, flags);
            _cfg.OnValueChanged<float>("wgpu.rim_light_strength", OnWgpuRimLightStrengthChanged, true);

            _cfg.RegisterCVar("wgpu.gi_temporal", true, flags);
            _cfg.OnValueChanged<bool>("wgpu.gi_temporal", OnWgpuGiTemporalChanged, true);

            _cfg.RegisterCVar("wgpu.gi_temporal_blend", 0.75f, flags);
            _cfg.OnValueChanged<float>("wgpu.gi_temporal_blend", OnWgpuGiTemporalBlendChanged, true);

            _cfg.RegisterCVar("wgpu.instanced_sprites", true, flags);
            _cfg.OnValueChanged<bool>("wgpu.instanced_sprites", OnWgpuInstancedSpritesChanged, true);
        }

        private void OnWgpuInstancedSpritesChanged(bool value)
        {
            _wgpuInstancedSprites = value;
        }

        private void LogWebGpuStage2Graphics()
        {
            var inv = CultureInfo.InvariantCulture;
            _sawmillWin.Info(
                "WebGPU Stage 2 graphics: hdrLighting=" + _wgpuHdrLighting +
                ", bloom=" + _wgpuBloom +
                " (intensity=" + _wgpuBloomIntensity.ToString("F2", inv) +
                ", threshold=" + _wgpuBloomThreshold.ToString("F2", inv) +
                ", knee=" + _wgpuBloomKnee.ToString("F2", inv) +
                ", tonemap=" + _wgpuTonemap.ToString(inv) + ")" +
                ", sharpBilinear=" + _wgpuSharpBilinear +
                " (sharpness=" + _wgpuSharpBilinearSharpness.ToString("F2", inv) + ")");
        }

        private void LogWebGpuStage3AGraphics()
        {
            var inv = CultureInfo.InvariantCulture;
            _sawmillWin.Info(
                "WebGPU Stage 3A graphics: contactAO=" + _wgpuContactAo +
                ", volumetrics=" + _wgpuVolumetrics +
                ", relief=" + _wgpuRelief +
                ", autoExposure=" + _wgpuAutoExposure +
                ", heatShimmer=" + _wgpuHeatShimmer +
                ", colorGrade=" + _wgpuColorGrade.ToString(inv) +
                ", vignette=" + _wgpuVignette.ToString("F2", inv));
        }

        private void LogWebGpuStage3BGraphics()
        {
            var inv = CultureInfo.InvariantCulture;
            _sawmillWin.Info(
                "WebGPU Stage 3B GI: gi=" + _wgpuGi +
                ", intensity=" + _wgpuGiIntensity.ToString("F2", inv) +
                ", range=" + _wgpuGiRange.ToString("F2", inv) +
                ", quality=" + _wgpuGiQuality.ToString(inv));
        }

        private void LogWebGpuStage3CGraphics()
        {
            var inv = CultureInfo.InvariantCulture;
            _sawmillWin.Info(
                "WebGPU Stage 3C graphics: renderScale=" + _wgpuRenderScale.ToString("F2", inv) +
                ", cas=" + _wgpuCasSharpness.ToString("F2", inv) +
                ", dither=" + _wgpuDither +
                ", rimLight=" + _wgpuRimLight +
                " (strength=" + _wgpuRimLightStrength.ToString("F2", inv) + ")" +
                ", giTemporal=" + _wgpuGiTemporal +
                " (blend=" + _wgpuGiTemporalBlend.ToString("F2", inv) + ")");
        }

        private void LogWebGpuStage3DGraphics()
        {
            _sawmillWin.Info(
                "WebGPU Stage 3D instancing: instancedSprites=" + _wgpuInstancedSprites);
        }

        private static string GetWgpuNativeLibraryPath()
        {
            var env = Environment.GetEnvironmentVariable("WGPU_NATIVE_LIB");
            return !string.IsNullOrWhiteSpace(env) ? env : DefaultWgpuNativeLibraryPath;
        }

        private static nint ResolveWgpuNativeLibrary(
            string libraryName,
            Assembly assembly,
            DllImportSearchPath? searchPath)
        {
            if (libraryName != "wgpu_native")
                return 0;

            var path = GetWgpuNativeLibraryPath();
            return File.Exists(path) && NativeLibrary.TryLoad(path, out var handle) ? handle : 0;
        }

        private static void EnsureWgpuNativeResolver()
        {
            if (Interlocked.Exchange(ref _wgpuNativeResolverInstalled, 1) != 0)
                return;

            // Force WgpuNative's own static constructor first so it can install its resolver on
            // the WgpuBackend assembly (SetDllImportResolver may only be called once per assembly).
            try
            {
                RuntimeHelpers.RunClassConstructor(typeof(Goob.WgpuBackend.WgpuNative).TypeHandle);
            }
            catch (Exception)
            {
                // Non-fatal: fall through and install our resolver below.
            }

            // If WgpuNative did not install a resolver (e.g. future refactor), install ours for it.
            try
            {
                NativeLibrary.SetDllImportResolver(typeof(Goob.WgpuBackend.WgpuBackend).Assembly, ResolveWgpuNativeLibrary);
            }
            catch (InvalidOperationException)
            {
                // Already installed by WgpuNative's static constructor.
            }
            catch (Exception)
            {
                // Non-fatal.
            }

            // Also resolve wgpu_native for DllImports placed directly in Robust.Client.
            try
            {
                NativeLibrary.SetDllImportResolver(typeof(Clyde).Assembly, ResolveWgpuNativeLibrary);
            }
            catch (InvalidOperationException)
            {
                // Already installed earlier in this process.
            }
            catch (Exception)
            {
                // Non-fatal.
            }

            // Best-effort preload so the pinned dylib is resident even if a resolver was skipped.
            try
            {
                var path = GetWgpuNativeLibraryPath();
                if (File.Exists(path))
                    NativeLibrary.TryLoad(path, out _);
            }
            catch (Exception)
            {
                // Non-fatal: WgpuBackend creation will report the concrete loader error.
            }
        }

        private bool InitMainWindowAndRendererWebGpu()
        {
            if (_useWebBridge)
                return InitMainWindowAndRendererWebBridge();

            // GameController may not have pushed DisplayVSync into VsyncEnabled yet; read it
            // before creating/configuring the surface so the first present mode is honored.
            _vSync = _cfg.GetCVar(CVars.DisplayVSync);
            DebugTools.AssertNotNull(_windowing);

            _chosenRenderer = Renderer.WebGpu;

            var width = _cfg.GetCVar(CVars.DisplayWidth);
            var height = _cfg.GetCVar(CVars.DisplayHeight);
            var prevWidth = width;
            var prevHeight = height;

            IClydeMonitor? monitor = null;
            var fullscreen = false;

            if (_windowMode == WindowMode.Fullscreen)
            {
                monitor = _monitorHandles[_primaryMonitorId];
                width = monitor.Size.X;
                height = monitor.Size.Y;
                fullscreen = true;
            }

            var parameters = new WindowCreateParameters
            {
                Width = width,
                Height = height,
                Monitor = monitor,
                Fullscreen = fullscreen,
                UseMetal = OperatingSystem.IsMacOS(),
            };

            var (reg, error) = SharedWindowCreate(null, parameters, null, isMain: true);
            if (reg == null)
            {
                _sawmillWin.Error("WebGPU: failed to create SDL3 main window: {0}", error);
                return false;
            }

            if (fullscreen)
            {
                reg.PrevWindowSize = (prevWidth, prevHeight);
                reg.PrevWindowPos = (50, 50);
            }

            try
            {
                EnsureWgpuNativeResolver();

                var size = ScreenSize;
                if (OperatingSystem.IsMacOS())
                {
                    var sdlHandle = _windowing!.WindowGetSdlHandle(_mainWindow!);
                    if (sdlHandle == 0)
                    {
                        _sawmillWin.Error("WebGPU: SDL3 main window has a null native handle, cannot create surface.");
                        return false;
                    }

                    _wgpuBackend = Goob.WgpuBackend.WgpuBackend.CreateWithSdlWindow(sdlHandle, size.X, size.Y, _vSync);
                }
                else if (OperatingSystem.IsWindows())
                {
                    var (hinstance, hwnd) = _windowing!.WindowGetWin32Handle(_mainWindow!);
                    if (hwnd == 0)
                    {
                        _sawmillWin.Error("WebGPU: SDL3 Windows main window has a null Win32 HWND, cannot create surface.");
                        return false;
                    }

                    _wgpuBackend = Goob.WgpuBackend.WgpuBackend.CreateWithWindowsHwnd(
                        hinstance,
                        hwnd,
                        size.X,
                        size.Y,
                        _vSync);
                    _sawmillWin.Info(
                        "WebGPU: Windows surface created for HWND=0x{Hwnd:X} (hinstance=0x{Hinstance:X}, size={Width}x{Height}, vsync={Vsync})",
                        hwnd.ToInt64(),
                        hinstance.ToInt64(),
                        size.X,
                        size.Y,
                        _vSync);
                }
                else if (OperatingSystem.IsLinux())
                {
                    // Prefer Wayland when the SDL3 video driver is Wayland; otherwise fall back to X11.
                    var (wlDisplay, wlSurface) = _windowing!.WindowGetWaylandHandle(_mainWindow!);
                    if (wlDisplay != 0 && wlSurface != 0)
                    {
                        _wgpuBackend = Goob.WgpuBackend.WgpuBackend.CreateWithWaylandSurface(
                            wlDisplay,
                            wlSurface,
                            size.X,
                            size.Y,
                            _vSync);
                        _sawmillWin.Info(
                            "WebGPU: Linux Wayland surface created (display=0x{Display:X}, surface=0x{Surface:X}, size={Width}x{Height}, vsync={Vsync})",
                            wlDisplay.ToInt64(),
                            wlSurface.ToInt64(),
                            size.X,
                            size.Y,
                            _vSync);
                    }
                    else
                    {
                        var (x11Display, x11Window) = _windowing.WindowGetX11Handle(_mainWindow!);
                        if (x11Display == 0 || x11Window == 0)
                        {
                            _sawmillWin.Error(
                                "WebGPU: failed to obtain a Linux native window handle (Wayland display=0x{WlDisplay:X} surface=0x{WlSurface:X}, X11 display=0x{X11Display:X} window=0x{X11Window:X}).",
                                wlDisplay.ToInt64(),
                                wlSurface.ToInt64(),
                                x11Display.ToInt64(),
                                x11Window);
                            return false;
                        }

                        _wgpuBackend = Goob.WgpuBackend.WgpuBackend.CreateWithXlibWindow(
                            x11Display,
                            x11Window,
                            size.X,
                            size.Y,
                            _vSync);
                        _sawmillWin.Info(
                            "WebGPU: Linux X11 surface created (display=0x{Display:X}, window=0x{Window:X}, size={Width}x{Height}, vsync={Vsync})",
                            x11Display.ToInt64(),
                            x11Window,
                            size.X,
                            size.Y,
                            _vSync);
                    }
                }
                else
                {
                    _sawmillWin.Error("WebGPU: native surface creation is supported on macOS (SDL3 Metal), Windows (HWND) and Linux (X11/Wayland) only.");
                    return false;
                }
                _sawmillWin.Info(
                    "WebGPU surface state: vsync={0}, presentMode={1}, validationScopes={2}",
                    _vSync,
                    _wgpuBackend.ActivePresentMode,
                    _wgpuBackend.ValidationScopesEnabled);
                _wgpuMaxTextureSize = (int) _wgpuBackend.GetMaxTextureDimension2D();

                // WebGPU feature capabilities used by the shared Clyde render paths.
                _hasGLSrgb = true;
                _hasGLFloatFramebuffers = false;
                _hasGLTextureSwizzle = true;
                _hasGLPrimitiveRestart = false;
                _hasGLPrimitiveRestartFixedIndex = false;
                _hasGLReadFramebuffer = true;
                _hasGLUniformBuffers = true;
                _isGLES = false;
                _isGLES2 = false;
                _isCore = false;

                DebugInfo = new ClydeDebugInfo(
                    new OpenGLVersion(4, 1, isES: false, isCore: false),
                    _wgpuBackend.Name,
                    "wgpu-native",
                    _wgpuBackend.AdapterDescription,
                    false,
                    _windowing!.GetDescription());

                var mainLoaded = RtToLoaded(_mainWindow!.RenderTarget);
                _wgpuMainRtId = _wgpuBackend.CreateRenderTarget(
                    size.X,
                    size.Y,
                    Goob.WgpuBackend.WgpuRenderTargetFormat.Rgba8Srgb,
                    depthStencil: true);
                mainLoaded.WgpuRtId = _wgpuMainRtId;
                // With the standard Clyde screen projection, WebGPU storage row 0 is the UI bottom
                // row (same as an OpenGL FBO), so no projection flip is applied.
                mainLoaded.FlipY = false;
                mainLoaded.IsSrgb = true;
                mainLoaded.ColorFormat = RenderTargetColorFormat.Rgba8Srgb;
                _wgpuMainRtLoaded = mainLoaded;

                _sawmillWin.Info(
                    "WebGPU renderer initialized ({0}x{1}): {2}, maxTexture2D={3}",
                    size.X,
                    size.Y,
                    _wgpuBackend.AdapterDescription,
                    _wgpuMaxTextureSize);

                InitWgslCompiler();
                InitRenderingBatchBuffers();
                InitWebGpuRendering();
                LogWebGpuStage2Graphics();
                LogWebGpuStage3AGraphics();
                LogWebGpuStage3BGraphics();
                LogWebGpuStage3CGraphics();
                LogWebGpuStage3DGraphics();

                _sawmillWin.Debug("WebGPU: loading stock textures...");
                LoadStockTextures();

                _sawmillWin.Debug("WebGPU: loading stock shaders...");
                LoadStockShaders();

                _sawmillWin.Debug("WebGPU: setting up RenderHandle...");
                _renderHandle = new RenderHandle(this, _entityManager);

                LogWgpuShaderSummary("init");
                LogWgpuDiagnostics("init");
                return true;
            }
            catch (Exception e)
            {
                _sawmillWin.Error(
                    "WebGPU: failed to initialize wgpu backend on native window; display.renderer=2 unavailable: {0}",
                    e);
                ShutdownWebGpu();
                return false;
            }
        }

        private bool InitMainWindowAndRendererWebBridge()
        {
            _vSync = _cfg.GetCVar(CVars.DisplayVSync);
            DebugTools.AssertNotNull(_windowing);

            _chosenRenderer = Renderer.WebBridge;

            var width = _cfg.GetCVar(CVars.DisplayWidth);
            var height = _cfg.GetCVar(CVars.DisplayHeight);
            var prevWidth = width;
            var prevHeight = height;

            IClydeMonitor? monitor = null;
            var fullscreen = false;

            if (_windowMode == WindowMode.Fullscreen)
            {
                monitor = _monitorHandles[_primaryMonitorId];
                width = monitor.Size.X;
                height = monitor.Size.Y;
                fullscreen = true;
            }

            var parameters = new WindowCreateParameters
            {
                Width = width,
                Height = height,
                Monitor = monitor,
                Fullscreen = fullscreen,
                UseMetal = false,
            };

            var (reg, error) = SharedWindowCreate(null, parameters, null, isMain: true);
            if (reg == null)
            {
                _sawmillWin.Error("WebBridge: failed to create virtual main window: {0}", error);
                return false;
            }

            if (fullscreen)
            {
                reg.PrevWindowSize = (prevWidth, prevHeight);
                reg.PrevWindowPos = (50, 50);
            }

            try
            {
                var server = _webBridgeServer;
                if (server == null)
                {
                    _sawmillWin.Error("WebBridge: server was not initialized by windowing; display.renderer=3 unavailable.");
                    return false;
                }

                var size = ScreenSize;
                _wgpuBackend = new WebBridgeWgpuBackend(server, size.X, size.Y, _sawmillWin);
                _wgpuBackend.SetVSync(_vSync);
                _sawmillWin.Info(
                    "WebBridge surface state: vsync={0}, presentMode={1}, validationScopes={2}, bindPort={3}",
                    _vSync,
                    _wgpuBackend.ActivePresentMode,
                    _wgpuBackend.ValidationScopesEnabled,
                    server.BoundPort);
                _wgpuMaxTextureSize = (int) _wgpuBackend.GetMaxTextureDimension2D();

                // WebGPU feature capabilities used by the shared Clyde render paths.
                _hasGLSrgb = true;
                _hasGLFloatFramebuffers = false;
                _hasGLTextureSwizzle = true;
                _hasGLPrimitiveRestart = false;
                _hasGLPrimitiveRestartFixedIndex = false;
                _hasGLReadFramebuffer = true;
                _hasGLUniformBuffers = true;
                _isGLES = false;
                _isGLES2 = false;
                _isCore = false;

                DebugInfo = new ClydeDebugInfo(
                    new OpenGLVersion(4, 1, isES: false, isCore: false),
                    _wgpuBackend.Name,
                    "webbridge-gwgp-v1",
                    _wgpuBackend.AdapterDescription,
                    false,
                    _windowing!.GetDescription());

                var mainLoaded = RtToLoaded(_mainWindow!.RenderTarget);
                _wgpuMainRtId = _wgpuBackend.CreateRenderTarget(
                    size.X,
                    size.Y,
                    Goob.WgpuBackend.WgpuRenderTargetFormat.Rgba8Srgb,
                    depthStencil: true);
                mainLoaded.WgpuRtId = _wgpuMainRtId;
                mainLoaded.FlipY = false;
                mainLoaded.IsSrgb = true;
                mainLoaded.ColorFormat = RenderTargetColorFormat.Rgba8Srgb;
                _wgpuMainRtLoaded = mainLoaded;

                _sawmillWin.Info(
                    "WebBridge renderer initialized ({0}x{1}): {2}, maxTexture2D={3}",
                    size.X,
                    size.Y,
                    _wgpuBackend.AdapterDescription,
                    _wgpuMaxTextureSize);

                InitWgslCompiler();
                InitRenderingBatchBuffers();
                InitWebGpuRendering();
                LogWebGpuStage2Graphics();
                LogWebGpuStage3AGraphics();
                LogWebGpuStage3BGraphics();
                LogWebGpuStage3CGraphics();
                LogWebGpuStage3DGraphics();

                _sawmillWin.Debug("WebBridge: loading stock textures...");
                LoadStockTextures();

                _sawmillWin.Debug("WebBridge: loading stock shaders...");
                LoadStockShaders();

                _sawmillWin.Debug("WebBridge: setting up RenderHandle...");
                _renderHandle = new RenderHandle(this, _entityManager);

                LogWgpuShaderSummary("init");
                LogWgpuDiagnostics("init");
                return true;
            }
            catch (Exception e)
            {
                _sawmillWin.Error(
                    "WebBridge: failed to initialize GWGP v1 backend; display.renderer=3 unavailable: {0}",
                    e);
                ShutdownWebGpu();
                return false;
            }
        }

        private void ShutdownWebGpu()
        {
            if (_wgpuBackend != null && _clydeSawmill != null)
            {
                LogWgpuShaderSummary("shutdown");
                LogWgpuDiagnostics("shutdown");
                LogWgpuBenchSummary("shutdown");
            }

            DisposeWgpuLightingResources();
            DisposeWgpuPostProcessGlobalResources();

            if (_wgpuScreenBufferTexture != null)
            {
                DeleteTexture(_wgpuScreenBufferTexture.TextureId);
                _wgpuScreenBufferTexture = null;
            }
            _wgpuScreenBufferFormat = Goob.WgpuBackend.WgpuTextureFormat.Rgba32;

            if (_wgpuBackend != null)
            {
                try
                {
                    _wgpuBackend.Dispose();
                }
                catch (Exception e)
                {
                    _sawmillWin?.Warning("WebGPU: backend dispose threw: {0}", e);
                }
                finally
                {
                    _wgpuBackend = null;
                }
            }

            _wgslCompiler = null;
            _wgslDiskCache = null;
            _wgpuMainRtLoaded = null;
            _wgpuMainRtId = 0;
        }
    }
}
