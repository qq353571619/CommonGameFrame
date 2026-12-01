#nullable enable

using System;
using System.Collections.Generic;

namespace Frame.Rendering
{
    /// <summary>
    /// 一次画质预设解析后的具体数值：目标质量等级、目标帧率与垂直同步次数。
    /// </summary>
    /// <remarks>
    /// 这是个纯数据载体，不持有任何 Unity 对象。真正把 <see cref="QualityLevel"/> 落到 URP 资产上，
    /// 是在 <c>QualitySettings.SetQualityLevel</c> 时由工程里「质量等级 → URP Asset」的绑定关系完成的：
    /// 每个质量等级在 Project Settings 里各自指向一个 URP Asset，切换等级就切换了管线参数。
    /// </remarks>
    public readonly struct QualityPreset
    {
        /// <summary>构造预设结果。</summary>
        /// <param name="qualityLevel">Unity 质量等级下标，必须落在 <c>QualitySettings.names</c> 范围内。</param>
        /// <param name="targetFrameRate">目标帧率；-1 表示不限制。</param>
        /// <param name="vSyncCount">垂直同步次数，0 表示关闭，1/2 表示同步到刷新率。</param>
        public QualityPreset(int qualityLevel, int targetFrameRate, int vSyncCount)
        {
            QualityLevel = qualityLevel;
            TargetFrameRate = targetFrameRate;
            VSyncCount = vSyncCount;
        }

        /// <summary>Unity 质量等级下标。</summary>
        public int QualityLevel { get; }

        /// <summary>目标帧率；-1 表示交由引擎按刷新率或垂直同步决定。</summary>
        public int TargetFrameRate { get; }

        /// <summary>垂直同步次数。</summary>
        public int VSyncCount { get; }
    }

    /// <summary>
    /// 预设解析器。负责把跨平台的逻辑预设（桌面/移动，高/均衡/性能）映射到具体项目的质量等级下标。
    /// </summary>
    /// <remarks>
    /// 之所以抽成接口：不同项目的质量等级命名各不相同（Ultra/High/Medium、PC/Mobile 等），
    /// 允许业务方注入自己的解析规则，而不必改动画质服务本身。
    /// </remarks>
    public interface IQualityPresetResolver
    {
        /// <summary>把逻辑预设解析为具体数值。</summary>
        /// <param name="preset">逻辑预设。</param>
        /// <param name="qualityLevelNames">当前工程的质量等级名称列表，顺序与 Unity 质量设置一致。</param>
        /// <returns>解析出的具体画质数值。</returns>
        QualityPreset Resolve(RenderPreset preset, IReadOnlyList<string> qualityLevelNames);
    }

    /// <summary>
    /// 默认预设解析器：按名称关键字在质量等级列表里做模糊匹配，匹配不到时退回到与预设绑定的兜底下标。
    /// </summary>
    /// <remarks>
    /// 匹配策略是「先精确组合，再单边匹配」：例如同时包含 desktop 与 high 的名称优先，
    /// 其次只包含 desktop 的名称，最后只包含 high 的名称。这样即使工程只写了平台名或只写了画质名，也能工作。
    /// 单例无状态，可安全共享。
    /// </remarks>
    public sealed class DefaultQualityPresetResolver : IQualityPresetResolver
    {
        /// <summary>全局唯一实例。</summary>
        public static DefaultQualityPresetResolver Instance { get; } = new();

        /// <summary>私有构造：只允许通过 <see cref="Instance"/> 使用。</summary>
        private DefaultQualityPresetResolver()
        {
        }

        /// <summary>把逻辑预设解析为质量等级下标、目标帧率与垂直同步设置。</summary>
        /// <param name="preset">逻辑预设。</param>
        /// <param name="qualityLevelNames">工程的质量等级名称列表。</param>
        /// <returns>解析结果。</returns>
        /// <exception cref="ArgumentNullException"><paramref name="qualityLevelNames"/> 为 null。</exception>
        /// <exception cref="InvalidOperationException">质量等级列表为空。</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="preset"/> 不是已定义的枚举值。</exception>
        public QualityPreset Resolve(RenderPreset preset, IReadOnlyList<string> qualityLevelNames)
        {
            if (qualityLevelNames == null)
                throw new ArgumentNullException(nameof(qualityLevelNames));
            if (qualityLevelNames.Count == 0)
                throw new InvalidOperationException("At least one quality level is required.");
            if (!Enum.IsDefined(typeof(RenderPreset), preset))
                throw new ArgumentOutOfRangeException(nameof(preset));

            // 兜底下标按预设语义给出：桌面高画质退到最高档，移动性能退到最低档，其余取中间档。
            var lastLevel = qualityLevelNames.Count - 1;
            var qualityLevel = preset switch
            {
                RenderPreset.DesktopHigh => FindQualityLevel(
                    qualityLevelNames, new[] { "desktop", "pc" }, new[] { "ultra", "high" }, lastLevel),
                RenderPreset.DesktopBalanced => FindQualityLevel(
                    qualityLevelNames, new[] { "desktop", "pc" }, new[] { "balanced", "medium" }, lastLevel),
                RenderPreset.MobileBalanced => FindQualityLevel(
                    qualityLevelNames, new[] { "mobile" }, new[] { "balanced", "medium", "mobile" }, Math.Min(2, lastLevel)),
                RenderPreset.MobilePerformance => FindQualityLevel(
                    qualityLevelNames, new[] { "mobile" }, new[] { "performance", "low" }, 0),
                _ => throw new ArgumentOutOfRangeException(nameof(preset))
            };

            // 帧率与垂直同步在此集中定义：桌面高画质交给垂直同步，其余锁 60/30 以稳定功耗与发热。
            return preset switch
            {
                RenderPreset.DesktopHigh => new QualityPreset(qualityLevel, targetFrameRate: -1, vSyncCount: 1),
                RenderPreset.DesktopBalanced => new QualityPreset(qualityLevel, targetFrameRate: 60, vSyncCount: 0),
                RenderPreset.MobileBalanced => new QualityPreset(qualityLevel, targetFrameRate: 60, vSyncCount: 0),
                RenderPreset.MobilePerformance => new QualityPreset(qualityLevel, targetFrameRate: 30, vSyncCount: 0),
                _ => throw new ArgumentOutOfRangeException(nameof(preset))
            };
        }

        /// <summary>
        /// 按「画质词 × 平台词」的组合优先级查找质量等级下标。
        /// </summary>
        /// <param name="names">质量等级名称列表。</param>
        /// <param name="platformTokens">平台关键字（desktop/pc/mobile）。</param>
        /// <param name="qualityTokens">画质关键字，按优先级从高到低排列。</param>
        /// <param name="fallback">完全匹配不到时使用的下标。</param>
        /// <returns>匹配到的下标；失败时返回经过裁剪的兜底下标。</returns>
        private static int FindQualityLevel(
            IReadOnlyList<string> names, string[] platformTokens, string[] qualityTokens, int fallback)
        {
            // 外层遍历画质词，保证「ultra」优先于「high」被尝试。
            for (var qualityIndex = 0; qualityIndex < qualityTokens.Length; qualityIndex++)
            {
                // 第一优先级：名称同时包含画质词与平台词。
                for (var platformIndex = 0; platformIndex < platformTokens.Length; platformIndex++)
                {
                    var match = FindIndex(names, qualityTokens[qualityIndex], platformTokens[platformIndex]);
                    if (match >= 0)
                        return match;
                }

                // 第二优先级：模糊匹配只要平台词（工程未按画质命名时常见）。
                var platformMatch = FindIndex(names, platformTokens);
                if (platformMatch >= 0)
                    return platformMatch;

                // 第三优先级：只要画质词（工程未按平台命名时常见）。
                var qualityMatch = FindIndex(names, qualityTokens[qualityIndex]);
                if (qualityMatch >= 0)
                    return qualityMatch;
            }

            // 全部落空：裁剪兜底下标，防止越界。
            return Math.Clamp(fallback, 0, names.Count - 1);
        }

        /// <summary>查找名称同时包含全部关键字的第一个下标（忽略大小写）。</summary>
        /// <param name="names">待搜索的名称列表。</param>
        /// <param name="tokens">必须全部命中的关键字。</param>
        /// <returns>命中的下标；无匹配时返回 -1。</returns>
        private static int FindIndex(IReadOnlyList<string> names, params string[] tokens)
        {
            for (var index = 0; index < names.Count; index++)
            {
                var name = names[index];
                if (string.IsNullOrEmpty(name))
                    continue;

                // 先假设命中，任一关键字缺失就立即否定，避免构造临时字符串。
                var matches = true;
                foreach (var token in tokens)
                {
                    if (name.Contains(token, StringComparison.OrdinalIgnoreCase))
                        continue;
                    matches = false;
                    break;
                }
                if (matches)
                    return index;
            }
            return -1;
        }
    }
}
