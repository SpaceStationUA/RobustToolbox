using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;
using Robust.Client.Input;
using Robust.Shared.Input;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Log;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Utility;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Key = Robust.Client.Input.Keyboard.Key;
using MouseButtonEnum = Robust.Client.Input.Mouse.Button;

namespace Robust.Client.Graphics.Clyde
{
    internal sealed partial class Clyde
    {
        /// <summary>
        /// Virtual windowing backend for display.renderer=3 (WebBridge).
        /// It creates no OS window, loads no SDL3, and tunnels browser input
        /// from the GWGP v1 WebSocket server into Clyde's regular event path.
        /// </summary>
        private sealed partial class WebBridgeWindowingImpl : IWindowingImpl
        {
            private const int DefaultWidth = 1280;
            private const int DefaultHeight = 720;

            [Dependency] private ILogManager _logManager = default!;

            private readonly Clyde _clyde;
            private readonly ISawmill _sawmill;
            private readonly CursorImpl[] _standardCursors = new CursorImpl[(int) StandardCursorShape.CountCursors];

            private WebBridgeServer? _server;
            private int _nextWindowId = 1;
            private string _clipboard = string.Empty;
            private Vector2i _virtualMonitorSize = new(DefaultWidth, DefaultHeight);
            private int _lastKeyModifiers;

            public WebBridgeWindowingImpl(Clyde clyde, IDependencyCollection deps)
            {
                _clyde = clyde;
                deps.InjectDependencies(this, true);
                _sawmill = _logManager.GetSawmill("clyde.win.webbridge");
            }

            public bool Init()
            {
                _server = new WebBridgeServer(_sawmill);
                _server.SetLegacyFlags(false, false, false, false);
                _clyde._webBridgeServer = _server;
                _server.Start();

                InitCursors();
                InitMonitor();

                _sawmill.Info(
                    "WebBridge virtual windowing initialized (no SDL3, no GL): bind={Bind}, static={Static}, assets={Assets}, auth={Auth}",
                    _server.BoundPort,
                    _server.StaticDir,
                    _server.AssetDir,
                    _server.AuthMode);
                return true;
            }

            public void Shutdown()
            {
                var server = _server;
                _server = null;
                if (ReferenceEquals(_clyde._webBridgeServer, server))
                    _clyde._webBridgeServer = null;

                if (server != null)
                {
                    _sawmill.Debug("WebBridge windowing shutdown");
                    server.Dispose();
                }
            }

            public void EnterWindowLoop()
            {
                // Frames are driven by the game loop; the HTTP/WS server owns its own threads.
            }

            public void PollEvents()
            {
                ProcessEvents();
            }

            public void TerminateWindowLoop()
            {
                // No dedicated window thread.
            }

            public void ProcessEvents(bool single = false)
            {
                var server = _server;
                if (server == null)
                    return;

                while (server.InputQueue.TryDequeue(out var ev))
                {
                    try
                    {
                        ProcessInputEvent(ev);
                    }
                    catch (Exception e)
                    {
                        _sawmill.Error("Exception processing WebBridge input event {Kind}: {Error}", ev.Kind, e);
                    }

                    if (single)
                        break;
                }
            }

            public void FlushDispose()
            {
            }

            private void InitMonitor()
            {
                var modes = new[]
                {
                    new VideoMode
                    {
                        Width = DefaultWidth,
                        Height = DefaultHeight,
                        RefreshRate = 60,
                        RedBits = 8,
                        GreenBits = 8,
                        BlueBits = 8,
                    }
                };

                var monitor = new MonitorHandle(
                    1,
                    "WebBridge Virtual Display",
                    _virtualMonitorSize,
                    60,
                    modes);
                _clyde._monitorHandles[1] = monitor;
                _clyde._primaryMonitorId = 1;
            }

            private void InitCursors()
            {
                for (var i = 0; i < _standardCursors.Length; i++)
                {
                    var shape = (StandardCursorShape) i;
                    var wireShape = shape switch
                    {
                        StandardCursorShape.Arrow => 1,
                        StandardCursorShape.IBeam => 3,
                        StandardCursorShape.Crosshair => 4,
                        StandardCursorShape.Hand => 2,
                        StandardCursorShape.Move => 5,
                        StandardCursorShape.NotAllowed => 7,
                        StandardCursorShape.Progress => 6,
                        StandardCursorShape.HResize => 5,
                        StandardCursorShape.VResize => 5,
                        StandardCursorShape.NWSEResize => 5,
                        StandardCursorShape.NESWResize => 5,
                        StandardCursorShape.NWResize => 5,
                        StandardCursorShape.NResize => 5,
                        StandardCursorShape.NEResize => 5,
                        StandardCursorShape.EResize => 5,
                        StandardCursorShape.SEResize => 5,
                        StandardCursorShape.SResize => 5,
                        StandardCursorShape.SWResize => 5,
                        StandardCursorShape.WResize => 5,
                        _ => 0,
                    };
                    _standardCursors[i] = new CursorImpl(this, _clyde.AllocRid(), (byte) wireShape);
                }
            }

            public ICursor CursorGetStandard(StandardCursorShape shape)
            {
                var index = (int) shape;
                if (index < 0 || index >= _standardCursors.Length)
                    return _standardCursors[0];
                return _standardCursors[index];
            }

            public ICursor CursorCreate(Image<Rgba32> image, Vector2i hotSpot)
            {
                // Custom cursors are reported as the default arrow shape to the browser.
                return new CursorImpl(this, _clyde.AllocRid(), 0);
            }

            public void CursorSet(WindowReg window, ICursor? cursor)
            {
                CheckWindowDisposed(window);
                cursor ??= CursorGetStandard(StandardCursorShape.Arrow);
                if (cursor is not CursorImpl impl)
                    return;
                if (impl.Id == default)
                    throw new ObjectDisposedException(nameof(cursor));

                _server?.SetCursorShape(impl.WireShape);
            }

            public (WindowReg?, string? error) WindowCreate(
                GLContextSpec? spec,
                WindowCreateParameters parameters,
                WindowReg? share,
                WindowReg? owner)
            {
                var width = Math.Clamp(parameters.Width, 1, ushort.MaxValue);
                var height = Math.Clamp(parameters.Height, 1, ushort.MaxValue);

                var reg = new WebBridgeWindowReg
                {
                    Id = new WindowId(_nextWindowId++),
                    Title = parameters.Title ?? string.Empty,
                    FramebufferSize = new Vector2i(width, height),
                    WindowSize = new Vector2i(width, height),
                    PrevWindowSize = new Vector2i(width, height),
                    PixelRatio = Vector2.One,
                    WindowScale = Vector2.One,
                    WindowPos = new Vector2i(0, 0),
                    PrevWindowPos = new Vector2i(0, 0),
                    IsVisible = parameters.Visible,
                    IsFocused = parameters.Main,
                };
                reg.Handle = new WindowHandle(_clyde, reg);
                reg.Owner = reg.Handle;

                if (parameters.Main)
                    _server?.SetCanvasSize(width, height);

                _sawmill.Debug(
                    "WebBridge virtual window created: id={Id}, {Width}x{Height}, main={Main}",
                    reg.Id,
                    width,
                    height,
                    parameters.Main);
                return (reg, null);
            }

            public void WindowDestroy(WindowReg window)
            {
                if (window is WebBridgeWindowReg reg)
                    reg.IsDisposed = true;
            }

            public void WindowSetTitle(WindowReg window, string title)
            {
                window.Title = title ?? string.Empty;
            }

            public void WindowSetMonitor(WindowReg window, IClydeMonitor monitor)
            {
                // Single virtual monitor; ignored.
            }

            public IClydeMonitor? WindowGetMonitor(WindowReg window)
            {
                return _clyde._monitorHandles.TryGetValue(_clyde._primaryMonitorId, out var monitor)
                    ? monitor
                    : null;
            }

            public void WindowSetSize(WindowReg window, Vector2i size)
            {
                CheckWindowDisposed(window);
                size = new Vector2i(Math.Max(1, size.X), Math.Max(1, size.Y));
                if (window.FramebufferSize == size && window.WindowSize == size)
                    return;

                var oldSize = window.FramebufferSize;
                window.FramebufferSize = size;
                window.WindowSize = size;
                _clyde.SendWindowResized(window, oldSize);
            }

            public void WindowSetVisible(WindowReg window, bool visible)
            {
                window.IsVisible = visible;
            }

            public void WindowSetRelativeMouseMode(WindowReg window, bool enabled)
            {
                // Browser pointer lock is not wired for the WebBridge stage; keep state only.
                if (window is WebBridgeWindowReg reg)
                    reg.RelativeMouseMode = enabled;
            }

            public void WindowRequestAttention(WindowReg window)
            {
            }

            public void WindowSetProgress(WindowReg reg, WindowProgressState state, float value)
            {
            }

            public void WindowMaximize(WindowReg window)
            {
                // No OS window to maximize.
            }

            public void WindowSwapBuffers(WindowReg window)
            {
                // Frames are presented by WebBridgeWgpuBackend.PresentSurface.
            }

            public uint? WindowGetX11Id(WindowReg window) => null;

            public nint? WindowGetX11Display(WindowReg window) => null;

            public nint? WindowGetWin32Window(WindowReg window) => null;

            public nint WindowGetSdlHandle(WindowReg window) => 0;

            public (nint Hinstance, nint Hwnd) WindowGetWin32Handle(WindowReg reg) => (0, 0);

            public (nint Display, ulong Window) WindowGetX11Handle(WindowReg reg) => (0, 0);

            public (nint Display, nint Surface) WindowGetWaylandHandle(WindowReg reg) => (0, 0);

            public string? KeyGetName(Key key)
            {
                return key == Key.Unknown ? null : key.ToString();
            }

            public Task<string> ClipboardGetText(WindowReg mainWindow)
            {
                return Task.FromResult(_clipboard);
            }

            public void ClipboardSetText(WindowReg mainWindow, string text)
            {
                _clipboard = text ?? string.Empty;
            }

            public void UpdateMainWindowMode()
            {
                // Virtual window covers the whole browser canvas.
            }

            public void GLMakeContextCurrent(WindowReg? reg)
            {
            }

            public void GLSwapInterval(WindowReg reg, int interval)
            {
            }

            public unsafe void* GLGetProcAddress(string procName) => null;

            public void RunOnWindowThread(Action a)
            {
                a();
            }

            public void TextInputSetRect(WindowReg reg, UIBox2i rect, int cursor)
            {
            }

            public void TextInputStart(WindowReg reg)
            {
            }

            public void TextInputStop(WindowReg reg)
            {
            }

            public string GetDescription()
            {
                return "WebBridge virtual windowing (GWGP v1, headless Chrome, no SDL3)";
            }

            private static void CheckWindowDisposed(WindowReg reg)
            {
                if (reg.IsDisposed)
                    throw new ObjectDisposedException("Window disposed");
            }

            private void ProcessInputEvent(WebBridgeInputEvent ev)
            {
                switch (ev.Kind)
                {
                    case WebBridgeInputKind.Resize:
                        ProcessResize(ev.A, ev.B, ev.X);
                        break;
                    case WebBridgeInputKind.Key:
                        ProcessKey(ev.A, ev.B, (int) ev.X);
                        break;
                    case WebBridgeInputKind.Text:
                        ProcessText(ev.Text ?? string.Empty);
                        break;
                    case WebBridgeInputKind.MouseMove:
                        ProcessMouseMove(ev.X, ev.Y);
                        break;
                    case WebBridgeInputKind.MouseButton:
                        ProcessMouseButton(ev.A, ev.B != 0, ev.X, ev.Y);
                        break;
                    case WebBridgeInputKind.MouseWheel:
                        ProcessMouseWheel(ev.X, ev.Y, ev.Z, ev.W);
                        break;
                    case WebBridgeInputKind.Focus:
                        ProcessFocus(ev.A != 0);
                        break;
                    case WebBridgeInputKind.ClipboardPaste:
                        ProcessText(ev.Text ?? string.Empty);
                        break;
                }
            }

            private void ProcessResize(int width, int height, float dpr)
            {
                var window = _clyde._mainWindow;
                if (window == null)
                    return;

                width = Math.Clamp(width, 1, ushort.MaxValue);
                height = Math.Clamp(height, 1, ushort.MaxValue);
                var newSize = new Vector2i(width, height);
                var oldSize = window.FramebufferSize;
                window.FramebufferSize = newSize;
                window.WindowSize = newSize;
                window.PixelRatio = dpr > 0f ? new Vector2(dpr, dpr) : Vector2.One;

                if (oldSize != newSize)
                    _clyde.SendWindowResized(window, oldSize);
            }

            private void ProcessKey(int state, int robustKey, int modifiers)
            {
                var key = (Key) (byte) robustKey;
                if (key == Key.Unknown || robustKey > byte.MaxValue)
                    return;

                _lastKeyModifiers = modifiers;
                var shift = (modifiers & 1) != 0;
                var control = (modifiers & 2) != 0;
                var alt = (modifiers & 4) != 0;
                var system = (modifiers & 8) != 0;
                var repeat = state == 2;

                var args = new KeyEventArgs(
                    key,
                    repeat,
                    alt,
                    control,
                    shift,
                    system,
                    robustKey,
                    0,
                    altGr: false);

                if (state == 0)
                    _clyde.SendKeyUp(args);
                else
                    _clyde.SendKeyDown(args);
            }

            private void ProcessText(string text)
            {
                if (string.IsNullOrEmpty(text))
                    return;
                _clyde.SendText(new TextEnteredEventArgs(text));
            }

            private void ProcessMouseMove(float x, float y)
            {
                var window = _clyde._mainWindow;
                if (window == null)
                    return;

                var newPos = new Vector2(x, y);
                var delta = newPos - window.LastMousePos;
                window.LastMousePos = newPos;
                _clyde._currentHoveredWindow = window;
                _clyde.SendMouseMove(new MouseMoveEventArgs(delta, new ScreenCoordinates(newPos, window.Id)));
            }

            private void ProcessMouseButton(int button, bool down, float x, float y)
            {
                var window = _clyde._mainWindow;
                if (window == null)
                    return;

                var newPos = new Vector2(x, y);
                window.LastMousePos = newPos;
                _clyde._currentHoveredWindow = window;

                // DOM PointerEvent.button: 0 left, 1 middle, 2 right, 3/4 extra buttons.
                MouseButtonEnum mapped = button switch
                {
                    0 => MouseButtonEnum.Left,
                    1 => MouseButtonEnum.Middle,
                    2 => MouseButtonEnum.Right,
                    3 => MouseButtonEnum.Button4,
                    4 => MouseButtonEnum.Button5,
                    _ => MouseButtonEnum.Left,
                };
                var key = Mouse.MouseButtonToKey(mapped);
                _sawmill.Debug(
                    "WebBridge mouse button: dom={DomButton}, mapped={Mapped}, key={Key}, down={Down}",
                    button,
                    mapped,
                    key,
                    down);
                var mods = _lastKeyModifiers;
                var args = new KeyEventArgs(
                    key,
                    false,
                    (mods & 4) != 0,
                    (mods & 2) != 0,
                    (mods & 1) != 0,
                    (mods & 8) != 0,
                    0,
                    0,
                    altGr: false);

                if (down)
                    _clyde.SendKeyDown(args);
                else
                    _clyde.SendKeyUp(args);
            }

            private void ProcessMouseWheel(float dx, float dy, float x, float y)
            {
                var window = _clyde._mainWindow;
                if (window == null)
                    return;

                var newPos = new Vector2(x, y);
                window.LastMousePos = newPos;
                _clyde._currentHoveredWindow = window;
                _clyde.SendScroll(new MouseWheelEventArgs(
                    new Vector2(dx, dy),
                    new ScreenCoordinates(newPos, window.Id)));
            }

            private void ProcessFocus(bool focused)
            {
                var window = _clyde._mainWindow;
                if (window == null)
                    return;

                window.IsFocused = focused;
                _clyde.SendWindowFocus(new WindowFocusedEventArgs(focused, window.Handle));
            }

            private sealed class WebBridgeWindowReg : WindowReg
            {
                public bool RelativeMouseMode;
            }

            private sealed class CursorImpl : ICursor
            {
                private readonly WebBridgeWindowingImpl _owner;
                public ClydeHandle Id { get; private set; }
                public byte WireShape { get; }

                public CursorImpl(WebBridgeWindowingImpl owner, ClydeHandle id, byte wireShape)
                {
                    _owner = owner;
                    Id = id;
                    WireShape = wireShape;
                }

                ~CursorImpl()
                {
                    Id = default;
                }

                public void Dispose()
                {
                    Id = default;
                    GC.SuppressFinalize(this);
                }
            }
        }
    }
}
