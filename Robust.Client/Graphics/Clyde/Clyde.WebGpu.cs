using System;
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

        // Main window render target lives in the backend render-target handle space; handle 0 is
        // the swapchain surface itself and cannot be used as a sampled/rendered-offscreen target.
        private uint _wgpuMainRtId;
        private LoadedRenderTarget? _wgpuMainRtLoaded;

        private static int _wgpuNativeResolverInstalled;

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

                    _wgpuBackend = Goob.WgpuBackend.WgpuBackend.CreateWithSdlWindow(sdlHandle, size.X, size.Y);
                    _wgpuBackend.SetVSync(_vSync);
                }
                else if (OperatingSystem.IsWindows())
                {
                    var (hinstance, hwnd) = _windowing!.WindowGetWin32Handle(_mainWindow!);
                    if (hwnd == 0)
                    {
                        _sawmillWin.Error("WebGPU: SDL3 Windows main window has a null Win32 HWND, cannot create surface.");
                        return false;
                    }

                    // Create the backend first, then attach the Windows HWND surface through the
                    // W23 seam (reflection keeps this compiling against goob-blood-client main).
                    _wgpuBackend = Goob.WgpuBackend.WgpuBackend.CreateHeadless(size.X, size.Y);
                    if (!CreateWindowsWebGpuSurface(_wgpuBackend, hinstance, hwnd, size.X, size.Y, _vSync))
                    {
                        _sawmillWin.Error(
                            "WebGPU: failed to create Windows WebGPU surface for HWND=0x{Hwnd:X}; display.renderer=2 unavailable on Windows.",
                            hwnd.ToInt64());
                        ShutdownWebGpu();
                        return false;
                    }

                    _wgpuBackend.SetVSync(_vSync);
                }
                else
                {
                    _sawmillWin.Error("WebGPU: native surface creation is supported on macOS (SDL3 Metal) and Windows (HWND) only.");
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
                    "WebGPU renderer initialized on SDL3 Metal window ({0}x{1}): {2}, maxTexture2D={3}",
                    size.X,
                    size.Y,
                    _wgpuBackend.AdapterDescription,
                    _wgpuMaxTextureSize);

                InitWgslCompiler();
                InitRenderingBatchBuffers();
                InitWebGpuRendering();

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
                    "WebGPU: failed to initialize wgpu backend on SDL3 Metal window; display.renderer=2 unavailable: {0}",
                    e);
                ShutdownWebGpu();
                return false;
            }
        }

        private bool InitMainWindowAndRendererWebBridge()
        {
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

        /// <summary>
        /// Windows WebGPU surface seam. W23 adds this exact instance contract to
        /// <c>IWgpuBackend</c>/<c>WgpuBackend</c>:
        /// <c>void CreateSurfaceFromWindowsHwnd(IntPtr hinstance, IntPtr hwnd, uint width, uint height, bool vsync = true)</c>.
        /// Until W23 is merged into goob-blood-client main we resolve it through guarded
        /// reflection, so this builds against main and lights up automatically after the merge.
        /// Integrator #4 can replace the reflection call with a direct typed call in one line.
        /// </summary>
        private bool CreateWindowsWebGpuSurface(
            Goob.WgpuBackend.IWgpuBackend backend,
            IntPtr hinstance,
            IntPtr hwnd,
            int width,
            int height,
            bool vsync)
        {
            const string methodName = "CreateSurfaceFromWindowsHwnd";

            if (backend == null)
            {
                _sawmillWin.Error("WebGPU: CreateWindowsWebGpuSurface called with a null backend.");
                return false;
            }

            if (hwnd == IntPtr.Zero)
            {
                _sawmillWin.Error("WebGPU: CreateWindowsWebGpuSurface called with a null HWND.");
                return false;
            }

            if (width <= 0 || height <= 0)
            {
                _sawmillWin.Error("WebGPU: CreateWindowsWebGpuSurface called with invalid size {0}x{1}.", width, height);
                return false;
            }

            MethodInfo? surfaceMethod = null;
            var surfaceMethodHasVsync = false;
            foreach (var type in new[] { backend.GetType(), typeof(Goob.WgpuBackend.IWgpuBackend) })
            {
                foreach (var candidate in type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (candidate.Name != methodName)
                        continue;

                    var ps = candidate.GetParameters();
                    if (ps.Length == 5 &&
                        ps[0].ParameterType == typeof(IntPtr) &&
                        ps[1].ParameterType == typeof(IntPtr) &&
                        ps[2].ParameterType == typeof(uint) &&
                        ps[3].ParameterType == typeof(uint) &&
                        ps[4].ParameterType == typeof(bool))
                    {
                        surfaceMethod = candidate;
                        surfaceMethodHasVsync = true;
                        break;
                    }

                    if (ps.Length == 4 &&
                        ps[0].ParameterType == typeof(IntPtr) &&
                        ps[1].ParameterType == typeof(IntPtr) &&
                        ps[2].ParameterType == typeof(uint) &&
                        ps[3].ParameterType == typeof(uint))
                    {
                        surfaceMethod = candidate;
                        surfaceMethodHasVsync = false;
                        break;
                    }
                }

                if (surfaceMethod != null)
                    break;
            }

            if (surfaceMethod == null)
            {
                _sawmillWin.Error(
                    "WebGPU: backend '{0}' does not expose {1}(IntPtr hinstance, IntPtr hwnd, uint width, uint height, bool vsync = true). " +
                    "Windows WebGPU surfaces require the W23 goob-blood-client changes (feat/w23-wgpu-win-wgsl).",
                    backend.GetType().FullName,
                    methodName);
                return false;
            }

            try
            {
                object?[] args = surfaceMethodHasVsync
                    ? new object?[] { hinstance, hwnd, (uint) width, (uint) height, vsync }
                    : new object?[] { hinstance, hwnd, (uint) width, (uint) height };
                surfaceMethod.Invoke(backend, args);
                _sawmillWin.Info(
                    "WebGPU: Windows surface created via {0}(hinstance=0x{1:X}, hwnd=0x{2:X}, size={3}x{4}, vsync={5})",
                    methodName,
                    hinstance.ToInt64(),
                    hwnd.ToInt64(),
                    width,
                    height,
                    vsync);
                return true;
            }
            catch (TargetInvocationException e)
            {
                _sawmillWin.Error(
                    "WebGPU: {0} threw for HWND=0x{1:X}: {2}",
                    methodName,
                    hwnd.ToInt64(),
                    e.InnerException ?? e);
                return false;
            }
            catch (Exception e)
            {
                _sawmillWin.Error(
                    "WebGPU: {0} invocation failed for HWND=0x{1:X}: {2}",
                    methodName,
                    hwnd.ToInt64(),
                    e);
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

            if (_wgpuScreenBufferTexture != null)
            {
                DeleteTexture(_wgpuScreenBufferTexture.TextureId);
                _wgpuScreenBufferTexture = null;
            }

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
