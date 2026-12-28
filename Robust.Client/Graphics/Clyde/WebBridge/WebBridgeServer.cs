using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Robust.Shared.Log;

namespace Robust.Client.Graphics.Clyde
{
    /// <summary>
    /// Thread-safe telemetry exposed by <c>GET /__bridge_stats</c>.
    /// </summary>
    internal sealed class WebBridgeStats
    {
        private long _framesSent;
        private long _framesAcked;
        private long _rawCmdBytes;
        private long _deflatedCmdBytes;
        private long _texAssets;
        private long _audioAssets;
        private long _shaderAssets;
        private long _wsRejects401;
        private long _inputEventsReceived;
        private long _textInputsReceived;
        private long _audioClipsDefined;
        private long _audioDefinedLazy;
        private long _audioIndexHits;
        private long _ffmpegRuns;
        private long _audioPlays;
        private long _assetRequests;
        private long _assetBytesServed;
        private long _lazyTexturesDefined;
        private long _lossyTexturesEncoded;
        private long _losslessTexturesEncoded;
        private long _texIndexHits;
        private long _bundleDeflateFrames;
        private long _geomCacheHits;
        private long _geomCacheMisses;
        private long _geomCacheBypassedOneShot;
        private long _geomBytesSaved;
        private long _subImageSkippedUnchanged;
        private long _subImageDirtyRowsSent;
        private uint _clientCaps;
        private int _connectedClients;
        private int _lastCanvasW;
        private int _lastCanvasH;
        private string _lastTextInput = string.Empty;
        private int _glContextCreated;
        private int _glBindingsLoaded;
        private int _sdlWindowCreated;
        private int _openAlInitialized;

        public int Renderer { get; set; } = 3;
        public int ConnectedClients => Volatile.Read(ref _connectedClients);
        public long FramesSent => Interlocked.Read(ref _framesSent);
        public long FramesAcked => Interlocked.Read(ref _framesAcked);
        public long RawCmdBytes => Interlocked.Read(ref _rawCmdBytes);
        public long DeflatedCmdBytes => Interlocked.Read(ref _deflatedCmdBytes);
        public long TexAssets => Interlocked.Read(ref _texAssets);
        public long AudioAssets => Interlocked.Read(ref _audioAssets);
        public long ShaderAssets => Interlocked.Read(ref _shaderAssets);
        public long WsRejects401 => Interlocked.Read(ref _wsRejects401);
        public long InputEventsReceived => Interlocked.Read(ref _inputEventsReceived);
        public long TextInputsReceived => Interlocked.Read(ref _textInputsReceived);
        public long AudioClipsDefined => Interlocked.Read(ref _audioClipsDefined);
        public long AudioDefinedLazy => Interlocked.Read(ref _audioDefinedLazy);
        public long AudioIndexHits => Interlocked.Read(ref _audioIndexHits);
        public long FfmpegRuns => Interlocked.Read(ref _ffmpegRuns);
        public long AudioPlays => Interlocked.Read(ref _audioPlays);
        public long AssetRequests => Interlocked.Read(ref _assetRequests);
        public long AssetBytesServed => Interlocked.Read(ref _assetBytesServed);
        public long LazyTexturesDefined => Interlocked.Read(ref _lazyTexturesDefined);
        public long LossyTexturesEncoded => Interlocked.Read(ref _lossyTexturesEncoded);
        public long LosslessTexturesEncoded => Interlocked.Read(ref _losslessTexturesEncoded);
        public long TexIndexHits => Interlocked.Read(ref _texIndexHits);
        public long BundleDeflateFrames => Interlocked.Read(ref _bundleDeflateFrames);
        public long GeomCacheHits => Interlocked.Read(ref _geomCacheHits);
        public long GeomCacheMisses => Interlocked.Read(ref _geomCacheMisses);
        public long GeomCacheBypassedOneShot => Interlocked.Read(ref _geomCacheBypassedOneShot);
        public long GeomBytesSaved => Interlocked.Read(ref _geomBytesSaved);
        public long SubImageSkippedUnchanged => Interlocked.Read(ref _subImageSkippedUnchanged);
        public long SubImageDirtyRowsSent => Interlocked.Read(ref _subImageDirtyRowsSent);
        public uint ClientCaps => Volatile.Read(ref _clientCaps);
        public long AvgDeflatedFrameBytes
        {
            get
            {
                var frames = FramesSent;
                return frames > 0 ? DeflatedCmdBytes / frames : 0;
            }
        }
        public int LastCanvasW => Volatile.Read(ref _lastCanvasW);
        public int LastCanvasH => Volatile.Read(ref _lastCanvasH);
        public string LastTextInput => Volatile.Read(ref _lastTextInput) ?? string.Empty;
        public bool GlContextCreated => Volatile.Read(ref _glContextCreated) != 0;
        public bool GlBindingsLoaded => Volatile.Read(ref _glBindingsLoaded) != 0;
        public bool SdlWindowCreated => Volatile.Read(ref _sdlWindowCreated) != 0;
        public bool OpenAlInitialized => Volatile.Read(ref _openAlInitialized) != 0;

        public void AddFrameSent() => Interlocked.Increment(ref _framesSent);
        public void AddFrameAcked() => Interlocked.Increment(ref _framesAcked);
        public void AddCmdBytes(long raw, long deflated)
        {
            Interlocked.Add(ref _rawCmdBytes, raw);
            Interlocked.Add(ref _deflatedCmdBytes, deflated);
        }

        public void AddTexAsset() => Interlocked.Increment(ref _texAssets);
        public void AddAudioAsset() => Interlocked.Increment(ref _audioAssets);
        public void AddShaderAsset() => Interlocked.Increment(ref _shaderAssets);
        public void AddWsReject401() => Interlocked.Increment(ref _wsRejects401);
        public void AddInputEvent() => Interlocked.Increment(ref _inputEventsReceived);
        public void AddTextInput(string text)
        {
            Interlocked.Increment(ref _textInputsReceived);
            Volatile.Write(ref _lastTextInput, text ?? string.Empty);
        }

        public void AddClipDefined() => Interlocked.Increment(ref _audioClipsDefined);
        public void AddClipDefinedLazy() => Interlocked.Increment(ref _audioDefinedLazy);
        public void AddAudioIndexHit() => Interlocked.Increment(ref _audioIndexHits);
        public void AddFfmpegRun() => Interlocked.Increment(ref _ffmpegRuns);
        public void AddAudioPlay() => Interlocked.Increment(ref _audioPlays);
        public void AddLazyTextureDefined() => Interlocked.Increment(ref _lazyTexturesDefined);
        public void AddLossyTextureEncoded() => Interlocked.Increment(ref _lossyTexturesEncoded);
        public void AddLosslessTextureEncoded() => Interlocked.Increment(ref _losslessTexturesEncoded);
        public void AddTexIndexHit() => Interlocked.Increment(ref _texIndexHits);
        public void AddBundleDeflateFrame() => Interlocked.Increment(ref _bundleDeflateFrames);
        public void AddGeomCacheHit(long bytesSaved)
        {
            Interlocked.Increment(ref _geomCacheHits);
            Interlocked.Add(ref _geomBytesSaved, bytesSaved);
        }

        public void AddGeomCacheMiss() => Interlocked.Increment(ref _geomCacheMisses);
        public void AddGeomCacheBypassedOneShot() => Interlocked.Increment(ref _geomCacheBypassedOneShot);
        public void AddSubImageSkippedUnchanged() => Interlocked.Increment(ref _subImageSkippedUnchanged);
        public void AddSubImageDirtyRowsSent(int dirtyHeight) =>
            Interlocked.Add(ref _subImageDirtyRowsSent, Math.Max(0, dirtyHeight));

        public void SetClientCaps(uint caps) => Volatile.Write(ref _clientCaps, caps);

        public void AddAssetRequest(long byteLength)
        {
            Interlocked.Increment(ref _assetRequests);
            Interlocked.Add(ref _assetBytesServed, byteLength);
        }

        public void SetConnectedClients(int count) => Volatile.Write(ref _connectedClients, count);
        public void SetLastCanvas(int width, int height)
        {
            Volatile.Write(ref _lastCanvasW, width);
            Volatile.Write(ref _lastCanvasH, height);
        }

        public void SetGlContextCreated(bool value) => Volatile.Write(ref _glContextCreated, value ? 1 : 0);
        public void SetGlBindingsLoaded(bool value) => Volatile.Write(ref _glBindingsLoaded, value ? 1 : 0);
        public void SetSdlWindowCreated(bool value) => Volatile.Write(ref _sdlWindowCreated, value ? 1 : 0);
        public void SetOpenAlInitialized(bool value) => Volatile.Write(ref _openAlInitialized, value ? 1 : 0);
    }

    /// <summary>
    /// Pure BCL HTTP/1.1 + WebSocket front end for the headless Clyde WebBridge renderer.
    /// Owns static file serving, content-addressed assets, whitelist auth and browser input telemetry.
    /// </summary>
    internal sealed class WebBridgeServer : IDisposable
    {
        public const string DefaultStaticDir = "/Users/daniilmiroshnykov/code/station/goob-blood-client/web-client";
        public const string DefaultBind = "127.0.0.1:8787";
        private const string SessionCookieName = "goob_session";
        private const int MaxHeaderBytes = 64 * 1024;
        private const int MaxLoginBodyBytes = 8 * 1024;
        private const int MaxWsPacketBytes = 8 * 1024 * 1024;
        private const int MaxCookiePayloadBytes = 12 * 1024;
        private static readonly byte[] WebSocketGuid = Encoding.ASCII.GetBytes("258EAFA5-E914-47DA-95CA-C5AB0DC85B11");

        private readonly ISawmill _sawmill;
        private readonly IPAddress _bindAddress;
        private readonly int _port;
        private readonly string _staticDir;
        private readonly string _staticDirPrefix;
        private readonly string _assetDir;
        private readonly bool _authRequired;
        private readonly Dictionary<string, byte[]> _whitelist = new(StringComparer.Ordinal);
        private readonly byte[] _sessionSecret;
        private readonly ConcurrentDictionary<string, byte> _writtenAssets = new(StringComparer.Ordinal);
        private readonly ConcurrentQueue<WebBridgeInputEvent> _inputQueue = new();
        private readonly ConcurrentQueue<byte[]> _audioQueue = new();
        private readonly long _startedTimestamp;
        private readonly CancellationTokenSource _shutdownCts = new();

        private TcpListener? _listener;
        private Task? _acceptTask;
        private ClientConnection? _activeClient;
        private ulong _connectionGeneration;
        private uint _lastAckedSeq;
        private int _snapshotRequested;
        private ulong _snapshotGeneration;
        private readonly object _snapshotLock = new();
        private readonly object _clientLock = new();
        private int _canvasWidth = 1280;
        private int _canvasHeight = 720;
        private int _cursorShape = 1;
        private int _cursorDirty;
        private bool _disposed;
        private readonly AutoResetEvent _wakeEvent = new(false);
        private long _lastAckTimestamp = Stopwatch.GetTimestamp();
        private long _texBackingBytes;
        private readonly object _rttLock = new();
        private const int FrameRttRingSize = 32;
        private readonly uint[] _frameSentSeq = new uint[FrameRttRingSize];
        private readonly long[] _frameSentTimestamp = new long[FrameRttRingSize];
        private readonly long[] _frameSentBytes = new long[FrameRttRingSize];
        private uint _lastRecordedSeq;
        private double _lastFrameRttMs;
        private int _inFlightLimit = 6;
        private int _targetFps = 60;
        private long _skippedPacingFrames;

        public WebBridgeStats Stats { get; } = new();
        public string AssetDir => _assetDir;
        public string StaticDir => _staticDir;
        public ConcurrentQueue<WebBridgeInputEvent> InputQueue => _inputQueue;
        public bool AuthRequired => _authRequired;
        public string AuthMode => _authRequired ? "whitelist" : "off";
        public Func<IReadOnlyList<byte[]>>? AudioSnapshotProvider { get; set; }
        public int CanvasWidth => Volatile.Read(ref _canvasWidth);
        public int CanvasHeight => Volatile.Read(ref _canvasHeight);
        public int CurrentCursorShape => Volatile.Read(ref _cursorShape);
        public uint LastAckedFrameSeq => Volatile.Read(ref _lastAckedSeq);
        public ulong CurrentClientGeneration => Volatile.Read(ref _connectionGeneration);
        public double LastFrameRttMs => Volatile.Read(ref _lastFrameRttMs);
        public int InFlightLimit => Volatile.Read(ref _inFlightLimit);
        public int TargetFps => Volatile.Read(ref _targetFps);
        public long SkippedPacingFrames => Interlocked.Read(ref _skippedPacingFrames);
        public double MsSinceLastAck => Stopwatch.GetElapsedTime(Volatile.Read(ref _lastAckTimestamp)).TotalMilliseconds;
        public long TexBackingBytes => Interlocked.Read(ref _texBackingBytes);

        public void AddTexBackingBytes(long delta)
        {
            if (delta != 0)
                Interlocked.Add(ref _texBackingBytes, delta);
        }

        public void ResetTexBackingBytes() => Interlocked.Exchange(ref _texBackingBytes, 0);

        public void SignalWake()
        {
            try
            {
                _wakeEvent.Set();
            }
            catch (ObjectDisposedException)
            {
                // Server is shutting down.
            }
        }

        public void WaitForWake(int timeoutMs)
        {
            if (Volatile.Read(ref _disposed) || timeoutMs <= 0)
                return;
            try
            {
                _wakeEvent.WaitOne(timeoutMs);
            }
            catch (ObjectDisposedException)
            {
                // Server is shutting down.
            }
        }

        public uint ActiveClientCaps
        {
            get
            {
                var client = Volatile.Read(ref _activeClient);
                return client != null ? Volatile.Read(ref client.Caps) : 0u;
            }
        }

        public bool SupportsBundleDeflate => (ActiveClientCaps & WebBridgeClientCaps.BundleDeflate) != 0;
        public bool SupportsGeomCache => (ActiveClientCaps & WebBridgeClientCaps.GeomCache) != 0;

        public long BytesInFlight
        {
            get
            {
                lock (_rttLock)
                {
                    var acked = Volatile.Read(ref _lastAckedSeq);
                    var last = _lastRecordedSeq;
                    long total = 0;
                    for (var i = 0; i < FrameRttRingSize; i++)
                    {
                        var seq = _frameSentSeq[i];
                        if (seq == 0)
                            continue;
                        if (seq > acked && seq <= last)
                            total += _frameSentBytes[i];
                    }

                    return Math.Max(0, total);
                }
            }
        }

        public bool IsClientReady
        {
            get
            {
                var client = Volatile.Read(ref _activeClient);
                return client != null && Volatile.Read(ref client.Ready) != 0;
            }
        }

        public WebBridgeServer(ISawmill sawmill)
        {
            _sawmill = sawmill;
            _startedTimestamp = Stopwatch.GetTimestamp();

            var bind = GetEnv("WEB_BRIDGE_BIND", DefaultBind).Trim();
            ParseBind(bind, out _bindAddress, out _port);

            _staticDir = Path.GetFullPath(GetEnv("WEB_BRIDGE_STATIC_DIR", DefaultStaticDir));
            _staticDirPrefix = _staticDir.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                ? _staticDir
                : _staticDir + Path.DirectorySeparatorChar;
            _assetDir = Path.GetFullPath(GetEnv("WEB_BRIDGE_ASSET_DIR", Path.Combine(Path.GetTempPath(), "ss14-web-assets")));

            Directory.CreateDirectory(Path.Combine(_assetDir, "tex"));
            Directory.CreateDirectory(Path.Combine(_assetDir, "audio"));
            Directory.CreateDirectory(Path.Combine(_assetDir, "shader"));

            var authMode = GetEnv("WEB_BRIDGE_AUTH_MODE", "off").Trim();
            _authRequired = string.Equals(authMode, "whitelist", StringComparison.OrdinalIgnoreCase);

            LoadWhitelist();

            var secretEnv = Environment.GetEnvironmentVariable("WEB_BRIDGE_SESSION_SECRET");
            if (!string.IsNullOrEmpty(secretEnv))
            {
                _sessionSecret = SHA256.HashData(Encoding.UTF8.GetBytes(secretEnv));
            }
            else
            {
                _sessionSecret = RandomNumberGenerator.GetBytes(32);
            }

            _sawmill.Info(
                "WebBridge server config: bind={Bind}, staticDir={StaticDir}, assetDir={AssetDir}, authMode={AuthMode}, users={Users}",
                bind,
                _staticDir,
                _assetDir,
                AuthMode,
                _whitelist.Count);
        }

        private static string GetEnv(string name, string fallback)
        {
            var value = Environment.GetEnvironmentVariable(name);
            return string.IsNullOrWhiteSpace(value) ? fallback : value;
        }

        private static void ParseBind(string bind, out IPAddress address, out int port)
        {
            var host = "127.0.0.1";
            var portText = bind;
            var colon = bind.LastIndexOf(':');
            if (colon >= 0)
            {
                host = bind[..colon];
                portText = bind[(colon + 1)..];
            }

            if (!int.TryParse(portText, NumberStyles.Integer, CultureInfo.InvariantCulture, out port) ||
                port < 0 || port > ushort.MaxValue)
            {
                throw new InvalidOperationException($"Invalid WEB_BRIDGE_BIND '{bind}'.");
            }

            if (string.IsNullOrWhiteSpace(host) || host == "localhost")
                address = IPAddress.Loopback;
            else if (host == "*" || host == "0.0.0.0")
                address = IPAddress.Any;
            else if (!IPAddress.TryParse(host, out address!))
                address = Dns.GetHostAddresses(host).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                          ?? IPAddress.Loopback;
        }

        private void LoadWhitelist()
        {
            var file = Environment.GetEnvironmentVariable("WEB_BRIDGE_WHITELIST_FILE");
            if (!string.IsNullOrWhiteSpace(file) && File.Exists(file))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllBytes(file));
                    if (doc.RootElement.TryGetProperty("users", out var users) && users.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var user in users.EnumerateArray())
                        {
                            if (!user.TryGetProperty("username", out var usernameProp) ||
                                !user.TryGetProperty("tokenSha256", out var hashProp) ||
                                usernameProp.ValueKind != JsonValueKind.String ||
                                hashProp.ValueKind != JsonValueKind.String)
                            {
                                continue;
                            }

                            var username = usernameProp.GetString();
                            var hashHex = hashProp.GetString();
                            if (string.IsNullOrWhiteSpace(username) || hashHex == null || hashHex.Length != 64)
                                continue;

                            try
                            {
                                var hash = Convert.FromHexString(hashHex);
                                if (hash.Length == 32)
                                    _whitelist[username] = hash;
                            }
                            catch (FormatException)
                            {
                                // Ignore malformed hashes.
                            }
                        }
                    }
                }
                catch (Exception e)
                {
                    _sawmill.Warning("WebBridge: failed to parse whitelist file '{File}': {Error}", file, e.Message);
                }
            }

            var token = Environment.GetEnvironmentVariable("WEB_BRIDGE_WHITELIST_TOKEN");
            if (!string.IsNullOrEmpty(token))
            {
                _whitelist["Tester"] = SHA256.HashData(Encoding.UTF8.GetBytes(token.Trim()));
            }
        }

        public void Start()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var listener = new TcpListener(_bindAddress, _port);
            listener.Start(128);
            _listener = listener;
            _acceptTask = Task.Run(AcceptLoopAsync);
            _sawmill.Info("WebBridge server listening on http://{Address}:{Port}/", _bindAddress, ((IPEndPoint) listener.LocalEndpoint).Port);
        }

        public int BoundPort
        {
            get
            {
                return _listener?.LocalEndpoint is IPEndPoint ep ? ep.Port : _port;
            }
        }

        public void SetCanvasSize(int width, int height)
        {
            if (width <= 0 || height <= 0)
                return;
            Volatile.Write(ref _canvasWidth, Math.Min(width, ushort.MaxValue));
            Volatile.Write(ref _canvasHeight, Math.Min(height, ushort.MaxValue));
        }

        public void SetLegacyFlags(bool glContextCreated, bool glBindingsLoaded, bool sdlWindowCreated, bool openAlInitialized)
        {
            Stats.SetGlContextCreated(glContextCreated);
            Stats.SetGlBindingsLoaded(glBindingsLoaded);
            Stats.SetSdlWindowCreated(sdlWindowCreated);
            Stats.SetOpenAlInitialized(openAlInitialized);
        }

        public void SetCursorShape(int shape)
        {
            if (shape < 0 || shape > 7)
                shape = 0;
            if (Volatile.Read(ref _cursorShape) == shape)
                return;
            Volatile.Write(ref _cursorShape, shape);
            Volatile.Write(ref _cursorDirty, 1);
        }

        public bool ConsumeCursorUpdate(out int shape)
        {
            shape = Volatile.Read(ref _cursorShape);
            return Interlocked.Exchange(ref _cursorDirty, 0) != 0;
        }

        public void EnqueueAudioMessage(byte[] packet)
        {
            _audioQueue.Enqueue(packet);
        }

        public void ClearAudioMessages()
        {
            while (_audioQueue.TryDequeue(out _))
            {
            }
        }

        public void DrainAudioMessages(List<byte[]> destination)
        {
            while (_audioQueue.TryDequeue(out var packet))
                destination.Add(packet);
        }

        public void SendPacket(byte[] packet)
        {
            var client = Volatile.Read(ref _activeClient);
            if (client == null)
                return;
            client.Outbound.Writer.TryWrite(packet);
        }

        private void SendToConnection(ClientConnection client, byte[] packet)
        {
            client.Outbound.Writer.TryWrite(packet);
        }

        public bool TryConsumeSnapshotRequest(out ulong generation)
        {
            lock (_snapshotLock)
            {
                if (Volatile.Read(ref _snapshotRequested) == 0)
                {
                    generation = 0;
                    return false;
                }

                generation = _snapshotGeneration;
                Interlocked.Exchange(ref _snapshotRequested, 0);
                return true;
            }
        }

        public void ResetAckBaseline(uint frameSeq)
        {
            lock (_rttLock)
            {
                for (var i = 0; i < FrameRttRingSize; i++)
                {
                    _frameSentSeq[i] = 0;
                    _frameSentTimestamp[i] = 0;
                    _frameSentBytes[i] = 0;
                }

                _lastRecordedSeq = frameSeq;
            }

            Volatile.Write(ref _lastAckTimestamp, Stopwatch.GetTimestamp());

            while (true)
            {
                var current = Volatile.Read(ref _lastAckedSeq);
                if (frameSeq <= current)
                    return;
                if (Interlocked.CompareExchange(ref _lastAckedSeq, frameSeq, current) == current)
                    return;
            }
        }

        public void MarkFrameSent(uint frameSeq, int packetBytes = 0)
        {
            lock (_rttLock)
            {
                var index = (int) (frameSeq & (FrameRttRingSize - 1));
                _frameSentSeq[index] = frameSeq;
                _frameSentTimestamp[index] = Stopwatch.GetTimestamp();
                _frameSentBytes[index] = Math.Max(0, packetBytes);
                if (unchecked((int) (frameSeq - _lastRecordedSeq)) > 0)
                    _lastRecordedSeq = frameSeq;
            }
        }

        private void ClearFrameTracking()
        {
            lock (_rttLock)
            {
                for (var i = 0; i < FrameRttRingSize; i++)
                {
                    _frameSentSeq[i] = 0;
                    _frameSentTimestamp[i] = 0;
                    _frameSentBytes[i] = 0;
                }

                _lastRecordedSeq = Volatile.Read(ref _lastAckedSeq);
            }
        }

        public void RecordFrameAckRtt(uint frameSeq)
        {
            Volatile.Write(ref _lastAckTimestamp, Stopwatch.GetTimestamp());
            lock (_rttLock)
            {
                var index = (int) (frameSeq & (FrameRttRingSize - 1));
                if (_frameSentSeq[index] != frameSeq)
                    return;
                var sent = _frameSentTimestamp[index];
                _frameSentSeq[index] = 0;
                _frameSentTimestamp[index] = 0;
                _frameSentBytes[index] = 0;
                if (sent == 0)
                    return;

                var rttMs = Stopwatch.GetElapsedTime(sent).TotalMilliseconds;
                if (double.IsNaN(rttMs) || rttMs < 0 || rttMs > 5000)
                    return;
                var previous = _lastFrameRttMs;
                var smoothed = previous <= 0 ? rttMs : previous * 0.8 + rttMs * 0.2;
                Volatile.Write(ref _lastFrameRttMs, smoothed);
            }
        }

        public void SetInFlightLimit(int limit) => Volatile.Write(ref _inFlightLimit, Math.Clamp(limit, 1, 32));
        public void SetTargetFps(int fps) => Volatile.Write(ref _targetFps, Math.Clamp(fps, 15, 120));
        public void AddSkippedPacingFrame() => Interlocked.Increment(ref _skippedPacingFrames);

        private void RequestSnapshot(ClientConnection client)
        {
            lock (_snapshotLock)
            {
                _snapshotGeneration = client.Generation;
                Interlocked.Exchange(ref _snapshotRequested, 1);
            }
        }

        public (byte[] Hash, string Hex) WriteAsset(string kind, string extension, ReadOnlySpan<byte> data)
        {
            var hash = SHA256.HashData(data);
            var hex = Convert.ToHexString(hash).ToLowerInvariant();
            var directory = Path.Combine(_assetDir, kind);
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"{hex}.{extension}");
            if (!_writtenAssets.TryAdd(path, 0))
                return (hash, hex);

            if (!File.Exists(path))
            {
                var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
                try
                {
                    using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        stream.Write(data);
                        stream.Flush(true);
                    }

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
                        // Best effort cleanup.
                    }
                }
            }

            switch (kind)
            {
                case "tex":
                    Stats.AddTexAsset();
                    break;
                case "audio":
                    Stats.AddAudioAsset();
                    break;
                case "shader":
                    Stats.AddShaderAsset();
                    break;
            }

            return (hash, hex);
        }

        private async Task AcceptLoopAsync()
        {
            var listener = _listener;
            if (listener == null)
                return;

            while (!_shutdownCts.IsCancellationRequested)
            {
                TcpClient tcp;
                try
                {
                    tcp = await listener.AcceptTcpClientAsync(_shutdownCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (SocketException)
                {
                    if (_shutdownCts.IsCancellationRequested)
                        break;
                    continue;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                _ = Task.Run(() => HandleConnectionAsync(tcp));
            }
        }

        private async Task HandleConnectionAsync(TcpClient tcp)
        {
            NetworkStream? stream = null;
            try
            {
                tcp.NoDelay = true;
                stream = tcp.GetStream();
                var reader = new BufferedHttpStream(stream);
                var ct = _shutdownCts.Token;
                while (!ct.IsCancellationRequested)
                {
                    var request = await ReadRequestAsync(reader, ct).ConfigureAwait(false);
                    if (request == null)
                        return;

                    var path = request.Path;
                    var headers = request.Headers;

                    if (path == "/ws")
                    {
                        if (IsWebSocketUpgrade(headers))
                        {
                            await HandleWebSocketAsync(stream, request, reader).ConfigureAwait(false);
                            stream = null;
                            return;
                        }

                        await WriteResponseAsync(stream, 400, "Bad Request", "application/json; charset=utf-8", Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"WebSocket upgrade required\"}"), "no-store", ct, keepAlive: false).ConfigureAwait(false);
                        return;
                    }

                    if (request.ContentLength > 0 &&
                        !(path == "/auth/login" && request.Method == "POST"))
                    {
                        if (request.ContentLength > 64 * 1024)
                        {
                            await WriteResponseAsync(stream, 413, "Payload Too Large", "application/json; charset=utf-8", Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"Payload too large\"}"), "no-store", ct, keepAlive: false).ConfigureAwait(false);
                            return;
                        }

                        await reader.ReadExactAsync(request.ContentLength, ct).ConfigureAwait(false);
                    }

                    await HandleHttpRequestAsync(stream, request, reader, ct).ConfigureAwait(false);
                    if (!request.KeepAlive)
                        return;
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (IOException)
            {
            }
            catch (SocketException)
            {
            }
            catch (Exception e)
            {
                _sawmill.Warning("WebBridge HTTP connection error: {Error}", e.Message);
            }
            finally
            {
                if (stream != null)
                {
                    try
                    {
                        await stream.DisposeAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        // Ignore.
                    }
                }

                tcp.Dispose();
            }
        }

        private static bool IsWebSocketUpgrade(Dictionary<string, string> headers)
        {
            return headers.TryGetValue("Upgrade", out var upgrade) &&
                   upgrade.Contains("websocket", StringComparison.OrdinalIgnoreCase) &&
                   headers.TryGetValue("Connection", out var connection) &&
                   connection.Contains("upgrade", StringComparison.OrdinalIgnoreCase);
        }

        private async Task<HttpRequest?> ReadRequestAsync(BufferedHttpStream reader, CancellationToken ct)
        {
            var headerBytes = await reader.ReadUntilHeaderEndAsync(MaxHeaderBytes, ct).ConfigureAwait(false);
            if (headerBytes == null)
                return null;

            var headerText = Encoding.Latin1.GetString(headerBytes);
            var lines = headerText.Split(["\r\n"], StringSplitOptions.None);
            if (lines.Length == 0 || string.IsNullOrWhiteSpace(lines[0]))
                return null;

            var requestLine = lines[0].Split(' ');
            if (requestLine.Length < 3)
                return null;
            var method = requestLine[0].ToUpperInvariant();
            var target = requestLine[1];
            var version = requestLine[2];
            var queryIndex = target.IndexOf('?');
            var rawPath = queryIndex >= 0 ? target[..queryIndex] : target;
            var query = queryIndex >= 0 ? target[(queryIndex + 1)..] : string.Empty;
            string path;
            try
            {
                path = Uri.UnescapeDataString(rawPath);
            }
            catch (UriFormatException)
            {
                path = rawPath;
            }

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 1; i < lines.Length; i++)
            {
                var line = lines[i];
                if (line.Length == 0)
                    break;
                var colon = line.IndexOf(':');
                if (colon <= 0)
                    continue;
                var key = line[..colon].Trim();
                var value = line[(colon + 1)..].Trim();
                if (headers.TryGetValue(key, out var existing))
                    headers[key] = existing + ", " + value;
                else
                    headers[key] = value;
            }

            var contentLength = 0;
            if (headers.TryGetValue("Content-Length", out var contentLengthText))
            {
                if (!int.TryParse(contentLengthText, NumberStyles.Integer, CultureInfo.InvariantCulture, out contentLength) || contentLength < 0)
                    return null;
            }

            var keepAlive = !string.Equals(version, "HTTP/1.0", StringComparison.OrdinalIgnoreCase);
            if (headers.TryGetValue("Connection", out var connectionHeader))
            {
                if (connectionHeader.Contains("close", StringComparison.OrdinalIgnoreCase))
                    keepAlive = false;
                else if (connectionHeader.Contains("keep-alive", StringComparison.OrdinalIgnoreCase))
                    keepAlive = true;
            }

            return new HttpRequest(method, path, query, headers, contentLength, keepAlive);
        }

        private async Task HandleHttpRequestAsync(NetworkStream stream, HttpRequest request, BufferedHttpStream reader, CancellationToken ct)
        {
            var method = request.Method;
            var path = request.Path;

            if (path == "/auth/status" && method == "GET")
            {
                var authenticated = TryAuthenticate(request.Headers, out var username);
                if (!_authRequired)
                    authenticated = true;
                var body = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    authRequired = _authRequired,
                    authenticated,
                    username = authenticated ? username : null
                });
                await WriteResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", body, "no-store", ct).ConfigureAwait(false);
                return;
            }

            if (path == "/auth/login" && method == "POST")
            {
                if (request.ContentLength > MaxLoginBodyBytes)
                {
                    await WriteResponseAsync(stream, 413, "Payload Too Large", "application/json; charset=utf-8", Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"Payload too large\"}"), "no-store", ct).ConfigureAwait(false);
                    return;
                }

                var bodyBytes = await reader.ReadExactAsync(request.ContentLength, ct).ConfigureAwait(false);
                if (!_authRequired)
                {
                    var offBody = JsonSerializer.SerializeToUtf8Bytes(new { ok = true, username = (string?) null });
                    await WriteResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", offBody, "no-store", ct).ConfigureAwait(false);
                    return;
                }

                var token = ExtractLoginToken(bodyBytes);
                if (string.IsNullOrEmpty(token) || !TryMatchToken(token, out var matchedUser))
                {
                    await WriteResponseAsync(stream, 401, "Unauthorized", "application/json; charset=utf-8", Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"Invalid token\"}"), "no-store", ct).ConfigureAwait(false);
                    return;
                }

                var session = CreateSessionToken(matchedUser!);
                var cookie = $"{SessionCookieName}={session}; Path=/; HttpOnly; SameSite=Strict";
                if (IsHttps(request.Headers))
                    cookie += "; Secure";
                var body = JsonSerializer.SerializeToUtf8Bytes(new { ok = true, username = matchedUser });
                await WriteResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", body, "no-store", ct, cookie).ConfigureAwait(false);
                return;
            }

            if (path == "/auth/logout" && method == "POST")
            {
                var cookie = $"{SessionCookieName}=; Path=/; HttpOnly; SameSite=Strict; Max-Age=0";
                if (IsHttps(request.Headers))
                    cookie += "; Secure";
                await WriteResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", Encoding.UTF8.GetBytes("{\"ok\":true}"), "no-store", ct, cookie).ConfigureAwait(false);
                return;
            }

            if (path == "/__bridge_stats" && method == "GET")
            {
                var body = BuildStatsJson();
                await WriteResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", body, "no-store", ct).ConfigureAwait(false);
                return;
            }

            if (path.StartsWith("/assets/", StringComparison.Ordinal))
            {
                await ServeAssetAsync(stream, request, ct).ConfigureAwait(false);
                return;
            }

            if (method is "GET" or "HEAD")
            {
                await ServeStaticAsync(stream, request, ct).ConfigureAwait(false);
                return;
            }

            await WriteResponseAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Not found"), "no-store", ct).ConfigureAwait(false);
        }

        private static string? ExtractLoginToken(byte[] bodyBytes)
        {
            var text = Encoding.UTF8.GetString(bodyBytes).Trim();
            if (text.Length == 0)
                return null;

            if (text[0] == '{')
            {
                try
                {
                    using var doc = JsonDocument.Parse(text);
                    if (doc.RootElement.TryGetProperty("token", out var tokenProp) && tokenProp.ValueKind == JsonValueKind.String)
                        return tokenProp.GetString()?.Trim();
                    return null;
                }
                catch (JsonException)
                {
                    return null;
                }
            }

            if (text.StartsWith("token=", StringComparison.Ordinal))
            {
                try
                {
                    return Uri.UnescapeDataString(text[6..]).Trim();
                }
                catch
                {
                    return text[6..].Trim();
                }
            }

            return text;
        }

        private bool TryMatchToken(string token, out string? username)
        {
            username = null;
            var tokenHash = SHA256.HashData(Encoding.UTF8.GetBytes(token.Trim()));
            var matched = false;
            foreach (var entry in _whitelist)
            {
                var equal = entry.Value.Length == tokenHash.Length &&
                            CryptographicOperations.FixedTimeEquals(entry.Value, tokenHash);
                if (!equal)
                    continue;
                username = entry.Key;
                matched = true;
            }

            return matched;
        }

        private string CreateSessionToken(string username)
        {
            var expires = DateTimeOffset.UtcNow.AddHours(24).ToUnixTimeSeconds();
            var payload = JsonSerializer.SerializeToUtf8Bytes(new { u = username, exp = expires });
            var payload64 = Base64UrlEncode(payload);
            var signature = HMACSHA256.HashData(_sessionSecret, Encoding.ASCII.GetBytes(payload64));
            return payload64 + "." + Base64UrlEncode(signature);
        }

        private bool TryValidateSessionToken(string token, out string? username)
        {
            username = null;
            var dot = token.IndexOf('.');
            if (dot <= 0 || dot >= token.Length - 1)
                return false;

            var payload64 = token[..dot];
            var signature64 = token[(dot + 1)..];
            byte[] suppliedSignature;
            try
            {
                suppliedSignature = Base64UrlDecode(signature64);
            }
            catch
            {
                return false;
            }

            var expectedSignature = HMACSHA256.HashData(_sessionSecret, Encoding.ASCII.GetBytes(payload64));
            if (suppliedSignature.Length != expectedSignature.Length ||
                !CryptographicOperations.FixedTimeEquals(suppliedSignature, expectedSignature))
            {
                return false;
            }

            byte[] payload;
            try
            {
                payload = Base64UrlDecode(payload64);
            }
            catch
            {
                return false;
            }

            if (payload.Length > MaxCookiePayloadBytes)
                return false;

            try
            {
                using var doc = JsonDocument.Parse(payload);
                if (!doc.RootElement.TryGetProperty("u", out var userProp) ||
                    userProp.ValueKind != JsonValueKind.String ||
                    !doc.RootElement.TryGetProperty("exp", out var expProp) ||
                    expProp.ValueKind != JsonValueKind.Number)
                {
                    return false;
                }

                if (expProp.GetInt64() < DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                    return false;

                var user = userProp.GetString();
                if (string.IsNullOrEmpty(user) || !_whitelist.ContainsKey(user))
                    return false;
                username = user;
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        private bool TryAuthenticate(Dictionary<string, string> headers, out string? username)
        {
            username = null;
            if (!headers.TryGetValue("Cookie", out var cookieHeader))
                return false;

            var cookie = GetCookie(cookieHeader, SessionCookieName);
            if (string.IsNullOrEmpty(cookie))
                return false;

            return TryValidateSessionToken(cookie, out username);
        }

        private static string? GetCookie(string cookieHeader, string name)
        {
            var parts = cookieHeader.Split(';');
            foreach (var part in parts)
            {
                var trimmed = part.Trim();
                var equals = trimmed.IndexOf('=');
                if (equals <= 0)
                    continue;
                if (string.Equals(trimmed[..equals], name, StringComparison.Ordinal))
                    return trimmed[(equals + 1)..].Trim();
            }

            return null;
        }

        private static bool IsHttps(Dictionary<string, string> headers)
        {
            if (!headers.TryGetValue("X-Forwarded-Proto", out var proto))
                return false;
            var first = proto.Split(',')[0].Trim();
            return string.Equals(first, "https", StringComparison.OrdinalIgnoreCase);
        }

        private static string Base64UrlEncode(byte[] bytes)
        {
            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        private static byte[] Base64UrlDecode(string text)
        {
            var padded = text.Replace('-', '+').Replace('_', '/');
            switch (padded.Length % 4)
            {
                case 2:
                    padded += "==";
                    break;
                case 3:
                    padded += "=";
                    break;
                case 1:
                    throw new FormatException("Invalid base64url length.");
            }

            return Convert.FromBase64String(padded);
        }

        private byte[] BuildStatsJson()
        {
            var uptime = (Stopwatch.GetTimestamp() - _startedTimestamp) / (double) Stopwatch.Frequency;
            var payload = new Dictionary<string, object?>
            {
                ["renderer"] = Stats.Renderer,
                ["connectedClients"] = Stats.ConnectedClients,
                ["framesSent"] = Stats.FramesSent,
                ["framesAcked"] = Stats.FramesAcked,
                ["rawCmdBytes"] = Stats.RawCmdBytes,
                ["deflatedCmdBytes"] = Stats.DeflatedCmdBytes,
                ["texAssets"] = Stats.TexAssets,
                ["audioAssets"] = Stats.AudioAssets,
                ["shaderAssets"] = Stats.ShaderAssets,
                ["authMode"] = AuthMode,
                ["wsRejects401"] = Stats.WsRejects401,
                ["lastCanvasW"] = Stats.LastCanvasW,
                ["lastCanvasH"] = Stats.LastCanvasH,
                ["inputEventsReceived"] = Stats.InputEventsReceived,
                ["textInputsReceived"] = Stats.TextInputsReceived,
                ["lastTextInput"] = Stats.LastTextInput,
                ["glContextCreated"] = Stats.GlContextCreated,
                ["glBindingsLoaded"] = Stats.GlBindingsLoaded,
                ["sdlWindowCreated"] = Stats.SdlWindowCreated,
                ["openAlInitialized"] = Stats.OpenAlInitialized,
                ["audioClipsDefined"] = Stats.AudioClipsDefined,
                ["audioDefinedLazy"] = Stats.AudioDefinedLazy,
                ["audioIndexHits"] = Stats.AudioIndexHits,
                ["ffmpegRuns"] = Stats.FfmpegRuns,
                ["audioPlays"] = Stats.AudioPlays,
                ["lazyTexturesDefined"] = Stats.LazyTexturesDefined,
                ["lossyTexturesEncoded"] = Stats.LossyTexturesEncoded,
                ["losslessTexturesEncoded"] = Stats.LosslessTexturesEncoded,
                ["texIndexHits"] = Stats.TexIndexHits,
                ["clientCaps"] = Stats.ClientCaps,
                ["bundleDeflateFrames"] = Stats.BundleDeflateFrames,
                ["geomCacheHits"] = Stats.GeomCacheHits,
                ["geomCacheMisses"] = Stats.GeomCacheMisses,
                ["geomCacheBypassedOneShot"] = Stats.GeomCacheBypassedOneShot,
                ["geomBytesSaved"] = Stats.GeomBytesSaved,
                ["subImageSkippedUnchanged"] = Stats.SubImageSkippedUnchanged,
                ["subImageDirtyRowsSent"] = Stats.SubImageDirtyRowsSent,
                ["texBackingBytes"] = TexBackingBytes,
                ["processWorkingSetMb"] = Math.Round(Environment.WorkingSet / (1024.0 * 1024.0), 2),
                ["bytesInFlight"] = BytesInFlight,
                ["avgDeflatedFrameBytes"] = Stats.AvgDeflatedFrameBytes,
                ["lastFrameRttMs"] = Math.Round(LastFrameRttMs, 3),
                ["inFlightLimit"] = InFlightLimit,
                ["skippedPacingFrames"] = SkippedPacingFrames,
                ["targetFps"] = TargetFps,
                ["uptimeSec"] = Math.Round(uptime, 3),
                ["assetRequests"] = Stats.AssetRequests,
                ["assetBytesServed"] = Stats.AssetBytesServed,
                ["canvasWidth"] = CanvasWidth,
                ["canvasHeight"] = CanvasHeight,
            };
            return JsonSerializer.SerializeToUtf8Bytes(payload);
        }

        private async Task ServeAssetAsync(NetworkStream stream, HttpRequest request, CancellationToken ct)
        {
            if (request.Method is not ("GET" or "HEAD"))
            {
                await WriteResponseAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Not found"), "no-store", ct).ConfigureAwait(false);
                return;
            }

            var remainder = request.Path["/assets/".Length..];
            var slash = remainder.IndexOf('/');
            if (slash <= 0)
            {
                await WriteResponseAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Not found"), "no-store", ct).ConfigureAwait(false);
                return;
            }

            var kind = remainder[..slash];
            var filename = remainder[(slash + 1)..];
            if (filename.Contains('/') || filename.Contains('\\'))
            {
                await WriteResponseAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Not found"), "no-store", ct).ConfigureAwait(false);
                return;
            }

            var dot = filename.LastIndexOf('.');
            if (dot != 64 || dot == filename.Length - 1)
            {
                await WriteResponseAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Not found"), "no-store", ct).ConfigureAwait(false);
                return;
            }

            var hex = filename[..dot];
            if (!IsLowerHex64(hex))
            {
                await WriteResponseAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Not found"), "no-store", ct).ConfigureAwait(false);
                return;
            }

            var extension = filename[(dot + 1)..];
            string? contentType = null;
            if (kind == "tex" && extension == "webp")
                contentType = "image/webp";
            else if (kind == "audio" && extension == "opus")
                contentType = "audio/ogg; codecs=opus";
            else if (kind == "audio" && extension == "ogg")
                contentType = "audio/ogg";
            else if (kind == "shader" && extension == "wgsl")
                contentType = "text/plain; charset=utf-8";

            if (contentType == null)
            {
                await WriteResponseAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Not found"), "no-store", ct).ConfigureAwait(false);
                return;
            }

            var path = Path.Combine(_assetDir, kind, filename);
            byte[] body;
            try
            {
                body = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            }
            catch (FileNotFoundException)
            {
                await WriteResponseAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Not found"), "no-store", ct).ConfigureAwait(false);
                return;
            }
            catch (DirectoryNotFoundException)
            {
                await WriteResponseAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Not found"), "no-store", ct).ConfigureAwait(false);
                return;
            }

            Stats.AddAssetRequest(body.Length);
            await WriteResponseAsync(
                stream,
                200,
                "OK",
                contentType,
                request.Method == "HEAD" ? Array.Empty<byte>() : body,
                "public, max-age=31536000, immutable",
                ct,
                contentLengthOverride: body.Length).ConfigureAwait(false);
        }

        private static bool IsLowerHex64(string text)
        {
            if (text.Length != 64)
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

        private async Task ServeStaticAsync(NetworkStream stream, HttpRequest request, CancellationToken ct)
        {
            var path = request.Path;
            if (string.IsNullOrEmpty(path) || path == "/")
                path = "/index.html";
            if (path.Contains('\0') || path.Contains('\\'))
            {
                await WriteResponseAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Not found"), "no-store", ct).ConfigureAwait(false);
                return;
            }

            var relative = path.TrimStart('/');
            var segments = relative.Split('/');
            foreach (var segment in segments)
            {
                if (segment.Length == 0 || segment == "." || segment == "..")
                {
                    await WriteResponseAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Not found"), "no-store", ct).ConfigureAwait(false);
                    return;
                }
            }

            var extensionIndex = relative.LastIndexOf('.');
            if (extensionIndex < 0)
            {
                await WriteResponseAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Not found"), "no-store", ct).ConfigureAwait(false);
                return;
            }

            var extension = relative[(extensionIndex + 1)..].ToLowerInvariant();
            var contentType = extension switch
            {
                "html" => "text/html; charset=utf-8",
                "mjs" => "text/javascript; charset=utf-8",
                "js" => "text/javascript; charset=utf-8",
                "css" => "text/css; charset=utf-8",
                "png" => "image/png",
                "svg" => "image/svg+xml",
                "json" => "application/json; charset=utf-8",
                _ => null
            };
            if (contentType == null)
            {
                await WriteResponseAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Not found"), "no-store", ct).ConfigureAwait(false);
                return;
            }

            var fullPath = Path.GetFullPath(Path.Combine(_staticDir, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!fullPath.StartsWith(_staticDirPrefix, StringComparison.Ordinal))
            {
                await WriteResponseAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Not found"), "no-store", ct).ConfigureAwait(false);
                return;
            }

            byte[] body;
            try
            {
                body = await File.ReadAllBytesAsync(fullPath, ct).ConfigureAwait(false);
            }
            catch (FileNotFoundException)
            {
                await WriteResponseAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Not found"), "no-store", ct).ConfigureAwait(false);
                return;
            }
            catch (DirectoryNotFoundException)
            {
                await WriteResponseAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Not found"), "no-store", ct).ConfigureAwait(false);
                return;
            }

            await WriteResponseAsync(
                stream,
                200,
                "OK",
                contentType,
                request.Method == "HEAD" ? Array.Empty<byte>() : body,
                "no-store",
                ct,
                contentLengthOverride: body.Length).ConfigureAwait(false);
        }

        private static async Task WriteResponseAsync(
            Stream stream,
            int status,
            string reason,
            string contentType,
            byte[] body,
            string cacheControl,
            CancellationToken ct,
            string? setCookie = null,
            int? contentLengthOverride = null,
            bool keepAlive = true)
        {
            var length = contentLengthOverride ?? body.Length;
            var builder = new StringBuilder(256);
            builder.Append("HTTP/1.1 ").Append(status).Append(' ').Append(reason).Append("\r\n");
            builder.Append("Content-Type: ").Append(contentType).Append("\r\n");
            builder.Append("Content-Length: ").Append(length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
            builder.Append("Cache-Control: ").Append(cacheControl).Append("\r\n");
            builder.Append(keepAlive ? "Connection: keep-alive\r\n" : "Connection: close\r\n");
            if (setCookie != null)
                builder.Append("Set-Cookie: ").Append(setCookie).Append("\r\n");
            builder.Append("\r\n");
            var headerBytes = Encoding.ASCII.GetBytes(builder.ToString());
            await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
            if (body.Length > 0)
                await stream.WriteAsync(body, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        private async Task HandleWebSocketAsync(NetworkStream stream, HttpRequest request, BufferedHttpStream reader)
        {
            if (!TryAuthenticate(request.Headers, out var username))
            {
                if (_authRequired)
                {
                    Stats.AddWsReject401();
                    await WriteResponseAsync(stream, 401, "Unauthorized", "application/json; charset=utf-8", Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"Unauthorized\"}"), "no-store", _shutdownCts.Token, keepAlive: false).ConfigureAwait(false);
                    return;
                }
            }

            if (!request.Headers.TryGetValue("Sec-WebSocket-Key", out var key) || string.IsNullOrWhiteSpace(key))
            {
                await WriteResponseAsync(stream, 400, "Bad Request", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Missing Sec-WebSocket-Key"), "no-store", _shutdownCts.Token, keepAlive: false).ConfigureAwait(false);
                return;
            }

            var acceptInput = Encoding.ASCII.GetBytes(key.Trim());
            var acceptBytes = new byte[acceptInput.Length + WebSocketGuid.Length];
            Buffer.BlockCopy(acceptInput, 0, acceptBytes, 0, acceptInput.Length);
            Buffer.BlockCopy(WebSocketGuid, 0, acceptBytes, acceptInput.Length, WebSocketGuid.Length);
            var acceptKey = Convert.ToBase64String(SHA1.HashData(acceptBytes));
            var handshake = Encoding.ASCII.GetBytes(
                "HTTP/1.1 101 Switching Protocols\r\n" +
                "Upgrade: websocket\r\n" +
                "Connection: Upgrade\r\n" +
                $"Sec-WebSocket-Accept: {acceptKey}\r\n\r\n");
            await stream.WriteAsync(handshake).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);

            using var socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions
            {
                IsServer = true,
                KeepAliveInterval = TimeSpan.FromSeconds(20)
            });

            var generation = Interlocked.Increment(ref _connectionGeneration);
            var token = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
            var client = new ClientConnection(generation, socket, token, username);
            ClientConnection? previous;
            lock (_clientLock)
            {
                previous = _activeClient;
                Volatile.Write(ref _activeClient, client);
            }

            Stats.SetClientCaps(0);
            ClearFrameTracking();
            if (previous != null)
                CloseClient(previous);

            SignalWake();
            Stats.SetConnectedClients(1);
            client.SendTask = Task.Run(() => SendLoopAsync(client));
            SendToConnection(client, WebBridgeWireUtil.MakeHello(
                (ushort) Math.Clamp(CanvasWidth, 1, ushort.MaxValue),
                (ushort) Math.Clamp(CanvasHeight, 1, ushort.MaxValue),
                username ?? "local"));

            try
            {
                await ReceiveLoopAsync(client).ConfigureAwait(false);
            }
            finally
            {
                CloseClient(client);
                if (client.SendTask != null)
                {
                    try
                    {
                        await Task.WhenAny(client.SendTask, Task.Delay(500)).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Ignore.
                    }
                }

                lock (_clientLock)
                {
                    if (ReferenceEquals(_activeClient, client))
                    {
                        Volatile.Write(ref _activeClient, null);
                        Volatile.Write(ref client.Caps, 0u);
                        Stats.SetClientCaps(0);
                        ClearFrameTracking();
                        Stats.SetConnectedClients(0);
                    }
                }

                SignalWake();
                client.Dispose();
            }
        }

        private static void CloseClient(ClientConnection client)
        {
            try
            {
                client.Token.Cancel();
            }
            catch
            {
                // Ignore.
            }

            client.Outbound.Writer.TryComplete();
        }

        private static async Task SendLoopAsync(ClientConnection client)
        {
            var ct = client.Token.Token;
            try
            {
                await foreach (var packet in client.Outbound.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    if (client.Socket.State != System.Net.WebSockets.WebSocketState.Open)
                        break;
                    await client.Socket.SendAsync(packet, System.Net.WebSockets.WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (System.Net.WebSockets.WebSocketException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (IOException)
            {
            }
        }

        private async Task ReceiveLoopAsync(ClientConnection client)
        {
            var ct = client.Token.Token;
            var buffer = new byte[64 * 1024];
            using var assembled = new MemoryStream();
            while (!ct.IsCancellationRequested)
            {
                assembled.SetLength(0);
                System.Net.WebSockets.WebSocketReceiveResult result;
                try
                {
                    do
                    {
                        result = await client.Socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                        if (result.MessageType == System.Net.WebSockets.WebSocketMessageType.Close)
                        {
                            try
                            {
                                await client.Socket.CloseOutputAsync(
                                    System.Net.WebSockets.WebSocketCloseStatus.NormalClosure,
                                    "bye",
                                    CancellationToken.None).ConfigureAwait(false);
                            }
                            catch
                            {
                                // Ignore.
                            }

                            return;
                        }

                        if (result.MessageType == System.Net.WebSockets.WebSocketMessageType.Binary)
                        {
                            assembled.Write(buffer, 0, result.Count);
                            if (assembled.Length > MaxWsPacketBytes)
                                return;
                        }
                    } while (!result.EndOfMessage);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (System.Net.WebSockets.WebSocketException)
                {
                    return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (IOException)
                {
                    return;
                }

                if (result.MessageType == System.Net.WebSockets.WebSocketMessageType.Binary && assembled.Length > 0)
                {
                    var packet = assembled.GetBuffer().AsSpan(0, (int) assembled.Length);
                    HandleClientPacket(client, packet);
                }
            }
        }

        private void HandleClientPacket(ClientConnection client, ReadOnlySpan<byte> packet)
        {
            var type = packet[0];
            var body = packet[1..];
            switch (type)
            {
                case WebBridgeMsg.HelloClient:
                {
                    if (body.Length < 12)
                        return;
                    var pixelW = BinaryPrimitives.ReadUInt16LittleEndian(body);
                    var pixelH = BinaryPrimitives.ReadUInt16LittleEndian(body[2..]);
                    var dpr = BitConverter.ToSingle(body.Slice(4, 4));
                    var caps = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(8, 4));
                    if (ReferenceEquals(Volatile.Read(ref _activeClient), client))
                    {
                        Volatile.Write(ref client.Caps, caps);
                        Stats.SetClientCaps(caps);
                    }

                    UpdateConnectionCanvas(client, pixelW, pixelH);
                    Stats.AddInputEvent();
                    _inputQueue.Enqueue(WebBridgeInputEvent.Resize(pixelW, pixelH, dpr));
                    if (Interlocked.Exchange(ref client.Ready, 1) == 0)
                    {
                        Volatile.Write(ref _lastAckTimestamp, Stopwatch.GetTimestamp());
                        RequestSnapshot(client);
                    }

                    SignalWake();
                    break;
                }
                case WebBridgeMsg.Resize:
                {
                    if (body.Length < 8)
                        return;
                    var pixelW = BinaryPrimitives.ReadUInt16LittleEndian(body);
                    var pixelH = BinaryPrimitives.ReadUInt16LittleEndian(body[2..]);
                    var dpr = BitConverter.ToSingle(body.Slice(4, 4));
                    UpdateConnectionCanvas(client, pixelW, pixelH);
                    Stats.AddInputEvent();
                    _inputQueue.Enqueue(WebBridgeInputEvent.Resize(pixelW, pixelH, dpr));
                    SignalWake();
                    break;
                }
                case WebBridgeMsg.KeyEvent:
                {
                    if (body.Length < 4)
                        return;
                    var state = body[0];
                    var key = BinaryPrimitives.ReadUInt16LittleEndian(body[1..]);
                    var modifiers = body[3];
                    Stats.AddInputEvent();
                    _inputQueue.Enqueue(WebBridgeInputEvent.Key(state, key, modifiers));
                    SignalWake();
                    break;
                }
                case WebBridgeMsg.TextInput:
                {
                    if (body.Length < 2)
                        return;
                    var byteLen = BinaryPrimitives.ReadUInt16LittleEndian(body);
                    if (body.Length < 2 + byteLen)
                        return;
                    var text = Encoding.UTF8.GetString(body.Slice(2, byteLen));
                    Stats.AddInputEvent();
                    Stats.AddTextInput(text);
                    _inputQueue.Enqueue(WebBridgeInputEvent.TextInput(text));
                    SignalWake();
                    break;
                }
                case WebBridgeMsg.MouseMove:
                {
                    if (body.Length < 8)
                        return;
                    var x = BitConverter.ToSingle(body[..4]);
                    var y = BitConverter.ToSingle(body[4..8]);
                    Stats.AddInputEvent();
                    _inputQueue.Enqueue(WebBridgeInputEvent.MouseMove(x, y));
                    SignalWake();
                    break;
                }
                case WebBridgeMsg.MouseButton:
                {
                    if (body.Length < 10)
                        return;
                    var button = body[0];
                    var down = body[1] != 0;
                    var x = BitConverter.ToSingle(body.Slice(2, 4));
                    var y = BitConverter.ToSingle(body.Slice(6, 4));
                    Stats.AddInputEvent();
                    _inputQueue.Enqueue(WebBridgeInputEvent.MouseButton(button, down, x, y));
                    SignalWake();
                    break;
                }
                case WebBridgeMsg.MouseWheel:
                {
                    if (body.Length < 16)
                        return;
                    var dx = BitConverter.ToSingle(body[..4]);
                    var dy = BitConverter.ToSingle(body[4..8]);
                    var x = BitConverter.ToSingle(body[8..12]);
                    var y = BitConverter.ToSingle(body[12..16]);
                    Stats.AddInputEvent();
                    _inputQueue.Enqueue(WebBridgeInputEvent.MouseWheel(dx, dy, x, y));
                    SignalWake();
                    break;
                }
                case WebBridgeMsg.Focus:
                {
                    if (body.Length < 1)
                        return;
                    var focused = body[0] != 0;
                    Stats.AddInputEvent();
                    _inputQueue.Enqueue(WebBridgeInputEvent.Focus(focused));
                    SignalWake();
                    break;
                }
                case WebBridgeMsg.FrameAck:
                {
                    if (body.Length < 4)
                        return;
                    var seq = BinaryPrimitives.ReadUInt32LittleEndian(body);
                    if (!ReferenceEquals(Volatile.Read(ref _activeClient), client))
                        return;
                    Stats.AddFrameAcked();
                    RecordFrameAckRtt(seq);
                    while (true)
                    {
                        var current = Volatile.Read(ref _lastAckedSeq);
                        if (seq <= current)
                            break;
                        if (Interlocked.CompareExchange(ref _lastAckedSeq, seq, current) == current)
                            break;
                    }

                    SignalWake();
                    break;
                }
                case WebBridgeMsg.ClipboardPaste:
                {
                    if (body.Length < 4)
                        return;
                    var byteLen = BinaryPrimitives.ReadUInt32LittleEndian(body);
                    if (byteLen > (uint) (body.Length - 4))
                        return;
                    var text = Encoding.UTF8.GetString(body.Slice(4, (int) byteLen));
                    Stats.AddInputEvent();
                    Stats.AddTextInput(text);
                    _inputQueue.Enqueue(WebBridgeInputEvent.ClipboardPaste(text));
                    SignalWake();
                    break;
                }
                case WebBridgeMsg.Ping:
                {
                    if (body.Length < 8)
                        return;
                    var timestamp = BinaryPrimitives.ReadUInt64LittleEndian(body);
                    SendToConnection(client, WebBridgeWireUtil.MakePong(timestamp));
                    break;
                }
            }
        }

        private void UpdateConnectionCanvas(ClientConnection client, int width, int height)
        {
            if (width <= 0 || height <= 0)
                return;
            Interlocked.Exchange(ref client.CanvasWidth, width);
            Interlocked.Exchange(ref client.CanvasHeight, height);
            Stats.SetLastCanvas(width, height);
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            Volatile.Write(ref _disposed, true);
            SignalWake();

            try
            {
                _shutdownCts.Cancel();
            }
            catch
            {
                // Ignore.
            }

            var client = Volatile.Read(ref _activeClient);
            if (client != null)
                CloseClient(client);

            try
            {
                _listener?.Stop();
            }
            catch
            {
                // Ignore.
            }

            try
            {
                if (_acceptTask != null)
                    _acceptTask.Wait(500);
            }
            catch
            {
                // Ignore.
            }

            _shutdownCts.Dispose();
            _wakeEvent.Dispose();
            _sawmill.Info("WebBridge server stopped (framesSent={Frames}, framesAcked={Acks})", Stats.FramesSent, Stats.FramesAcked);
        }

        private sealed class HttpRequest
        {
            public readonly string Method;
            public readonly string Path;
            public readonly string Query;
            public readonly Dictionary<string, string> Headers;
            public readonly int ContentLength;
            public readonly bool KeepAlive;

            public HttpRequest(string method, string path, string query, Dictionary<string, string> headers, int contentLength, bool keepAlive)
            {
                Method = method;
                Path = path;
                Query = query;
                Headers = headers;
                ContentLength = contentLength;
                KeepAlive = keepAlive;
            }
        }

        private sealed class BufferedHttpStream
        {
            private readonly Stream _stream;
            private readonly byte[] _buffer = new byte[16 * 1024];
            private int _offset;
            private int _count;

            public BufferedHttpStream(Stream stream)
            {
                _stream = stream;
            }

            private async Task<bool> FillAsync(CancellationToken ct)
            {
                _offset = 0;
                _count = await _stream.ReadAsync(_buffer, ct).ConfigureAwait(false);
                return _count > 0;
            }

            private async Task<int> ReadByteAsync(CancellationToken ct)
            {
                if (_offset >= _count && !await FillAsync(ct).ConfigureAwait(false))
                    return -1;
                return _buffer[_offset++];
            }

            public async Task<byte[]?> ReadUntilHeaderEndAsync(int maxBytes, CancellationToken ct)
            {
                using var ms = new MemoryStream(1024);
                var matched = 0;
                var pattern = new byte[] { 13, 10, 13, 10 };
                while (ms.Length < maxBytes)
                {
                    var b = await ReadByteAsync(ct).ConfigureAwait(false);
                    if (b < 0)
                        return ms.Length == 0 ? null : ms.ToArray();
                    ms.WriteByte((byte) b);
                    if ((byte) b == pattern[matched])
                    {
                        matched++;
                        if (matched == 4)
                            return ms.ToArray();
                    }
                    else
                    {
                        matched = (byte) b == pattern[0] ? 1 : 0;
                    }
                }

                return null;
            }

            public async Task<byte[]> ReadExactAsync(int length, CancellationToken ct)
            {
                if (length <= 0)
                    return Array.Empty<byte>();
                var result = new byte[length];
                var written = 0;
                while (written < length)
                {
                    if (_offset < _count)
                    {
                        var take = Math.Min(length - written, _count - _offset);
                        Buffer.BlockCopy(_buffer, _offset, result, written, take);
                        _offset += take;
                        written += take;
                        continue;
                    }

                    var read = await _stream.ReadAsync(result.AsMemory(written, length - written), ct).ConfigureAwait(false);
                    if (read <= 0)
                        break;
                    written += read;
                }

                return written == length ? result : result[..written];
            }
        }

        private sealed class ClientConnection : IDisposable
        {
            public readonly ulong Generation;
            public readonly System.Net.WebSockets.WebSocket Socket;
            public readonly CancellationTokenSource Token;
            public readonly string? Username;
            public readonly Channel<byte[]> Outbound = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false
            });

            public Task? SendTask;
            public int Ready;
            public int CanvasWidth;
            public int CanvasHeight;
            public uint Caps;
            private int _disposed;

            public ClientConnection(ulong generation, System.Net.WebSockets.WebSocket socket, CancellationTokenSource token, string? username)
            {
                Generation = generation;
                Socket = socket;
                Token = token;
                Username = username;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                    return;
                try
                {
                    Socket.Dispose();
                }
                catch
                {
                    // Ignore.
                }

                try
                {
                    Token.Dispose();
                }
                catch
                {
                    // Ignore.
                }
            }
        }
    }
}
