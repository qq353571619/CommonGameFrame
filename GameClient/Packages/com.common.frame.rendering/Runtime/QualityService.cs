#nullable enable

using System;
using Frame.Core;
using UnityEngine;

namespace Frame.Rendering
{
    /// <summary>
    /// 画质服务。对外提供质量等级、分辨率、帧率三个可调维度，以及跨平台预设的应用入口。
    /// </summary>
    /// <remarks>
    /// 所有修改都是「立即生效」语义，但底层 Unity API 的生效时机并不一致：
    /// 质量等级当帧即切换管线资产；分辨率与目标帧率要到帧末/下一帧才真正落实。
    /// 因此调用方不要在同一帧内「设置后立刻断言」，否则会读到旧值。
    /// </remarks>
    public interface IQualityService
    {
        /// <summary>当前质量等级下标。</summary>
        int CurrentQualityLevel { get; }

        /// <summary>切换到指定质量等级。</summary>
        /// <param name="level">质量等级下标，必须落在有效范围内。</param>
        void SetQualityLevel(int level);

        /// <summary>切换分辨率与全屏模式。</summary>
        /// <param name="width">宽度（像素），必须大于 0。</param>
        /// <param name="height">高度（像素），必须大于 0。</param>
        /// <param name="fullscreen">true 使用全屏窗口模式，false 使用窗口模式。</param>
        void SetResolution(int width, int height, bool fullscreen);

        /// <summary>设置目标帧率，并自动处理垂直同步的取舍。</summary>
        /// <param name="frameRate">目标帧率；-1 表示不限制。</param>
        void SetTargetFrameRate(int frameRate);

        /// <summary>应用跨平台画质预设。</summary>
        /// <param name="preset">逻辑预设。</param>
        void ApplyPreset(RenderPreset preset);
    }

    /// <summary>
    /// 跨平台逻辑画质档位。与具体工程的质量等级名称解耦，由解析器负责映射。
    /// </summary>
    public enum RenderPreset
    {
        /// <summary>桌面高画质：最高等级、垂直同步开启。</summary>
        DesktopHigh,

        /// <summary>桌面均衡：中高等级、锁 60 帧。</summary>
        DesktopBalanced,

        /// <summary>移动均衡：中等等级、锁 60 帧。</summary>
        MobileBalanced,

        /// <summary>移动性能：最低等级、锁 30 帧，优先控制发热与耗电。</summary>
        MobilePerformance
    }

    /// <summary>
    /// 预设应用的静态门面，内部走 <see cref="QualityPresets.ApplyCore"/> 的带回滚实现。
    /// </summary>
    public static class QualityPresets
    {
        /// <summary>把预设直接应用到全局 Unity 设置。</summary>
        /// <param name="preset">要应用的预设。</param>
        public static void Apply(RenderPreset preset)
        {
            EnsureMainThread();
            ApplyCore(UnityRenderSettings.Instance, preset, DefaultQualityPresetResolver.Instance);
        }

        /// <summary>
        /// 应用预设的核心实现：解析 → 校验 → 抓快照 → 逐字段写入 → 失败整体回滚。
        /// </summary>
        /// <param name="settings">目标设置容器，便于测试注入。</param>
        /// <param name="preset">要应用的预设。</param>
        /// <param name="resolver">预设解析器。</param>
        /// <exception cref="InvalidOperationException">解析出的等级或垂直同步次数非法。</exception>
        /// <exception cref="ArgumentOutOfRangeException">帧率非法。</exception>
        internal static void ApplyCore(IRenderSettings settings, RenderPreset preset, IQualityPresetResolver resolver)
        {
            var definition = resolver.Resolve(preset, settings.QualityLevelNames);

            // 先校验再写入：宁可一个字段都不改，也不要写了一半才发现越界。
            if (definition.QualityLevel < 0 || definition.QualityLevel >= settings.QualityLevelNames.Count)
                throw new InvalidOperationException("The quality preset selected an invalid quality level.");
            ValidateFrameRate(definition.TargetFrameRate);
            if (definition.VSyncCount is < 0 or > 2)
                throw new InvalidOperationException("The quality preset selected an invalid VSync count.");

            // 三项设置互相关联（垂直同步会压制帧率），失败时必须一起回滚，否则会留下半套状态。
            var snapshot = settings.Capture();
            try
            {
                ApplyDefinition(settings, definition);
            }
            catch (Exception applyException)
            {
                try
                {
                    settings.Restore(snapshot);
                }
                catch (Exception restoreException)
                {
                    // 应用失败且回滚也失败：两个异常都保留，方便定位是「写不进去」还是「退不回来」。
                    throw new AggregateException("The quality preset failed and its settings could not be restored.", applyException, restoreException);
                }
                throw;
            }
        }

        /// <summary>把解析结果逐字段写入设置。</summary>
        /// <param name="settings">目标设置容器。</param>
        /// <param name="definition">已校验的预设数值。</param>
        private static void ApplyDefinition(IRenderSettings settings, QualityPreset definition)
        {
            // 顺序很关键：先切质量等级（可能重置垂直同步），再显式写回垂直同步，最后才设帧率。
            settings.QualityLevel = definition.QualityLevel;
            settings.VSyncCount = definition.VSyncCount;
            settings.TargetFrameRate = definition.TargetFrameRate;
        }

        /// <summary>校验帧率：允许 -1（不限制），其余必须为正数。</summary>
        /// <param name="frameRate">待校验的帧率。</param>
        /// <exception cref="ArgumentOutOfRangeException">既不是 -1 也不是正数。</exception>
        private static void ValidateFrameRate(int frameRate)
        {
            if (frameRate != -1 && frameRate <= 0)
                throw new ArgumentOutOfRangeException(nameof(frameRate), "Target frame rate must be -1 or greater than zero.");
        }

        /// <summary>断言当前位于 Unity 主线程。</summary>
        /// <exception cref="InvalidOperationException">不在主线程。</exception>
        private static void EnsureMainThread()
        {
            if (!MainThread.IsMainThread)
                throw new InvalidOperationException("Quality settings must be used on the Unity main thread.");
        }
    }

    /// <summary>
    /// <see cref="IQualityService"/> 的默认实现。记录初始设置以便 <see cref="Reset"/> 与释放时还原。
    /// </summary>
    /// <remarks>
    /// 每个修改入口都会先抓快照、失败回滚，保证服务始终处于「可解释」的状态。
    /// <see cref="CurrentPreset"/> 只在通过预设或等级切换时维护；手动改分辨率不会清空它，
    /// 因为分辨率与预设并不冲突。
    /// </remarks>
    public sealed class QualityService : IQualityService, IDisposable
    {
        /// <summary>底层设置容器。</summary>
        private readonly IRenderSettings _settings;

        /// <summary>预设解析器。</summary>
        private readonly IQualityPresetResolver _presetResolver;

        /// <summary>服务创建时的设置，用于重置与释放时还原。</summary>
        private readonly RenderSettingsSnapshot _initialSettings;

        /// <summary>是否已释放。</summary>
        private bool _disposed;

        /// <summary>使用全局 Unity 设置与默认解析器创建服务。</summary>
        public QualityService()
            : this(UnityRenderSettings.Instance, DefaultQualityPresetResolver.Instance)
        {
        }

        /// <summary>创建画质服务，并记录当前设置作为还原基线。</summary>
        /// <param name="settings">设置容器，不能为 null。</param>
        /// <param name="presetResolver">预设解析器；为 null 时使用默认实现。</param>
        /// <exception cref="ArgumentNullException"><paramref name="settings"/> 为 null。</exception>
        public QualityService(IRenderSettings settings, IQualityPresetResolver? presetResolver = null)
        {
            EnsureMainThread();
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _presetResolver = presetResolver ?? DefaultQualityPresetResolver.Instance;

            // 基线必须在任何修改之前抓取，否则 Reset 会把「改过的状态」当成初始值。
            _initialSettings = _settings.Capture();
        }

        /// <summary>当前质量等级下标。</summary>
        public int CurrentQualityLevel => _settings.QualityLevel;

        /// <summary>最近一次成功应用的预设；手动修改等级或恢复默认后为 null。</summary>
        public RenderPreset? CurrentPreset { get; private set; }

        /// <summary>切换到指定质量等级。</summary>
        /// <param name="level">质量等级下标。</param>
        /// <exception cref="ArgumentOutOfRangeException">下标越界。</exception>
        /// <exception cref="ObjectDisposedException">服务已释放。</exception>
        public void SetQualityLevel(int level)
        {
            EnsureMainThread();
            ThrowIfDisposed();
            if (level < 0 || level >= _settings.QualityLevelNames.Count)
                throw new ArgumentOutOfRangeException(nameof(level));
            Mutate(() => _settings.QualityLevel = level);

            // 手动跳档后不再对应任何逻辑预设，清空以免 UI 显示错误档位。
            CurrentPreset = null;
        }

        /// <summary>切换分辨率与全屏模式。</summary>
        /// <param name="width">宽度，必须大于 0。</param>
        /// <param name="height">高度，必须大于 0。</param>
        /// <param name="fullscreen">是否全屏窗口模式。</param>
        /// <exception cref="ArgumentOutOfRangeException">宽或高不为正。</exception>
        /// <exception cref="ObjectDisposedException">服务已释放。</exception>
        public void SetResolution(int width, int height, bool fullscreen)
        {
            EnsureMainThread();
            ThrowIfDisposed();
            if (width <= 0)
                throw new ArgumentOutOfRangeException(nameof(width));
            if (height <= 0)
                throw new ArgumentOutOfRangeException(nameof(height));

            // 统一映射到 FullScreenWindow/Windowed，避免调用方还要理解 Unity 的六种模式。
            var mode = fullscreen ? FullScreenMode.FullScreenWindow : FullScreenMode.Windowed;
            Mutate(() => _settings.SetResolution(width, height, mode));
        }

        /// <summary>设置目标帧率，并自动决定垂直同步开关。</summary>
        /// <remarks>-1 表示不限制帧率，此时打开垂直同步避免撕裂；其余值必须关闭垂直同步，否则会被刷新率压制。</remarks>
        /// <param name="frameRate">目标帧率；-1 或正数。</param>
        /// <exception cref="ArgumentOutOfRangeException">帧率非法。</exception>
        /// <exception cref="ObjectDisposedException">服务已释放。</exception>
        public void SetTargetFrameRate(int frameRate)
        {
            EnsureMainThread();
            ThrowIfDisposed();
            ValidateFrameRate(frameRate);
            Mutate(() =>
            {
                // Unity ignores targetFrameRate while VSync is enabled.
                _settings.VSyncCount = frameRate == -1 ? 1 : 0;
                _settings.TargetFrameRate = frameRate;
            });
            CurrentPreset = null;
        }

        /// <summary>应用逻辑预设。解析与回滚逻辑复用 <see cref="QualityPresets.ApplyCore"/>。</summary>
        /// <param name="preset">要应用的预设。</param>
        /// <exception cref="ObjectDisposedException">服务已释放。</exception>
        public void ApplyPreset(RenderPreset preset)
        {
            EnsureMainThread();
            ThrowIfDisposed();
            QualityPresets.ApplyCore(_settings, preset, _presetResolver);
            CurrentPreset = preset;
        }

        /// <summary>恢复到服务创建时的设置。</summary>
        /// <exception cref="ObjectDisposedException">服务已释放。</exception>
        public void Reset()
        {
            EnsureMainThread();
            ThrowIfDisposed();
            Mutate(() => _settings.Restore(_initialSettings));
            CurrentPreset = null;
        }

        /// <summary>释放服务并还原初始设置。</summary>
        public void Dispose()
        {
            EnsureMainThread();

            // 幂等释放。
            if (_disposed)
                return;
            _disposed = true;

            // 关闭时必须还原，否则下次启动会继承本次运行临时改过的分辨率或帧率。
            _settings.Restore(_initialSettings);
            CurrentPreset = null;
        }

        /// <summary>执行一次带快照保护的修改：失败时尽量回滚到修改前状态。</summary>
        /// <param name="action">要执行的修改。</param>
        private void Mutate(Action action)
        {
            var snapshot = _settings.Capture();
            try
            {
                action();
            }
            catch (Exception applyException)
            {
                try
                {
                    _settings.Restore(snapshot);
                }
                catch (Exception restoreException)
                {
                    throw new AggregateException("Render settings changed and could not be restored.", applyException, restoreException);
                }
                throw;
            }
        }

        /// <summary>已释放时抛出异常。</summary>
        /// <exception cref="ObjectDisposedException">服务已释放。</exception>
        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(QualityService));
        }

        /// <summary>校验帧率：-1 或正数。</summary>
        /// <param name="frameRate">待校验的帧率。</param>
        /// <exception cref="ArgumentOutOfRangeException">帧率非法。</exception>
        private static void ValidateFrameRate(int frameRate)
        {
            if (frameRate != -1 && frameRate <= 0)
                throw new ArgumentOutOfRangeException(nameof(frameRate), "Target frame rate must be -1 or greater than zero.");
        }

        /// <summary>断言当前位于 Unity 主线程。</summary>
        /// <exception cref="InvalidOperationException">不在主线程。</exception>
        private static void EnsureMainThread()
        {
            if (!MainThread.IsMainThread)
                throw new InvalidOperationException("Quality settings must be used on the Unity main thread.");
        }
    }
}
