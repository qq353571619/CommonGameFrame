#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Audio;

namespace Frame.Audio
{
    /// <summary>
    /// 音频通道。以位标志（Flags）表达，因此既支持单选，也能用「按位或」组合成批量操作的目标集合
    /// （例如 <c>Music | Sfx</c> 只对这两类生效）；<see cref="All"/> 是所有通道的掩码。
    /// </summary>
    /// <remarks>
    /// 通道在框架里承担三重职责：一是音量、静音、暂停的作用域（每个通道各有一份状态）；
    /// 二是声源池与并发上限的划分单位（每个通道单独池化、单独限流）；
    /// 三是混音路由的挂点（可为每个通道指定不同的 <c>AudioMixerGroup</c>）。
    /// 之所以不直接把通道等同于混音总线，是因为通道是逻辑概念（「谁在响」），
    /// 而 <c>AudioMixerGroup</c> 是混音工程概念，两者的数量与命名往往对不上。
    /// </remarks>
    [Flags]
    public enum AudioChannel
    {
        /// <summary>背景音乐。默认只允许 1 个并发声源，优先级最高；切换时旧音乐会等新音乐成功启动后才停止。</summary>
        Music = 1 << 0,
        /// <summary>场景与战斗音效。默认 3D 声源，数量最多，优先级居中偏下，是「声源不够时的主要牺牲者」。</summary>
        Sfx = 1 << 1,
        /// <summary>界面音效。2D 声源，不随距离衰减；并发上限低于 <see cref="Sfx"/>，避免连点按钮挤掉战斗反馈。</summary>
        UI = 1 << 2,
        /// <summary>语音与对白。优先级仅次于音乐，单独成通道便于整通道暂停（例如打开菜单时静音对白）。</summary>
        Voice = 1 << 3,
        /// <summary>环境音（风声、雨声、人群底噪）。3D 声源，优先级最低，最先被抢占。</summary>
        Ambient = 1 << 4,
        /// <summary>全部通道的按位或掩码。仅用于批量操作参数；传给单通道接口会被参数校验拒绝。</summary>
        All = Music | Sfx | UI | Voice | Ambient
    }

    /// <summary>
    /// <see cref="AudioService"/> 的构造期配置。服务在构造时会把它深拷贝一份，
    /// 之后修改这个对象不会影响已创建的服务实例。
    /// </summary>
    /// <remarks>
    /// 之所以「构造时深拷贝」而不是持有引用：这个对象通常是全局共享的静态实例
    /// （例如 <c>AudioModule.DefaultOptions</c>）。若服务直接持有，运行期任意一处改动
    /// 都会让所有实例的限流阈值悄悄漂移，且没有任何日志可查。
    /// </remarks>
    public sealed class AudioServiceOptions
    {
        /// <summary>全局并发声源上限（所有通道合计）。达到上限且找不到可抢占目标时，新播放会抛 <see cref="AudioVoiceLimitException"/>。</summary>
        public int MaxActiveVoices { get; set; } = 32;

        /// <summary>每通道并发上限的默认值。未在 <see cref="ChannelVoiceLimits"/> 中显式配置的通道使用它；即便配置了，也会被裁剪到不超过它。</summary>
        public int MaxVoicesPerChannel { get; set; } = 16;

        /// <summary>每个通道在池中保留的空闲 <c>AudioSource</c> 数量。超出部分在归还时直接销毁，用来在「峰值并发」与「常驻内存」之间留一个旋钮。</summary>
        public int RetainedSourcesPerChannel { get; set; } = 8;
        // 限制同时等待资源的播放/预热数量，超出立即失败。
        /// <summary>同时处于「加载中/排队中」的播放与预热操作上限。超过后立即失败而不是排队，避免一次误触发的批量播放把加载队列撑爆。</summary>
        public int MaxPendingOperations { get; set; } = 64;
        // 限制真实音频资源加载并发，命中预热缓存时不占槽。
        /// <summary>真实发起资源加载（未命中预热表）的并发数上限。命中预热时直接返回子租约，不占这个槽位。</summary>
        public int MaxConcurrentPreloads { get; set; } = 8;

        /// <summary>各通道的并发声源上限。必须是「单通道 → 正整数」的映射，不应包含 <see cref="AudioChannel.All"/>。</summary>
        public IReadOnlyDictionary<AudioChannel, int> ChannelVoiceLimits { get; set; } = new Dictionary<AudioChannel, int>
        {
            [AudioChannel.Music] = 1,
            [AudioChannel.Sfx] = 16,
            [AudioChannel.UI] = 8,
            [AudioChannel.Voice] = 4,
            [AudioChannel.Ambient] = 8
        };
    }

    /// <summary>
    /// 单次播放的可选参数。遵循「为 <c>null</c> 即取默认值」的约定，便于后续加参数时不破坏现有调用。
    /// </summary>
    public sealed class AudioPlaybackOptions
    {
        /// <summary>
        /// 本声音的抢占优先级，取值 0~255（越界会被夹紧）。新声音只有在优先级「严格大于」某个正在播放的声音时才能抢占它。
        /// 为 <c>null</c> 时按通道取默认值（音乐 255、语音 220、UI 200、音效 128、环境 64）。
        /// </summary>
        public int? Priority { get; set; }
    }

    /// <summary>
    /// 音频服务的运行期诊断快照。由 <see cref="IAudioService.Stats"/> 在持锁状态下一次性填充，
    /// 因此拿到的是某一瞬间的一致视图，可以安全地跨线程读取。
    /// </summary>
    /// <remarks>
    /// 刻意只暴露数字而不暴露内部集合：调试面板与自动化测试只需要计数，
    /// 一旦暴露集合，调用方就有机会在锁外遍历内部状态。
    /// </remarks>
    public sealed class AudioServiceStats
    {
        /// <summary>当前正在播放（含暂停）的声源数。</summary>
        public int ActiveVoices { get; internal set; }

        /// <summary>各通道声源池中空闲 <c>AudioSource</c> 的总数。</summary>
        public int PooledSources { get; internal set; }

        /// <summary>尚未完成的播放与预热操作数。长期不归零说明有请求卡在资源加载上。</summary>
        public int PendingOperations { get; internal set; }

        /// <summary>预热表中持有的音频条目数（按地址去重）。</summary>
        public int PreloadedClips { get; internal set; }

        /// <summary>累计成功启动的播放次数。</summary>
        public long PlaybacksStarted { get; internal set; }

        /// <summary>累计停止的播放次数（含自然播完后的回收）。正常情况下应与 <see cref="PlaybacksStarted"/> 接近。</summary>
        public long PlaybacksStopped { get; internal set; }

        /// <summary>因声源预算不足而被拒绝的播放次数。持续升高意味着限流阈值偏紧，或音量设计过于铺张。</summary>
        public long VoiceLimitRejections { get; internal set; }

        /// <summary>因预算不足而抢占掉低优先级声源的次数。</summary>
        public long VoicesStolen { get; internal set; }

        /// <summary>累计成功加入预热表的资源数。重复预热同一地址不会重复计数。</summary>
        public long ClipsPreloaded { get; internal set; }
    }

    /// <summary>
    /// 声源预算不足时抛出：既可能是通道上限到顶，也可能是全局上限到顶，异常里带了当时的上下文。
    /// </summary>
    /// <remarks>
    /// 用异常而不是返回 <c>null</c>：播放失败是「调用方的意图没能实现」，
    /// 静默返回空句柄会让业务代码写出 <c>playback.Stop()</c> 这样的空引用。
    /// 如果业务确实想「尽力播放」，应当自行捕获这个异常并降级（例如换成更短的音效）。
    /// </remarks>
    public sealed class AudioVoiceLimitException : InvalidOperationException
    {
        /// <summary>创建异常实例。</summary>
        /// <param name="channel">发生预算不足的通道。</param>
        /// <param name="activeVoices">当时的活动声源数（通道级或全局级，取决于哪一级先满）。</param>
        /// <param name="maximumVoices">对应的上限值。</param>
        public AudioVoiceLimitException(AudioChannel channel, int activeVoices, int maximumVoices)
            : base($"Audio voice limit reached for channel '{channel}': {activeVoices}/{maximumVoices} active voices.")
        {
            Channel = channel;
            ActiveVoices = activeVoices;
            MaximumVoices = maximumVoices;
        }

        /// <summary>发生预算不足的通道。</summary>
        public AudioChannel Channel { get; }

        /// <summary>当时的活动声源数。</summary>
        public int ActiveVoices { get; }

        /// <summary>触发的上限值。与 <see cref="ActiveVoices"/> 比较即可判断超出多少。</summary>
        public int MaximumVoices { get; }
    }

    /// <summary>
    /// 挂起操作数超过 <see cref="AudioServiceOptions.MaxPendingOperations"/> 时抛出。
    /// </summary>
    /// <remarks>
    /// 这不是「暂时忙」，而是明确的拒绝：说明上游在短时间内发起了远超预期的播放/预热请求，
    /// 通常是循环里忘了 await，或者把每一帧都当成一次播放时机。
    /// </remarks>
    public sealed class AudioOperationLimitException : InvalidOperationException
    {
        /// <summary>创建异常实例。</summary>
        /// <param name="pendingOperations">当时的挂起操作数。</param>
        /// <param name="maximumOperations">配置的上限。</param>
        public AudioOperationLimitException(int pendingOperations, int maximumOperations)
            : base($"Audio pending operation limit reached: {pendingOperations}/{maximumOperations}.")
        {
            PendingOperations = pendingOperations;
            MaximumOperations = maximumOperations;
        }

        /// <summary>当时的挂起操作数。</summary>
        public int PendingOperations { get; }

        /// <summary>配置的上限。</summary>
        public int MaximumOperations { get; }
    }

    /// <summary>
    /// 单次播放的句柄。由播放接口返回，用于查询状态与主动停止。
    /// </summary>
    /// <remarks>
    /// 句柄可以在声音自然播完后继续持有：此时 <see cref="IsPlaying"/> 为 <c>false</c>，
    /// 但声源与资源句柄要等服务在下一次帧驱动里回收，或由调用方显式 <see cref="Stop"/> 才归还。
    /// 也就是说「不 Stop 也不 Dispose」只是延迟回收，并不是泄漏。
    /// 所有成员都必须在主线程调用，实现内部会做断言。
    /// </remarks>
    public interface IAudioPlayback : IDisposable
    {
        /// <summary>是否正在发声。以 <c>AudioSource.isPlaying</c> 为准，因此能反映自然播完与被外部 Stop 两种情况。</summary>
        bool IsPlaying { get; }

        /// <summary>是否处于暂停。暂停期间 <see cref="IsPlaying"/> 为 <c>false</c>，但声源仍被占用、不会被别人抢走。</summary>
        bool IsPaused { get; }

        /// <summary>立即停止，并归还声源与资源句柄。幂等：重复调用无副作用。</summary>
        void Stop();
    }

    /// <summary>
    /// 音频服务的对外契约。业务层只依赖这个接口，实现可以整体替换（例如测试用静音实现）。
    /// </summary>
    /// <remarks>
    /// 同步成员（音量、静音、暂停、停止）必须在 Unity 主线程调用；
    /// 异步成员可以从任意线程发起，返回的任务在主线程上完成。
    /// 播放接口的返回值代表「启动成功」，之后的状态变化请通过句柄查询。
    /// </remarks>
    public interface IAudioService
    {
        /// <summary>当前活动声源数（含暂停）。</summary>
        int ActiveVoices { get; }

        /// <summary>诊断快照。用于调试面板与自动化测试，不要在高频路径里每帧读取。</summary>
        AudioServiceStats Stats { get; }

        /// <summary>播放一个 2D 声音。</summary>
        /// <param name="clipAddress">资源地址。</param>
        /// <param name="channel">目标通道。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>启动成功后完成的播放句柄。</returns>
        Task<IAudioPlayback> PlayAsync(string clipAddress, AudioChannel channel = AudioChannel.Sfx, CancellationToken cancellationToken = default);

        /// <summary>播放一个 2D 声音，并覆盖优先级等参数。</summary>
        /// <param name="clipAddress">资源地址。</param>
        /// <param name="channel">目标通道。</param>
        /// <param name="options">播放参数。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>启动成功后完成的播放句柄。</returns>
        Task<IAudioPlayback> PlayAsync(string clipAddress, AudioChannel channel, AudioPlaybackOptions options, CancellationToken cancellationToken = default);

        /// <summary>在指定世界坐标播放 3D 声音。</summary>
        /// <param name="clipAddress">资源地址。</param>
        /// <param name="position">世界坐标。</param>
        /// <param name="channel">目标通道，不能是音乐。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>启动成功后完成的播放句柄。</returns>
        Task<IAudioPlayback> PlayAtAsync(string clipAddress, Vector3 position, AudioChannel channel = AudioChannel.Sfx, CancellationToken cancellationToken = default);

        /// <summary>在指定世界坐标播放 3D 声音，并覆盖优先级等参数。</summary>
        /// <param name="clipAddress">资源地址。</param>
        /// <param name="position">世界坐标。</param>
        /// <param name="channel">目标通道，不能是音乐。</param>
        /// <param name="options">播放参数。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>启动成功后完成的播放句柄。</returns>
        Task<IAudioPlayback> PlayAtAsync(string clipAddress, Vector3 position, AudioChannel channel, AudioPlaybackOptions options, CancellationToken cancellationToken = default);

        /// <summary>播放背景音乐。同一时刻只保留一首。</summary>
        /// <param name="clipAddress">资源地址。</param>
        /// <param name="loop">是否循环。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>启动成功后完成的播放句柄。</returns>
        Task<IAudioPlayback> PlayMusicAsync(string clipAddress, bool loop = true, CancellationToken cancellationToken = default);

        /// <summary>播放背景音乐，并覆盖优先级等参数。</summary>
        /// <param name="clipAddress">资源地址。</param>
        /// <param name="options">播放参数。</param>
        /// <param name="loop">是否循环。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>启动成功后完成的播放句柄。</returns>
        Task<IAudioPlayback> PlayMusicAsync(string clipAddress, AudioPlaybackOptions options, bool loop = true, CancellationToken cancellationToken = default);

        /// <summary>预热一批音频资源，供后续播放直接命中。</summary>
        /// <param name="clipAddresses">资源地址集合，内部会去重。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>全部地址处理完成的任务。</returns>
        Task PreloadAsync(IEnumerable<string> clipAddresses, CancellationToken cancellationToken = default);

        /// <summary>设置通道音量并立即生效。</summary>
        /// <param name="channel">单一通道。</param>
        /// <param name="volume">0~1 的音量，越界会被夹紧。</param>
        void SetVolume(AudioChannel channel, float volume);

        /// <summary>设置通道静音。静音不会覆盖原来的音量值，恢复后自动回到原音量。</summary>
        /// <param name="channel">单一通道。</param>
        /// <param name="muted">是否静音。</param>
        void SetMuted(AudioChannel channel, bool muted);

        /// <summary>为通道指定混音组，实现总线级的 EQ/压缩/混响处理。</summary>
        /// <param name="channel">单一通道。</param>
        /// <param name="mixerGroup">混音组；传 <c>null</c> 表示直接输出到 Master。</param>
        void SetMixerGroup(AudioChannel channel, AudioMixerGroup? mixerGroup);

        /// <summary>暂停或恢复一个或多个通道。状态是持久的，之后新开始的播放也会继承。</summary>
        /// <param name="channel">通道掩码，可以是组合值。</param>
        /// <param name="paused"><c>true</c> 暂停，<c>false</c> 恢复。</param>
        void Pause(AudioChannel channel, bool paused);

        /// <summary>停止指定通道集合下的全部播放，并作废仍在加载中的同通道请求。</summary>
        /// <param name="channels">通道掩码，默认全部。</param>
        void StopAll(AudioChannel channels = AudioChannel.All);
    }
}
