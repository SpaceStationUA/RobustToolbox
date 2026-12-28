using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Security.Cryptography;
using System.Threading;
using Robust.Client.Audio.Sources;
using Robust.Client.Graphics;
using Robust.Client.Graphics.Clyde;
using Robust.Shared;
using Robust.Shared.Audio;
using Robust.Shared.Audio.AudioLoading;
using Robust.Shared.Audio.Effects;
using Robust.Shared.Audio.Sources;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Configuration;
using Robust.Shared.IoC;
using Robust.Shared.Log;
using Robust.Shared.Maths;

namespace Robust.Client.Audio
{
    /// <summary>
    /// Audio backend for display.renderer=3. It never touches OpenAL:
    /// loaded streams are transcoded (ffmpeg) to content-addressed Opus/Ogg CDN assets
    /// and playback/update/listener events are streamed as GWGP v1 messages.
    /// </summary>
    internal sealed partial class WebBridgeAudioManager : IAudioInternal
    {
        private const float MasterFadeDuration = 0.25f;
        private static readonly string DefaultFfmpegPath = "/opt/homebrew/bin/ffmpeg";

        [Dependency] private IConfigurationManager _cfg = default!;
        [Dependency] private ILogManager _logMan = default!;
        [Dependency] private IClydeInternal _clyde = default!;

        private readonly Dictionary<string, ClipDefinition> _clipsBySourceHash = new();
        private readonly Dictionary<uint, ClipDefinition> _clipsById = new();
        private readonly Dictionary<int, uint> _clipByBufferId = new();
        private readonly Dictionary<uint, WebBridgeAudioSource> _sources = new();
        private readonly List<uint> _deadSources = new();

        private ISawmill _sawmill = default!;
        private WebBridgeServer? _server;
        private Func<IReadOnlyList<byte[]>>? _snapshotProvider;
        private uint _nextClipId = 1;
        private uint _nextSourceId = 1;
        private int _nextBufferId = 1;
        private bool _initialized;
        private bool _focused = true;
        private bool _muteUnfocused;
        private float _masterFadeElapsed = MasterFadeDuration;
        private float _masterFadeStartGain = 1f;
        private float _masterFadeTargetGain = 1f;

        private Vector2 _listenerPosition;
        private float _listenerRotation;
        private Vector2 _listenerVelocity;
        private float _zOffset;
        private float _fadeGain = 1f;
        private Attenuation _attenuation = Attenuation.InverseDistanceClamped;
        private float _dopplerFactor = 1f;
        private bool _listenerDirty;

        public float BaseGain { get; private set; } = 1f;
        public float FadeGain => _fadeGain;

        public void InitializePostWindowing()
        {
            _sawmill = _logMan.GetSawmill("clyde.audio.webbridge");
            _server = (_clyde as Graphics.Clyde.Clyde)?.WebBridgeServer;
            if (_server != null)
            {
                _snapshotProvider = BuildSnapshot;
                _server.AudioSnapshotProvider = _snapshotProvider;
                _server.Stats.SetOpenAlInitialized(false);
                _sawmill.Info(
                    "WebBridge audio initialized (no OpenAL): assetDir={AssetDir}, clips={Clips}",
                    _server.AssetDir,
                    _clipsById.Count);
            }
            else
            {
                _sawmill.Warning("WebBridge audio initialized without an active WebBridge server");
            }

            _cfg.OnValueChanged(CVars.AudioMasterVolume, SetMasterGain, true);
            _cfg.OnValueChanged(CVars.AudioMuteUnfocused, OnMuteUnfocusedChanged, true);
            _clyde.OnWindowFocused += OnWindowFocused;
            _masterFadeElapsed = MasterFadeDuration;
            _fadeGain = 1f;
            _initialized = true;
            _listenerDirty = true;
        }

        public void Shutdown()
        {
            if (!_initialized)
                return;

            _initialized = false;
            _cfg.UnsubValueChanged(CVars.AudioMasterVolume, SetMasterGain);
            _cfg.UnsubValueChanged(CVars.AudioMuteUnfocused, OnMuteUnfocusedChanged);
            _clyde.OnWindowFocused -= OnWindowFocused;

            var server = _server;
            _server = null;
            if (server != null && _snapshotProvider != null && ReferenceEquals(server.AudioSnapshotProvider, _snapshotProvider))
                server.AudioSnapshotProvider = null;
            _snapshotProvider = null;

            foreach (var source in _sources.Values)
                source.MarkManagerShutdown();

            _sources.Clear();
            _deadSources.Clear();
            _sawmill?.Debug("WebBridge audio shutdown");
        }

        public void FlushALDisposeQueues()
        {
            if (_deadSources.Count == 0)
                return;

            for (var i = 0; i < _deadSources.Count; i++)
                _sources.Remove(_deadSources[i]);
            _deadSources.Clear();
        }

        public void FrameUpdate(float frameTime)
        {
            var fadeActive = false;
            if (MathF.Abs(_fadeGain - _masterFadeTargetGain) >= 0.001f)
            {
                _masterFadeElapsed = MathF.Min(_masterFadeElapsed + MathF.Max(0f, frameTime), MasterFadeDuration);
                var t = MasterFadeDuration <= 0f ? 1f : _masterFadeElapsed / MasterFadeDuration;
                _fadeGain = MathHelper.Lerp(_masterFadeStartGain, _masterFadeTargetGain, t);
                fadeActive = true;
            }

            if (_listenerDirty || fadeActive)
                EmitListener();

            if (_sources.Count == 0)
                return;

            foreach (var source in _sources.Values)
                source.FlushUpdates();
        }

        public IReadOnlyList<string> GetAudioDevices() => Array.Empty<string>();

        public string? GetDefaultAudioDevice() => null;

        public void SetVelocity(Vector2 velocity)
        {
            _listenerVelocity = velocity;
            _listenerDirty = true;
        }

        public void SetPosition(Vector2 position)
        {
            _listenerPosition = position;
            _listenerDirty = true;
        }

        public void SetRotation(Angle angle)
        {
            var vec = angle.ToVec();
            _listenerRotation = MathF.Atan2(vec.Y, vec.X);
            _listenerDirty = true;
        }

        public void SetAttenuation(Attenuation attenuation)
        {
            _attenuation = attenuation;
        }

        public void SetDopplerFactor(float factor)
        {
            _dopplerFactor = factor;
        }

        public void SetZOffset(float offset)
        {
            _zOffset = offset;
        }

        public void SetMasterGain(float newGain)
        {
            if (float.IsNaN(newGain) || newGain < 0f)
                newGain = 0f;
            BaseGain = newGain;
            ApplyMasterFadeTarget();
        }

        private void OnMuteUnfocusedChanged(bool muteUnfocused)
        {
            _muteUnfocused = muteUnfocused;
            ApplyMasterFadeTarget();
        }

        private void OnWindowFocused(WindowFocusedEventArgs args)
        {
            if (args.Window != _clyde.MainWindow)
                return;
            _focused = args.Focused;
            ApplyMasterFadeTarget();
        }

        private void ApplyMasterFadeTarget()
        {
            var target = _muteUnfocused && !_focused ? 0f : 1f;
            if (MathF.Abs(_masterFadeTargetGain - target) < 0.001f)
                return;
            _masterFadeStartGain = _fadeGain;
            _masterFadeTargetGain = target;
            _masterFadeElapsed = 0f;
            EmitListener();
        }

        private float EffectiveMasterGain => MathF.Max(0f, BaseGain * _fadeGain);

        private void EmitListener()
        {
            var server = _server;
            if (server == null)
            {
                _listenerDirty = false;
                return;
            }

            _listenerDirty = false;
            if (!server.IsClientReady)
                return;

            var writer = new WireWriter(17);
            writer.U8(WebBridgeMsg.AudioListener);
            writer.F32(_listenerPosition.X);
            writer.F32(_listenerPosition.Y);
            writer.F32(_listenerRotation);
            writer.F32(EffectiveMasterGain);
            server.EnqueueAudioMessage(writer.ToArray());
        }

        public IAudioSource? CreateAudioSource(AudioStream stream)
        {
            if (stream == null)
                return null;

            var sourceId = _nextSourceId++;
            if (sourceId == 0)
                sourceId = _nextSourceId++;

            _clipByBufferId.TryGetValue(stream.BufferId, out var clipId);
            var source = new WebBridgeAudioSource(this, sourceId, clipId, stream);
            _sources[sourceId] = source;
            return source;
        }

        IBufferedAudioSource? IAudioInternal.CreateBufferedAudioSource(int buffers, bool floatAudio)
        {
            return DummyBufferedAudioSource.Instance;
        }

        public void Remove(AudioStream stream)
        {
            if (stream == null)
                return;

            _clipByBufferId.Remove(stream.BufferId);
        }

        public void StopAllAudio()
        {
            if (_sources.Count == 0)
                return;
            foreach (var source in _sources.Values)
                source.StopPlaying();
        }

        public void _checkAlError([System.Runtime.CompilerServices.CallerMemberName] string callerMember = "",
            [System.Runtime.CompilerServices.CallerLineNumber] int callerLineNumber = -1)
        {
        }

        public float GetAttenuationGain(float distance, float rolloffFactor, float referenceDistance, float maxDistance)
        {
            switch (_attenuation)
            {
                case Attenuation.LinearDistance:
                    return 1 - rolloffFactor * (distance - referenceDistance) / (maxDistance - referenceDistance);
                case Attenuation.LinearDistanceClamped:
                    distance = MathF.Max(referenceDistance, MathF.Min(distance, maxDistance));
                    return 1 - rolloffFactor * (distance - referenceDistance) / (maxDistance - referenceDistance);
                default:
                    return referenceDistance / (referenceDistance + rolloffFactor * MathF.Max(0f, distance - referenceDistance));
            }
        }

        public AudioStream LoadAudioOggVorbis(Stream stream, string? name = null)
        {
            var bytes = ReadAllBytes(stream);
            var metadata = ReadOggMetadata(bytes);
            var clipId = RegisterClip(bytes, isOggSource: true, metadata.Length, out var bufferId);
            return new AudioStream(
                this,
                bufferId,
                null,
                metadata.Length,
                metadata.ChannelCount,
                name,
                metadata.Title,
                metadata.Artist);
        }

        public AudioStream LoadAudioWav(Stream stream, string? name = null)
        {
            var bytes = ReadAllBytes(stream);
            var metadata = ReadWavMetadata(bytes);
            var clipId = RegisterClip(bytes, isOggSource: false, metadata.Length, out var bufferId);
            return new AudioStream(this, bufferId, null, metadata.Length, metadata.ChannelCount, name);
        }

        public AudioStream LoadAudioRaw(ReadOnlySpan<short> samples, int channels, int sampleRate, string? name = null)
        {
            var length = TimeSpan.FromSeconds(sampleRate <= 0 || channels <= 0
                ? 0d
                : (double) samples.Length / channels / sampleRate);
            var wav = BuildWav(samples, channels, sampleRate);
            RegisterClip(wav, isOggSource: false, length, out var bufferId);
            return new AudioStream(this, bufferId, null, length, channels, name);
        }

        private static byte[] ReadAllBytes(Stream stream)
        {
            if (stream is MemoryStream ms && ms.Position == 0)
                return ms.ToArray();
            using var output = new MemoryStream();
            if (stream.CanSeek)
                stream.Position = 0;
            stream.CopyTo(output);
            return output.ToArray();
        }

        private AudioMetadata ReadOggMetadata(byte[] bytes)
        {
            try
            {
                using var ms = new MemoryStream(bytes, writable: false);
                return AudioLoaderOgg.LoadAudioMetadata(ms);
            }
            catch (Exception e)
            {
                _sawmill?.Warning("WebBridge audio: Ogg metadata read failed: {Error}", e.Message);
                return new AudioMetadata(TimeSpan.Zero, 2);
            }
        }

        private AudioMetadata ReadWavMetadata(byte[] bytes)
        {
            try
            {
                using var ms = new MemoryStream(bytes, writable: false);
                return AudioLoaderWav.LoadAudioMetadata(ms);
            }
            catch (Exception e)
            {
                _sawmill?.Warning("WebBridge audio: WAV metadata read failed: {Error}", e.Message);
                return new AudioMetadata(TimeSpan.Zero, 2);
            }
        }

        private uint RegisterClip(byte[] sourceBytes, bool isOggSource, TimeSpan duration, out int bufferId)
        {
            bufferId = _nextBufferId++;
            var sourceHash = Convert.ToHexString(SHA256.HashData(sourceBytes)).ToLowerInvariant();
            if (_clipsBySourceHash.TryGetValue(sourceHash, out var existing))
            {
                _clipByBufferId[bufferId] = existing.ClipId;
                return existing.ClipId;
            }

            var clipId = _nextClipId++;
            if (clipId == 0)
                clipId = _nextClipId++;

            // Lazy audio: store metadata + source bytes/hash only. ffmpeg/asset publishing and
            // AUDIO_DEFINE happen on first play (or reconnect snapshot for playing sources) so
            // thousands of never-played audio assets cost zero startup ffmpeg work and traffic.
            var clip = new ClipDefinition
            {
                ClipId = clipId,
                SourceBytes = sourceBytes,
                SourceHash = sourceHash,
                IsOggSource = isOggSource,
                DurationSec = (float) Math.Max(0d, duration.TotalSeconds),
            };

            _clipsBySourceHash[sourceHash] = clip;
            _clipsById[clipId] = clip;
            _clipByBufferId[bufferId] = clipId;
            return clipId;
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

        private string? GetAudioIndexPath(string sourceHash)
        {
            var server = _server;
            if (server == null)
                return null;
            return Path.Combine(server.AssetDir, "audio", ".src-index", sourceHash + ".sha256");
        }

        private bool TryReadAudioIndex(string sourceHash, out string opusHex)
        {
            opusHex = string.Empty;
            var server = _server;
            var indexPath = GetAudioIndexPath(sourceHash);
            if (server == null || indexPath == null)
                return false;
            try
            {
                if (!File.Exists(indexPath))
                    return false;
                var text = File.ReadAllText(indexPath).Trim();
                if (!IsLowerHex64(text))
                    return false;
                var opusPath = Path.Combine(server.AssetDir, "audio", text + ".opus");
                if (!File.Exists(opusPath))
                    return false;
                opusHex = text;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void TryWriteAudioIndex(string sourceHash, string opusHex)
        {
            var indexPath = GetAudioIndexPath(sourceHash);
            if (indexPath == null)
                return;
            try
            {
                var directory = Path.GetDirectoryName(indexPath);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);
                var temp = indexPath + ".tmp-" + Guid.NewGuid().ToString("N");
                try
                {
                    File.WriteAllText(temp, opusHex);
                    File.Move(temp, indexPath, overwrite: true);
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
                // Index failures are non-fatal: next run just re-encodes deterministically.
            }
        }

        private bool EnsureClipResolved(ClipDefinition clip)
        {
            if (clip.Resolved)
                return true;
            if (clip.Failed)
                return false;

            var server = _server;
            if (server == null)
                return false;

            if (TryReadAudioIndex(clip.SourceHash, out var cachedOpusHex))
            {
                clip.Mode = 0; // CDN_OPUS
                clip.Digest = Convert.FromHexString(cachedOpusHex);
                clip.Resolved = true;
                clip.SourceBytes = null;
                clip.Packet = MakeDefinePacket(clip);
                server.Stats.AddAudioIndexHit();
                return true;
            }

            var sourceBytes = clip.SourceBytes;
            if (sourceBytes == null || sourceBytes.Length == 0)
            {
                clip.Failed = true;
                return false;
            }

            var opusBytes = TryTranscodeToOpus(sourceBytes, clip.IsOggSource ? ".ogg" : ".wav");
            if (opusBytes is { Length: > 0 })
            {
                var (hash, hex) = server.WriteAsset("audio", "opus", opusBytes);
                TryWriteAudioIndex(clip.SourceHash, hex);
                clip.Mode = 0; // CDN_OPUS
                clip.Digest = hash;
            }
            else if (clip.IsOggSource && LooksLikeOgg(sourceBytes))
            {
                var (hash, _) = server.WriteAsset("audio", "ogg", sourceBytes);
                clip.Mode = 1; // CDN_OGG
                clip.Digest = hash;
            }
            else
            {
                _sawmill?.Warning(
                    "WebBridge audio: unable to encode audio clip as Opus/Ogg (ffmpeg unavailable?); clip will be silent");
                clip.Failed = true;
                return false;
            }

            clip.Resolved = true;
            clip.SourceBytes = null;
            clip.Packet = MakeDefinePacket(clip);
            return true;
        }

        private static bool LooksLikeOgg(byte[] data)
        {
            return data.Length >= 4 &&
                   data[0] == (byte) 'O' && data[1] == (byte) 'g' && data[2] == (byte) 'g' && data[3] == (byte) 'S';
        }

        private static byte[] MakeDefinePacket(ClipDefinition clip)
        {
            var writer = new WireWriter(4 + 1 + 32 + 4 + 1 + 16);
            writer.U8(WebBridgeMsg.AudioDefine);
            writer.U32(clip.ClipId);
            writer.U8(clip.Mode);
            if (clip.Mode is 0 or 1)
            {
                writer.Bytes(clip.Digest);
            }
            else if (clip.Mode == 2)
            {
                var inline = clip.Inline ?? Array.Empty<byte>();
                writer.U32((uint) inline.Length);
                writer.Bytes(inline);
            }

            writer.F32(clip.DurationSec);
            return writer.ToArray();
        }

        private static string ResolveFfmpegPath()
        {
            var env = Environment.GetEnvironmentVariable("WEB_BRIDGE_FFMPEG");
            if (!string.IsNullOrWhiteSpace(env) && File.Exists(env))
                return env;
            if (File.Exists(DefaultFfmpegPath))
                return DefaultFfmpegPath;
            return "ffmpeg";
        }

        private byte[]? TryTranscodeToOpus(byte[] inputBytes, string inputExtension)
        {
            var ffmpeg = ResolveFfmpegPath();
            var tempDir = Path.Combine(Path.GetTempPath(), "webbridge-audio-" + Guid.NewGuid().ToString("N"));
            var inputPath = Path.Combine(tempDir, "input" + inputExtension);
            var outputPath = Path.Combine(tempDir, "output.ogg");
            try
            {
                Directory.CreateDirectory(tempDir);
                File.WriteAllBytes(inputPath, inputBytes);

                var psi = new ProcessStartInfo
                {
                    FileName = ffmpeg,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    RedirectStandardInput = false,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                psi.ArgumentList.Add("-y");
                psi.ArgumentList.Add("-hide_banner");
                psi.ArgumentList.Add("-loglevel");
                psi.ArgumentList.Add("error");
                psi.ArgumentList.Add("-i");
                psi.ArgumentList.Add(inputPath);
                psi.ArgumentList.Add("-vn");
                psi.ArgumentList.Add("-c:a");
                psi.ArgumentList.Add("libopus");
                psi.ArgumentList.Add("-b:a");
                psi.ArgumentList.Add("64k");
                // Deterministic Ogg/Opus output: no random Ogg serial numbers / encoder metadata,
                // so identical source audio always hashes to the same content-addressed asset.
                // The output-side -fflags +bitexact is what pins the Ogg muxer serial number.
                psi.ArgumentList.Add("-flags:a");
                psi.ArgumentList.Add("+bitexact");
                psi.ArgumentList.Add("-fflags");
                psi.ArgumentList.Add("+bitexact");
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add("ogg");
                psi.ArgumentList.Add(outputPath);

                using var process = new Process { StartInfo = psi };
                if (!process.Start())
                    return null;
                _server?.Stats.AddFfmpegRun();

                var stderrTask = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(20000))
                {
                    try
                    {
                        process.Kill(entireProcessTree: true);
                    }
                    catch
                    {
                        // Ignore kill failures.
                    }

                    _sawmill?.Warning("WebBridge audio: ffmpeg timed out transcoding {Extension} input", inputExtension);
                    return null;
                }

                var stderr = stderrTask.GetAwaiter().GetResult();
                if (process.ExitCode != 0 || !File.Exists(outputPath))
                {
                    _sawmill?.Warning(
                        "WebBridge audio: ffmpeg failed (exit {Exit}): {Error}",
                        process.ExitCode,
                        stderr.Trim());
                    return null;
                }

                var output = File.ReadAllBytes(outputPath);
                return output.Length > 0 ? output : null;
            }
            catch (Exception e)
            {
                _sawmill?.Warning("WebBridge audio: ffmpeg transcode error: {Error}", e.Message);
                return null;
            }
            finally
            {
                try
                {
                    if (Directory.Exists(tempDir))
                        Directory.Delete(tempDir, recursive: true);
                }
                catch
                {
                    // Best-effort cleanup.
                }
            }
        }

        private static byte[] BuildWav(ReadOnlySpan<short> samples, int channels, int sampleRate)
        {
            var dataBytes = samples.Length * sizeof(short);
            var bytes = new byte[44 + dataBytes];
            using var ms = new MemoryStream(bytes);
            using var bw = new BinaryWriter(ms);
            bw.Write("RIFF"u8);
            bw.Write(36 + dataBytes);
            bw.Write("WAVE"u8);
            bw.Write("fmt "u8);
            bw.Write(16);
            bw.Write((short) 1);
            bw.Write((short) Math.Max(1, channels));
            bw.Write(Math.Max(1, sampleRate));
            bw.Write(Math.Max(1, sampleRate) * Math.Max(1, channels) * 2);
            bw.Write((short) (Math.Max(1, channels) * 2));
            bw.Write((short) 16);
            bw.Write("data"u8);
            bw.Write(dataBytes);
            for (var i = 0; i < samples.Length; i++)
                bw.Write(samples[i]);
            bw.Flush();
            return bytes;
        }

        // ---- Called by WebBridgeAudioSource ----

        internal void SendPlay(WebBridgeAudioSource source)
        {
            var server = _server;
            if (server == null || !server.IsClientReady)
                return;
            if (!_clipsById.TryGetValue(source.ClipId, out var clip))
                return;
            if (!EnsureClipResolved(clip))
                return;

            var generation = server.CurrentClientGeneration;
            if (clip.DefinedGeneration != generation)
            {
                server.EnqueueAudioMessage(clip.Packet);
                clip.DefinedGeneration = generation;
                server.Stats.AddClipDefined();
                server.Stats.AddClipDefinedLazy();
            }

            server.EnqueueAudioMessage(source.BuildPlayPacket());
            server.Stats.AddAudioPlay();
        }

        internal void SendUpdate(WebBridgeAudioSource source, byte mask)
        {
            if (mask == 0)
                return;
            var server = _server;
            if (server == null || !server.IsClientReady)
                return;
            server.EnqueueAudioMessage(source.BuildUpdatePacket(mask));
        }

        internal void SendStop(WebBridgeAudioSource source)
        {
            var server = _server;
            if (server == null || !server.IsClientReady)
                return;
            server.EnqueueAudioMessage(source.BuildStopPacket());
        }

        internal void UnregisterSource(WebBridgeAudioSource source)
        {
            if (_sources.TryGetValue(source.SourceId, out var existing) && ReferenceEquals(existing, source))
                _deadSources.Add(source.SourceId);
        }

        private IReadOnlyList<byte[]> BuildSnapshot()
        {
            var messages = new List<byte[]>(_sources.Count + 2);
            var generation = _server?.CurrentClientGeneration ?? 0;
            foreach (var source in _sources.Values)
            {
                if (!source.IsPlaying)
                    continue;
                if (!_clipsById.TryGetValue(source.ClipId, out var clip) || !EnsureClipResolved(clip))
                    continue;
                if (clip.DefinedGeneration != generation)
                {
                    messages.Add(clip.Packet);
                    clip.DefinedGeneration = generation;
                    _server?.Stats.AddClipDefined();
                }

                messages.Add(source.BuildPlayPacket());
                _server?.Stats.AddAudioPlay();
            }

            var listener = new WireWriter(17);
            listener.U8(WebBridgeMsg.AudioListener);
            listener.F32(_listenerPosition.X);
            listener.F32(_listenerPosition.Y);
            listener.F32(_listenerRotation);
            listener.F32(EffectiveMasterGain);
            messages.Add(listener.ToArray());
            return messages;
        }

        private sealed class ClipDefinition
        {
            public uint ClipId;
            public byte Mode;
            public byte[] Digest = Array.Empty<byte>();
            public byte[]? Inline;
            public float DurationSec;
            public byte[] Packet = Array.Empty<byte>();
            public byte[]? SourceBytes;
            public string SourceHash = string.Empty;
            public bool IsOggSource;
            public bool Resolved;
            public bool Failed;
            public ulong DefinedGeneration;
        }

        internal sealed class WebBridgeAudioSource : IAudioSource
        {
            private const byte FlagLoop = 1 << 0;
            private const byte FlagPositional = 1 << 1;
            private const byte FlagGlobal = 1 << 2;
            private const byte UpdateGain = 1;
            private const byte UpdatePitch = 2;
            private const byte UpdatePosition = 4;

            private readonly WebBridgeAudioManager _manager;
            private readonly AudioStream _stream;
            private readonly uint _clipId;

            private bool _playing;
            private bool _disposed;
            private bool _managerShutdown;
            private bool _looping;
            private bool _global;
            private Vector2 _position;
            private float _pitch = 1f;
            private float _gain = 1f;
            private float _maxDistance = SharedAudioSystem.DefaultSoundRange;
            private float _rolloffFactor = 1f;
            private float _referenceDistance = 1f;
            private float _occlusion;
            private float _playbackPosition;
            private Vector2 _velocity;
            private byte _dirtyMask;

            public uint SourceId { get; }
            public uint ClipId => _clipId;
            public bool IsPlaying => _playing && !_disposed;

            public WebBridgeAudioSource(WebBridgeAudioManager manager, uint sourceId, uint clipId, AudioStream stream)
            {
                _manager = manager;
                SourceId = sourceId;
                _clipId = clipId;
                _stream = stream;
                _maxDistance = AudioParams.Default.MaxDistance;
                _pitch = AudioParams.Default.Pitch;
                _referenceDistance = AudioParams.Default.ReferenceDistance;
                _rolloffFactor = AudioParams.Default.RolloffFactor;
            }

            public void MarkManagerShutdown()
            {
                _managerShutdown = true;
                _playing = false;
                _disposed = true;
            }

            private void CheckDisposed()
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(WebBridgeAudioSource));
            }

            public void Pause()
            {
                if (_disposed || !_playing)
                    return;
                _playing = false;
                _manager.SendStop(this);
            }

            public void StartPlaying()
            {
                if (_disposed)
                    return;
                if (_playing)
                    return;
                _playing = true;
                _dirtyMask = 0;
                _manager.SendPlay(this);
            }

            public void StopPlaying()
            {
                if (_disposed || !_playing)
                    return;
                _playing = false;
                _dirtyMask = 0;
                _manager.SendStop(this);
            }

            public void Restart()
            {
                if (_disposed)
                    return;
                if (_playing)
                    _manager.SendStop(this);
                _playbackPosition = 0f;
                _playing = true;
                _dirtyMask = 0;
                _manager.SendPlay(this);
            }

            public bool Playing
            {
                get
                {
                    CheckDisposed();
                    return _playing;
                }
                set
                {
                    if (value)
                        StartPlaying();
                    else
                        StopPlaying();
                }
            }

            public bool Looping
            {
                get
                {
                    CheckDisposed();
                    return _looping;
                }
                set
                {
                    CheckDisposed();
                    _looping = value;
                }
            }

            public bool Global
            {
                get
                {
                    CheckDisposed();
                    return _global;
                }
                set
                {
                    CheckDisposed();
                    _global = value;
                }
            }

            public Vector2 Position
            {
                get
                {
                    CheckDisposed();
                    return _position;
                }
                set
                {
                    CheckDisposed();
                    if (!float.IsFinite(value.X) || !float.IsFinite(value.Y))
                        return;
                    if (_position == value)
                        return;
                    _position = value;
                    if (_playing)
                        _dirtyMask |= UpdatePosition;
                }
            }

            public float Pitch
            {
                get
                {
                    CheckDisposed();
                    return _pitch;
                }
                set
                {
                    CheckDisposed();
                    if (float.IsNaN(value))
                        value = 1f;
                    value = MathF.Max(0.05f, MathF.Min(value, 8f));
                    if (MathF.Abs(_pitch - value) < 0.0001f)
                        return;
                    _pitch = value;
                    if (_playing)
                        _dirtyMask |= UpdatePitch;
                }
            }

            public float Volume
            {
                get => SharedAudioSystem.GainToVolume(Gain);
                set => Gain = SharedAudioSystem.VolumeToGain(value);
            }

            public float Gain
            {
                get
                {
                    CheckDisposed();
                    return _gain;
                }
                set
                {
                    CheckDisposed();
                    if (float.IsNaN(value))
                        value = 0f;
                    value = MathF.Max(0f, value);
                    if (MathF.Abs(_gain - value) < 0.0001f)
                        return;
                    _gain = value;
                    _dirtyMask |= UpdateGain;
                }
            }

            public float MaxDistance
            {
                get
                {
                    CheckDisposed();
                    return _maxDistance;
                }
                set
                {
                    CheckDisposed();
                    _maxDistance = MathF.Max(0f, value);
                }
            }

            public float RolloffFactor
            {
                get
                {
                    CheckDisposed();
                    return _rolloffFactor;
                }
                set
                {
                    CheckDisposed();
                    _rolloffFactor = MathF.Max(0f, value);
                }
            }

            public float ReferenceDistance
            {
                get
                {
                    CheckDisposed();
                    return _referenceDistance;
                }
                set
                {
                    CheckDisposed();
                    _referenceDistance = MathF.Max(0f, value);
                }
            }

            public float Occlusion
            {
                get
                {
                    CheckDisposed();
                    return _occlusion;
                }
                set
                {
                    CheckDisposed();
                    if (float.IsNaN(value))
                        value = 0f;
                    value = MathF.Max(0f, value);
                    if (MathF.Abs(_occlusion - value) < 0.0001f)
                        return;
                    _occlusion = value;
                    if (_playing)
                        _dirtyMask |= UpdateGain;
                }
            }

            public float PlaybackPosition
            {
                get
                {
                    CheckDisposed();
                    return _playbackPosition;
                }
                set
                {
                    CheckDisposed();
                    _playbackPosition = MathF.Max(0f, value);
                }
            }

            public Vector2 Velocity
            {
                get
                {
                    CheckDisposed();
                    return _velocity;
                }
                set
                {
                    CheckDisposed();
                    _velocity = value;
                }
            }

            public void SetAuxiliary(IAuxiliaryAudio? audio)
            {
                // EFX auxiliary filters are not available in WebAudio bridge.
            }

            public void FlushUpdates()
            {
                if (_disposed || !_playing || _dirtyMask == 0)
                    return;
                _manager.SendUpdate(this, _dirtyMask);
                _dirtyMask = 0;
            }

            public byte[] BuildPlayPacket()
            {
                var flags = (byte) 0;
                if (_looping)
                    flags |= FlagLoop;
                if (_global)
                    flags |= FlagGlobal;
                else
                    flags |= FlagPositional;

                var writer = new WireWriter(42);
                writer.U8(WebBridgeMsg.AudioPlay);
                writer.U32(SourceId);
                writer.U32(_clipId);
                writer.U8(flags);
                writer.F32(EffectiveGain());
                writer.F32(_pitch);
                writer.F32(_playbackPosition);
                writer.F32(_position.X);
                writer.F32(_position.Y);
                writer.F32(_maxDistance);
                writer.F32(_referenceDistance);
                writer.F32(_rolloffFactor);
                return writer.ToArray();
            }

            public byte[] BuildUpdatePacket(byte mask)
            {
                var writer = new WireWriter(22);
                writer.U8(WebBridgeMsg.AudioUpdate);
                writer.U32(SourceId);
                writer.U8(mask);
                writer.F32(EffectiveGain());
                writer.F32(_pitch);
                writer.F32(_position.X);
                writer.F32(_position.Y);
                return writer.ToArray();
            }

            public byte[] BuildStopPacket()
            {
                var writer = new WireWriter(5);
                writer.U8(WebBridgeMsg.AudioStop);
                writer.U32(SourceId);
                return writer.ToArray();
            }

            private float EffectiveGain()
            {
                var gain = _gain * MathF.Exp(-_occlusion);
                if (!float.IsFinite(gain))
                    gain = 0f;
                return MathF.Max(0f, gain);
            }

            public void Dispose()
            {
                if (_disposed)
                    return;
                if (_playing && !_managerShutdown)
                    _manager.SendStop(this);
                _playing = false;
                _disposed = true;
                _manager.UnregisterSource(this);
                // Break the reference from the source to the stream without disposing the stream
                // (AudioStream.Dispose is owned by the resource system).
                _ = _stream;
            }
        }
    }
}
