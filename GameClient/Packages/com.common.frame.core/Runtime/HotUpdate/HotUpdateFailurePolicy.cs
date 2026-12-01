#nullable enable

namespace Frame.Core
{
    /// <summary>
    /// 热更失败时的处置策略。放在配置里而不是写死在代码中，
    /// 让「严格版本」和「保底可玩」两种发行诉求共用同一套流程。
    /// </summary>
    public enum HotUpdateFailurePolicy
    {
        /// <summary>快速失败：热更出错即终止启动。适合对版本一致性极度敏感的正式服。</summary>
        FailFast,

        /// <summary>回退到随包内置版本：保证游戏能起来，代价是玩家停在旧版本。</summary>
        BundledFallback,

        /// <summary>
        /// 跳过可选功能继续启动：热更包里的非核心模块被剔除，基础玩法仍可运行。
        /// 剔除时会级联移除依赖这些模块的下游模块（见 <see cref="HotUpdateModuleRegistry.FilterDependents"/>）。
        /// </summary>
        ContinueWithoutOptionalFeatures
    }
}
