#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using Frame.Resources;
using UnityEngine;
using UnityEngine.Audio;
using Object = UnityEngine.Object;

namespace Frame.Audio
{
    public sealed class AudioService : Tickable, IAudioService, IDisposable, IAsyncDisposable
    {
        private readonly IResourceService _resources;
        private readonly TickDispatcher _ticks;
        private readonly AudioServiceOptions _options;
        private readonly Dictionary<AudioChannel, int> _voiceLimits;
        private readonly Dictionary<AudioChannel, float> _volumes = new();
        private readonly Dictionary<AudioChannel, bool> _muted = new();
        // 暂停是通道的持久状态，加载中的声音也会继承。
        private readonly Dictionary<AudioChannel, bool> _channelPaused = new();
        // StopAll 通过代次失效已经通过检查、尚未播放的请求。
        private readonly Dictionary<AudioChannel, long> _stopGenerations = new();
        private readonly Dictionary<AudioChannel, AudioMixerGroup?> _mixerGroups = new();
        private readonly Dictionary<AudioChannel, ObjectPool<AudioSource>> _pools = new();
        private readonly Dictionary<string, PreloadedAudio> _preloaded = new(StringComparer.Ordinal);
        private readonly SemaphoreSlim _preloadSlots;
        private readonly List<AudioPlayback> _active = new();
        private readonly HashSet<Task> _pendingPlays = new();
        private readonly object _stateGate = new();
        private readonly CancellationTokenSource _lifetimeCts = new();
        private readonly Lazy<Task> _disposeTask;
        private GameObject? _root;
        private MusicRequest? _currentMusicRequest;
        private int _disposed;
        private int _lifetimeCancellationStarted;
        private int _lifetimeDisposed;
        private long _playbacksStarted;
        private long _playbacksStopped;
        private long _voiceLimitRejections;
        private long _voicesStolen;
        private long _clipsPreloaded;

        public AudioService(IResourceService resources, TickDispatcher ticks)
            : this(resources, ticks, null)
        {
        }

        public AudioService(IResourceService resources, TickDispatcher ticks, AudioServiceOptions? options = null)
        {
            if (!MainThread.IsMainThread)
                throw new InvalidOperationException("AudioService must be constructed on the Unity main thread.");
            _resources = resources ?? throw new ArgumentNullException(nameof(resources));
            _ticks = ticks ?? throw new ArgumentNullException(nameof(ticks));
            _options = CopyOptions(options ?? new AudioServiceOptions());
            _voiceLimits = CopyVoiceLimits(_options);
            _preloadSlots = new SemaphoreSlim(_options.MaxConcurrentPreloads);
            _disposeTask = new Lazy<Task>(DisposeCoreAsync, LazyThreadSafetyMode.ExecutionAndPublication);
            foreach (AudioChannel channel in Enum.GetValues(typeof(AudioChannel)))
            {
                if (channel == AudioChannel.All)
                    continue;
                _volumes[channel] = 1f;
                _muted[channel] = false;
                _channelPaused[channel] = false;
                _stopGenerations[channel] = 0;
                _mixerGroups[channel] = null;
                _pools[channel] = new ObjectPool<AudioSource>(
                    () => CreateSource(channel),
                    capacity: Math.Min(_options.RetainedSourcesPerChannel, _voiceLimits[channel]));
            }
            ticks.Register(this);
        }

        public int ActiveVoices
        {
            get
            {
                lock (_stateGate)
                    return _active.Count;
            }
        }

        public AudioServiceStats Stats
        {
            get
            {
                lock (_stateGate)
                {
                    return new AudioServiceStats
                    {
                        ActiveVoices = _active.Count,
                        PooledSources = _pools.Values.Sum(pool => pool.Count),
                        PendingOperations = _pendingPlays.Count,
                        PreloadedClips = _preloaded.Count,
                        PlaybacksStarted = _playbacksStarted,
                        PlaybacksStopped = _playbacksStopped,
                        VoiceLimitRejections = _voiceLimitRejections,
                        VoicesStolen = _voicesStolen,
                        ClipsPreloaded = _clipsPreloaded
                    };
                }
            }
        }

        public override int TickOrder => 500;

        public Task<IAudioPlayback> PlayAsync(string clipAddress, AudioChannel channel = AudioChannel.Sfx, CancellationToken cancellationToken = default)
            => RunTrackedPlayAsync(token => channel == AudioChannel.Music
                ? PlayMusicCoreAsync(clipAddress, loop: false, priority: GetDefaultPriority(channel), cancellationToken: token)
                : PlayCoreAsync(clipAddress, channel, null, loop: false, priority: GetDefaultPriority(channel), cancellationToken: token), cancellationToken);

        public Task<IAudioPlayback> PlayAsync(string clipAddress, AudioChannel channel, AudioPlaybackOptions options, CancellationToken cancellationToken = default)
        {
            var priority = GetPriority(options, channel);
            return RunTrackedPlayAsync(token => channel == AudioChannel.Music
                ? PlayMusicCoreAsync(clipAddress, loop: false, priority, token)
                : PlayCoreAsync(clipAddress, channel, null, loop: false, priority, token), cancellationToken);
        }

        public Task<IAudioPlayback> PlayAtAsync(string clipAddress, Vector3 position, AudioChannel channel = AudioChannel.Sfx, CancellationToken cancellationToken = default)
        {
            if (channel == AudioChannel.Music)
                throw new ArgumentOutOfRangeException(nameof(channel), "Use PlayMusicAsync or PlayAsync for music playback.");
            return RunTrackedPlayAsync(token => PlayCoreAsync(
                clipAddress, channel, position, loop: false, GetDefaultPriority(channel), token), cancellationToken);
        }

        public Task<IAudioPlayback> PlayAtAsync(string clipAddress, Vector3 position, AudioChannel channel, AudioPlaybackOptions options, CancellationToken cancellationToken = default)
        {
            if (channel == AudioChannel.Music)
                throw new ArgumentOutOfRangeException(nameof(channel), "Use PlayMusicAsync or PlayAsync for music playback.");
            var priority = GetPriority(options, channel);
            return RunTrackedPlayAsync(token => PlayCoreAsync(
                clipAddress, channel, position, loop: false, priority, token), cancellationToken);
        }

        public Task<IAudioPlayback> PlayMusicAsync(string clipAddress, bool loop = true, CancellationToken cancellationToken = default)
            => RunTrackedPlayAsync(token => PlayMusicCoreAsync(
                clipAddress, loop, GetDefaultPriority(AudioChannel.Music), token), cancellationToken);

        public Task<IAudioPlayback> PlayMusicAsync(string clipAddress, AudioPlaybackOptions options, bool loop = true, CancellationToken cancellationToken = default)
        {
            var priority = GetPriority(options, AudioChannel.Music);
            return RunTrackedPlayAsync(token => PlayMusicCoreAsync(clipAddress, loop, priority, token), cancellationToken);
        }

        public Task PreloadAsync(IEnumerable<string> clipAddresses, CancellationToken cancellationToken = default)
        {
            if (clipAddresses == null)
                throw new ArgumentNullException(nameof(clipAddresses));
            var addresses = clipAddresses.Distinct(StringComparer.Ordinal).ToArray();
            return RunTrackedOperationAsync(token => PreloadCoreAsync(addresses, token), cancellationToken);
        }

        public void SetVolume(AudioChannel channel, float volume)
        {
            ValidateSingleChannel(channel);
            EnsureMainThread();
            if (float.IsNaN(volume) || float.IsInfinity(volume))
                throw new ArgumentOutOfRangeException(nameof(volume));
            lock (_stateGate)
            {
                _volumes[channel] = Mathf.Clamp01(volume);
                ApplySettingsCore();
            }
        }

        public void SetMuted(AudioChannel channel, bool muted)
        {
            ValidateSingleChannel(channel);
            EnsureMainThread();
            lock (_stateGate)
            {
                _muted[channel] = muted;
                ApplySettingsCore();
            }
        }

        public void SetMixerGroup(AudioChannel channel, AudioMixerGroup? mixerGroup)
        {
            ValidateSingleChannel(channel);
            EnsureMainThread();
            if (mixerGroup != null && mixerGroup == null)
                throw new ArgumentException("The audio mixer group has been destroyed.", nameof(mixerGroup));
            lock (_stateGate)
            {
                _mixerGroups[channel] = mixerGroup;
                ApplySettingsCore();
            }
        }

        public void Pause(AudioChannel channel, bool paused)
        {
            ValidateChannel(channel);
            EnsureMainThread();
            var errors = new List<Exception>();
            lock (_stateGate)
            {
                foreach (AudioChannel selected in Enum.GetValues(typeof(AudioChannel)))
                {
                    if (selected == AudioChannel.All || (selected & channel) == 0)
                        continue;
                    // 先记录状态，确保尚未开始的播放也能保持暂停。
                    _channelPaused[selected] = paused;
                }

                foreach (var playback in _active)
                {
                    if ((playback.Channel & channel) == 0)
                        continue;
                    try
                    {
                        playback.SetPaused(paused);
                    }
                    catch (Exception exception)
                    {
                        errors.Add(exception);
                    }
                }
            }
            ThrowErrors(errors, "One or more audio playbacks failed to pause or resume.");
        }

        public void StopAll(AudioChannel channels = AudioChannel.All)
        {
            ValidateChannel(channels);
            EnsureMainThread();
            var errors = new List<Exception>();
            MusicRequest? musicRequestToCancel = null;
            lock (_stateGate)
            {
                foreach (AudioChannel selected in Enum.GetValues(typeof(AudioChannel)))
                {
                    if (selected == AudioChannel.All || (selected & channels) == 0)
                        continue;
                    // 代次只在这里递增；播放启动前会再次核对。
                    _stopGenerations[selected]++;
                }

                if ((channels & AudioChannel.Music) != 0)
                {
                    musicRequestToCancel = _currentMusicRequest;
                    _currentMusicRequest = null;
                }

                foreach (var playback in _active.AsEnumerable().Reverse().ToArray())
                {
                    if ((playback.Channel & channels) != 0)
                        TryStop(playback, errors);
                }
            }
            // 取消回调可能重入服务，必须放在状态锁外。
            musicRequestToCancel?.Cancel();
            ThrowErrors(errors, "One or more audio playbacks failed to stop.");
        }

        public override void OnUpdate(float deltaTime)
        {
            EnsureMainThread();
            List<Exception>? errors = null;
            lock (_stateGate)
            {
                for (var index = _active.Count - 1; index >= 0; index--)
                {
                    var playback = _active[index];
                    // 循环声音被外部 Stop 后也需要在这里主动回收。
                    if (!playback.IsPlaying && !playback.IsPaused)
                        TryStop(playback, ref errors);
                }
            }
            ThrowErrors(errors, "One or more finished audio playbacks failed to clean up.");
        }

        public ValueTask DisposeAsync() => new(_disposeTask.Value);

        public void Dispose() => _ = ObserveDisposeAsync(DisposeAsync().AsTask());

        private async Task<IAudioPlayback> PlayMusicCoreAsync(string clipAddress, bool loop, int priority, CancellationToken cancellationToken)
        {
            var request = BeginMusicRequest(cancellationToken);
            try
            {
                request.Token.ThrowIfCancellationRequested();
                ThrowIfDisposed();
                var stopGeneration = GetPlaybackGeneration(AudioChannel.Music);
                var handle = await AcquireAudioHandleAsync(clipAddress, request.Token);
                try
                {
                    var errors = new List<Exception>();
                    var playback = await RunOnMainThreadAsync<AudioPlayback>(() =>
                    {
                        lock (_stateGate)
                        {
                            request.Token.ThrowIfCancellationRequested();
                            ThrowIfDisposed();
                            EnsureCurrentMusicRequestCore(request);
                            EnsurePlaybackGenerationCore(AudioChannel.Music, stopGeneration, request.Token);

                            var previousMusic = _active
                                .Where(current => (current.Channel & AudioChannel.Music) != 0)
                                .ToArray();
                            var playback = StartPlaybackCore(
                                handle, AudioChannel.Music, null, loop, priority, errors,
                                ignoredVoice: previousMusic.FirstOrDefault(),
                                validateStart: () =>
                                {
                                    EnsureCurrentMusicRequestCore(request);
                                    EnsurePlaybackGenerationCore(AudioChannel.Music, stopGeneration, request.Token);
                                });
                            foreach (var current in previousMusic)
                                TryStop(current, errors);
                            return playback;
                        }
                    }, CancellationToken.None);
                    LogErrors(errors, "The previous music failed to stop cleanly.");
                    return playback;
                }
                catch
                {
                    await ReleaseHandleAsync(handle);
                    throw;
                }
            }
            finally
            {
                EndMusicRequest(request);
            }
        }

        private async Task<IAudioPlayback> PlayCoreAsync(
            string clipAddress, AudioChannel channel, Vector3? position, bool loop, int priority, CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            ValidateSingleChannel(channel);
            var stopGeneration = GetPlaybackGeneration(channel);
            var handle = await AcquireAudioHandleAsync(clipAddress, cancellationToken);
            try
            {
                var errors = new List<Exception>();
                var playback = await RunOnMainThreadAsync<AudioPlayback>(() =>
                {
                    lock (_stateGate)
                    {
                        ThrowIfDisposed();
                        cancellationToken.ThrowIfCancellationRequested();
                        EnsurePlaybackGenerationCore(channel, stopGeneration, cancellationToken);
                        return StartPlaybackCore(
                            handle, channel, position, loop, priority, errors,
                            validateStart: () =>
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                EnsurePlaybackGenerationCore(channel, stopGeneration, cancellationToken);
                            });
                    }
                }, CancellationToken.None);
                LogErrors(errors, "A lower-priority voice failed to stop cleanly.");
                return playback;
            }
            catch
            {
                await ReleaseHandleAsync(handle);
                throw;
            }
        }

        private async Task PreloadCoreAsync(string[] addresses, CancellationToken cancellationToken)
        {
            await Task.WhenAll(addresses.Select(address => PreloadClipAsync(address, cancellationToken)));
        }

        private async Task PreloadClipAsync(string address, CancellationToken cancellationToken)
        {
            await _preloadSlots.WaitAsync(cancellationToken);
            try
            {
                var handle = await _resources.LoadAssetAsync<AudioClip>(address, cancellationToken);
                if (!RetainPreloadedHandle(address, handle))
                    await ReleaseHandleAsync(handle);
            }
            finally
            {
                _preloadSlots.Release();
            }
        }

        private Task<IAssetHandle<AudioClip>> AcquireAudioHandleAsync(
            string clipAddress, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_stateGate)
            {
                ThrowIfDisposed();
                // 子租约增加引用计数，最后一个子租约释放时才释放根句柄。
                if (_preloaded.TryGetValue(clipAddress, out var preloaded))
                    return Task.FromResult(preloaded.Acquire());
            }
            return _resources.LoadAssetAsync<AudioClip>(clipAddress, cancellationToken);
        }

        private bool RetainPreloadedHandle(string address, IAssetHandle<AudioClip> handle)
        {
            lock (_stateGate)
            {
                if (_disposed != 0)
                    return false;
                if (_preloaded.ContainsKey(address))
                    return false;
                _preloaded.Add(address, new PreloadedAudio(handle));
                // 每个地址只保留一个服务根引用，重复预热不增加后端引用。
                _clipsPreloaded++;
                return true;
            }
        }

        private AudioPlayback StartPlaybackCore(
            IResourceHandle handle, AudioChannel channel, Vector3? position, bool loop, int priority,
            List<Exception> errors, AudioPlayback? ignoredVoice = null, Action? validateStart = null)
        {
            var source = _pools[channel].Rent();
            try
            {
                if (source == null)
                    throw new InvalidOperationException("The pooled audio source is no longer valid.");
                source.clip = (handle as IAssetHandle<AudioClip>)?.Asset ?? throw new InvalidOperationException("The audio resource handle does not contain an AudioClip.");
                source.loop = loop;
                source.spatialBlend = position.HasValue ? 1f : 0f;
                if (position.HasValue)
                    source.transform.position = position.Value;
                source.volume = _muted[channel] ? 0f : _volumes[channel];
                source.outputAudioMixerGroup = _mixerGroups[channel];
                validateStart?.Invoke();
                var voiceToSteal = SelectVoiceBudgetCandidateCore(channel, priority, ignoredVoice);
                validateStart?.Invoke();
                // 新声音成功启动后才停止旧声音，准备失败时保留旧播放。
                source.Play();
                var paused = _channelPaused[channel];
                if (paused)
                    source.Pause();
                var playback = new AudioPlayback(this, source, handle, channel, loop, priority, paused);
                _active.Add(playback);
                _playbacksStarted++;
                if (voiceToSteal != null)
                {
                    TryStop(voiceToSteal, errors);
                    _voicesStolen++;
                }
                return playback;
            }
            catch
            {
                if (source != null)
                {
                    try
                    {
                        source.Stop();
                        source.clip = null;
                    }
                    catch (Exception exception)
                    {
                        errors.Add(exception);
                    }
                    try
                    {
                        ReturnSourceCore(channel, source, errors);
                    }
                    catch (Exception exception)
                    {
                        errors.Add(exception);
                    }
                }
                throw;
            }
        }

        private AudioPlayback? SelectVoiceBudgetCandidateCore(
            AudioChannel channel, int priority, AudioPlayback? ignoredVoice)
        {
            var channelLimit = _voiceLimits[channel];
            var channelVoices = _active.Count(playback =>
                playback.Channel == channel && !ReferenceEquals(playback, ignoredVoice));
            var activeVoices = _active.Count(playback => !ReferenceEquals(playback, ignoredVoice));
            var globalFull = activeVoices >= _options.MaxActiveVoices;
            if (!globalFull && channelVoices < channelLimit)
                return null;

            AudioPlayback? candidate;
            if (channelVoices >= channelLimit)
            {
                candidate = _active
                    .Where(playback => playback.Channel == channel &&
                        !ReferenceEquals(playback, ignoredVoice) && playback.Priority < priority)
                    .OrderBy(playback => playback.Priority)
                    .FirstOrDefault();
            }
            else
            {
                candidate = _active
                    .Where(playback => playback.Channel != AudioChannel.Music &&
                        !ReferenceEquals(playback, ignoredVoice) && playback.Priority < priority)
                    .OrderBy(playback => playback.Priority)
                    .FirstOrDefault();
            }

            if (candidate == null)
            {
                _voiceLimitRejections++;
                var maximum = channelVoices >= channelLimit ? channelLimit : _options.MaxActiveVoices;
                var active = channelVoices >= channelLimit ? channelVoices : activeVoices;
                throw new AudioVoiceLimitException(channel, active, maximum);
            }

            return candidate;
        }

        private MusicRequest BeginMusicRequest(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            MusicRequest request;
            MusicRequest? previous;
            lock (_stateGate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ThrowIfDisposed();
                request = new MusicRequest(CancellationTokenSource.CreateLinkedTokenSource(cancellationToken));
                previous = _currentMusicRequest;
                _currentMusicRequest = request;
            }
            // 取消会同步执行用户回调，必须离开生命周期锁。
            previous?.Cancel();
            return request;
        }

        private long GetPlaybackGeneration(AudioChannel channel)
        {
            lock (_stateGate)
            {
                ThrowIfDisposed();
                return _stopGenerations[channel];
            }
        }

        private void EnsurePlaybackGenerationCore(
            AudioChannel channel, long stopGeneration, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_stopGenerations[channel] != stopGeneration)
                throw new OperationCanceledException(
                    $"Playback for channel '{channel}' was superseded by StopAll.",
                    cancellationToken);
        }

        private void EndMusicRequest(MusicRequest request)
        {
            lock (_stateGate)
            {
                if (ReferenceEquals(_currentMusicRequest, request))
                    _currentMusicRequest = null;
            }
            request.Dispose();
        }

        private void EnsureCurrentMusicRequestCore(MusicRequest request)
        {
            ThrowIfDisposed();
            request.Token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_currentMusicRequest, request))
                throw new OperationCanceledException("A newer music request superseded this request.", request.Token);
        }

        private Task<IAudioPlayback> RunTrackedPlayAsync(
            Func<CancellationToken, Task<IAudioPlayback>> operation, CancellationToken cancellationToken)
        {
            var completion = new TaskCompletionSource<IAudioPlayback>(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationTokenSource operationCts;
            lock (_stateGate)
            {
                if (_disposed != 0)
                {
                    completion.SetException(new ObjectDisposedException(nameof(AudioService)));
                    return completion.Task;
                }
                if (_pendingPlays.Count >= _options.MaxPendingOperations)
                {
                    completion.SetException(new AudioOperationLimitException(
                        _pendingPlays.Count, _options.MaxPendingOperations));
                    return completion.Task;
                }
                operationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeCts.Token);
                _pendingPlays.Add(completion.Task);
            }

            _ = completion.Task.ContinueWith(_ =>
            {
                lock (_stateGate)
                {
                    _pendingPlays.Remove(completion.Task);
                    DisposeLifetimeIfIdleCore();
                }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            _ = CompleteTrackedPlayAsync(operation, completion, operationCts);
            return completion.Task;
        }

        private Task RunTrackedOperationAsync(Func<CancellationToken, Task> operation, CancellationToken cancellationToken)
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationTokenSource operationCts;
            lock (_stateGate)
            {
                if (_disposed != 0)
                {
                    completion.SetException(new ObjectDisposedException(nameof(AudioService)));
                    return completion.Task;
                }
                if (_pendingPlays.Count >= _options.MaxPendingOperations)
                {
                    completion.SetException(new AudioOperationLimitException(
                        _pendingPlays.Count, _options.MaxPendingOperations));
                    return completion.Task;
                }
                operationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeCts.Token);
                _pendingPlays.Add(completion.Task);
            }

            _ = completion.Task.ContinueWith(_ =>
            {
                lock (_stateGate)
                {
                    _pendingPlays.Remove(completion.Task);
                    DisposeLifetimeIfIdleCore();
                }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            _ = CompleteTrackedOperationAsync(operation, completion, operationCts);
            return completion.Task;
        }

        private static async Task CompleteTrackedPlayAsync(
            Func<CancellationToken, Task<IAudioPlayback>> operation,
            TaskCompletionSource<IAudioPlayback> completion,
            CancellationTokenSource operationCts)
        {
            try
            {
                completion.SetResult(await operation(operationCts.Token));
            }
            catch (OperationCanceledException exception)
            {
                completion.TrySetCanceled(exception.CancellationToken);
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
            finally
            {
                operationCts.Dispose();
            }
        }

        private static async Task CompleteTrackedOperationAsync(
            Func<CancellationToken, Task> operation,
            TaskCompletionSource<bool> completion,
            CancellationTokenSource operationCts)
        {
            try
            {
                await operation(operationCts.Token);
                completion.SetResult(true);
            }
            catch (OperationCanceledException exception)
            {
                completion.TrySetCanceled(exception.CancellationToken);
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
            finally
            {
                operationCts.Dispose();
            }
        }

        private async Task DisposeCoreAsync()
        {
            var errors = new List<Exception>();
            lock (_stateGate)
                _disposed = 1;

            try
            {
                _ticks.Unregister(this);
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }

            try
            {
                _lifetimeCts.Cancel();
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }
            Volatile.Write(ref _lifetimeCancellationStarted, 1);

            // 先取消挂起请求，再在主线程停止播放并释放预热根引用。
            await RunOnMainThreadAsync(() =>
            {
                lock (_stateGate)
                {
                    foreach (var playback in _active.AsEnumerable().Reverse().ToArray())
                        TryStop(playback, errors);
                    var preloaded = _preloaded.Values.ToArray();
                    _preloaded.Clear();
                    foreach (var clip in preloaded)
                    {
                        try
                        {
                            clip.ReleaseReference();
                        }
                        catch (Exception exception)
                        {
                            errors.Add(exception);
                        }
                    }
                    if (_root != null)
                    {
                        try
                        {
                            DestroyUnityObject(_root);
                        }
                        catch (Exception exception)
                        {
                            errors.Add(exception);
                        }
                        finally
                        {
                            _root = null;
                        }
                    }
                    foreach (var pool in _pools.Values)
                    {
                        try
                        {
                            pool.Clear();
                        }
                        catch (Exception exception)
                        {
                            errors.Add(exception);
                        }
                    }
                    DisposeLifetimeIfIdleCore();
                }
            }, CancellationToken.None);
            ThrowErrors(errors, "One or more audio resources failed during disposal.");
        }

        private void DisposeLifetimeIfIdleCore()
        {
            if (_disposed != 0 && Volatile.Read(ref _lifetimeCancellationStarted) != 0 &&
                _pendingPlays.Count == 0 && Interlocked.Exchange(ref _lifetimeDisposed, 1) == 0)
            {
                // CTS/信号量必须等所有挂起操作退出后再销毁。
                _lifetimeCts.Dispose();
                _preloadSlots.Dispose();
            }
        }

        private void TryStop(AudioPlayback playback, List<Exception> errors)
        {
            try
            {
                playback.Stop();
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }
        }

        private void TryStop(AudioPlayback playback, ref List<Exception>? errors)
        {
            try
            {
                playback.Stop();
            }
            catch (Exception exception)
            {
                (errors ??= new List<Exception>()).Add(exception);
            }
        }

        private AudioSource CreateSource(AudioChannel channel)
        {
            var root = GetOrCreateRoot();
            var source = root.AddComponent<AudioSource>();
            source.playOnAwake = false;
            source.spatialBlend = channel == AudioChannel.Ambient || channel == AudioChannel.Sfx ? 1f : 0f;
            source.outputAudioMixerGroup = _mixerGroups[channel];
            return source;
        }

        private GameObject GetOrCreateRoot()
        {
            if (_root != null)
                return _root;
            _root = new GameObject("[Frame.Audio]");
            _root.hideFlags = HideFlags.HideAndDontSave;
            if (Application.isPlaying)
                Object.DontDestroyOnLoad(_root);
            return _root;
        }

        private void ReturnSourceCore(AudioChannel channel, AudioSource? source, List<Exception> errors)
        {
            if (source == null)
                return;
            if (_pools[channel].Count < _options.RetainedSourcesPerChannel)
            {
                _pools[channel].Return(source);
                return;
            }
            try
            {
                DestroyUnityObject(source);
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }
        }

        private void ApplySettingsCore()
        {
            foreach (var playback in _active)
            {
                if (playback.Source == null)
                    continue;
                playback.Source.volume = _muted[playback.Channel] ? 0f : _volumes[playback.Channel];
                playback.Source.outputAudioMixerGroup = _mixerGroups[playback.Channel];
            }
        }

        private Task<T> RunOnMainThreadAsync<T>(Func<T> action, CancellationToken cancellationToken)
        {
            if (MainThread.IsMainThread)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Task.FromResult(action());
            }
            return MainThread.RunAsync(action, cancellationToken);
        }

        private Task RunOnMainThreadAsync(Action action, CancellationToken cancellationToken)
            => RunOnMainThreadAsync<object?>(() =>
            {
                action();
                return null;
            }, cancellationToken);

        private Task ReleaseHandleAsync(IResourceHandle handle)
            => RunOnMainThreadAsync(handle.Dispose, CancellationToken.None);

        private static AudioServiceOptions CopyOptions(AudioServiceOptions options)
            => new()
            {
                MaxActiveVoices = options.MaxActiveVoices,
                MaxVoicesPerChannel = options.MaxVoicesPerChannel,
                RetainedSourcesPerChannel = options.RetainedSourcesPerChannel,
                MaxPendingOperations = options.MaxPendingOperations,
                MaxConcurrentPreloads = options.MaxConcurrentPreloads,
                ChannelVoiceLimits = options.ChannelVoiceLimits == null
                    ? throw new ArgumentException("ChannelVoiceLimits is required.", nameof(options))
                    : new Dictionary<AudioChannel, int>(options.ChannelVoiceLimits)
            };

        private static Dictionary<AudioChannel, int> CopyVoiceLimits(AudioServiceOptions options)
        {
            if (options.MaxActiveVoices <= 0)
                throw new ArgumentOutOfRangeException(nameof(options), "MaxActiveVoices must be greater than zero.");
            if (options.MaxVoicesPerChannel <= 0)
                throw new ArgumentOutOfRangeException(nameof(options), "MaxVoicesPerChannel must be greater than zero.");
            if (options.RetainedSourcesPerChannel < 0)
                throw new ArgumentOutOfRangeException(nameof(options), "RetainedSourcesPerChannel cannot be negative.");
            if (options.MaxPendingOperations <= 0)
                throw new ArgumentOutOfRangeException(nameof(options), "MaxPendingOperations must be greater than zero.");
            if (options.MaxConcurrentPreloads <= 0)
                throw new ArgumentOutOfRangeException(nameof(options), "MaxConcurrentPreloads must be greater than zero.");

            var limits = new Dictionary<AudioChannel, int>();
            foreach (AudioChannel channel in Enum.GetValues(typeof(AudioChannel)))
            {
                if (channel == AudioChannel.All)
                    continue;
                var configured = options.ChannelVoiceLimits.TryGetValue(channel, out var value)
                    ? value
                    : options.MaxVoicesPerChannel;
                var limit = Math.Min(configured, options.MaxVoicesPerChannel);
                if (limit <= 0)
                    throw new ArgumentOutOfRangeException(nameof(options), $"Voice limit for '{channel}' must be greater than zero.");
                limits[channel] = limit;
            }
            return limits;
        }

        private static int GetPriority(AudioPlaybackOptions? options, AudioChannel channel)
            => options?.Priority is int priority
                ? Math.Max(0, Math.Min(255, priority))
                : GetDefaultPriority(channel);

        private static int GetDefaultPriority(AudioChannel channel) => channel switch
        {
            AudioChannel.Music => 255,
            AudioChannel.Voice => 220,
            AudioChannel.UI => 200,
            AudioChannel.Sfx => 128,
            AudioChannel.Ambient => 64,
            _ => 128
        };

        private void EnsureMainThread()
        {
            if (!MainThread.IsMainThread)
                throw new InvalidOperationException("Audio controls and playback handles must be used on the Unity main thread.");
        }

        private static void ValidateChannel(AudioChannel channel)
        {
            if (channel == 0 || (channel & AudioChannel.All) == 0 || (channel & ~AudioChannel.All) != 0)
                throw new ArgumentOutOfRangeException(nameof(channel));
        }

        private static void ValidateSingleChannel(AudioChannel channel)
        {
            ValidateChannel(channel);
            if (channel == AudioChannel.All || (channel & (channel - 1)) != 0)
                throw new ArgumentOutOfRangeException(nameof(channel), "Select exactly one audio channel.");
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(AudioService));
        }

        private static void ThrowErrors(List<Exception>? errors, string message)
        {
            if (errors == null || errors.Count == 0)
                return;
            if (errors.Count == 1)
                throw errors[0];
            throw new AggregateException(message, errors);
        }

        private static void LogErrors(List<Exception> errors, string message)
        {
            if (errors.Count == 1)
                Debug.LogException(errors[0]);
            else if (errors.Count > 1)
                Debug.LogException(new AggregateException(message, errors));
        }

        private static void DestroyUnityObject(Object unityObject)
        {
            if (Application.isPlaying)
                Object.Destroy(unityObject);
            else
                Object.DestroyImmediate(unityObject);
        }

        private static async Task ObserveDisposeAsync(Task task)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }
        }

        private sealed class PreloadedAudio
        {
            private readonly object _gate = new();
            private readonly IAssetHandle<AudioClip> _root;
            // 1 是服务持有的根引用；每次播放 Acquire 再增加。
            private int _references = 1;
            private bool _released;

            public PreloadedAudio(IAssetHandle<AudioClip> root) => _root = root;

            public string Key => _root.Key;
            public AudioClip Asset => _root.Asset;

            public IAssetHandle<AudioClip> Acquire()
            {
                lock (_gate)
                {
                    if (_released)
                        throw new ObjectDisposedException(nameof(PreloadedAudio));
                    _references++;
                }
                return new PreloadedAudioHandle(this);
            }

            public void ReleaseReference()
            {
                lock (_gate)
                {
                    if (_released || --_references != 0)
                        return;
                    _released = true;
                }
                // 后端释放可能触发回调，放在锁外。
                _root.Dispose();
            }
        }

        private sealed class PreloadedAudioHandle : IAssetHandle<AudioClip>
        {
            private readonly PreloadedAudio _owner;
            private int _released;

            public PreloadedAudioHandle(PreloadedAudio owner) => _owner = owner;

            public string Key => _owner.Key;
            public AudioClip Asset => _owner.Asset;
            public bool IsReleased => Volatile.Read(ref _released) != 0;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _released, 1) == 0)
                    _owner.ReleaseReference();
            }
        }

        private sealed class MusicRequest
        {
            private readonly object _gate = new();
            private readonly CancellationTokenSource _cancellation;
            private bool _canceling;
            private bool _disposeRequested;
            private bool _disposed;

            public MusicRequest(CancellationTokenSource cancellation)
            {
                _cancellation = cancellation;
                Token = cancellation.Token;
            }

            public CancellationToken Token { get; }

            public void Cancel()
            {
                lock (_gate)
                {
                    if (_canceling || _disposed)
                        return;
                    _canceling = true;
                }

                try
                {
                    _cancellation.Cancel();
                }
                catch (Exception exception)
                {
                    Debug.LogException(exception);
                }
                finally
                {
                    bool dispose;
                    lock (_gate)
                    {
                        _canceling = false;
                        dispose = _disposeRequested && !_disposed;
                        if (dispose)
                            _disposed = true;
                    }
                    if (dispose)
                        _cancellation.Dispose();
                }
            }

            public void Dispose()
            {
                lock (_gate)
                {
                    if (_disposed)
                        return;
                    if (_canceling)
                    {
                        _disposeRequested = true;
                        return;
                    }
                    _disposed = true;
                }
                _cancellation.Dispose();
            }
        }

        private sealed class AudioPlayback : IAudioPlayback
        {
            private readonly AudioService _owner;
            private int _stopped;
            private int _paused;

            public AudioPlayback(
                AudioService owner, AudioSource source, IResourceHandle resourceHandle, AudioChannel channel,
                bool loop, int priority, bool paused)
            {
                _owner = owner;
                Source = source;
                ResourceHandle = resourceHandle;
                Channel = channel;
                Loop = loop;
                Priority = priority;
                _paused = paused ? 1 : 0;
            }

            public AudioSource Source { get; }
            public IResourceHandle ResourceHandle { get; }
            public AudioChannel Channel { get; }
            public bool Loop { get; }
            public int Priority { get; }
            public bool IsPaused => Volatile.Read(ref _paused) != 0;

            public bool IsPlaying
            {
                get
                {
                    _owner.EnsureMainThread();
                    // 以 Unity 实际播放状态为准，能发现外部 Stop 和自然结束。
                    return Volatile.Read(ref _stopped) == 0 && !IsPaused &&
                        Source != null && Source.isPlaying;
                }
            }

            public void SetPaused(bool paused)
            {
                _owner.EnsureMainThread();
                if (Volatile.Read(ref _stopped) != 0 || IsPaused == paused || Source == null)
                    return;
                if (paused)
                {
                    Source.Pause();
                    Volatile.Write(ref _paused, 1);
                }
                else
                {
                    Source.UnPause();
                    Volatile.Write(ref _paused, 0);
                }
            }

            public void Stop()
            {
                _owner.EnsureMainThread();
                var errors = new List<Exception>();
                lock (_owner._stateGate)
                {
                    if (_stopped != 0)
                        return;
                    _stopped = 1;
                    if (!_owner._active.Remove(this))
                        return;
                    if (Source != null)
                    {
                        try
                        {
                            Source.Stop();
                        }
                        catch (Exception exception)
                        {
                            errors.Add(exception);
                        }
                        try
                        {
                            Source.clip = null;
                        }
                        catch (Exception exception)
                        {
                            errors.Add(exception);
                        }
                    }
                    try
                    {
                        _owner.ReturnSourceCore(Channel, Source, errors);
                    }
                    catch (Exception exception)
                    {
                        errors.Add(exception);
                    }
                    finally
                    {
                        try
                        {
                            ResourceHandle.Dispose();
                        }
                        catch (Exception exception)
                        {
                            errors.Add(exception);
                        }
                        _owner._playbacksStopped++;
                    }
                }
                ThrowErrors(errors, "Failed to stop audio playback.");
            }

            public void Dispose() => Stop();

            private static void ThrowErrors(List<Exception> errors, string message)
            {
                if (errors.Count == 1)
                    throw errors[0];
                if (errors.Count > 1)
                    throw new AggregateException(message, errors);
            }
        }
    }
}
