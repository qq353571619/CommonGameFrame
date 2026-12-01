#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace Frame.Data
{
    /// <summary>
    /// 存档服务契约。以「槽位（slot）」为单位管理多份独立存档，
    /// 每份存档自带格式版本与数据版本，支持迁移、备份与完整性校验。
    /// </summary>
    /// <remarks>
    /// 接口刻意全部异步（除 <see cref="Delete"/> 与 <see cref="Exists"/>）：
    /// 存档写入涉及真实磁盘 IO，在移动端可能阻塞几十毫秒，同步调用会直接造成掉帧。
    /// <para>
    /// 所有方法都接受 <see cref="CancellationToken"/>，因为玩家可能在保存过程中退出游戏——
    /// 此时必须能干净地中止，而不是让写文件卡住关闭流程。
    /// </para>
    /// <para>
    /// 「槽位」是逻辑单位而非文件：实现可以把它映射成任意目录结构，
    /// 但必须保证槽位名本身是安全的（实现内部会做字符白名单校验，拒绝路径分隔符与系统保留名）。
    /// </para>
    /// </remarks>
    public interface ISaveService
    {
        /// <summary>存档根目录的绝对路径。便于调试时直接打开目录查看文件。</summary>
        string SaveRoot { get; }

        /// <summary>把数据写入指定槽位。</summary>
        /// <param name="slot">槽位名。</param>
        /// <param name="data">待保存的数据对象，必须能被 JSON 序列化器处理。</param>
        /// <param name="schemaVersion">本次写入的数据版本，必须大于 0。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>写入完成的任务。</returns>
        Task SaveAsync<T>(string slot, T data, int schemaVersion, CancellationToken cancellationToken = default);

        /// <summary>从指定槽位读取数据，必要时按已注册的迁移链升级到期望版本。</summary>
        /// <typeparam name="T">目标数据类型。</typeparam>
        /// <param name="slot">槽位名。</param>
        /// <param name="expectedSchemaVersion">调用方期望的数据版本。存档版本低于此值时触发迁移。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>反序列化后的数据对象。</returns>
        Task<T> LoadAsync<T>(string slot, int expectedSchemaVersion, CancellationToken cancellationToken = default);

        /// <summary>读取槽位元信息（版本、保存时间、长度、哈希），不做完整反序列化。</summary>
        /// <param name="slot">槽位名。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>元信息。</returns>
        Task<SaveMetadata> GetMetadataAsync(string slot, CancellationToken cancellationToken = default);

        /// <summary>列出根目录下所有有效槽位名，按序数序排序。</summary>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>槽位名列表。</returns>
        Task<IReadOnlyList<string>> ListSlotsAsync(CancellationToken cancellationToken = default);

        /// <summary>把当前存档复制一份到备份区（滚动保留两代）。</summary>
        /// <param name="slot">槽位名。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>备份完成的任务。</returns>
        Task BackupAsync(string slot, CancellationToken cancellationToken = default);

        /// <summary>用最新的可用备份覆盖当前存档。</summary>
        /// <param name="slot">槽位名。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>恢复完成的任务。</returns>
        /// <remarks>
        /// 实现会依次尝试两代新备份与一代旧路径备份，取第一个<b>校验通过</b>的。
        /// 备份文件本身也可能损坏，因此「存在」不等于「可用」。
        /// </remarks>
        Task RestoreAsync(string slot, CancellationToken cancellationToken = default);

        /// <summary>删除槽位及其所有备份。不存在的文件会被静默忽略。</summary>
        /// <param name="slot">槽位名。</param>
        void Delete(string slot);

        /// <summary>判断槽位是否存在且格式可识别。</summary>
        /// <param name="slot">槽位名。</param>
        /// <returns>存在返回 <c>true</c>。</returns>
        /// <remarks>
        /// 同步方法：实现只做文件存在性与轻量头部判断，不做完整校验，
        /// 因此可以安全地在 UI 刷新等高频路径调用。
        /// </remarks>
        bool Exists(string slot);

        /// <summary>
        /// 注册一条版本迁移规则。
        /// </summary>
        /// <param name="fromVersion">源数据版本，必须大于 0。</param>
        /// <param name="toVersion">目标数据版本，必须大于 <paramref name="fromVersion"/>。</param>
        /// <param name="migrate">迁移函数：输入源版本的信封 JSON，输出目标版本的信封 JSON。</param>
        /// <remarks>
        /// 迁移函数的输入输出都是<b>信封</b>而非纯数据 JSON：
        /// 信封里含版本号、槽位、保存时间等元信息，迁移时可能需要读取它们做条件判断。
        /// 实现会在迁移后校验这些字段未被改动，防止迁移函数破坏存档的身份信息。
        /// <para>
        /// 每个源版本只能注册一条规则（形成函数式依赖链），
        /// 因此从 1 升到 5 需要注册 1→2、2→3、3→4、4→5 四条。
        /// </para>
        /// </remarks>
        void RegisterMigration(int fromVersion, int toVersion, Func<string, string> migrate);
    }

    /// <summary>
    /// 存档信封。真正的「内容外壳」：业务数据以 JSON 字符串形式放在 <see cref="DataJson"/> 内，
    /// 其余字段描述这份数据的身份与版本。
    /// </summary>
    /// <remarks>
    /// 为什么业务数据存成<b>字符串</b>而不是直接内联进外层 JSON：
    /// 存档格式需要与业务数据的结构解耦。若把业务字段内联，任何业务结构调整都会
    /// 改变存档文件的整体形状，迁移代码将不得不处理「字段在不在、类型变没变」，
    /// 而现在迁移函数只需处理一个独立的 JSON 字符串，边界清晰得多。
    /// <para>
    /// 该类型会被序列化落盘，字段名属于磁盘格式的一部分，<b>改名等于破坏兼容</b>。
    /// </para>
    /// </remarks>
    [Serializable]
    public sealed class SaveEnvelope
    {
        /// <summary>外层容器格式版本，标识磁盘布局。与业务数据版本无关。</summary>
        public int FormatVersion;

        /// <summary>业务数据版本。迁移逻辑围绕这个值工作。</summary>
        public int SchemaVersion;

        /// <summary>槽位名。写入哪个槽位就记录哪个，读取时用于交叉验证。</summary>
        public string Slot = string.Empty;

        /// <summary>保存时刻的 UTC 时间，ISO 8601 往返格式（<c>O</c>），精确到 tick 且时区无关。</summary>
        public string SavedAtUtc = string.Empty;

        /// <summary>业务数据的 JSON 字符串。</summary>
        public string DataJson = string.Empty;
    }

    /// <summary>
    /// 存档元信息。是信封中「不需要解密就能知道」的那部分字段。
    /// </summary>
    /// <remarks>
    /// 设计意图是让 UI 能低成本展示存档列表：读元信息不需要解密整个存档、
    /// 也不需要反序列化业务数据，因此「存档界面上显示 20 个槽位」不会触发 20 次解密。
    /// <para>
    /// <see cref="Sha256"/> 与 <see cref="PayloadLength"/> 是对<b>载荷</b>（可能已加密）的校验值，
    /// 用于在反序列化之前就发现文件损坏或被截断。
    /// </para>
    /// </remarks>
    [Serializable]
    public sealed class SaveMetadata
    {
        /// <summary>外层容器格式版本。</summary>
        public int FormatVersion;

        /// <summary>业务数据版本。</summary>
        public int SchemaVersion;

        /// <summary>槽位名。</summary>
        public string Slot = string.Empty;

        /// <summary>保存时刻（UTC，ISO 8601 往返格式）。</summary>
        public string SavedAtUtc = string.Empty;

        /// <summary>载荷字节数。与哈希配合可在解密前发现截断。</summary>
        public long PayloadLength;

        /// <summary>载荷的 SHA-256，小写十六进制，共 64 字符。</summary>
        public string Sha256 = string.Empty;
    }

    /// <summary>
    /// 存档服务构造选项。
    /// </summary>
    /// <remarks>
    /// 目前只有文件大小上限。之所以专门给一个上限，是因为存档路径往往接受来自
    /// 上层的槽位名与用户数据，若不设限，一次异常的数据结构（例如误把整个场景图序列化进来）
    /// 就能写出一个几百 MB 的文件，在移动端直接导致存储告警甚至写盘失败。
    /// 上限同时约束读与写：读取时也按此值截断，防止外部塞进来的巨型文件耗尽内存。
    /// </remarks>
    public sealed class SaveServiceOptions
    {
        /// <summary>默认单文件上限：16 MB。对存档而言已相当宽松，正常游戏数据远小于此。</summary>
        public const long DefaultMaxFileBytes = 16 * 1024 * 1024;

        /// <summary>单文件上限（字节）。必须大于 0 且不超过 <see cref="int.MaxValue"/>。</summary>
        public long MaxFileBytes { get; set; } = DefaultMaxFileBytes;
    }

    /// <summary>
    /// 存档超出大小上限时抛出的异常。继承 <see cref="IOException"/>，
    /// 使调用方可以用「IO 出问题」这一统一视角处理它。
    /// </summary>
    /// <remarks>
    /// 携带 <see cref="Slot"/>、<see cref="Limit"/>、<see cref="Actual"/> 三个字段，
    /// 让日志与用户提示能直接写出「哪个槽位、超了多少」，而不需要再去代码里找常量。
    /// </remarks>
    public sealed class SaveSizeLimitException : IOException
    {
        /// <summary>构造异常并生成人类可读的消息。</summary>
        /// <param name="slot">出问题的槽位。</param>
        /// <param name="limit">允许的上限。</param>
        /// <param name="actual">实际大小。</param>
        public SaveSizeLimitException(string slot, long limit, long actual)
            : base($"Save slot '{slot}' is {actual} bytes, which exceeds the {limit}-byte limit.")
        {
            Slot = slot;
            Limit = limit;
            Actual = actual;
        }

        /// <summary>出问题的槽位名。</summary>
        public string Slot { get; }

        /// <summary>允许的字节上限。</summary>
        public long Limit { get; }

        /// <summary>实际字节数。</summary>
        public long Actual { get; }
    }

    /// <summary>
    /// 版本迁移失败的异常。用于区分「迁移代码本身出错」与「存档没坏但迁移不了」。
    /// </summary>
    /// <remarks>
    /// 单独的类型很重要：迁移失败通常意味着<b>新版本有 bug</b>，
    /// 而不是存档损坏。两者的处置完全不同——前者要发补丁，后者可以让玩家回滚备份。
    /// 用独立异常类型，上层才能做正确的分流。
    /// <para>
    /// 同样继承 <see cref="IOException"/>，保持「存档相关的失败都是 IO 类问题」的一致语义。
    /// </para>
    /// </remarks>
    public sealed class SaveMigrationException : IOException
    {
        /// <summary>构造异常。</summary>
        /// <param name="slot">出问题的槽位。</param>
        /// <param name="fromVersion">迁移的源版本。</param>
        /// <param name="toVersion">迁移的目标版本。</param>
        /// <param name="message">失败原因描述。</param>
        /// <param name="innerException">内部异常，通常是迁移函数抛出的原始异常。</param>
        public SaveMigrationException(string slot, int fromVersion, int toVersion, string message, Exception? innerException = null)
            : base($"Migration {fromVersion} -> {toVersion} failed for save slot '{slot}': {message}", innerException)
        {
            Slot = slot;
            FromVersion = fromVersion;
            ToVersion = toVersion;
        }

        /// <summary>出问题的槽位名。</summary>
        public string Slot { get; }

        /// <summary>迁移的源版本。</summary>
        public int FromVersion { get; }

        /// <summary>迁移的目标版本。</summary>
        public int ToVersion { get; }
    }

    /// <summary>
    /// 存档版本无法升级到期望版本时抛出的异常（缺少迁移路径或迁移链不完整）。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="SaveMigrationException"/> 的区别：这里表示「根本没有可用的迁移路线」，
    /// 属于<b>配置缺失</b>——通常是新版本忘了为旧存档注册迁移函数。
    /// 这种情况不是数据损坏，而是开发者疏漏，因此异常消息直接点明「没有完整迁移路径」。
    /// <para>
    /// 刻意<b>不</b>继承 <see cref="IOException"/>：这不是 IO 问题，不该被
    /// 「捕获 IO 异常做降级」的代码顺手吞掉。它应该一路抛到调用方，暴露为明显的开发错误。
    /// </para>
    /// </remarks>
    public sealed class SaveDataVersionException : Exception
    {
        /// <summary>构造异常。</summary>
        /// <param name="slot">出问题的槽位。</param>
        /// <param name="fromVersion">存档当前版本。</param>
        /// <param name="expectedVersion">调用方期望版本。</param>
        public SaveDataVersionException(string slot, int fromVersion, int expectedVersion)
            : base($"Save slot '{slot}' has schema {fromVersion}; expected {expectedVersion}, and no complete migration path exists.")
        {
            Slot = slot;
            FromVersion = fromVersion;
            ExpectedVersion = expectedVersion;
        }

        /// <summary>出问题的槽位名。</summary>
        public string Slot { get; }

        /// <summary>存档当前的数据版本。</summary>
        public int FromVersion { get; }

        /// <summary>调用方期望的数据版本。</summary>
        public int ExpectedVersion { get; }
    }
}
