#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Audio;

namespace Frame.Audio
{
    [Flags]
    public enum AudioChannel
    {
        Music = 1 << 0,
        Sfx = 1 << 1,
        UI = 1 << 2,
        Voice = 1 << 3,
        Ambient = 1 << 4,
        All = Music | Sfx | UI | Voice | Ambient
    }

    public sealed class AudioServiceOptions
    {
        public int MaxActiveVoices { get; set; } = 32;
        public int MaxVoicesPerChannel { get; set; } = 16;
        public int RetainedSourcesPerChannel { get; set; } = 8;
        // 限制同时等待资源的播放/预热数量，超出立即失败。
        public int MaxPendingOperations { get; set; } = 64;
        // 限制真实音频资源加载并发，命中预热缓存时不占槽。
        public int MaxConcurrentPreloads { get; set; } = 8;
        public IReadOnlyDictionary<AudioChannel, int> ChannelVoiceLimits { get; set; } = new Dictionary<AudioChannel, int>
        {
            [AudioChannel.Music] = 1,
            [AudioChannel.Sfx] = 16,
            [AudioChannel.UI] = 8,
            [AudioChannel.Voice] = 4,
            [AudioChannel.Ambient] = 8
        };
    }

    public sealed class AudioPlaybackOptions
    {
        public int? Priority { get; set; }
    }

    public sealed class AudioServiceStats
    {
        public int ActiveVoices { get; internal set; }
        public int PooledSources { get; internal set; }
        public int PendingOperations { get; internal set; }
        public int PreloadedClips { get; internal set; }
        public long PlaybacksStarted { get; internal set; }
        public long PlaybacksStopped { get; internal set; }
        public long VoiceLimitRejections { get; internal set; }
        public long VoicesStolen { get; internal set; }
        public long ClipsPreloaded { get; internal set; }
    }

    public sealed class AudioVoiceLimitException : InvalidOperationException
    {
        public AudioVoiceLimitException(AudioChannel channel, int activeVoices, int maximumVoices)
            : base($"Audio voice limit reached for channel '{channel}': {activeVoices}/{maximumVoices} active voices.")
        {
            Channel = channel;
            ActiveVoices = activeVoices;
            MaximumVoices = maximumVoices;
        }

        public AudioChannel Channel { get; }
        public int ActiveVoices { get; }
        public int MaximumVoices { get; }
    }

    public sealed class AudioOperationLimitException : InvalidOperationException
    {
        public AudioOperationLimitException(int pendingOperations, int maximumOperations)
            : base($"Audio pending operation limit reached: {pendingOperations}/{maximumOperations}.")
        {
            PendingOperations = pendingOperations;
            MaximumOperations = maximumOperations;
        }

        public int PendingOperations { get; }
        public int MaximumOperations { get; }
    }

    public interface IAudioPlayback : IDisposable
    {
        bool IsPlaying { get; }
        bool IsPaused { get; }
        void Stop();
    }

    public interface IAudioService
    {
        int ActiveVoices { get; }
        AudioServiceStats Stats { get; }
        Task<IAudioPlayback> PlayAsync(string clipAddress, AudioChannel channel = AudioChannel.Sfx, CancellationToken cancellationToken = default);
        Task<IAudioPlayback> PlayAsync(string clipAddress, AudioChannel channel, AudioPlaybackOptions options, CancellationToken cancellationToken = default);
        Task<IAudioPlayback> PlayAtAsync(string clipAddress, Vector3 position, AudioChannel channel = AudioChannel.Sfx, CancellationToken cancellationToken = default);
        Task<IAudioPlayback> PlayAtAsync(string clipAddress, Vector3 position, AudioChannel channel, AudioPlaybackOptions options, CancellationToken cancellationToken = default);
        Task<IAudioPlayback> PlayMusicAsync(string clipAddress, bool loop = true, CancellationToken cancellationToken = default);
        Task<IAudioPlayback> PlayMusicAsync(string clipAddress, AudioPlaybackOptions options, bool loop = true, CancellationToken cancellationToken = default);
        Task PreloadAsync(IEnumerable<string> clipAddresses, CancellationToken cancellationToken = default);
        void SetVolume(AudioChannel channel, float volume);
        void SetMuted(AudioChannel channel, bool muted);
        void SetMixerGroup(AudioChannel channel, AudioMixerGroup? mixerGroup);
        void Pause(AudioChannel channel, bool paused);
        void StopAll(AudioChannel channels = AudioChannel.All);
    }
}
