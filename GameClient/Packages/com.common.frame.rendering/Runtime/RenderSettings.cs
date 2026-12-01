#nullable enable

using System;
using System.Collections.Generic;
using UnityEngine;

namespace Frame.Rendering
{
    /// <summary>
    /// 画质相关设置的不可变快照，用于「改之前先存、失败则整体回滚」。
    /// </summary>
    /// <remarks>
    /// 覆盖质量等级、帧率、垂直同步与分辨率四类状态。实现值相等语义，
    /// 便于测试断言与日志比对；不包含任何 Unity 引用，跨线程传递也安全。
    /// </remarks>
    public readonly struct RenderSettingsSnapshot : IEquatable<RenderSettingsSnapshot>
    {
        /// <summary>构造快照。</summary>
        /// <param name="qualityLevel">质量等级下标。</param>
        /// <param name="targetFrameRate">目标帧率。</param>
        /// <param name="vSyncCount">垂直同步次数。</param>
        /// <param name="width">屏幕宽度（像素）。</param>
        /// <param name="height">屏幕高度（像素）。</param>
        /// <param name="fullScreenMode">全屏模式。</param>
        public RenderSettingsSnapshot(
            int qualityLevel,
            int targetFrameRate,
            int vSyncCount,
            int width,
            int height,
            FullScreenMode fullScreenMode)
        {
            QualityLevel = qualityLevel;
            TargetFrameRate = targetFrameRate;
            VSyncCount = vSyncCount;
            Width = width;
            Height = height;
            FullScreenMode = fullScreenMode;
        }

        /// <summary>质量等级下标。</summary>
        public int QualityLevel { get; }

        /// <summary>目标帧率。</summary>
        public int TargetFrameRate { get; }

        /// <summary>垂直同步次数。</summary>
        public int VSyncCount { get; }

        /// <summary>屏幕宽度。</summary>
        public int Width { get; }

        /// <summary>屏幕高度。</summary>
        public int Height { get; }

        /// <summary>全屏模式。</summary>
        public FullScreenMode FullScreenMode { get; }

        /// <summary>逐字段比较两个快照是否完全一致。</summary>
        /// <param name="other">对比目标。</param>
        /// <returns>所有字段都相等时返回 true。</returns>
        public bool Equals(RenderSettingsSnapshot other)
            => QualityLevel == other.QualityLevel &&
               TargetFrameRate == other.TargetFrameRate &&
               VSyncCount == other.VSyncCount &&
               Width == other.Width &&
               Height == other.Height &&
               FullScreenMode == other.FullScreenMode;

        /// <summary>装箱相等比较。</summary>
        /// <param name="obj">对比目标。</param>
        /// <returns>目标为同类型快照且字段相等时返回 true。</returns>
        public override bool Equals(object? obj) => obj is RenderSettingsSnapshot other && Equals(other);

        /// <summary>生成与字段组合一致的哈希值。</summary>
        /// <returns>哈希码。</returns>
        public override int GetHashCode() => HashCode.Combine(QualityLevel, TargetFrameRate, VSyncCount, Width, Height, FullScreenMode);
    }

    /// <summary>
    /// 画质设置的抽象读写接口。抽出来是为了让画质服务可以在不触碰真实 <c>QualitySettings</c> 的前提下被测试。
    /// </summary>
    /// <remarks>
    /// 读写都会直接影响引擎全局状态，因此约定只在 Unity 主线程使用，且每次批量修改都应先 <see cref="Capture"/>。
    /// </remarks>
    public interface IRenderSettings
    {
        /// <summary>工程配置的质量等级名称列表，顺序与 Unity 质量设置一致。</summary>
        IReadOnlyList<string> QualityLevelNames { get; }

        /// <summary>当前质量等级下标。赋值会立即应用昂贵的画质变更。</summary>
        int QualityLevel { get; set; }

        /// <summary>目标帧率；-1 表示不限制。</summary>
        int TargetFrameRate { get; set; }

        /// <summary>垂直同步次数。</summary>
        int VSyncCount { get; set; }

        /// <summary>当前屏幕宽度。</summary>
        int ScreenWidth { get; }

        /// <summary>当前屏幕高度。</summary>
        int ScreenHeight { get; }

        /// <summary>当前全屏模式。</summary>
        FullScreenMode FullScreenMode { get; }

        /// <summary>抓取当前全部设置，生成回滚用快照。</summary>
        /// <returns>当前设置快照。</returns>
        RenderSettingsSnapshot Capture();

        /// <summary>应用分辨率与全屏模式。</summary>
        /// <param name="width">宽度（像素）。</param>
        /// <param name="height">高度（像素）。</param>
        /// <param name="fullScreenMode">全屏模式。</param>
        void SetResolution(int width, int height, FullScreenMode fullScreenMode);

        /// <summary>按快照恢复全部设置。</summary>
        /// <param name="snapshot">要恢复到的状态。</param>
        void Restore(RenderSettingsSnapshot snapshot);
    }

    /// <summary>
    /// <see cref="IRenderSettings"/> 的 Unity 实现，把读写转发到 <c>QualitySettings</c>、<c>Application</c> 与 <c>Screen</c>。
    /// </summary>
    /// <remarks>
    /// 单例无状态，仅做转发。注意 <c>QualitySettings.SetQualityLevel(..., applyExpensiveChanges: true)</c>
    /// 会触发管线资产切换、着色器变体预热等重操作，应避免每帧调用。
    /// </remarks>
    public sealed class UnityRenderSettings : IRenderSettings
    {
        /// <summary>全局唯一实例。</summary>
        public static UnityRenderSettings Instance { get; } = new();

        /// <summary>私有构造：只允许通过 <see cref="Instance"/> 使用。</summary>
        private UnityRenderSettings()
        {
        }

        /// <summary>工程的质量等级名称列表。</summary>
        public IReadOnlyList<string> QualityLevelNames => QualitySettings.names;

        /// <summary>当前质量等级。写入时立即应用昂贵变更，保证 URP 资产同步切换。</summary>
        public int QualityLevel
        {
            get => QualitySettings.GetQualityLevel();
            set => QualitySettings.SetQualityLevel(value, applyExpensiveChanges: true);
        }

        /// <summary>目标帧率。垂直同步开启时 Unity 会忽略该值。</summary>
        public int TargetFrameRate
        {
            get => Application.targetFrameRate;
            set => Application.targetFrameRate = value;
        }

        /// <summary>垂直同步次数。</summary>
        public int VSyncCount
        {
            get => QualitySettings.vSyncCount;
            set => QualitySettings.vSyncCount = value;
        }

        /// <summary>当前屏幕宽度。</summary>
        public int ScreenWidth => Screen.width;

        /// <summary>当前屏幕高度。</summary>
        public int ScreenHeight => Screen.height;

        /// <summary>当前全屏模式。</summary>
        public FullScreenMode FullScreenMode => Screen.fullScreenMode;

        /// <summary>抓取当前设置快照。</summary>
        /// <returns>当前设置快照。</returns>
        public RenderSettingsSnapshot Capture() => new(
            QualityLevel,
            TargetFrameRate,
            VSyncCount,
            ScreenWidth,
            ScreenHeight,
            FullScreenMode);

        /// <summary>
        /// 请求切换分辨率。Unity 会在本帧末尾（呈现阶段）才真正重建交换链，
        /// 因此调用后立即读取 <c>Screen.width/height</c> 可能仍是旧值，不能拿它做同步校验。
        /// </summary>
        /// <param name="width">宽度（像素）。</param>
        /// <param name="height">高度（像素）。</param>
        /// <param name="fullScreenMode">全屏模式。</param>
        public void SetResolution(int width, int height, FullScreenMode fullScreenMode)
            => Screen.SetResolution(width, height, fullScreenMode);

        /// <summary>按快照恢复全部设置；顺序上先切质量与垂直同步，最后才改分辨率。</summary>
        /// <param name="snapshot">要恢复到的状态。</param>
        public void Restore(RenderSettingsSnapshot snapshot)
        {
            QualityLevel = snapshot.QualityLevel;
            VSyncCount = snapshot.VSyncCount;
            TargetFrameRate = snapshot.TargetFrameRate;
            SetResolution(snapshot.Width, snapshot.Height, snapshot.FullScreenMode);
        }
    }
}
