// 音频服务实现。
//
// 阅读顺序建议：构造函数（通道状态与声源池初始化）→ StartPlaybackCore（一次播放的完整装配）
// → AudioPlayback.Stop（唯一的归零点）→ DisposeCoreAsync（整体拆除）。
//
// 贯穿全文件的三条主线：
//   1. 声源池：每通道一个 ObjectPool<AudioSource>，Rent 即「占用」，Return/销毁即「释放」；
//   2. 所有权：AudioPlayback 同时持有 AudioSource 与资源句柄，两者必须在同一个 Stop 里成对归还；
//   3. 线程：所有接触 Unity 对象的操作都被 EnsureMainThread 或 RunOnMainThreadAsync 收敛到主线程，
//      状态变更一律进入 _stateGate，且锁内不调用任何可能触发用户回调的外部代码。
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
    /// <summary>
    /// 基于 <c>AudioSource</c> 池的音频服务：负责资源加载、播放调度、声源预算、通道音量与暂停，
    /// 以及跨场景播放器根节点的管理。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 线程模型：<see cref="SetVolume"/>、<see cref="SetMuted"/>、<see cref="SetMixerGroup"/>、
    /// <see cref="Pause"/>、<see cref="StopAll"/> 以及 <see cref="IAudioPlayback"/> 的全部成员
    /// 都必须在 Unity 主线程调用；异步播放接口可从任意线程发起，内部会把真正接触 Unity 对象的那一步
    /// 通过 <see cref="MainThread"/> 切回主线程。
    /// </para>
    /// <para>
    /// 状态所有权：<see cref="_active"/>、各通道设置、预热表、句柄引用计数全部由 <see cref="_stateGate"/> 保护。
    /// 持锁期间只做集合操作与 Unity 的轻量调用（Play/Stop/volume 赋值）；任何可能触发用户回调的操作
    /// （<see cref="CancellationTokenSource.Cancel"/>、资源句柄 Dispose、混音组校验）都被刻意挪到锁外，
    /// 否则回调里一句「顺手停个音乐」就会在持锁状态下重入本服务并死锁。
    /// </para>
    /// <para>
    /// 释放：<see cref="Dispose"/> 与 <see cref="DisposeAsync"/> 共用同一个惰性任务，重复调用安全；
    /// 服务级 CTS 与预热信号量要等所有挂起操作退出后才销毁，避免「释放后仍在 await」抛 ObjectDisposedException。
    /// </para>
    /// </remarks>
    public sealed class AudioService : Tickable, IAudioService, IDisposable, IAsyncDisposable
    {
        /// <summary>资源服务。所有音频片段的加载与句柄释放都经过它，便于统一做引用计数与热更替换。</summary>
        private readonly IResourceService _resources;

        /// <summary>帧驱动分发器。构造时注册自己，用于回收自然播完的声音（这是归还声源的兜底路径）。</summary>
        private readonly TickDispatcher _ticks;

        /// <summary>构造时深拷贝的配置。运行期只读，保证限流阈值在整个实例生命周期内稳定。</summary>
        private readonly AudioServiceOptions _options;

        /// <summary>各通道的并发声源上限，已在构造期按全局上限裁剪并校验过。</summary>
        private readonly Dictionary<AudioChannel, int> _voiceLimits;

        /// <summary>各通道的逻辑音量（0~1）。写入 AudioSource 时会再叠加静音标记，二者不互相覆盖。</summary>
        private readonly Dictionary<AudioChannel, float> _volumes = new();

        /// <summary>各通道的静音标记。与音量分开存，是为了「静音再恢复」时能拿回原来的音量，而不是被 0 覆盖掉。</summary>
        private readonly Dictionary<AudioChannel, bool> _muted = new();
        // 暂停是通道的持久状态，加载中的声音也会继承。
        /// <summary>各通道的暂停状态。注意这是「通道属性」而非单个声源状态：之后新开始的播放也会继承。</summary>
        private readonly Dictionary<AudioChannel, bool> _channelPaused = new();
        // StopAll 通过代次失效已经通过检查、尚未播放的请求。
        /// <summary>各通道的停播代次。每次 <see cref="StopAll"/> 自增，用来作废「已通过检查但尚未启动」的请求。</summary>
        private readonly Dictionary<AudioChannel, long> _stopGenerations = new();

        /// <summary>各通道的混音组。<c>null</c> 表示直接输出到 Master，不做额外路由。</summary>
        private readonly Dictionary<AudioChannel, AudioMixerGroup?> _mixerGroups = new();

        /// <summary>每个通道一个声源池。池内元素即「空闲声源」，被 Rent 出去的即「占用中」——不需要额外的占用标记位。</summary>
        private readonly Dictionary<AudioChannel, ObjectPool<AudioSource>> _pools = new();

        /// <summary>预热表：资源地址 → 带引用计数的根句柄。键使用 Ordinal 比较，避免大小写不同的地址被当成两条。</summary>
        private readonly Dictionary<string, PreloadedAudio> _preloaded = new(StringComparer.Ordinal);

        /// <summary>限制真实加载并发的信号量。命中预热表时不经过它，因此预热过的资源可以瞬间起播。</summary>
        private readonly SemaphoreSlim _preloadSlots;

        /// <summary>当前所有活动播放。既是停止/暂停的遍历目标，也是声源预算的计算依据。</summary>
        private readonly List<AudioPlayback> _active = new();

        /// <summary>尚未完成的播放与预热任务。用于统计、限流，以及「全部退出后才销毁生命周期资源」的判定。</summary>
        private readonly HashSet<Task> _pendingPlays = new();

        /// <summary>保护全部可变状态的锁。对 _active/_pools/_volumes/_preloaded 的读写都必须持有它。</summary>
        private readonly object _stateGate = new();

        /// <summary>服务级取消源。释放时取消，把仍挂在资源加载上的请求一起叫醒。</summary>
        private readonly CancellationTokenSource _lifetimeCts = new();

        /// <summary>惰性释放任务。保证并发与重复 Dispose 只执行一次真正的清理。</summary>
        private readonly Lazy<Task> _disposeTask;

        /// <summary>播放器根节点。<c>DontDestroyOnLoad</c>，因此跨场景播放的声音不会随场景卸载一起被销毁。</summary>
        private GameObject? _root;

        /// <summary>当前「最新一次」音乐请求。新请求会取消旧的，确保连续切歌时不会有两首 BGM 同时起播。</summary>
        private MusicRequest? _currentMusicRequest;

        /// <summary>释放标记（0/1）。用 Volatile 读、Interlocked 写，保证无锁路径也能看到释放状态。</summary>
        private int _disposed;

        /// <summary>生命周期取消是否已经开始。与 <see cref="_disposed"/> 分开，是因为「置位」与「取消」之间还有一段清理。</summary>
        private int _lifetimeCancellationStarted;

        /// <summary>CTS 与信号量是否已销毁（0/1）。用 Interlocked 保证只销毁一次。</summary>
        private int _lifetimeDisposed;

        /// <summary>累计启动的播放数，仅用于诊断。</summary>
        private long _playbacksStarted;

        /// <summary>累计停止的播放数，仅用于诊断；与 <see cref="_playbacksStarted"/> 的差值可反映泄漏或存活声音数。</summary>
        private long _playbacksStopped;

        /// <summary>累计因预算不足被拒绝的播放数，持续增长说明阈值偏紧。</summary>
        private long _voiceLimitRejections;

        /// <summary>累计被抢占的低优先级声源数。</summary>
        private long _voicesStolen;

        /// <summary>累计加入预热表的资源数（按地址去重后计数）。</summary>
        private long _clipsPreloaded;

        /// <summary>无配置重载：等价于传入 <c>null</c>，由主构造函数填充默认配置。</summary>
        public AudioService(IResourceService resources, TickDispatcher ticks)
            : this(resources, ticks, null)
        {
        }

        /// <summary>创建音频服务。</summary>
        /// <param name="resources">资源服务，用于加载 <c>AudioClip</c> 与释放句柄。</param>
        /// <param name="ticks">帧驱动分发器，服务会把自己注册进去以回收结束的播放。</param>
        /// <param name="options">配置；为 <c>null</c> 时使用 <see cref="AudioServiceOptions"/> 的默认值。</param>
        /// <exception cref="InvalidOperationException">不在 Unity 主线程构造时抛出。</exception>
        /// <exception cref="ArgumentNullException">依赖为 <c>null</c> 时抛出。</exception>
        /// <exception cref="ArgumentOutOfRangeException">配置中的数值非法时抛出。</exception>
        /// <remarks>
        /// 构造期就把所有通道的状态表建好，而不是惰性初始化：音频 API 常被 UI 在极早期调用，
        /// 惰性初始化会把「首次播放」变成一次可能失败的字典写入，出错点离调用方更远。
        /// </remarks>
        public AudioService(IResourceService resources, TickDispatcher ticks, AudioServiceOptions? options = null)
        {
            // Unity 的 GameObject/AudioSource 只能在主线程创建。在这里拦下，比等到 AddComponent
            // 时由引擎抛一句语焉不详的异常更容易定位调用方。
            if (!MainThread.IsMainThread)
                throw new InvalidOperationException("AudioService must be constructed on the Unity main thread.");

            // 依赖为空直接抛：否则服务能构造成功，但每个 API 都在更深处空引用，错误信息会失真。
            _resources = resources ?? throw new ArgumentNullException(nameof(resources));
            _ticks = ticks ?? throw new ArgumentNullException(nameof(ticks));

            // 配置先深拷贝再使用：之后外部改动共享的 Options 对象不会影响本实例的阈值。
            _options = CopyOptions(options ?? new AudioServiceOptions());

            // 逐通道上限在拷贝时就校验（正整数、不超过全局每通道上限），避免运行期出现「上限 <= 0」的诡异分支。
            _voiceLimits = CopyVoiceLimits(_options);

            // 预热信号量按配置创建；它是唯一会限制「同时真正加载」的闸门。
            _preloadSlots = new SemaphoreSlim(_options.MaxConcurrentPreloads);

            // ExecutionAndPublication：并发 Dispose 时只有一个线程执行清理，其余直接等待同一个 Task。
            _disposeTask = new Lazy<Task>(DisposeCoreAsync, LazyThreadSafetyMode.ExecutionAndPublication);

            // 逐通道初始化状态表。跳过 All —— 它是掩码而不是真实通道，不该有音量或声源池。
            foreach (AudioChannel channel in Enum.GetValues(typeof(AudioChannel)))
            {
                if (channel == AudioChannel.All)
                    continue;
                _volumes[channel] = 1f;
                _muted[channel] = false;

                // 初始状态统一为「满音量、未静音、未暂停、代次 0」，让服务在没有外部设置时也能直接播放。
                _channelPaused[channel] = false;
                _stopGenerations[channel] = 0;
                _mixerGroups[channel] = null;

                // 池容量取「保留数」与「通道上限」的较小值：为一个只会用 1 个声源的通道预留 8 个没有意义。
                _pools[channel] = new ObjectPool<AudioSource>(
                    () => CreateSource(channel),
                    capacity: Math.Min(_options.RetainedSourcesPerChannel, _voiceLimits[channel]));
            }

            // 注册帧驱动。OnUpdate 里回收自然结束的播放，是「调用方忘了 Stop」时唯一的兜底。
            ticks.Register(this);
        }

        /// <summary>当前活动声源数（含暂停）。持锁读取，保证与 <see cref="Stats"/> 的口径一致。</summary>
        public int ActiveVoices
        {
            get
            {
                lock (_stateGate)
                    return _active.Count;
            }
        }

        /// <summary>诊断快照。所有数字在同一次持锁遍历中取到，因此彼此之间是自洽的。</summary>
        public AudioServiceStats Stats
        {
            get
            {
                lock (_stateGate)
                {
                    return new AudioServiceStats

                    // 一次性拷贝所有计数，避免调用方在锁外逐项读取时拿到跨帧拼接的数值。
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

        /// <summary>帧序 500：音频回收不参与玩法顺序，但应排在大多数游戏逻辑之后，避免同帧内先回收再播放造成统计抖动。</summary>
        public override int TickOrder => 500;

        /// <summary>播放一个 2D 声音（不随位置衰减）。</summary>
        /// <param name="clipAddress">资源地址，与 <see cref="IResourceService"/> 的键一致。</param>
        /// <param name="channel">目标通道，默认 <see cref="AudioChannel.Sfx"/>；传音乐通道时内部改走音乐路径。</param>
        /// <param name="cancellationToken">取消令牌，加载期间取消会释放已获取的资源。</param>
        /// <returns>启动成功后完成的播放句柄。</returns>
        /// <exception cref="AudioVoiceLimitException">声源预算不足且无可抢占目标时抛出。</exception>
        /// <exception cref="AudioOperationLimitException">挂起操作数超限时抛出。</exception>
        /// <exception cref="ObjectDisposedException">服务已释放时抛出。</exception>
        /// <remarks>
        /// 「成功」的含义是：资源就绪、声源已租出、<c>Play()</c> 已返回。
        /// 若在资源加载期间被 <see cref="StopAll"/> 作废，任务会以 <see cref="OperationCanceledException"/> 结束。
        /// </remarks>
        public Task<IAudioPlayback> PlayAsync(string clipAddress, AudioChannel channel = AudioChannel.Sfx, CancellationToken cancellationToken = default)
            => RunTrackedPlayAsync(token => channel == AudioChannel.Music
                ? PlayMusicCoreAsync(clipAddress, loop: false, priority: GetDefaultPriority(channel), cancellationToken: token)
                : PlayCoreAsync(clipAddress, channel, null, loop: false, priority: GetDefaultPriority(channel), cancellationToken: token), cancellationToken);

        /// <summary>带播放参数的 2D 播放重载，可覆盖优先级。</summary>
        /// <param name="clipAddress">资源地址。</param>
        /// <param name="channel">目标通道；音乐通道会转交音乐路径。</param>
        /// <param name="options">播放参数，允许为 <c>null</c>（此时按通道取默认优先级）。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>启动成功后完成的播放句柄。</returns>
        public Task<IAudioPlayback> PlayAsync(string clipAddress, AudioChannel channel, AudioPlaybackOptions options, CancellationToken cancellationToken = default)
        {
            var priority = GetPriority(options, channel);
            return RunTrackedPlayAsync(token => channel == AudioChannel.Music
                ? PlayMusicCoreAsync(clipAddress, loop: false, priority, token)
                : PlayCoreAsync(clipAddress, channel, null, loop: false, priority, token), cancellationToken);
        }

        /// <summary>在指定世界坐标播放 3D 声音（<c>spatialBlend = 1</c>）。</summary>
        /// <param name="clipAddress">资源地址。</param>
        /// <param name="position">世界坐标。只改常驻根节点下声源的 transform，不会挂到场景物体上。</param>
        /// <param name="channel">目标通道，默认 <see cref="AudioChannel.Sfx"/>。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>启动成功后完成的播放句柄。</returns>
        /// <exception cref="ArgumentOutOfRangeException">通道为音乐时抛出：BGM 是全局 2D 声音，位置没有意义。</exception>
        /// <remarks>
        /// 声源不跟随任何物体（例如不挂在角色身上）：一旦播放开始，位置就固定了。
        /// 需要跟随的效果应由上层每帧改写声源位置，或改用别的音频方案。
        /// </remarks>
        public Task<IAudioPlayback> PlayAtAsync(string clipAddress, Vector3 position, AudioChannel channel = AudioChannel.Sfx, CancellationToken cancellationToken = default)
        {
            if (channel == AudioChannel.Music)
                throw new ArgumentOutOfRangeException(nameof(channel), "Use PlayMusicAsync or PlayAsync for music playback.");
            return RunTrackedPlayAsync(token => PlayCoreAsync(
                clipAddress, channel, position, loop: false, GetDefaultPriority(channel), token), cancellationToken);
        }

        /// <summary>带播放参数的 3D 播放重载。</summary>
        /// <param name="clipAddress">资源地址。</param>
        /// <param name="position">世界坐标。</param>
        /// <param name="channel">目标通道，不能是音乐。</param>
        /// <param name="options">播放参数，允许为 <c>null</c>。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>启动成功后完成的播放句柄。</returns>
        public Task<IAudioPlayback> PlayAtAsync(string clipAddress, Vector3 position, AudioChannel channel, AudioPlaybackOptions options, CancellationToken cancellationToken = default)
        {
            if (channel == AudioChannel.Music)
                throw new ArgumentOutOfRangeException(nameof(channel), "Use PlayMusicAsync or PlayAsync for music playback.");
            var priority = GetPriority(options, channel);
            return RunTrackedPlayAsync(token => PlayCoreAsync(
                clipAddress, channel, position, loop: false, priority, token), cancellationToken);
        }

        /// <summary>播放背景音乐。同一时刻只保留一首。</summary>
        /// <param name="clipAddress">音乐资源地址。</param>
        /// <param name="loop">是否循环，默认 <c>true</c>。</param>
        /// <param name="cancellationToken">取消令牌。取消只作废本次请求，不会影响仍在播放的旧音乐。</param>
        /// <returns>启动成功后完成的播放句柄。</returns>
        /// <remarks>
        /// 音乐走独立的请求对象：后一次调用会让前一次「仍在加载」的请求作废，
        /// 从而避免玩家快速切歌时多次加载同时完成、几首 BGM 抢同一个声源。
        /// 切换策略是「先起新、再停旧」，中间不会出现静音空档；代价是极短时间内两个声源同时存在。
        /// </remarks>
        public Task<IAudioPlayback> PlayMusicAsync(string clipAddress, bool loop = true, CancellationToken cancellationToken = default)
            => RunTrackedPlayAsync(token => PlayMusicCoreAsync(
                clipAddress, loop, GetDefaultPriority(AudioChannel.Music), token), cancellationToken);

        /// <summary>带播放参数的音乐重载。</summary>
        /// <param name="clipAddress">音乐资源地址。</param>
        /// <param name="options">播放参数，允许为 <c>null</c>。</param>
        /// <param name="loop">是否循环。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>启动成功后完成的播放句柄。</returns>
        public Task<IAudioPlayback> PlayMusicAsync(string clipAddress, AudioPlaybackOptions options, bool loop = true, CancellationToken cancellationToken = default)
        {
            var priority = GetPriority(options, AudioChannel.Music);
            return RunTrackedPlayAsync(token => PlayMusicCoreAsync(clipAddress, loop, priority, token), cancellationToken);
        }

        /// <summary>预热一批音频资源：加载并持有根引用，后续播放直接取子租约，省掉一次异步加载。</summary>
        /// <param name="clipAddresses">资源地址集合，内部按 Ordinal 去重。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>全部（去重后的）地址都处理完成的任务。</returns>
        /// <exception cref="AudioOperationLimitException">挂起操作数超限时抛出。</exception>
        /// <remarks>
        /// 重复预热不会失败：已存在的条目由 <see cref="RetainPreloadedHandle"/> 识别后忽略，
        /// 因此可以放心在每次场景切换时把「本场景可能用到的音频」整批再预热一次。
        /// </remarks>
        public Task PreloadAsync(IEnumerable<string> clipAddresses, CancellationToken cancellationToken = default)
        {
            if (clipAddresses == null)
                throw new ArgumentNullException(nameof(clipAddresses));

            // 先去重再并发：同一地址重复预热既浪费信号量槽位，也会让「全部完成」的语义变得含糊。
            var addresses = clipAddresses.Distinct(StringComparer.Ordinal).ToArray();
            return RunTrackedOperationAsync(token => PreloadCoreAsync(addresses, token), cancellationToken);
        }

        /// <summary>设置通道逻辑音量，并立即应用到该通道全部正在播放的声源。</summary>
        /// <param name="channel">必须是单一通道，不能是 <see cref="AudioChannel.All"/> 或组合值。</param>
        /// <param name="volume">0~1；越界会被夹紧。</param>
        /// <exception cref="ArgumentOutOfRangeException">通道非法，或音量为 NaN/Infinity 时抛出。</exception>
        /// <remarks>
        /// 越界值夹紧而不是拒绝，是为了让音量滑条这类连续输入不必自己做边界处理；
        /// 但 NaN 必须拒绝——它写进 AudioSource 后会污染整个混音图且不报错，是最难排查的一类问题。
        /// 音量变化是瞬时的，没有做平滑插值：需要淡变应由上层按帧调用本方法推进。
        /// </remarks>
        public void SetVolume(AudioChannel channel, float volume)
        {
            ValidateSingleChannel(channel);
            EnsureMainThread();
            if (float.IsNaN(volume) || float.IsInfinity(volume))
                throw new ArgumentOutOfRangeException(nameof(volume));
            lock (_stateGate)
            {
                // 夹紧后写入状态表，再由 ApplySettingsCore 统一刷到活动声源，保证「状态」与「声源」不会分叉。
                _volumes[channel] = Mathf.Clamp01(volume);
                ApplySettingsCore();
            }
        }

        /// <summary>设置通道静音。静音只是让写出的瞬时音量为 0，不会覆盖原有音量值。</summary>
        /// <param name="channel">单一通道。</param>
        /// <param name="muted">是否静音。</param>
        /// <exception cref="ArgumentOutOfRangeException">通道非法时抛出。</exception>
        /// <remarks>
        /// 之所以把静音与音量分开存：如果静音直接把音量置 0，那么「静音 → 恢复」就丢失了用户原本设定的音量，
        /// 这类 bug 在设置界面里非常常见。
        /// </remarks>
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

        /// <summary>为通道指定混音组，使该通道的声音可以走独立的总线处理（EQ、压缩、混响等）。</summary>
        /// <param name="channel">单一通道。</param>
        /// <param name="mixerGroup">混音组；<c>null</c> 表示直接输出到 Master。</param>
        /// <exception cref="ArgumentException">传入的混音组已被销毁时抛出。</exception>
        /// <remarks>
        /// 混音组是「逻辑通道 → 工程总线」的桥：一个通道对应一个组即可，
        /// 不需要也不应该把通道枚举直接映射成总线数量。
        /// </remarks>
        public void SetMixerGroup(AudioChannel channel, AudioMixerGroup? mixerGroup)
        {
            ValidateSingleChannel(channel);
            EnsureMainThread();

            // Unity 对象被销毁后会变成「伪空引用」：与非 null 比较仍为 true，但访问成员会抛异常。
            // 这里用 mixerGroup != null && mixerGroup == null 的写法把它拦在入口处（该表达式只在伪空时成立）。
            if (mixerGroup != null && mixerGroup == null)
                throw new ArgumentException("The audio mixer group has been destroyed.", nameof(mixerGroup));
            lock (_stateGate)
            {
                _mixerGroups[channel] = mixerGroup;
                ApplySettingsCore();
            }
        }

        /// <summary>暂停或恢复一个或多个通道。</summary>
        /// <param name="channel">通道掩码，可以是组合值（如 <c>Music | Ambient</c>）。</param>
        /// <param name="paused"><c>true</c> 暂停，<c>false</c> 恢复。</param>
        /// <exception cref="ArgumentOutOfRangeException">通道值非法时抛出。</exception>
        /// <exception cref="AggregateException">多个播放的暂停/恢复失败时聚合抛出。</exception>
        /// <remarks>
        /// 暂停是通道级的持久状态：除了停掉当前正在响的，还会记进 <see cref="_channelPaused"/>，
        /// 让「加载期间按下暂停」的声音在起播时也保持暂停（否则会出现按下暂停后反而响一声）。
        /// 单个播放失败不会中断其余处理。
        /// </remarks>
        public void Pause(AudioChannel channel, bool paused)
        {
            ValidateChannel(channel);
            EnsureMainThread();
            var errors = new List<Exception>();
            lock (_stateGate)
            {
                // 先把掩码展开成单通道并写入状态，这一步必须在动声源之前完成：
                // 否则「暂停状态下新起播的声音」会先响一下再被暂停。
                foreach (AudioChannel selected in Enum.GetValues(typeof(AudioChannel)))
                {
                    if (selected == AudioChannel.All || (selected & channel) == 0)
                        continue;
                    // 先记录状态，确保尚未开始的播放也能保持暂停。
                    _channelPaused[selected] = paused;
                }

                // 再逐个作用到活动声源。用集合聚合异常而不是遇错即抛，避免一个坏声源让其余通道停在半状态。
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

        /// <summary>停止指定通道集合下的全部播放。</summary>
        /// <param name="channels">通道掩码，默认全部。</param>
        /// <exception cref="ArgumentOutOfRangeException">通道值非法时抛出。</exception>
        /// <exception cref="AggregateException">多个播放停止失败时聚合抛出。</exception>
        /// <remarks>
        /// 除了逐个 Stop，还会递增对应通道的停播代次：那些「已通过校验、正卡在资源加载」的请求
        /// 在真正启动前会再核对一次代次，发现被作废就以取消结束——否则会出现「按下停止后过一会儿又响一声」。
        /// 音乐还会额外取消当前音乐请求，让上一首在加载阶段就被放弃。
        /// </remarks>
        public void StopAll(AudioChannel channels = AudioChannel.All)
        {
            ValidateChannel(channels);
            EnsureMainThread();
            var errors = new List<Exception>();
            MusicRequest? musicRequestToCancel = null;
            lock (_stateGate)
            {
                // 代次自增是 StopAll 的「时间戳」：它让所有更早发起的播放请求在起播前失效。
                foreach (AudioChannel selected in Enum.GetValues(typeof(AudioChannel)))
                {
                    if (selected == AudioChannel.All || (selected & channels) == 0)
                        continue;
                    // 代次只在这里递增；播放启动前会再次核对。
                    _stopGenerations[selected]++;
                }

                // 音乐额外走请求取消：音乐请求可能正卡在加载中，不取消的话它会带着旧意图完成起播。
                if ((channels & AudioChannel.Music) != 0)
                {
                    musicRequestToCancel = _currentMusicRequest;
                    _currentMusicRequest = null;
                }

                // 倒序停止：最新启动的声音先停，符合「后进先出」的直觉，也让被抢占关系更清晰。
                // ToArray 是必需的——Stop 内部会从 _active 移除自身，边遍历边改集合会抛异常。
                foreach (var playback in _active.AsEnumerable().Reverse().ToArray())
                {
                    if ((playback.Channel & channels) != 0)
                        TryStop(playback, errors);
                }
            }

            // 取消回调可能重入本服务，必须放在状态锁之外执行。
            // 取消回调可能重入服务，必须放在状态锁外。
            musicRequestToCancel?.Cancel();
            ThrowErrors(errors, "One or more audio playbacks failed to stop.");
        }

        /// <summary>每帧回收已经结束（自然播完或被外部 Stop）的播放，归还声源与资源句柄。</summary>
        /// <param name="deltaTime">距上一帧的时间，本方法不使用，仅满足 <see cref="Tickable"/> 的签名。</param>
        /// <remarks>
        /// 这是「不 Stop 也不 Dispose」不会泄漏的原因：只要声音真的结束了，回收就一定会在某一帧发生。
        /// 反过来，暂停中的声音即使 <c>isPlaying</c> 为 false 也必须保留，因此判断里带了 <c>!IsPaused</c>。
        /// </remarks>
        public override void OnUpdate(float deltaTime)
        {
            EnsureMainThread();
            List<Exception>? errors = null;

            // 遍历与 Stop 都必须持锁：Stop 会修改 _active，而锁外可能有播放请求正在读它。
            lock (_stateGate)
            {
                // 倒序遍历，便于在遍历中安全移除元素。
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

        /// <summary>异步释放。多次调用返回同一个任务，内部清理只执行一次。</summary>
        /// <returns>释放完成的任务。</returns>
        public ValueTask DisposeAsync() => new(_disposeTask.Value);

        /// <summary>同步释放入口：触发异步清理但不等待，异常只记日志。</summary>
        /// <remarks>
        /// 之所以不阻塞等待：在 Unity 主线程上阻塞会直接死锁——清理流程本身需要主线程执行。
        /// 因此「Dispose 返回」不代表「已经释放完成」，需要确定性时序时请 await <see cref="DisposeAsync"/>。
        /// </remarks>
        public void Dispose() => _ = ObserveDisposeAsync(DisposeAsync().AsTask());

        /// <summary>音乐的完整播放流程：登记请求 → 取资源 → 主线程起播 → 停旧音乐 → 收尾。</summary>
        /// <param name="clipAddress">音乐资源地址。</param>
        /// <param name="loop">是否循环。</param>
        /// <param name="priority">抢占优先级。</param>
        /// <param name="cancellationToken">调用方令牌。</param>
        /// <returns>启动成功后的播放句柄。</returns>
        /// <remarks>
        /// 起播那一段刻意使用 <c>CancellationToken.None</c>：此时已经确定在主线程且持有状态锁，
        /// 再让 MainThread 的排队逻辑做一次取消判断没有意义，反而可能在锁内执行取消回调。
        /// 真正的取消判断被放进 <c>validateStart</c>，在锁内以「查令牌 → 查请求身份 → 查代次」三步完成。
        /// </remarks>
        private async Task<IAudioPlayback> PlayMusicCoreAsync(string clipAddress, bool loop, int priority, CancellationToken cancellationToken)
        {
            // 先把自己登记为「当前音乐请求」，旧请求会在锁外被取消。
            var request = BeginMusicRequest(cancellationToken);
            try
            {
                // 快速失败：令牌已取消或服务已释放时不必去加载资源。
                request.Token.ThrowIfCancellationRequested();
                ThrowIfDisposed();

                // 记录基准代次，用于识别「加载期间发生的 StopAll」。
                var stopGeneration = GetPlaybackGeneration(AudioChannel.Music);

                // 资源获取是异步的，可能耗时；期间若被新请求或 StopAll 作废，起播前会再次校验。
                var handle = await AcquireAudioHandleAsync(clipAddress, request.Token);
                try
                {
                    var errors = new List<Exception>();

                    // 起播必须回到主线程：AudioSource 的操作不允许跨线程。
                    var playback = await RunOnMainThreadAsync<AudioPlayback>(() =>
                    {
                        lock (_stateGate)
                        {
                            request.Token.ThrowIfCancellationRequested();
                            ThrowIfDisposed();
                            EnsureCurrentMusicRequestCore(request);
                            EnsurePlaybackGenerationCore(AudioChannel.Music, stopGeneration, request.Token);

                            // 找出当前所有音乐（正常只有一首）。新音乐启动成功后再停它们，避免切换瞬间的静音空档。
                            var previousMusic = _active
                                .Where(current => (current.Channel & AudioChannel.Music) != 0)
                                .ToArray();

                            // 旧音乐不参与预算计算：它马上就会被停掉，算进来会把新音乐自己挤掉。
                            var playback = StartPlaybackCore(
                                handle, AudioChannel.Music, null, loop, priority, errors,
                                ignoredVoice: previousMusic.FirstOrDefault(),
                                // 起播前的最终校验：确保自己仍是最新音乐请求、且期间没有 StopAll。
                                validateStart: () =>
                                {
                                    EnsureCurrentMusicRequestCore(request);
                                    EnsurePlaybackGenerationCore(AudioChannel.Music, stopGeneration, request.Token);
                                });

                            // 到这里新音乐已经 Play 成功，停旧音乐是安全的；单首失败只记日志，不推翻已完成的切换。
                            foreach (var current in previousMusic)
                                TryStop(current, errors);
                            return playback;
                        }
                    }, CancellationToken.None);

                    // 旧音乐清理失败不应让新音乐半途而废，按日志上报即可。
                    LogErrors(errors, "The previous music failed to stop cleanly.");
                    return playback;
                }

                // 起播失败必须把拿到的句柄还回去，否则引用计数永久 +1，这份资源再也释放不掉。
                catch
                {
                    await ReleaseHandleAsync(handle);
                    throw;
                }
            }

            // 无论成败都要注销当前请求：成功时它已经「完成任务」，失败时更要让位给下一次请求。
            finally
            {
                EndMusicRequest(request);
            }
        }

        /// <summary>非音乐通道的播放流程：校验 → 取资源 → 主线程起播。</summary>
        /// <param name="clipAddress">资源地址。</param>
        /// <param name="channel">目标通道，必须是单一通道。</param>
        /// <param name="position">世界坐标；<c>null</c> 表示 2D。</param>
        /// <param name="loop">是否循环。</param>
        /// <param name="priority">抢占优先级。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>启动成功后的播放句柄。</returns>
        private async Task<IAudioPlayback> PlayCoreAsync(
            string clipAddress, AudioChannel channel, Vector3? position, bool loop, int priority, CancellationToken cancellationToken)
        {
            // 尽早失败：服务已释放或通道非法时，没必要白跑一次资源加载。
            ThrowIfDisposed();
            ValidateSingleChannel(channel);

            // 记录请求发起时的代次，起播前再比对，用来识别期间发生的 StopAll。
            var stopGeneration = GetPlaybackGeneration(channel);

            // 先拿句柄：命中预热表时同步返回子租约，未命中才真正发起加载。
            var handle = await AcquireAudioHandleAsync(clipAddress, cancellationToken);
            try
            {
                var errors = new List<Exception>();

                // 与音乐一致：切主线程、持锁、在 validateStart 内做最终校验。
                var playback = await RunOnMainThreadAsync<AudioPlayback>(() =>
                {
                    lock (_stateGate)
                    {
                        // 锁内再查一次释放状态：加载期间服务可能已经进入释放流程。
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

                // 被抢占的旧声音停止失败属于非致命问题：新声音已经响了，不应因此让调用方以为播放失败。
                LogErrors(errors, "A lower-priority voice failed to stop cleanly.");
                return playback;
            }

            // 起播阶段抛异常时必须归还句柄，否则资源引用计数会永久失衡。
            catch
            {
                await ReleaseHandleAsync(handle);
                throw;
            }
        }

        /// <summary>并发预热的入口：每个地址各自抢信号量，整体等待全部完成。</summary>
        /// <param name="addresses">已去重的地址数组。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>全部地址处理完成的任务。</returns>
        private async Task PreloadCoreAsync(string[] addresses, CancellationToken cancellationToken)
        {
            // WhenAll 让任一失败立刻浮出（异常会带着原始堆栈），其余仍在进行的加载由取消令牌负责收敛。
            await Task.WhenAll(addresses.Select(address => PreloadClipAsync(address, cancellationToken)));
        }

        /// <summary>预热单个地址：占用一个加载槽位，加载成功后尝试登记为预热根句柄。</summary>
        /// <param name="address">资源地址。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <remarks>
        /// 槽位只在这一步占用，命中预热表的播放路径完全不会经过这里，
        /// 因此「已预热的资源可以被瞬间大量播放」不会挤占加载并发。
        /// </remarks>
        private async Task PreloadClipAsync(string address, CancellationToken cancellationToken)
        {
            // 限流：预热经常是「一次性灌一批」，不限并发会把加载带宽占满，拖慢同时进行的场景加载。
            await _preloadSlots.WaitAsync(cancellationToken);
            try
            {
                var handle = await _resources.LoadAssetAsync<AudioClip>(address, cancellationToken);

                // 只有第一个成功入表的句柄被保留；返回 false 说明已有人抢先预热，本次结果属于多余的一份。
                if (!RetainPreloadedHandle(address, handle))
                    await ReleaseHandleAsync(handle);
            }
            finally
            {
                _preloadSlots.Release();
            }
        }

        /// <summary>获取可用的资源句柄：命中预热表返回子租约，否则直接向资源服务发起加载。</summary>
        /// <param name="clipAddress">资源地址。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>已就绪的资源句柄，所有权归调用方。</returns>
        private Task<IAssetHandle<AudioClip>> AcquireAudioHandleAsync(
            string clipAddress, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // 持锁查预热表：登记与查询都在锁内改同一个字典，锁外读可能看到半更新的状态。
            lock (_stateGate)
            {
                ThrowIfDisposed();

                // 子租约增加引用计数，最后一个子租约释放时才释放根句柄。
                // 子租约增加引用计数，最后一个子租约释放时才释放根句柄。
                if (_preloaded.TryGetValue(clipAddress, out var preloaded))
                    return Task.FromResult(preloaded.Acquire());
            }

            // 未预热则走普通加载路径，句柄所有权直接交给调用方，无需经过引用计数。
            return _resources.LoadAssetAsync<AudioClip>(clipAddress, cancellationToken);
        }

        /// <summary>把加载结果登记为预热根句柄。</summary>
        /// <param name="address">资源地址。</param>
        /// <param name="handle">已加载的句柄。</param>
        /// <returns><c>true</c> 表示已接管所有权；<c>false</c> 表示调用方需要自行释放。</returns>
        private bool RetainPreloadedHandle(string address, IAssetHandle<AudioClip> handle)
        {
            lock (_stateGate)
            {
                // 已释放或已存在同地址条目：本次加载结果是「多余的那一份」，交回调用方释放。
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

        /// <summary>
        /// 在「已持有状态锁的主线程上下文」中启动一次播放：租声源、配参数、算预算、Play、登记。
        /// </summary>
        /// <param name="handle">已就绪的资源句柄，所有权转交给返回的播放对象。</param>
        /// <param name="channel">目标通道。</param>
        /// <param name="position">世界坐标；<c>null</c> 表示 2D。</param>
        /// <param name="loop">是否循环。</param>
        /// <param name="priority">抢占优先级。</param>
        /// <param name="errors">收集「旧声音停止失败」这类非致命错误。</param>
        /// <param name="ignoredVoice">不参与预算计算的声音（正在被替换的旧音乐）。</param>
        /// <param name="validateStart">起播前的最终校验回调，用于检查取消与服务状态。</param>
        /// <returns>已登记进活动列表的播放对象。</returns>
        /// <exception cref="AudioVoiceLimitException">预算不足且无可抢占声源时抛出。</exception>
        /// <remarks>
        /// 顺序是刻意安排的：租声源 → 配参数 → 校验预算 → Play → 停被抢占者。
        /// 任何一步失败都会在 catch 中把声源还回池里，保证异常不会泄漏声源；
        /// 而「新声音真响了才停旧的」避免了切换瞬间的静音空档。
        /// </remarks>
        private AudioPlayback StartPlaybackCore(
            IResourceHandle handle, AudioChannel channel, Vector3? position, bool loop, int priority,
            List<Exception> errors, AudioPlayback? ignoredVoice = null, Action? validateStart = null)
        {
            // 从池中租一个声源。池为空时会通过构造函数传入的工厂新建，因此这里永远能拿到（除非被外部销毁）。
            var source = _pools[channel].Rent();
            try
            {
                // 池里的 AudioSource 可能因场景卸载或外部误删变成伪空引用，显式拦下而不是等 NullReferenceException。
                if (source == null)
                    throw new InvalidOperationException("The pooled audio source is no longer valid.");

                // handle 必为 IAssetHandle<AudioClip>（由 AcquireAudioHandleAsync 保证）；拿不到片段说明资源类型配错。
                source.clip = (handle as IAssetHandle<AudioClip>)?.Asset ?? throw new InvalidOperationException("The audio resource handle does not contain an AudioClip.");
                source.loop = loop;

                // 有坐标即 3D 声源：spatialBlend 取 1，距离衰减完全交给 AudioSource 的 3D 曲线。
                source.spatialBlend = position.HasValue ? 1f : 0f;
                if (position.HasValue)
                    source.transform.position = position.Value;

                // 音量同时受通道音量与静音标记影响：静音不是改写音量，而是让写出的瞬时值为 0。
                source.volume = _muted[channel] ? 0f : _volumes[channel];
                source.outputAudioMixerGroup = _mixerGroups[channel];

                // 第一次校验放在算预算之前：若请求已作废，没必要去动别人的声源。
                validateStart?.Invoke();

                // 预算计算返回「候选者」而不是直接停止它：只有新声音真的响起来，才允许牺牲旧的。
                var voiceToSteal = SelectVoiceBudgetCandidateCore(channel, priority, ignoredVoice);

                // 第二次校验：预算计算要遍历活动列表，期间状态可能已经变化（例如同帧的 StopAll）。
                validateStart?.Invoke();
                // 新声音成功启动后才停止旧声音，准备失败时保留旧播放。
                source.Play();

                // 通道处于暂停态时，新声音也要以暂停启动：先 Play 再立刻 Pause 是唯一写法
                //（AudioSource 没有「预置暂停」状态），这样「暂停」才是通道级而非单个声源的语义。
                var paused = _channelPaused[channel];
                if (paused)
                    source.Pause();

                // 播放对象同时持有声源与资源句柄：归还声源与释放句柄必须在同一个 Stop 内成对发生。
                var playback = new AudioPlayback(this, source, handle, channel, loop, priority, paused);
                _active.Add(playback);
                _playbacksStarted++;

                // 抢占放在登记之后：被抢占者 Stop 时会把自己从 _active 移除，顺序反了会破坏遍历结果。
                if (voiceToSteal != null)
                {
                    TryStop(voiceToSteal, errors);
                    _voicesStolen++;
                }
                return playback;
            }

            // 失败路径：把已经租出的声源清干净再还回池，否则池里会残留「绑着片段」的脏声源。
            catch
            {
                // source 可能为 null（Rent 之后被外部销毁），这里要做空判断再操作。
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

                    // 归还失败只记录不抛出：原始异常更重要，不能被清理阶段的次生异常覆盖。
                    try
                    {
                        ReturnSourceCore(channel, source, errors);
                    }
                    catch (Exception exception)
                    {
                        errors.Add(exception);
                    }
                }

                // 原样重抛：调用方需要看到真正的失败原因（预算不足、片段缺失等）。
                throw;
            }
        }

        /// <summary>判断本次播放是否超预算；超了则挑一个可被抢占的低优先级声源，挑不到就抛异常。</summary>
        /// <param name="channel">本次播放的通道。</param>
        /// <param name="priority">本次播放的优先级。</param>
        /// <param name="ignoredVoice">不参与统计的声音（正在被替换的旧音乐）。</param>
        /// <returns>应被抢占的播放；<c>null</c> 表示预算充足，无需抢占。</returns>
        /// <exception cref="AudioVoiceLimitException">两级预算都满且没有更低优先级的目标时抛出。</exception>
        /// <remarks>
        /// 两级预算：先看通道是否到顶，再看全局是否到顶。
        /// 通道到顶时只在同通道内抢占（保持通道间的隔离性，避免音效互相踩踏）；
        /// 全局到顶时可以在任意非音乐通道间抢占——音乐永远保留一个名额，否则会出现「一个音效把 BGM 挤掉」。
        /// </remarks>
        private AudioPlayback? SelectVoiceBudgetCandidateCore(
            AudioChannel channel, int priority, AudioPlayback? ignoredVoice)
        {
            var channelLimit = _voiceLimits[channel];

            // 统计时排除 ignoredVoice：它即将被停止，算进来会把「未满」误判成「已满」。
            var channelVoices = _active.Count(playback =>
                playback.Channel == channel && !ReferenceEquals(playback, ignoredVoice));
            var activeVoices = _active.Count(playback => !ReferenceEquals(playback, ignoredVoice));
            var globalFull = activeVoices >= _options.MaxActiveVoices;
            if (!globalFull && channelVoices < channelLimit)
                return null;

            AudioPlayback? candidate;

            // 通道级超限：优先在同通道内找低优先级目标，避免跨通道抢占导致音量忽大忽小。
            if (channelVoices >= channelLimit)
            {
                candidate = _active
                    .Where(playback => playback.Channel == channel &&
                        !ReferenceEquals(playback, ignoredVoice) && playback.Priority < priority)
                    .OrderBy(playback => playback.Priority)
                    .FirstOrDefault();
            }

            // 全局超限：可在除音乐外的通道间抢占，音乐始终保留名额。
            else
            {
                candidate = _active
                    .Where(playback => playback.Channel != AudioChannel.Music &&
                        !ReferenceEquals(playback, ignoredVoice) && playback.Priority < priority)
                    .OrderBy(playback => playback.Priority)
                    .FirstOrDefault();
            }

            // 没有任何可抢占目标：这是「真的放不下」，记一次拒绝并抛出带上下文的异常。
            if (candidate == null)
            {
                // 计数在抛异常前自增，保证即使调用方吞掉异常，统计面板也能反映真实压力。
                _voiceLimitRejections++;
                var maximum = channelVoices >= channelLimit ? channelLimit : _options.MaxActiveVoices;
                var active = channelVoices >= channelLimit ? channelVoices : activeVoices;
                throw new AudioVoiceLimitException(channel, active, maximum);
            }

            return candidate;
        }

        /// <summary>登记一次新的音乐请求，并取消上一任。</summary>
        /// <param name="cancellationToken">调用方令牌，会与请求自身的令牌做链接。</param>
        /// <returns>新建的请求对象，调用方须在 finally 中交给 <see cref="EndMusicRequest"/>。</returns>
        /// <remarks>
        /// 取消放在锁外：<see cref="CancellationTokenSource.Cancel"/> 会同步执行所有已注册回调，
        /// 回调里若再调用本服务（例如业务在取消回调里顺手停音乐），就会在持锁状态下重入并死锁。
        /// </remarks>
        private MusicRequest BeginMusicRequest(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            MusicRequest request;
            MusicRequest? previous;

            // 两次检查取消：一次在锁外快速失败，一次在锁内防止「刚检查完就被取消」的窄窗口。
            lock (_stateGate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ThrowIfDisposed();

                // 链接调用方令牌：调用方取消或服务释放都能让这个请求结束。
                request = new MusicRequest(CancellationTokenSource.CreateLinkedTokenSource(cancellationToken));
                previous = _currentMusicRequest;
                _currentMusicRequest = request;
            }

            // 取消必须离开生命周期锁：Cancel 会同步跑用户回调。
            // 取消会同步执行用户回调，必须离开生命周期锁。
            previous?.Cancel();
            return request;
        }

        /// <summary>读取通道当前的停播代次，作为后续「是否被 StopAll 作废」的基准。</summary>
        /// <param name="channel">目标通道。</param>
        /// <returns>当前代次。</returns>
        private long GetPlaybackGeneration(AudioChannel channel)
        {
            lock (_stateGate)
            {
                ThrowIfDisposed();
                return _stopGenerations[channel];
            }
        }

        /// <summary>校验通道代次未变；变了说明期间发生过 <see cref="StopAll"/>，本次播放应当作废。</summary>
        /// <param name="channel">通道。</param>
        /// <param name="stopGeneration">发起请求时记录的代次。</param>
        /// <param name="cancellationToken">用于构造取消异常的令牌。</param>
        /// <exception cref="OperationCanceledException">代次已变化时抛出。</exception>
        /// <remarks>
        /// 用取消异常而不是自定义异常：对调用方来说「被 StopAll 打断」与「主动取消」是同一种结局，
        /// 都应当被静默处理，而不是各自写一个 catch。
        /// </remarks>
        private void EnsurePlaybackGenerationCore(
            AudioChannel channel, long stopGeneration, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_stopGenerations[channel] != stopGeneration)
                throw new OperationCanceledException(
                    $"Playback for channel '{channel}' was superseded by StopAll.",
                    cancellationToken);
        }

        /// <summary>请求收尾：若自己仍是当前请求则清空槽位，然后释放请求内部的 CTS。</summary>
        /// <param name="request">要收尾的请求。</param>
        private void EndMusicRequest(MusicRequest request)
        {
            lock (_stateGate)
            {
                // 只有「仍然是自己」才清空：否则会把后来者的请求误清掉，导致新请求失去身份。
                if (ReferenceEquals(_currentMusicRequest, request))
                    _currentMusicRequest = null;
            }
            request.Dispose();
        }

        /// <summary>校验自己仍是最新音乐请求；被取代时以取消结束，而不是继续播放。</summary>
        /// <param name="request">本次请求。</param>
        /// <exception cref="OperationCanceledException">已被更新的请求取代，或令牌已取消时抛出。</exception>
        private void EnsureCurrentMusicRequestCore(MusicRequest request)
        {
            ThrowIfDisposed();
            request.Token.ThrowIfCancellationRequested();

            // 用引用比较而不是序号：请求对象本身就是「这一代」的身份标识。
            if (!ReferenceEquals(_currentMusicRequest, request))
                throw new OperationCanceledException("A newer music request superseded this request.", request.Token);
        }

        /// <summary>播放请求的统一包装：释放检查、限流、建立操作级 CTS、登记挂起任务，并把结果桥接到 TCS。</summary>
        /// <param name="operation">真正的播放逻辑，接收合并后的取消令牌。</param>
        /// <param name="cancellationToken">调用方令牌。</param>
        /// <returns>代表这次播放的完成任务。</returns>
        /// <remarks>
        /// 这里用 TCS + 后台 fire-and-forget 而不是直接 <c>return operation(token)</c>：
        /// 只有自己创建的 Task 才能与 <see cref="_pendingPlays"/> 里的对象保持一致，
        /// 从而在真正结束（成功/失败/取消）时精确销账；直接返回会让限流计数永远偏高。
        /// </remarks>
        private Task<IAudioPlayback> RunTrackedPlayAsync(
            Func<CancellationToken, Task<IAudioPlayback>> operation, CancellationToken cancellationToken)
        {
            var completion = new TaskCompletionSource<IAudioPlayback>(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationTokenSource operationCts;

            // 检查与登记必须同一把锁：否则并发调用会同时通过限流判断，把上限突破。
            lock (_stateGate)
            {
                if (_disposed != 0)
                {
                    // 已释放：直接把异常塞进 TCS 返回，调用方拿到的仍是一个「已完成的任务」而不是抛异常。
                    completion.SetException(new ObjectDisposedException(nameof(AudioService)));
                    return completion.Task;
                }
                if (_pendingPlays.Count >= _options.MaxPendingOperations)
                {
                    completion.SetException(new AudioOperationLimitException(
                        _pendingPlays.Count, _options.MaxPendingOperations));
                    return completion.Task;
                }

                // 合并两个令牌：调用方的取消与服务释放都能打断挂起中的加载。
                operationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeCts.Token);
                _pendingPlays.Add(completion.Task);
            }

            // 无论以何种方式结束都要销账，并顺带检查生命周期资源是否已可以销毁。
            // RunContinuationsAsynchronously 保证这个续体不会在 SetResult 的调用线程上同步执行，避免持锁重入。
            _ = completion.Task.ContinueWith(_ =>
            {
                lock (_stateGate)
                {
                    _pendingPlays.Remove(completion.Task);
                    DisposeLifetimeIfIdleCore();
                }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

            // 不 await：异常已经写进 completion，这里只是把流程跑起来。
            _ = CompleteTrackedPlayAsync(operation, completion, operationCts);
            return completion.Task;
        }

        /// <summary><see cref="PreloadAsync"/> 使用的无返回值版本，限流与销账逻辑与播放完全一致。</summary>
        /// <param name="operation">真正的异步操作。</param>
        /// <param name="cancellationToken">调用方令牌。</param>
        /// <returns>代表这次操作完成的任务。</returns>
        /// <remarks>
        /// 没有把两个版本抽成泛型公共实现，是因为两者只在「是否携带结果」上不同，
        /// 强行抽象反而要引入一层包装类型，可读性更差。
        /// </remarks>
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

                // 与播放路径共用同一个计数：预热同样会占用加载带宽，理应一起受限。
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

        /// <summary>执行真正的播放逻辑，并把结果、异常或取消状态转交给 TCS。</summary>
        /// <param name="operation">播放逻辑。</param>
        /// <param name="completion">结果出口。</param>
        /// <param name="operationCts">本次操作专用的 CTS。</param>
        private static async Task CompleteTrackedPlayAsync(
            Func<CancellationToken, Task<IAudioPlayback>> operation,
            TaskCompletionSource<IAudioPlayback> completion,
            CancellationTokenSource operationCts)
        {
            try
            {
                // SetResult 而非 TrySetResult：到这里 TCS 一定还没完成，唯一的完成途径就是这一行。
                completion.SetResult(await operation(operationCts.Token));
            }

            // 取消要带上原始令牌：调用方据此区分「自己被取消」还是「服务被释放」。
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
                // CTS 必须在这里释放：每次请求都新建一个，不释放会随请求数线性泄漏句柄。
                operationCts.Dispose();
            }
        }

        /// <summary>无返回值版本的结果桥接，逻辑与播放版本对称。</summary>
        /// <param name="operation">异步操作。</param>
        /// <param name="completion">结果出口。</param>
        /// <param name="operationCts">本次操作专用的 CTS。</param>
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

        /// <summary>
        /// 真正的释放流程：先置位并取消，再把「停播放、释放预热、销毁根节点、清池」收敛到主线程执行。
        /// </summary>
        /// <returns>释放完成的任务。</returns>
        /// <remarks>
        /// 顺序是「置位 → 注销 Tick → 取消 → 主线程清理」：
        /// 置位让后续 API 立刻失败；注销 Tick 防止清理过程中还有 OnUpdate 进来动集合；
        /// 取消让所有挂起的加载尽快退出，主线程清理才不会与它们长时间抢锁。
        /// </remarks>
        private async Task DisposeCoreAsync()
        {
            var errors = new List<Exception>();

            // 先置位：此后所有公开 API 都会抛 ObjectDisposedException，不再受理新请求。
            lock (_stateGate)
                _disposed = 1;

            try
            {
                // 注销 Tick 单独 try：即使失败也要继续清理，否则会漏掉声源销毁，留下常驻 GameObject。
                _ticks.Unregister(this);
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }

            try
            {
                // 取消服务级令牌，唤醒所有挂在加载上的请求，让它们以取消结束而不是永远等下去。
                _lifetimeCts.Cancel();
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }

            // 用 Volatile 写：其他线程的 DisposeLifetimeIfIdleCore 要能看到这个状态。
            Volatile.Write(ref _lifetimeCancellationStarted, 1);

            // 先取消挂起请求，再在主线程停止播放并释放预热根引用。
            // 所有 Unity 对象操作集中到一次主线程回调里完成，减少线程切换次数，也保证顺序确定。
            await RunOnMainThreadAsync(() =>
            {
                lock (_stateGate)
                {
                    // 倒序停止：尾部通常是最后启动的声音，先停它们更贴合「新的先走」的直觉。
                    foreach (var playback in _active.AsEnumerable().Reverse().ToArray())
                        TryStop(playback, errors);

                    // 先摘出再释放：句柄 Dispose 可能触发外部回调，不能一边遍历字典一边执行外部代码。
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

                    // 根节点销毁会连带销毁其下所有 AudioSource（含池中空闲的），所以必须在清池之前处理。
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

                    // 池里剩下的都是空闲声源，Clear 会逐个销毁，避免常驻对象泄漏。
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

                    // 清理完成后检查一次：若此时已无挂起操作，就可以安全销毁 CTS 与信号量。
                    DisposeLifetimeIfIdleCore();
                }
            }, CancellationToken.None);
            ThrowErrors(errors, "One or more audio resources failed during disposal.");
        }

        /// <summary>在所有挂起操作退出后销毁 CTS 与信号量。用 Interlocked 保证只执行一次。</summary>
        /// <remarks>
        /// 提前销毁 <see cref="_lifetimeCts"/> 会让仍在等待的请求抛 ObjectDisposedException 而不是取消，
        /// 所以必须等 <see cref="_pendingPlays"/> 清空。本方法在「任务销账」与「清理结束」两处被调用，
        /// 谁最后到达谁负责销毁。
        /// </remarks>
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

        /// <summary>停止单个播放并吞掉异常，交由调用方统一上报。批量操作中不能让一个失败中断其余。</summary>
        /// <param name="playback">要停止的播放。</param>
        /// <param name="errors">错误收集表。</param>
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

        /// <summary>同上，但按需惰性创建错误列表，供每帧回收路径使用（多数帧没有错误，避免白白分配）。</summary>
        /// <param name="playback">要停止的播放。</param>
        /// <param name="errors">错误收集表，为 <c>null</c> 时才会创建。</param>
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

        /// <summary>池的工厂方法：在常驻根节点下新建一个配置好的 <c>AudioSource</c>。</summary>
        /// <param name="channel">该声源所属通道，决定默认的 2D/3D 与混音组。</param>
        /// <returns>尚未绑定片段、未播放的声源。</returns>
        private AudioSource CreateSource(AudioChannel channel)
        {
            // 所有声源都挂在同一个 DontDestroyOnLoad 根下：跨场景播放的声音才不会随场景卸载被销毁。
            var root = GetOrCreateRoot();
            var source = root.AddComponent<AudioSource>();
            source.playOnAwake = false;

            // 环境音与音效默认 3D；音乐/UI/语音默认 2D。起播时若给了坐标会再覆盖一次。
            source.spatialBlend = channel == AudioChannel.Ambient || channel == AudioChannel.Sfx ? 1f : 0f;
            source.outputAudioMixerGroup = _mixerGroups[channel];
            return source;
        }

        /// <summary>惰性创建播放器根节点。</summary>
        /// <returns>常驻根节点。</returns>
        /// <remarks>
        /// <c>HideFlags.HideAndDontSave</c> 让它不出现在 Hierarchy，也不会被「保存场景」写进磁盘；
        /// 配合 <c>DontDestroyOnLoad</c> 实现「跨场景存活但不可见」。
        /// </remarks>
        private GameObject GetOrCreateRoot()
        {
            if (_root != null)
                return _root;
            _root = new GameObject("[Frame.Audio]");
            _root.hideFlags = HideFlags.HideAndDontSave;

            // 只在运行时调用 DontDestroyOnLoad：编辑模式下该 API 会告警，且本就没有场景切换。
            if (Application.isPlaying)
                Object.DontDestroyOnLoad(_root);
            return _root;
        }

        /// <summary>把声源还给池；池已满时直接销毁，避免常驻声源无限增长。</summary>
        /// <param name="channel">声源所属通道的池。</param>
        /// <param name="source">要归还的声源，可为 <c>null</c>（已被销毁）。</param>
        /// <param name="errors">收集销毁失败的错误。</param>
        private void ReturnSourceCore(AudioChannel channel, AudioSource? source, List<Exception> errors)
        {
            if (source == null)
                return;

            // 上限用「保留数」而不是「通道并发上限」：峰值过后应把多余声源还给系统，而不是一直占着内存。
            if (_pools[channel].Count < _options.RetainedSourcesPerChannel)
            {
                _pools[channel].Return(source);
                return;
            }

            // 销毁失败通常说明声源已被外部销毁，记录后继续——调用方的停止流程不应因此失败。
            try
            {
                DestroyUnityObject(source);
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }
        }

        /// <summary>把通道的音量、静音与混音组重新写进所有活动声源。调用方必须持有状态锁。</summary>
        /// <remarks>
        /// 只在设置变化时调用，而不是每帧轮询：音频参数变化是低频事件，
        /// 每帧全量遍历 _active 在声源较多时会产生可观测的 GC 与 CPU 开销。
        /// </remarks>
        private void ApplySettingsCore()
        {
            foreach (var playback in _active)
            {
                // 声源可能已被外部销毁（伪空引用），跳过即可；真正的归还由 Tick 回收负责。
                if (playback.Source == null)
                    continue;
                playback.Source.volume = _muted[playback.Channel] ? 0f : _volumes[playback.Channel];
                playback.Source.outputAudioMixerGroup = _mixerGroups[playback.Channel];
            }
        }

        /// <summary>在主线程执行一段逻辑；已经在主线程时同步执行，省掉一次队列往返。</summary>
        /// <param name="action">要执行的逻辑。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>逻辑的返回值。</returns>
        private Task<T> RunOnMainThreadAsync<T>(Func<T> action, CancellationToken cancellationToken)
        {
            // 快路径：已在主线程就同步跑完，避免「本来就在主线程却要等下一帧」的延迟与额外分配。
            if (MainThread.IsMainThread)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Task.FromResult(action());
            }
            return MainThread.RunAsync(action, cancellationToken);
        }

        /// <summary>无返回值的重载，转调泛型版本。</summary>
        /// <param name="action">要执行的逻辑。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>操作完成的任务。</returns>
        private Task RunOnMainThreadAsync(Action action, CancellationToken cancellationToken)
            => RunOnMainThreadAsync<object?>(() =>
            {
                action();
                return null;
            }, cancellationToken);

        /// <summary>把句柄释放排到主线程执行：句柄内部可能卸载 Unity 对象，不能在工作线程做。</summary>
        /// <param name="handle">要释放的句柄。</param>
        /// <returns>释放完成的任务。</returns>
        private Task ReleaseHandleAsync(IResourceHandle handle)
            => RunOnMainThreadAsync(handle.Dispose, CancellationToken.None);

        /// <summary>深拷贝配置，防止调用方在服务运行期间修改共享的选项对象。</summary>
        /// <param name="options">来源选项。</param>
        /// <returns>独立副本。</returns>
        /// <exception cref="ArgumentException"><see cref="AudioServiceOptions.ChannelVoiceLimits"/> 为 <c>null</c> 时抛出。</exception>
        private static AudioServiceOptions CopyOptions(AudioServiceOptions options)
            => new()
            {
                MaxActiveVoices = options.MaxActiveVoices,
                MaxVoicesPerChannel = options.MaxVoicesPerChannel,
                RetainedSourcesPerChannel = options.RetainedSourcesPerChannel,
                MaxPendingOperations = options.MaxPendingOperations,
                MaxConcurrentPreloads = options.MaxConcurrentPreloads,
                // 逐字段复制而不是 MemberwiseClone：后者会与源对象共享 ChannelVoiceLimits 这个字典。
                ChannelVoiceLimits = options.ChannelVoiceLimits == null
                    ? throw new ArgumentException("ChannelVoiceLimits is required.", nameof(options))
                    : new Dictionary<AudioChannel, int>(options.ChannelVoiceLimits)
            };

        /// <summary>校验配置并生成「每通道上限」表。</summary>
        /// <param name="options">已深拷贝的选项。</param>
        /// <returns>通道 → 上限的映射（不含 <see cref="AudioChannel.All"/>）。</returns>
        /// <exception cref="ArgumentOutOfRangeException">任一数值非法时抛出。</exception>
        /// <remarks>
        /// 单个通道的上限会被裁剪到 <see cref="AudioServiceOptions.MaxVoicesPerChannel"/> 以内：
        /// 否则「通道上限大于全局默认值」这种配置会让预算计算得出自相矛盾的结论。
        /// </remarks>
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

                // 未显式配置的通道退回全局默认值；显式配置的也不能超过全局每通道上限。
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

        /// <summary>取生效优先级：显式值夹紧到 0~255，未指定则按通道取默认。</summary>
        /// <param name="options">播放参数，可为 <c>null</c>。</param>
        /// <param name="channel">目标通道。</param>
        /// <returns>0~255 的优先级。</returns>
        private static int GetPriority(AudioPlaybackOptions? options, AudioChannel channel)
            => options?.Priority is int priority
                ? Math.Max(0, Math.Min(255, priority))
                : GetDefaultPriority(channel);

        /// <summary>通道默认优先级。</summary>
        /// <param name="channel">目标通道。</param>
        /// <returns>优先级数值。</returns>
        /// <remarks>
        /// 这套顺序决定了「声源不够时谁先被牺牲」：环境音最先，音乐最后。
        /// 未列出的通道（含 <see cref="AudioChannel.All"/>，理论上不该走到这里）退回 128。
        /// </remarks>
        private static int GetDefaultPriority(AudioChannel channel) => channel switch
        {
            AudioChannel.Music => 255,
            AudioChannel.Voice => 220,
            AudioChannel.UI => 200,
            AudioChannel.Sfx => 128,
            AudioChannel.Ambient => 64,
            _ => 128
        };

        /// <summary>断言当前在主线程。所有直接操作 AudioSource 的公开方法都先过这一关。</summary>
        /// <exception cref="InvalidOperationException">不在主线程时抛出。</exception>
        private void EnsureMainThread()
        {
            // 抛异常而不是静默 Post：这类误用几乎都是调用方逻辑错误，悄悄换线程只会让问题更难复现。
            if (!MainThread.IsMainThread)
                throw new InvalidOperationException("Audio controls and playback handles must be used on the Unity main thread.");
        }

        /// <summary>校验通道掩码：不能为 0，也不能包含 <see cref="AudioChannel.All"/> 之外的未知位。</summary>
        /// <param name="channel">待校验的掩码。</param>
        /// <exception cref="ArgumentOutOfRangeException">取值非法时抛出。</exception>
        private static void ValidateChannel(AudioChannel channel)
        {
            // 未知位检查用按位取反：任何落在 All 掩码之外的位都说明调用方拼错了枚举值（例如手写了 1 << 9）。
            if (channel == 0 || (channel & AudioChannel.All) == 0 || (channel & ~AudioChannel.All) != 0)
                throw new ArgumentOutOfRangeException(nameof(channel));
        }

        /// <summary>校验「恰好一个」通道，用于音量/静音/混音组这类只能作用于单通道的接口。</summary>
        /// <param name="channel">待校验的通道。</param>
        /// <exception cref="ArgumentOutOfRangeException">不是单一通道时抛出。</exception>
        private static void ValidateSingleChannel(AudioChannel channel)
        {
            ValidateChannel(channel);

            // (channel & (channel - 1)) == 0 是「只有一个 1 位」的经典判断，能把组合值挡在门外。
            if (channel == AudioChannel.All || (channel & (channel - 1)) != 0)
                throw new ArgumentOutOfRangeException(nameof(channel), "Select exactly one audio channel.");
        }

        /// <summary>释放检查。用 Volatile 读，保证无锁路径也能及时看到其他线程写入的释放标记。</summary>
        /// <exception cref="ObjectDisposedException">服务已释放时抛出。</exception>
        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(AudioService));
        }

        /// <summary>把批量操作收集到的错误重新抛出：单个原样抛，多个包装成 <see cref="AggregateException"/>。</summary>
        /// <param name="errors">收集到的错误，可为 <c>null</c>。</param>
        /// <param name="message">聚合时的说明文字。</param>
        /// <remarks>
        /// 单个异常原样抛出（而不是也包一层）是为了让调用方的精确捕获（如 <c>catch (AudioVoiceLimitException)</c>）
        /// 仍然有效；只有确实发生多个独立故障时才需要聚合。
        /// </remarks>
        private static void ThrowErrors(List<Exception>? errors, string message)
        {
            if (errors == null || errors.Count == 0)
                return;
            if (errors.Count == 1)
                throw errors[0];
            throw new AggregateException(message, errors);
        }

        /// <summary>只记录不抛出：用于「失败不应中断主流程」的清理路径。</summary>
        /// <param name="errors">收集到的错误。</param>
        /// <param name="message">聚合时的说明文字。</param>
        private static void LogErrors(List<Exception> errors, string message)
        {
            if (errors.Count == 1)
                Debug.LogException(errors[0]);
            else if (errors.Count > 1)
                Debug.LogException(new AggregateException(message, errors));
        }

        /// <summary>按运行模式选择销毁方式：运行时用 <c>Destroy</c>（延迟到帧末），编辑模式用 <c>DestroyImmediate</c>。</summary>
        /// <param name="unityObject">要销毁的对象。</param>
        /// <remarks>
        /// 编辑模式下 <c>Destroy</c> 不会立即生效，会让「清池 → 重建」这类流程看到仍然存在的旧对象，
        /// 因此必须区分；否则编辑器里的测试会读到脏状态。
        /// </remarks>
        private static void DestroyUnityObject(Object unityObject)
        {
            if (Application.isPlaying)
                Object.Destroy(unityObject);
            else
                Object.DestroyImmediate(unityObject);
        }

        /// <summary>等待释放任务并吞掉异常：Dispose 是同步签名，不能把异常抛给调用方，只能记日志。</summary>
        /// <param name="task">要观察的任务。</param>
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

        /// <summary>
        /// 预热条目：持有一个「根」资源句柄，并通过引用计数向下分发子租约。
        /// </summary>
        /// <remarks>
        /// 根引用计数的初值是 1（服务自己持有）。每次播放 <see cref="Acquire"/> 加一，
        /// 播放结束时对应的 <see cref="PreloadedAudioHandle.Dispose"/> 减一，归零才真正释放根句柄。
        /// 这样「预热缓存」与「正在播放」共享同一份底层资源：
        /// 既不会因为一次播放结束就卸载资源，也不会因为预热表被清空而让正在响的声音被截断。
        /// </remarks>
        private sealed class PreloadedAudio
        {
            /// <summary>保护引用计数与释放标记的锁。与服务状态锁独立：句柄释放可能发生在任意线程。</summary>
            private readonly object _gate = new();

            /// <summary>底层根句柄，只有引用归零时才会被 Dispose。</summary>
            private readonly IAssetHandle<AudioClip> _root;
            // 1 是服务持有的根引用；每次播放 Acquire 再增加。
            /// <summary>当前引用数。初值 1 代表服务自己持有的那一份。</summary>
            private int _references = 1;

            /// <summary>是否已归零并释放。释放后不再接受新的 Acquire。</summary>
            private bool _released;

            /// <summary>创建一个预热条目，接管根句柄的所有权。</summary>
            /// <param name="root">已加载的根句柄。</param>
            public PreloadedAudio(IAssetHandle<AudioClip> root) => _root = root;

            /// <summary>资源地址，透传根句柄的键。</summary>
            public string Key => _root.Key;

            /// <summary>已加载的音频片段。</summary>
            public AudioClip Asset => _root.Asset;

            /// <summary>申请一个子租约，同时把引用计数加一。</summary>
            /// <returns>新的子租约句柄，调用方负责 Dispose。</returns>
            /// <exception cref="ObjectDisposedException">条目已释放时抛出。</exception>
            public IAssetHandle<AudioClip> Acquire()
            {
                // 计数自增必须在锁内，避免与 ReleaseReference 的「减到 0」竞争而漏减。
                lock (_gate)
                {
                    if (_released)
                        throw new ObjectDisposedException(nameof(PreloadedAudio));
                    _references++;
                }

                // 返回一个新的句柄对象而不是 this：每个持有者各有一个「只减一次」的额度。
                return new PreloadedAudioHandle(this);
            }

            /// <summary>释放一个引用；计数归零时释放根句柄。</summary>
            public void ReleaseReference()
            {
                lock (_gate)
                {
                    // 先判断后自减：已释放或计数未归零都直接返回，只有减到 0 的那一次才真正释放。
                    if (_released || --_references != 0)
                        return;
                    _released = true;
                }
                // 后端释放可能触发回调，放在锁外。
                _root.Dispose();
            }
        }

        /// <summary>子租约句柄。可以重复 Dispose，但只会真正减一次引用计数。</summary>
        /// <remarks>
        /// 同一个句柄可能同时被播放对象与调用方持有（例如上层缓存了它），
        /// 因此必须自己保证幂等，不能依赖调用方的自觉。
        /// </remarks>
        private sealed class PreloadedAudioHandle : IAssetHandle<AudioClip>
        {
            /// <summary>所属的预热条目。</summary>
            private readonly PreloadedAudio _owner;

            /// <summary>是否已释放（0/1）。用 Interlocked 保证并发 Dispose 只生效一次。</summary>
            private int _released;

            /// <summary>创建子租约。</summary>
            /// <param name="owner">所属的预热条目。</param>
            public PreloadedAudioHandle(PreloadedAudio owner) => _owner = owner;

            /// <summary>资源地址，透传自所属条目。</summary>
            public string Key => _owner.Key;

            /// <summary>已加载的音频片段。</summary>
            public AudioClip Asset => _owner.Asset;

            /// <summary>是否已释放。</summary>
            public bool IsReleased => Volatile.Read(ref _released) != 0;

            /// <summary>释放本租约。重复调用无副作用。</summary>
            public void Dispose()
            {
                // Exchange 返回旧值：只有从 0 变成 1 的那一次才去减引用，保证幂等。
                if (Interlocked.Exchange(ref _released, 1) == 0)
                    _owner.ReleaseReference();
            }
        }

        /// <summary>
        /// 一次音乐请求的身份对象：持有链接后的 CTS，并处理「取消进行中又要释放」的竞态。
        /// </summary>
        /// <remarks>
        /// <see cref="CancellationTokenSource.Dispose"/> 与 <see cref="CancellationTokenSource.Cancel"/> 并发调用会抛异常，
        /// 因此这里用 <c>_canceling</c> / <c>_disposeRequested</c> 做两阶段握手：
        /// 取消过程中收到的释放请求先挂起，等 Cancel 返回后再销毁 CTS。
        /// </remarks>
        private sealed class MusicRequest
        {
            /// <summary>保护三个状态标记的锁。</summary>
            private readonly object _gate = new();

            /// <summary>请求专用取消源（已与调用方令牌链接）。</summary>
            private readonly CancellationTokenSource _cancellation;

            /// <summary>是否正在执行 Cancel。用于阻止并发 Dispose。</summary>
            private bool _canceling;

            /// <summary>取消期间收到的释放请求，等 Cancel 收尾时补做。</summary>
            private bool _disposeRequested;

            /// <summary>CTS 是否已销毁。</summary>
            private bool _disposed;

            /// <summary>包装一个已链接的取消源。</summary>
            /// <param name="cancellation">已与调用方令牌链接的取消源，所有权转交本对象。</param>
            public MusicRequest(CancellationTokenSource cancellation)
            {
                _cancellation = cancellation;
                Token = cancellation.Token;
            }

            /// <summary>本请求的令牌，用于起播前的身份与取消校验。</summary>
            public CancellationToken Token { get; }

            /// <summary>取消本请求。可能在任意线程被上一任请求的登记流程调用。</summary>
            public void Cancel()
            {
                lock (_gate)
                {
                    // 已销毁或已在取消中：重复取消没有意义，直接返回。
                    if (_canceling || _disposed)
                        return;
                    _canceling = true;
                }

                try
                {
                    // Cancel 会同步执行所有回调；某个回调抛异常不能阻断收尾流程，所以包在 try 里。
                    _cancellation.Cancel();
                }
                catch (Exception exception)
                {
                    Debug.LogException(exception);
                }
                finally
                {
                    // 收尾：若取消期间有人请求释放，这里补做；否则把销毁留给调用方的 Dispose。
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

            /// <summary>释放 CTS。若此刻正在取消，则延后到 Cancel 收尾时执行。</summary>
            public void Dispose()
            {
                lock (_gate)
                {
                    // 已销毁直接返回，保证重复 Dispose 安全。
                    if (_disposed)
                        return;

                    // 正在取消：记下意图后立刻返回，由 Cancel 的 finally 负责真正的 Dispose。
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

        /// <summary>
        /// 一次播放的句柄：同时持有 <c>AudioSource</c> 与资源句柄，<see cref="Stop"/> 是唯一的归还点。
        /// </summary>
        /// <remarks>
        /// <para>
        /// 关于淡入淡出：本服务刻意不提供。淡出需要逐帧推进音量并等待结束，
        /// 会把「停止」变成异步操作，调用方就必须处理「停止中」这个中间态，
        /// 而 StopAll/释放路径也就无法保证「调用返回即资源已归还」。
        /// 现阶段的取舍是把控制权留给上层：需要淡变就用协程每帧调 <see cref="IAudioService.SetVolume"/>
        /// 推进插值，结束后再 Stop；服务本身保持「Stop 立即生效」的简单语义。
        /// </para>
        /// <para>
        /// 释放时机：声源在 <see cref="Stop"/> 中归还到池（池满则销毁），资源句柄在同一次调用中释放。
        /// 自然播完不会触发这里，而是由 <see cref="AudioService.OnUpdate"/> 调用 Stop 完成回收。
        /// </para>
        /// </remarks>
        private sealed class AudioPlayback : IAudioPlayback
        {
            /// <summary>所属服务，用于断言主线程、归还声源与修改计数。</summary>
            private readonly AudioService _owner;

            /// <summary>是否已停止（0/1）。用 Volatile 访问，避免与 IsPlaying 的读产生撕裂。</summary>
            private int _stopped;

            /// <summary>是否暂停（0/1）。与 AudioSource 的实际状态保持同步。</summary>
            private int _paused;

            /// <summary>创建播放句柄。只由 <see cref="AudioService.StartPlaybackCore"/> 调用。</summary>
            /// <param name="owner">所属服务。</param>
            /// <param name="source">已配置并已起播的声源。</param>
            /// <param name="resourceHandle">资源句柄，Stop 时释放。</param>
            /// <param name="channel">所属通道。</param>
            /// <param name="loop">是否循环。</param>
            /// <param name="priority">抢占优先级。</param>
            /// <param name="paused">是否以暂停状态启动。</param>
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

            /// <summary>底层声源。外部不应直接持有它做播放控制，否则会绕过归还逻辑。</summary>
            public AudioSource Source { get; }

            /// <summary>资源句柄。持有期间这份音频资源不会被卸载，这是「播放中的声音不会被热更或卸载打断」的保证。</summary>
            public IResourceHandle ResourceHandle { get; }

            /// <summary>所属通道，用于音量/静音的路由与批量停止。</summary>
            public AudioChannel Channel { get; }

            /// <summary>是否循环，仅作为元信息暴露，修改它不会影响正在播放的声源。</summary>
            public bool Loop { get; }

            /// <summary>抢占优先级，预算计算时用它比较。</summary>
            public int Priority { get; }

            /// <summary>是否暂停。</summary>
            public bool IsPaused => Volatile.Read(ref _paused) != 0;

            /// <summary>是否正在发声。以 Unity 的实际状态为准，因此能反映自然播完与被外部 Stop。</summary>
            /// <exception cref="InvalidOperationException">不在主线程读取时抛出。</exception>
            public bool IsPlaying
            {
                get
                {
                    // 每次读都断言主线程：AudioSource.isPlaying 只能在主线程访问。
                    _owner.EnsureMainThread();

                    // 同时检查自身标记与引擎状态：_stopped 为 1 时声源可能已被归还，不能再读 isPlaying。
                    // 以 Unity 实际播放状态为准，能发现外部 Stop 和自然结束。
                    return Volatile.Read(ref _stopped) == 0 && !IsPaused &&
                        Source != null && Source.isPlaying;
                }
            }

            /// <summary>暂停或恢复本次播放。</summary>
            /// <param name="paused"><c>true</c> 暂停，<c>false</c> 恢复。</param>
            /// <exception cref="InvalidOperationException">不在主线程调用时抛出。</exception>
            /// <remarks>
            /// 幂等：已经处于目标状态或已经停止时直接返回，不做无意义的引擎调用。
            /// </remarks>
            public void SetPaused(bool paused)
            {
                _owner.EnsureMainThread();

                // 已停止、状态相同、或声源已销毁：三种情况都不该再动引擎状态。
                if (Volatile.Read(ref _stopped) != 0 || IsPaused == paused || Source == null)
                    return;
                if (paused)
                {
                    // 先动引擎再改标记：若引擎调用抛异常，标记与实际状态不会脱节。
                    Source.Pause();
                    Volatile.Write(ref _paused, 1);
                }
                else
                {
                    Source.UnPause();
                    Volatile.Write(ref _paused, 0);
                }
            }

            /// <summary>立即停止播放，并归还声源与资源句柄。幂等。</summary>
            /// <exception cref="AggregateException">停止或归还过程中出现多个错误时聚合抛出。</exception>
            /// <remarks>
            /// 整个流程持服务锁：从 _active 移除、停止声源、归还声源、释放句柄、更新计数必须原子完成，
            /// 否则 Tick 回收可能看到一个「已移除但声源未归还」的中间状态，导致同一个声源被租出两次。
            /// </remarks>
            public void Stop()
            {
                _owner.EnsureMainThread();
                var errors = new List<Exception>();

                // 错误先收集再统一抛出：中途抛会让后面的归还步骤全部跳过，直接泄漏声源。
                lock (_owner._stateGate)
                {
                    // 双重停止保护：并发 Stop（例如 StopAll 与 Tick 回收同时命中）时只有一个能继续。
                    if (_stopped != 0)
                        return;
                    _stopped = 1;

                    // Remove 返回 false 说明已被别处处理过，直接退出，避免重复归还同一个声源。
                    if (!_owner._active.Remove(this))
                        return;

                    // 声源可能已被外部销毁；此时停止与解绑会抛异常，记录后继续做最重要的归还。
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

                    // 归还声源：池未满则入池复用，满了就销毁——占用标记在 Rent/Return 之间自动成立。
                    try
                    {
                        _owner.ReturnSourceCore(Channel, Source, errors);
                    }
                    catch (Exception exception)
                    {
                        errors.Add(exception);
                    }

                    // 资源句柄必须在 finally 里释放：即使归还声源失败，也不能让引用计数永久泄漏。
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

                        // 计数在句柄释放之后自增，保证「已停止」与「已释放资源」在统计上一致。
                        _owner._playbacksStopped++;
                    }
                }
                ThrowErrors(errors, "Failed to stop audio playback.");
            }

            /// <summary>Dispose 等价于 Stop；设置界面里常见的 using 写法可以直接用。</summary>
            public void Dispose() => Stop();

            /// <summary>本类的错误聚合：单个原样抛，多个包装。与服务的静态版本重复是有意的——它不依赖实例状态。</summary>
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
