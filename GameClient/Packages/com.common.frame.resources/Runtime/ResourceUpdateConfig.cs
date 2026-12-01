#nullable enable

using System;

namespace Frame.Resources
{
    [Serializable]
    /// <summary>
    /// 资源热更配置。作为 <see cref="ResourceProviderConfig"/> 的子对象序列化，运行时以克隆形式注入 Provider。
    /// </summary>
    /// <remarks>
    /// 全部用公开字段而不是属性，因为 <see cref="JsonUtility"/> 与 Unity 序列化都只认字段。
    /// 该类同时承担「默认值」职责：字段初始值就是推荐配置，策划不改也能跑。
    /// 所有上限值都做了双向校验（<see cref="Validate"/>），既防手误把并发开到 1000，
    /// 也防 CDN 侧返回超大文件把客户端流量打爆。
    /// </remarks>
    public sealed class ResourceUpdateConfig
    {
        /// <summary>是否启用热更。关闭时所有热更入口都会短路，直接使用随包资源。</summary>
        public bool Enabled;
        /// <summary>版本清单的远端地址。启用热更时必填，允许带查询串（用于 CDN 缓存穿透）。</summary>
        public string VersionManifestUrl = string.Empty;
        /// <summary>资源内容的基础地址。必填，且<b>不允许</b>带查询串，因为要在此基础上拼接文件名。</summary>
        public string RemoteContentBaseUrl = string.Empty;
        /// <summary>是否在初始化时自动检查更新。关闭后只能由业务层显式触发，适合「先让玩家进大厅再后台更新」的场景。</summary>
        public bool CheckOnInitialize;
        /// <summary>下载并发数。默认 4：移动端网络栈在高并发下握手开销显著，收益递减且更耗电。</summary>
        public int MaximumConcurrency = 4;
        /// <summary>单文件重试次数。默认 2，即最多请求 3 次。</summary>
        public int RetryCount = 2;
        /// <summary>单次请求超时（秒）。默认 60，覆盖弱网下大文件的传输耗时。</summary>
        public int RequestTimeoutSeconds = 60;
        /// <summary>版本清单大小上限（字节）。默认 2 MiB，只是防御性上限，正常清单只有几十 KB。</summary>
        public int MaximumManifestBytes = 2 * 1024 * 1024;
        /// <summary>后端元数据大小上限（字节）。默认 64 MiB，Addressables 的 catalog 在大型项目里可能达到数十 MB。</summary>
        public int MaximumMetadataBytes = 64 * 1024 * 1024;
        /// <summary>单次更新的总下载量上限（字节）。默认 4 GiB，超出即视为配置错误而非正常更新。</summary>
        public long MaximumDownloadBytes = 4L * 1024 * 1024 * 1024;

        /// <summary>
        /// 拷贝一份配置。Provider 持有的是副本，编辑器里后续的修改不会影响已运行的服务。
        /// </summary>
        /// <returns>字段逐一复制的新实例。</returns>
        /// <remarks>
        /// 手写拷贝而不是用 <c>MemberwiseClone</c>：这里全是值类型与字符串，手写更直观也更安全，
        /// 将来加字段时编译器不会提醒你，但漏字段的后果只是默认值，不会破坏引用关系。
        /// </remarks>
        public ResourceUpdateConfig Clone() => new()
        {
            Enabled = Enabled,
            VersionManifestUrl = VersionManifestUrl,
            RemoteContentBaseUrl = RemoteContentBaseUrl,
            CheckOnInitialize = CheckOnInitialize,
            MaximumConcurrency = MaximumConcurrency,
            RetryCount = RetryCount,
            RequestTimeoutSeconds = RequestTimeoutSeconds,
            MaximumManifestBytes = MaximumManifestBytes,
            MaximumMetadataBytes = MaximumMetadataBytes,
            MaximumDownloadBytes = MaximumDownloadBytes
        };

        /// <summary>
        /// 校验配置。未启用热更时直接返回，因为此时所有 URL 与上限都无意义。
        /// </summary>
        /// <exception cref="InvalidOperationException">任一必填项缺失或数值越界时抛出，消息里带字段名便于定位。</exception>
        /// <remarks>
        /// 校验在初始化阶段一次性完成，而不是在每次请求时逐项判断：
        /// 配置错误属于「部署问题」，应当在启动时就炸出来，而不是等玩家走到下载界面才失败。
        /// 上限的选取兼顾了两端——下界防止设成 0 导致永久失败，上界防止误配把内存或流量打爆。
        /// </remarks>
        public void Validate()
        {
            // 未启用时直接跳过：这是唯一允许配置留空的合法状态。
            if (!Enabled)
                return;
            if (string.IsNullOrWhiteSpace(VersionManifestUrl))
                throw new InvalidOperationException("Resource update VersionManifestUrl is required.");
            if (string.IsNullOrWhiteSpace(RemoteContentBaseUrl))
                throw new InvalidOperationException("Resource update RemoteContentBaseUrl is required.");
            // URL 校验交给 HTTP 层，保证「配置校验」与「请求前校验」用的是同一套规则（协议白名单等）。
            ResourceUpdateHttp.ValidateUrl(VersionManifestUrl, allowQuery: true);
            ResourceUpdateHttp.ValidateUrl(RemoteContentBaseUrl, allowQuery: false);
            // 并发上限 32：再高对移动端没有收益，反而会耗尽连接池并触发服务端限流。
            if (MaximumConcurrency is < 1 or > 32)
                throw new InvalidOperationException("Resource update MaximumConcurrency must be between 1 and 32.");
            if (RetryCount is < 0 or > 10)
                throw new InvalidOperationException("Resource update RetryCount must be between 0 and 10.");
            if (RequestTimeoutSeconds is < 1 or > 300)
                throw new InvalidOperationException("Resource update RequestTimeoutSeconds must be between 1 and 300.");
            // 清单上限最高 16 MiB：清单是纯 JSON，超过这个量级说明构建出了问题（例如把文件列表写重复了）。
            if (MaximumManifestBytes is < 1024 or > 16 * 1024 * 1024)
                throw new InvalidOperationException("Resource update MaximumManifestBytes must be between 1 KiB and 16 MiB.");
            if (MaximumMetadataBytes is < 1024 or > 512 * 1024 * 1024)
                throw new InvalidOperationException("Resource update MaximumMetadataBytes must be between 1 KiB and 512 MiB.");
            // 下载总量上限 64 GiB 用 long 计算，避免 32 位 int 溢出成负数导致校验永远通过。
            if (MaximumDownloadBytes is < 1024 * 1024 or > 64L * 1024 * 1024 * 1024)
                throw new InvalidOperationException("Resource update MaximumDownloadBytes must be between 1 MiB and 64 GiB.");
        }
    }
}
