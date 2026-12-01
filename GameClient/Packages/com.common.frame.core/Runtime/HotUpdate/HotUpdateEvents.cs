#nullable enable

namespace Frame.Core
{
    /// <summary>
    /// 热更事件集合。全部为结构体，配合 <see cref="EventBus"/> 零分配发布。
    /// 命名遵循「阶段 + 结果」：Started / Succeeded / Failed，便于业务层按需挂载。
    /// </summary>
    /// <remarks>
    /// 这些事件在热更代码加载完成之前就可能触发，因此订阅方应放在基础包里，
    /// 不要写进热更程序集，否则会错过早期事件。
    /// </remarks>
    public readonly struct HotUpdateCheckStarted
    {
        public HotUpdateCheckStarted(string codePackageName) => CodePackageName = codePackageName;

        /// <summary>本次检查的代码包名。</summary>
        public string CodePackageName { get; }
    }

    /// <summary>热更包检查成功。此时已确认存在可用版本，但尚未加载。</summary>
    public readonly struct HotUpdateCheckSucceeded
    {
        public HotUpdateCheckSucceeded(string version, int buildNumber, string codePackageName)
        {
            Version = version;
            BuildNumber = buildNumber;
            CodePackageName = codePackageName;
        }

        /// <summary>检查到的版本号。</summary>
        public string Version { get; }

        /// <summary>构建号。</summary>
        public int BuildNumber { get; }

        /// <summary>代码包名。</summary>
        public string CodePackageName { get; }
    }

    /// <summary>开始激活（校验 + 加载程序集）。耗时长，适合在此显示进度条。</summary>
    public readonly struct HotUpdateActivationStarted
    {
        public HotUpdateActivationStarted(string version, int buildNumber)
        {
            Version = version;
            BuildNumber = buildNumber;
        }

        /// <summary>待激活的版本号。</summary>
        public string Version { get; }

        /// <summary>待激活的构建号。</summary>
        public int BuildNumber { get; }
    }

    /// <summary>激活成功。此时热更程序集已加载、模块已注册到内核。</summary>
    public readonly struct HotUpdateActivationSucceeded
    {
        public HotUpdateActivationSucceeded(string version, int buildNumber)
        {
            Version = version;
            BuildNumber = buildNumber;
        }

        /// <summary>已激活的版本号。</summary>
        public string Version { get; }

        /// <summary>已激活的构建号。</summary>
        public int BuildNumber { get; }
    }

    /// <summary>激活失败。业务层可据此展示错误页或触发上报。</summary>
    public readonly struct HotUpdateActivationFailed
    {
        public HotUpdateActivationFailed(string version, int buildNumber, string reason)
        {
            Version = version;
            BuildNumber = buildNumber;
            Reason = reason;
        }

        /// <summary>失败版本号。</summary>
        public string Version { get; }

        /// <summary>失败构建号。</summary>
        public int BuildNumber { get; }

        /// <summary>失败原因的可读描述，可直接展示或上报。</summary>
        public string Reason { get; }
    }

    /// <summary>开始回滚到上一个可用版本。</summary>
    public readonly struct HotUpdateRollbackStarted
    {
        public HotUpdateRollbackStarted(string version, int buildNumber)
        {
            Version = version;
            BuildNumber = buildNumber;
        }

        /// <summary>要回滚到的版本号。</summary>
        public string Version { get; }

        /// <summary>要回滚到的构建号。</summary>
        public int BuildNumber { get; }
    }

    /// <summary>回滚完成。</summary>
    public readonly struct HotUpdateRollbackCompleted
    {
        public HotUpdateRollbackCompleted(string version, int buildNumber, bool restartRequired)
        {
            Version = version;
            BuildNumber = buildNumber;
            RestartRequired = restartRequired;
        }

        /// <summary>已回滚到的版本号。</summary>
        public string Version { get; }

        /// <summary>已回滚到的构建号。</summary>
        public int BuildNumber { get; }

        /// <summary>
        /// 是否需要重启应用。已加载的程序集无法卸载，因此多数回滚只能在下次启动时生效。
        /// </summary>
        public bool RestartRequired { get; }
    }
}
