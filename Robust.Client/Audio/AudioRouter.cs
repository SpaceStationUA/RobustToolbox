using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Robust.Shared;
using Robust.Shared.Audio;
using Robust.Shared.Audio.Sources;
using Robust.Shared.Configuration;
using Robust.Shared.IoC;
using Robust.Shared.Maths;

namespace Robust.Client.Audio
{
    /// <summary>
    /// Selects the OpenAL audio manager for display.renderer=0|1|2 and the
    /// zero-OpenAL WebBridge audio manager for display.renderer=3.
    /// </summary>
    internal sealed partial class AudioRouter : IAudioInternal
    {
        [Dependency] private IConfigurationManager _cfg = default!;
        [Dependency] private AudioManager _openAl = default!;
        [Dependency] private WebBridgeAudioManager _webBridge = default!;

        private IAudioInternal Active =>
            _cfg.GetCVar(CVars.DisplayRenderer) == 3 // Clyde.Renderer.WebBridge
                ? _webBridge
                : _openAl;

        public void InitializePostWindowing() => Active.InitializePostWindowing();
        public void Shutdown() => Active.Shutdown();
        public void FlushALDisposeQueues() => Active.FlushALDisposeQueues();
        public void FrameUpdate(float frameTime) => Active.FrameUpdate(frameTime);
        public float BaseGain => Active.BaseGain;
        public float FadeGain => Active.FadeGain;
        public IReadOnlyList<string> GetAudioDevices() => Active.GetAudioDevices();
        public string? GetDefaultAudioDevice() => Active.GetDefaultAudioDevice();
        public IAudioSource? CreateAudioSource(AudioStream stream) => Active.CreateAudioSource(stream);
        public AudioStream LoadAudioOggVorbis(Stream stream, string? name = null) => Active.LoadAudioOggVorbis(stream, name);
        public AudioStream LoadAudioWav(Stream stream, string? name = null) => Active.LoadAudioWav(stream, name);
        public AudioStream LoadAudioRaw(ReadOnlySpan<short> samples, int channels, int sampleRate, string? name = null)
            => Active.LoadAudioRaw(samples, channels, sampleRate, name);
        public void SetMasterGain(float gain) => Active.SetMasterGain(gain);
        public void SetVelocity(Vector2 velocity) => Active.SetVelocity(velocity);
        public void SetPosition(Vector2 position) => Active.SetPosition(position);
        public void SetRotation(Angle angle) => Active.SetRotation(angle);
        public void SetAttenuation(Attenuation attenuation) => Active.SetAttenuation(attenuation);
        public void SetDopplerFactor(float factor) => Active.SetDopplerFactor(factor);
        public void SetZOffset(float f) => Active.SetZOffset(f);
        public float GetAttenuationGain(float distance, float rolloffFactor, float referenceDistance, float maxDistance)
            => Active.GetAttenuationGain(distance, rolloffFactor, referenceDistance, maxDistance);
        public void StopAllAudio() => Active.StopAllAudio();
        public void _checkAlError(string callerMember = "", int callerLineNumber = -1)
            => Active._checkAlError(callerMember, callerLineNumber);
        public void Remove(AudioStream stream) => Active.Remove(stream);
        public IBufferedAudioSource? CreateBufferedAudioSource(int buffers, bool floatAudio = false)
            => Active.CreateBufferedAudioSource(buffers, floatAudio);
    }
}
