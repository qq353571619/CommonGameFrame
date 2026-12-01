#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using UnityEngine;

namespace Frame.Data
{
    /// <summary>
    /// 单文件存档文档。当前格式版本（2）的落盘结构：元信息与载荷放在同一个 JSON 里。
    /// </summary>
    /// <remarks>
    /// 为什么把元信息与载荷合并成一个文件（版本 0 是「数据 + 独立 .meta.json」两文件）：
    /// 两文件布局存在一个无法回避的一致性问题——写完数据、还没来得及写元信息时崩溃，
    /// 磁盘上就留下「新数据 + 旧元信息」，读取时哈希必然不匹配，存档直接报废。
    /// 合并成单文件后，一次原子替换就能同时更新两者，崩溃不会产生「半套」状态。
    /// <para>
    /// 该类型只用于序列化，不对外暴露（internal）。字段名是磁盘格式的一部分，改名即破坏兼容。
    /// </para>
    /// </remarks>
    [Serializable]
    internal sealed class SaveFileDocument
    {
        /// <summary>外层格式版本。与 <see cref="SaveService.CurrentFormatVersion"/> 比对，不等则拒绝读取。</summary>
        public int FormatVersion;

        /// <summary>元信息。为 null 说明文件不是合法的当前格式（<see cref="SaveService"/> 据此回退到旧格式）。</summary>
        public SaveMetadata? Metadata;

        /// <summary>载荷。可能已加密，也可能是明文 JSON 字节；为 null 表示不是当前格式。</summary>
        public byte[]? Payload;
    }

    /// <summary>
    /// 存档服务实现。负责槽位寻址、原子写入、完整性校验、版本迁移、备份轮转与并发串行化。
    /// </summary>
    /// <remarks>
    /// <b>一、原子写入与崩溃一致性</b>
    /// <para>
    /// 所有写入都遵循「先写临时文件 → fsync → 原子替换」三步：
    /// 临时文件与目标同目录（保证同一卷，替换才能是原子操作），
    /// 写完先 <c>Flush(flushToDisk: true)</c> 把数据真正刷到物理介质，
    /// 再用 <see cref="File.Replace(string, string, string?)"/>（目标存在时）
    /// 或 <see cref="File.Move(string, string)"/>（目标不存在时）一次性切换。
    /// </para>
    /// <para>
    /// 这样做的结果是：任意时刻断电，磁盘上的目标文件要么是<b>完整的旧版本</b>，
    /// 要么是<b>完整的新版本</b>，绝不会出现「写了一半」的文件。
    /// 若省掉 fsync，文件系统可能只把「替换」这个元数据操作落了盘，
    /// 而数据块还在缓存里——崩溃后得到一个长度正确但内容为零的文件，
    /// 这比没有存档更难诊断。
    /// </para>
    /// <para>
    /// <b>二、SHA-256 校验的层次</b>
    /// 校验在<b>解密之前</b>进行，覆盖的是「磁盘上的载荷字节」。理由是：
    /// 先验哈希可以廉价地排除截断、位翻转、拷贝错误；只有哈希通过后才值得花代价去解密与反序列化。
    /// 解密之后的认证标签（见 <see cref="IAuthenticatedSaveCrypto"/>）是第二道防线，
    /// 用于抵抗<b>主动篡改</b>——哈希只能证明「字节没坏」，无法证明「字节是我们写的」，
    /// 因为攻击者改了内容可以顺手把哈希一起改掉。
    /// </para>
    /// <para>
    /// <b>三、版本迁移的顺序</b>
    /// 迁移严格按「源版本 → 注册的目标版本」逐级推进，绝不允许跳级：
    /// <c>v1 → v3</c> 必须经过 <c>v1 → v2</c> 与 <c>v2 → v3</c> 两条规则。
    /// 每步迁移后都重新解析信封并校验版本号确实变成了声明的目标版本，
    /// 同时确认 <c>FormatVersion</c>、<c>Slot</c>、<c>SavedAtUtc</c> 未被改动——
    /// 迁移函数只应该改业务数据，若它顺手改了身份字段，说明实现有 bug，必须立刻失败。
    /// 步数上限由已注册规则数决定，防止迁移链意外成环导致死循环。
    /// </para>
    /// <para>
    /// <b>四、与加密适配器的职责边界</b>
    /// 本类只做三件事：把字节交给适配器、把适配器返回的字节写盘、把读到的字节交回适配器。
    /// 它<b>不</b>知道密钥、算法、IV、标签的任何细节，也不知道「密文长什么样」。
    /// 反过来，适配器不知道槽位文件在哪、不知道元信息结构、不做任何 IO。
    /// 这条边界让「换加密算法」与「改存储布局」可以互不影响地独立演进。
    /// 唯一的耦合点是：认证加密需要槽位名与版本号作为关联数据，
    /// 因此本类在调用前会把它们从元信息里取出来传进去。
    /// </para>
    /// <para>
    /// <b>五、并发模型</b>
    /// 两层保护：<c>OperationLease</c> 统计进行中的操作数（用于安全释放资源），
    /// <c>SlotLockLease</c> 按槽位提供互斥信号量（同一槽位的读写必须串行，
    /// 不同槽位可并行）。目录底层的锁 <c>_gate</c> 只保护内存中的字典与计数器，
    /// 绝不在持锁期间做 IO。
    /// </para>
    /// </remarks>
    public sealed class SaveService : ISaveService, IDisposable, IAsyncDisposable
    {
        /// <summary>当前写入的格式版本。读取到更高版本会拒绝（不认识的布局无法安全解析）。</summary>
        public const int CurrentFormatVersion = 2;

        /// <summary>
        /// 旧版（两文件）布局的格式版本标识。用 0 表示「没有记录格式版本」的历史存档。
        /// </summary>
        private const int LegacyFormatVersion = 0;

        /// <summary>备份保留代数。两代足够覆盖「最近一次写入损坏」与「上一次也坏了」两种场景。</summary>
        private const int BackupGenerationCount = 2;

        /// <summary>拷贝缓冲区大小（80 KB）。取自 .NET 流拷贝的常用值，兼顾内存与系统调用次数。</summary>
        private const int CopyBufferSize = 81920;

        /// <summary>
        /// 严格 UTF-8：不带 BOM、遇到非法字节直接抛异常。
        /// </summary>
        /// <remarks>
        /// 「严格」是关键：默认的 UTF-8 解码器遇到非法字节会静默替换成 U+FFFD，
        /// 于是一份被损坏的存档会被「成功」解析成一段带替换字符的 JSON，
        /// 进而产生难以理解的业务错误。这里宁可抛 <see cref="DecoderFallbackException"/>，
        /// 让问题以「数据损坏」的明确形式暴露。
        /// </remarks>
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        /// <summary>
        /// 槽位名白名单正则：1–64 个字母/数字/下划线/点/连字符。
        /// </summary>
        /// <remarks>
        /// 槽位名会被直接拼进文件名，因此必须收紧到「不可能构成路径」的字符集。
        /// 用 <see cref="RegexOptions.Compiled"/> 是因为每次读写都要校验，编译开销能摊薄；
        /// <see cref="RegexOptions.CultureInvariant"/> 保证不同区域设置下行为一致
        /// （某些文化里字母范围含特殊字符）。
        /// </remarks>
        private static readonly Regex SlotPattern = new("^[A-Za-z0-9_.-]{1,64}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        /// <summary>
        /// 槽位名比较器。Windows 与 macOS 的常见文件系统不区分大小写，Linux 区分。
        /// </summary>
        /// <remarks>
        /// 必须跟随平台：若在 Windows 上按大小写敏感处理，<c>Save1</c> 与 <c>save1</c>
        /// 会被当作两个槽位，但它们实际映射到同一个文件，导致元信息与内容错配。
        /// </remarks>
        private static readonly StringComparer SlotComparer =
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal;

        /// <summary>保护所有内存状态的锁。仅保护字典与计数器，不覆盖任何 IO。</summary>
        private readonly object _gate = new();

        /// <summary>槽位名到锁条目的映射。条目在用完后自动移除，避免长跑进程中无限增长。</summary>
        private readonly Dictionary<string, SlotLockEntry> _locks = new(SlotComparer);

        /// <summary>迁移规则表：源版本 → (目标版本, 迁移函数)。每个源版本只允许一条。</summary>
        private readonly Dictionary<int, (int ToVersion, Func<string, string> Migrate)> _migrations = new();

        /// <summary>JSON 序列化器。由构造注入，便于替换实现。</summary>
        private readonly IJsonSerializer _json;

        /// <summary>传统加密适配器。可能为 null（不加密）。</summary>
        private readonly ISaveCrypto? _crypto;

        /// <summary>认证加密适配器。当 <see cref="_crypto"/> 实现了认证接口时与其指向同一实例。</summary>
        private readonly IAuthenticatedSaveCrypto? _authenticatedCrypto;

        /// <summary>单文件字节上限。读写两侧都按此值设限。</summary>
        private readonly long _maxFileBytes;

        /// <summary>
        /// 关闭信号。所有操作都会把它与外部令牌链接起来，
        /// 从而让 <see cref="Dispose"/> 能中断进行中的 IO。
        /// </summary>
        private readonly CancellationTokenSource _shutdownCts = new();

        /// <summary>
        /// 释放完成的信号。只有进行中的操作全部退出、资源真正释放后才会 SetResult，
        /// <see cref="DisposeAsync"/> 返回的 ValueTask 就是等这个。
        /// </summary>
        private readonly TaskCompletionSource<bool> _disposeCompletion = NewCompletionSource();

        /// <summary>当前进行中的操作数。用于判断「现在能不能安全释放」。</summary>
        private int _activeOperations;

        /// <summary>是否已请求释放。置位后新的操作会被拒绝。</summary>
        private bool _disposeRequested;

        /// <summary>资源是否已实际释放。与 <see cref="_disposeRequested"/> 分离，支持「已请求但还在等收尾」的中间态。</summary>
        private bool _resourcesDisposed;

        /// <summary>
        /// 构造存档服务。
        /// </summary>
        /// <param name="rootPath">存档根目录；为 null 时使用 <c>persistentDataPath/Saves</c>。</param>
        /// <param name="json">JSON 序列化器；为 null 时使用 <see cref="JsonUtilitySerializer"/>。</param>
        /// <param name="crypto">加密适配器；为 null 表示明文存储。若实现了认证接口会自动启用强校验路径。</param>
        /// <param name="options">额外选项；为 null 时使用默认值（16 MB 上限）。</param>
        /// <exception cref="ArgumentException">rootPath 非 null 但为空白。</exception>
        /// <exception cref="ArgumentOutOfRangeException">MaxFileBytes 不在 (0, int.MaxValue] 区间内。</exception>
        /// <remarks>
        /// 上限卡在 <see cref="int.MaxValue"/> 而不是 <see cref="long.MaxValue"/>：
        /// 内部多处按 <see cref="byte"/> 数组处理，单数组上限就是 int.MaxValue，
        /// 允许更大的配置值只会在运行时以 <see cref="OutOfMemoryException"/> 告终。
        /// <para>
        /// 根目录在构造时就创建，后续所有操作都不必再判空目录是否存在。
        /// </para>
        /// <para>
        /// <c>_authenticatedCrypto</c> 用 <c>as</c> 从同一个实例上取：
        /// 认证接口只是传统接口的扩展，两者必须指向<b>同一份</b>密钥材料，
        /// 否则加密走一个适配器、解密走另一个，永远对不上。
        /// </para>
        /// </remarks>
        public SaveService(
            string? rootPath = null,
            IJsonSerializer? json = null,
            ISaveCrypto? crypto = null,
            SaveServiceOptions? options = null)
        {
            // 显式传空字符串是调用方的错误（本意通常是「用默认路径」），
            // 静默回退到默认值会让人误以为自己的配置生效了。
            if (rootPath != null && string.IsNullOrWhiteSpace(rootPath))
                throw new ArgumentException("A save root path cannot be empty.", nameof(rootPath));

            var maxFileBytes = options?.MaxFileBytes ?? SaveServiceOptions.DefaultMaxFileBytes;
            if (maxFileBytes <= 0 || maxFileBytes > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(options), "MaxFileBytes must be between 1 and Int32.MaxValue.");

            // 默认落在 persistentDataPath 下：这是各平台唯一保证可写且不会被清理的目录。
            var resolvedRoot = rootPath ?? Path.Combine(Application.persistentDataPath, "Saves");
            // 统一转绝对路径：后续所有拼接都基于它，避免相对路径受当前工作目录影响。
            SaveRoot = Path.GetFullPath(resolvedRoot);
            _maxFileBytes = maxFileBytes;
            Directory.CreateDirectory(SaveRoot);
            // 序列化器有默认实现（无状态、无依赖），可以安全地兜底。
            _json = json ?? new JsonUtilitySerializer();
            _crypto = crypto;
            // 同一实例的接口转换：若适配器支持认证加密，则优先走那条更强的路径。
            _authenticatedCrypto = crypto as IAuthenticatedSaveCrypto;
        }

        /// <summary>存档根目录的绝对路径。</summary>
        public string SaveRoot { get; }

        /// <summary>
        /// 保存数据到指定槽位。
        /// </summary>
        /// <typeparam name="T">数据类型。</typeparam>
        /// <param name="slot">槽位名，必须匹配白名单正则。</param>
        /// <param name="data">待保存对象。</param>
        /// <param name="schemaVersion">数据版本，必须大于 0。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>写入完成的任务。</returns>
        /// <exception cref="ArgumentException">槽位名非法。</exception>
        /// <exception cref="ArgumentOutOfRangeException">schemaVersion 不大于 0。</exception>
        /// <exception cref="ArgumentNullException">data 为 null。</exception>
        /// <exception cref="SaveSizeLimitException">序列化后超过单文件上限。</exception>
        /// <exception cref="ObjectDisposedException">服务已释放。</exception>
        /// <inheritdoc />
        /// <remarks>
        /// 流程刻意设计成「先做无副作用的重活，最后才取槽位锁」：
        /// 序列化、加密、哈希都可能耗时几十毫秒，若在持锁期间做，
        /// 同槽位的并发读会被整段阻塞，玩家看到的就是「存档时界面卡住」。
        /// <para>
        /// 写完数据后立刻删除可能残留的旧 <c>.meta.json</c>：
        /// 那是旧版两文件布局的遗留物。新旧文件同时存在时，读取逻辑会优先按新格式解析，
        /// 但残留文件会误导人工排查，也可能被误认为是有效元信息。
        /// </para>
        /// </remarks>
        public async Task SaveAsync<T>(string slot, T data, int schemaVersion, CancellationToken cancellationToken = default)
        {
            // 性能标记：便于在 Profiler 里把存档写入的耗时单独拉出来看。
            using var marker = PerformanceMarkers.SaveWrite.Auto();
            ValidateSlot(slot);
            if (schemaVersion <= 0)
                throw new ArgumentOutOfRangeException(nameof(schemaVersion));

            // 操作租约：让 Dispose 知道「现在还有活干」，必须最先获取、最后释放。
            using var operation = BeginOperation();
            // 链接外部令牌与关闭令牌：玩家退出时即使调用方没传令牌也能中断。
            using var linkedCancellation = CreateLinkedCancellationSource(cancellationToken);
            var token = linkedCancellation.Token;
            token.ThrowIfCancellationRequested();
            if (data is null)
                throw new ArgumentNullException(nameof(data));

            // 序列化必须在锁外完成（可能是最耗时的一步）。
            var dataJson = _json.Serialize(data) ?? throw new ArgumentException("The save data could not be serialized.", nameof(data));
            var envelope = new SaveEnvelope
            {
                // 信封自身的格式版本，与业务数据版本是两回事。
                FormatVersion = CurrentFormatVersion,
                SchemaVersion = schemaVersion,
                Slot = slot,
                // 用 UTC 与往返格式（"O"）：跨时区、跨机器可排序且精确到 tick。
                // 存本地时间会在玩家换时区后出现「存档时间比现在晚」之类的怪象。
                SavedAtUtc = DateTime.UtcNow.ToString("O"),
                DataJson = dataJson
            };
            // 在锁外完成加密、元信息构建与哈希计算，得到最终要落盘的字节。
            var bytes = SerializeDocument(BuildDocument(envelope));

            // 取槽位锁：从这一刻起，同槽位的读/写/备份/恢复都被串行化。
            using var slotLock = await AcquireSlotLockAsync(slot, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            // 真正的落盘：内部是「临时文件 + 原子替换」，崩溃不会留下半截文件。
            await WriteAtomicAsync(GetDataPath(slot), bytes, token).ConfigureAwait(false);
            // 清理旧布局残留的元信息文件。失败不影响主流程，因此用 Try 版本。
            TryDeleteFile(GetMetadataPath(slot));
        }

        /// <summary>
        /// 从槽位读取数据，并按需迁移到期望版本。
        /// </summary>
        /// <typeparam name="T">目标数据类型。</typeparam>
        /// <param name="slot">槽位名。</param>
        /// <param name="expectedSchemaVersion">调用方期望的数据版本，必须大于 0。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>反序列化后的对象。</returns>
        /// <exception cref="FileNotFoundException">槽位不存在。</exception>
        /// <exception cref="InvalidDataException">文件损坏、格式不支持或哈希不符。</exception>
        /// <exception cref="SaveDataVersionException">缺少从存档版本到期望版本的完整迁移链。</exception>
        /// <exception cref="SaveMigrationException">迁移函数执行失败或产出非法结果。</exception>
        /// <inheritdoc />
        /// <remarks>
        /// 迁移在<b>持有槽位锁</b>的情况下进行：迁移函数是用户代码，可能耗时较长，
        /// 但它读的是内存中的字符串，不涉及磁盘。放在锁内是为了与并发的写入保持顺序一致——
        /// 若在锁外迁移，期间发生的写入可能让「刚迁移完的数据」立刻过时。
        /// <para>
        /// 迁移只影响内存中的副本，<b>不会自动回写磁盘</b>。这是刻意的：
        /// 若迁移有 bug，回写会永久毁掉原存档；不回写则玩家下次保存时才以新版本落盘，
        /// 期间原始数据始终完好，可从备份恢复。
        /// </para>
        /// </remarks>
        public async Task<T> LoadAsync<T>(string slot, int expectedSchemaVersion, CancellationToken cancellationToken = default)
        {
            using var marker = PerformanceMarkers.SaveRead.Auto();
            ValidateSlot(slot);
            if (expectedSchemaVersion <= 0)
                throw new ArgumentOutOfRangeException(nameof(expectedSchemaVersion));

            using var operation = BeginOperation();
            using var linkedCancellation = CreateLinkedCancellationSource(cancellationToken);
            var token = linkedCancellation.Token;
            token.ThrowIfCancellationRequested();

            using var slotLock = await AcquireSlotLockAsync(slot, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            // 一次调用完成「读取 + 解格式 + 验哈希 + 解密 + 解析信封 + 交叉校验」全套。
            var save = await ReadValidatedSaveAsync(GetDataPath(slot), GetMetadataPath(slot), slot, token).ConfigureAwait(false);

            // 迁移规则拍一份快照：迁移过程中可能有新规则被注册，
            // 用快照能保证本次迁移的步数上限与实际可用规则数一致。
            var migrations = SnapshotMigrations();
            var json = save.EnvelopeJson;
            var envelope = save.Envelope;
            var version = envelope.SchemaVersion;
            // 逐级推进。步数上限设为「规则总数」：每条规则最多用一次，
            // 超过就说明链条成环或某个迁移没有真正提升版本号。
            var migrationSteps = 0;
            while (version != expectedSchemaVersion)
            {
                token.ThrowIfCancellationRequested();
                if (++migrationSteps > migrations.Count || !migrations.TryGetValue(version, out var migration))
                    throw new SaveDataVersionException(slot, version, expectedSchemaVersion);

                (json, envelope) = ApplyMigration(json, envelope, migration, slot, token);
                version = envelope.SchemaVersion;
            }

            token.ThrowIfCancellationRequested();
            // 只有最终版本的业务数据才会被反序列化：中间版本的结构可能已经不兼容 T。
            return DeserializeData<T>(envelope.DataJson, slot);
        }

        /// <summary>
        /// 读取槽位元信息而不解密业务数据。
        /// </summary>
        /// <param name="slot">槽位名。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>元信息。</returns>
        /// <exception cref="FileNotFoundException">槽位不存在。</exception>
        /// <exception cref="InvalidDataException">文件损坏或格式不支持。</exception>
        /// <inheritdoc />
        /// <remarks>
        /// 仍然会走完整的 <see cref="ReadValidatedSaveAsync"/>（含哈希与解密）：
        /// 元信息本身是明文可读的，但若不验证载荷，就可能把一份「元信息看起来正常、
        /// 载荷已损坏」的存档当作可用存档展示给玩家。
        /// <para>
        /// 代价是读元信息也需要解密一次。对于「列出 20 个槽位」这类场景，
        /// 若成为性能瓶颈，可以考虑为元信息单独建索引文件——
        /// 但那会重新引入两文件的一致性问题，当前规模下不值得。
        /// </para>
        /// </remarks>
        public async Task<SaveMetadata> GetMetadataAsync(string slot, CancellationToken cancellationToken = default)
        {
            ValidateSlot(slot);
            using var operation = BeginOperation();
            using var linkedCancellation = CreateLinkedCancellationSource(cancellationToken);
            var token = linkedCancellation.Token;
            token.ThrowIfCancellationRequested();

            using var slotLock = await AcquireSlotLockAsync(slot, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var save = await ReadValidatedSaveAsync(GetDataPath(slot), GetMetadataPath(slot), slot, token).ConfigureAwait(false);
            return save.Metadata;
        }

        /// <summary>
        /// 列出所有有效槽位名。
        /// </summary>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>按序数序升序排列的槽位名列表；目录不存在时返回空列表。</returns>
        /// <inheritdoc />
        /// <remarks>
        /// 用 <see cref="Task.Run{TResult}(Func{TResult}, CancellationToken)"/> 把目录枚举丢到线程池：
        /// <see cref="Directory.GetFiles(string, string)"/> 是同步阻塞调用，
        /// 在存有大量文件的慢速存储（如机械硬盘、SD 卡）上可能耗时数十毫秒，
        /// 直接在调用线程执行会造成掉帧。
        /// <para>
        /// 不取槽位锁：这是只读的目录枚举，与单个槽位的写入不冲突。
        /// 因此列表可能包含「正在被写入的槽位」，但那只是暂时状态，不影响正确性。
        /// </para>
        /// <para>
        /// 过滤掉 <c>.meta</c> 后缀：旧布局的元信息文件名形如 <c>slot.meta.json</c>，
        /// 去掉扩展名后是 <c>slot.meta</c>，会被误认为一个槽位。
        /// </para>
        /// </remarks>
        public async Task<IReadOnlyList<string>> ListSlotsAsync(CancellationToken cancellationToken = default)
        {
            using var operation = BeginOperation();
            using var linkedCancellation = CreateLinkedCancellationSource(cancellationToken);
            var token = linkedCancellation.Token;
            token.ThrowIfCancellationRequested();
            return await Task.Run<IReadOnlyList<string>>(() =>
            {
                token.ThrowIfCancellationRequested();
                // 目录可能被外部删除（用户手工清理），此时「没有存档」而不是「出错」。
                if (!Directory.Exists(SaveRoot))
                    return Array.Empty<string>();

                return Directory.GetFiles(SaveRoot, "*.json")
                    .Select(Path.GetFileNameWithoutExtension)
                    .Where(name => !string.IsNullOrEmpty(name)
                        // 排除旧布局的 meta 文件（见上方说明）。
                        && !name!.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)
                        // 再按槽位规则过滤一次：目录里可能有备份、临时文件等非槽位文件。
                        && IsValidSlotName(name!))
                    .Select(name => name!)
                    // 按序数序排序：保证不同平台、不同语言环境下列表顺序一致，
                    // 也让「最近存档在第一个」这类 UI 假设不会因区域设置而失效。
                    .OrderBy(name => name, StringComparer.Ordinal)
                    .ToArray();
            }, token).ConfigureAwait(false);
        }

        /// <summary>
        /// 把当前存档备份到备份区，并把原备份轮转为第二代。
        /// </summary>
        /// <param name="slot">槽位名。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>备份完成的任务。</returns>
        /// <exception cref="FileNotFoundException">槽位不存在。</exception>
        /// <exception cref="InvalidDataException">源存档已损坏（不允许把坏数据做成备份）。</exception>
        /// <inheritdoc />
        /// <remarks>
        /// 备份前先<b>完整校验</b>源存档，而不是简单复制文件：
        /// 把一份已经损坏的存档复制成备份，会让玩家失去唯一可用的恢复点。
        /// 校验通过后再按「解密 → 重新构建文档 → 重新序列化」的路径写出，
        /// 因此备份总是以当前格式保存，即使源存档是旧布局。
        /// </remarks>
        public async Task BackupAsync(string slot, CancellationToken cancellationToken = default)
        {
            ValidateSlot(slot);
            using var operation = BeginOperation();
            using var linkedCancellation = CreateLinkedCancellationSource(cancellationToken);
            var token = linkedCancellation.Token;
            token.ThrowIfCancellationRequested();

            using var slotLock = await AcquireSlotLockAsync(slot, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var save = await ReadValidatedSaveAsync(GetDataPath(slot), GetMetadataPath(slot), slot, token).ConfigureAwait(false);
            // 若是当前格式，直接复用原始文档（保留原样的载荷字节）；
            // 若是旧格式，重新构建一份当前格式的文档，让备份与主存档格式一致。
            var document = save.Document ?? BuildDocument(save.Envelope);
            var bytes = SerializeDocument(document);
            await WriteNewestBackupAsync(slot, bytes, token).ConfigureAwait(false);
        }

        /// <summary>
        /// 用最新的可用备份覆盖当前存档。
        /// </summary>
        /// <param name="slot">槽位名。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>恢复完成的任务。</returns>
        /// <exception cref="FileNotFoundException">不存在任何备份。</exception>
        /// <exception cref="InvalidDataException">所有备份候选都无法通过校验。</exception>
        /// <inheritdoc />
        /// <remarks>
        /// 「候选」按<b>从新到旧</b>排列：第一代备份、第二代备份、旧布局备份。
        /// 逐个尝试而不是只试第一个——备份本身也可能损坏（例如上一次恢复时写坏了），
        /// 此时应该继续尝试更旧的，而不是直接宣布无法恢复。
        /// <para>
        /// 只捕获「数据问题」类异常（<see cref="InvalidDataException"/>、
        /// <see cref="CryptographicException"/>、<see cref="IOException"/>、
        /// <see cref="UnauthorizedAccessException"/>）：
        /// 这些意味着「这个候选不可用，换下一个」。
        /// 其它异常（如 <see cref="OutOfMemoryException"/>）属于系统性故障，
        /// 继续尝试只会重复失败，必须让它向上传播。
        /// </para>
        /// <para>
        /// 恢复同样走原子写入，因此「恢复到一半崩溃」不会毁掉当前存档——
        /// 最坏情况是恢复没生效，玩家还能再试一次。
        /// </para>
        /// </remarks>
        public async Task RestoreAsync(string slot, CancellationToken cancellationToken = default)
        {
            ValidateSlot(slot);
            using var operation = BeginOperation();
            using var linkedCancellation = CreateLinkedCancellationSource(cancellationToken);
            var token = linkedCancellation.Token;
            token.ThrowIfCancellationRequested();

            using var slotLock = await AcquireSlotLockAsync(slot, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            // 候选顺序即优先级：越靠前越新。旧布局放最后作为最终兜底。
            var candidates = new[]
            {
                (Data: GetBackupPath(slot, 1), Metadata: GetBackupMetadataPath(slot, 1)),
                (Data: GetBackupPath(slot, 2), Metadata: GetBackupMetadataPath(slot, 2)),
                (Data: GetLegacyBackupDataPath(slot), Metadata: GetLegacyBackupMetadataPath(slot))
            };
            var errors = new List<Exception>();
            ValidatedSave? save = null;
            foreach (var candidate in candidates)
            {
                // 文件都不存在就跳过，不计入错误——「没有这一代备份」是正常情况。
                if (!File.Exists(candidate.Data))
                    continue;
                try
                {
                    save = await ReadValidatedSaveAsync(candidate.Data, candidate.Metadata, slot, token).ConfigureAwait(false);
                    break;
                }
                catch (Exception exception) when (exception is InvalidDataException
                    or CryptographicException
                    or IOException
                    or UnauthorizedAccessException)
                {
                    // 收集原因但继续尝试：最终若全失败，把所有原因聚合成一条异常，
                    // 便于判断是「全坏了」还是「某一代格式不兼容」。
                    errors.Add(exception);
                }
            }

            if (save == null)
            {
                // 一个文件都没有：明确告诉调用方「没有备份」，而不是含糊的「恢复失败」。
                if (errors.Count == 0)
                    throw new FileNotFoundException($"No backup exists for save slot '{slot}'.", GetBackupPath(slot, 1));
                // 单条错误直接作为 inner，多条则聚合，保持异常链的可读性。
                var inner = errors.Count == 1 ? errors[0] : new AggregateException("All backup candidates failed validation.", errors);
                throw new InvalidDataException($"No valid backup exists for save slot '{slot}'.", inner);
            }

            // 与备份对称：旧格式备份会被重新构建成当前格式后再写回主存档。
            var document = save.Document ?? BuildDocument(save.Envelope);
            var bytes = SerializeDocument(document);
            await WriteAtomicAsync(GetDataPath(slot), bytes, token).ConfigureAwait(false);
            // 主存档已更新，旧的独立元信息文件随之失效。
            TryDeleteFile(GetMetadataPath(slot));
        }

        /// <summary>
        /// 删除槽位及其全部备份。
        /// </summary>
        /// <param name="slot">槽位名。</param>
        /// <remarks>
        /// 同步方法（接口如此定义）：删除操作本身很快，且调用方通常在菜单/退出流程里，
        /// 不需要异步。
        /// <para>
        /// 逐个文件删除而不删目录：备份目录可能被多个槽位共享（旧布局下就是如此），
        /// 直接删目录会误伤其它槽位。
        /// </para>
        /// <para>
        /// 用<b>不吞异常</b>的 <see cref="DeleteFile"/>：删除失败（如文件被占用）
        /// 必须让调用方知道，否则会出现「玩家以为存档删了，其实还在」的隐私问题。
        /// </para>
        /// </remarks>
        public void Delete(string slot)
        {
            ValidateSlot(slot);
            using var operation = BeginOperation();
            using var slotLock = AcquireSlotLock(slot);
            // 显式列出所有可能存在的文件：主数据、旧元信息、旧备份、两代新备份。
            var paths = new List<string>
            {
                GetDataPath(slot),
                GetMetadataPath(slot),
                GetLegacyBackupDataPath(slot),
                GetLegacyBackupMetadataPath(slot)
            };
            for (var generation = 1; generation <= BackupGenerationCount; generation++)
            {
                paths.Add(GetBackupPath(slot, generation));
                paths.Add(GetBackupMetadataPath(slot, generation));
            }

            foreach (var path in paths)
                DeleteFile(path);
        }

        /// <summary>
        /// 判断槽位是否存在且格式可识别。
        /// </summary>
        /// <param name="slot">槽位名。</param>
        /// <returns>存在返回 <c>true</c>。</returns>
        /// <remarks>
        /// 不做完整校验（不解密、不验哈希），因此可以在 UI 刷新等高频路径调用。
        /// 判定标准见 <see cref="ExistsCore"/>。
        /// </remarks>
        public bool Exists(string slot)
        {
            ValidateSlot(slot);
            using var operation = BeginOperation();
            using var slotLock = AcquireSlotLock(slot);
            return ExistsCore(slot);
        }

        /// <summary>
        /// 注册一条版本迁移规则。
        /// </summary>
        /// <param name="fromVersion">源版本，必须大于 0。</param>
        /// <param name="toVersion">目标版本，必须大于源版本。</param>
        /// <param name="migrate">迁移函数：信封 JSON → 新信封 JSON。</param>
        /// <exception cref="ArgumentOutOfRangeException">版本参数不满足约束。</exception>
        /// <exception cref="ArgumentNullException">migrate 为 null。</exception>
        /// <exception cref="InvalidOperationException">该源版本已注册过规则。</exception>
        /// <exception cref="ObjectDisposedException">服务已释放。</exception>
        /// <inheritdoc />
        /// <remarks>
        /// 强制 <c>toVersion &gt; fromVersion</c>：允许「降级迁移」会让迁移图出现环，
        /// 而 <see cref="LoadAsync{T}"/> 的推进逻辑依赖版本号单调递增来保证终止。
        /// <para>
        /// 每个源版本只允许一条规则（函数式依赖），因此同一个 fromVersion 重复注册会报错。
        /// 这样迁移路径完全由版本号唯一确定，不存在「该用哪条规则」的歧义。
        /// </para>
        /// </remarks>
        public void RegisterMigration(int fromVersion, int toVersion, Func<string, string> migrate)
        {
            if (fromVersion <= 0)
                throw new ArgumentOutOfRangeException(nameof(fromVersion));
            // 必须严格递增，否则迁移链可能成环。
            if (toVersion <= fromVersion)
                throw new ArgumentOutOfRangeException(nameof(toVersion));
            if (migrate == null)
                throw new ArgumentNullException(nameof(migrate));

            lock (_gate)
            {
                ThrowIfDisposedCore();
                // 重复注册意味着两条路径指向同一源版本，行为不确定，直接拒绝。
                if (_migrations.ContainsKey(fromVersion))
                    throw new InvalidOperationException($"A migration from schema {fromVersion} is already registered.");
                _migrations.Add(fromVersion, (toVersion, migrate));
            }
        }

        /// <summary>
        /// 请求释放。不等待进行中的操作结束（同步版本无法等待）。
        /// </summary>
        /// <remarks>
        /// 语义是「不再接受新操作，并尽快中断现有操作」：
        /// <see cref="RequestDisposal"/> 会取消 <see cref="_shutdownCts"/>，
        /// 现有操作的链接令牌随之触发，IO 会抛 <see cref="OperationCanceledException"/> 退出。
        /// <para>
        /// 真正的资源清理由最后一个退出的操作在 <see cref="EndOperation"/> 里触发，
        /// 因此 <see cref="Dispose"/> 返回时资源<b>可能</b>还没释放完。
        /// 需要确定性释放请用 <see cref="DisposeAsync"/>。
        /// </para>
        /// </remarks>
        public void Dispose()
        {
            RequestDisposal();
            CleanupIfIdle();
        }

        /// <summary>
        /// 请求释放并等待所有进行中的操作退出。
        /// </summary>
        /// <returns>释放完成后才结束的 <see cref="ValueTask"/>。</returns>
        /// <remarks>
        /// 这是推荐的释放方式，尤其是关闭游戏前：它会真正等 IO 结束，
        /// 确保不会出现「进程退出时正在写存档」从而留下临时文件的情况。
        /// <para>
        /// 返回 <see cref="ValueTask"/> 而不是 <see cref="Task"/>：已经空闲时
        /// （最常见的情形）不会产生额外的任务分配。
        /// </para>
        /// </remarks>
        public ValueTask DisposeAsync()
        {
            RequestDisposal();
            CleanupIfIdle();
            return new ValueTask(_disposeCompletion.Task);
        }

        /// <summary>
        /// 读取并完整校验一份存档，返回所有中间结果。
        /// </summary>
        /// <param name="dataPath">主数据文件路径。</param>
        /// <param name="metadataPath">旧布局的元信息文件路径（新布局下不存在）。</param>
        /// <param name="slot">槽位名，用于错误信息与交叉校验。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>校验通过的存档。</returns>
        /// <exception cref="FileNotFoundException">数据文件不存在。</exception>
        /// <exception cref="InvalidDataException">格式、长度、哈希或字段一致性任一不符。</exception>
        /// <exception cref="CryptographicException">认证标签校验失败（数据被篡改）。</exception>
        /// <remarks>
        /// 这是整个服务里最核心的方法，校验顺序是刻意设计的：
        /// <list type="number">
        /// <item><b>限长读取</b>：先确认文件大小在范围内，避免被巨型文件打爆内存。</item>
        /// <item><b>格式探测</b>：能解析成当前格式的文档就用它；否则按旧两文件布局处理。</item>
        /// <item><b>元信息校验</b>：版本、槽位、时间、长度、哈希格式逐项检查。</item>
        /// <item><b>长度与哈希比对</b>：此时才碰真实载荷字节，确认未被截断或损坏。</item>
        /// <item><b>解密 + 严格 UTF-8 解码</b>：哈希通过后才值得付出解密代价。</item>
        /// <item><b>信封校验</b>：信封与元信息必须完全一致，防止其中之一被单独篡改。</item>
        /// </list>
        /// 每一步都在为下一步「排除廉价失败」，因此绝大多数损坏文件会以最小的代价报错。
        /// </remarks>
        private async Task<ValidatedSave> ReadValidatedSaveAsync(
            string dataPath,
            string metadataPath,
            string slot,
            CancellationToken cancellationToken)
        {
            if (!File.Exists(dataPath))
                throw new FileNotFoundException($"Save slot '{slot}' does not exist.", dataPath);

            // 带长度上限的异步读取：文件可能被外部替换成超大文件，必须防护。
            var fileBytes = await ReadFileBoundedAsync(dataPath, slot, cancellationToken).ConfigureAwait(false);
            // 尝试按当前格式解析。失败返回 null 而不是抛异常——「不是新格式」
            // 是合法情况（旧存档），需要回退到旧布局继续尝试。
            var document = TryReadDocument(fileBytes);
            SaveMetadata metadata;
            byte[] payload;
            int expectedFormatVersion;
            if (document != null)
            {
                expectedFormatVersion = CurrentFormatVersion;
                // 能解析成文档但版本号不对：可能是更高版本写的存档（未来版本回退到旧客户端）。
                // 这种情况不能猜着解析，必须明确拒绝。
                if (document.FormatVersion != CurrentFormatVersion)
                    throw new InvalidDataException($"Save slot '{slot}' uses unsupported format version {document.FormatVersion}.");
                // Payload 非 null 是 TryReadDocument 的返回前提，但 Metadata 没有这层保证。
                metadata = document.Metadata ?? throw new InvalidDataException($"Save slot '{slot}' has no metadata in its single-file document.");
                payload = document.Payload!;
            }
            else
            {
                // 旧两文件布局：文件本身就是载荷，元信息在独立的 .meta.json 里。
                expectedFormatVersion = LegacyFormatVersion;
                if (!File.Exists(metadataPath))
                    throw new InvalidDataException($"Save slot '{slot}' is neither a supported single-file save nor a complete legacy save.");
                var metadataBytes = await ReadFileBoundedAsync(metadataPath, slot, cancellationToken).ConfigureAwait(false);
                metadata = ParseMetadata(DecodeUtf8(metadataBytes, slot, "metadata"), slot);
                payload = fileBytes;
            }

            // 元信息自洽性检查（不看载荷内容，纯字段校验）。
            ValidateMetadata(metadata, slot, expectedFormatVersion);
            // 长度比对是「廉价完整性检查」：能立刻发现截断，且不需要算哈希。
            if (metadata.PayloadLength != payload.LongLength)
                throw new InvalidDataException($"Save slot '{slot}' has a PayloadLength mismatch.");
            // SHA-256 完整比对。大小写不敏感：不同工具产出的十六进制大小写可能不同。
            if (!string.Equals(ComputeSha256(payload), metadata.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Save slot '{slot}' failed its SHA-256 integrity check.");

            // 哈希通过后才解密：此时可以确信字节没有意外损坏，
            // 若接下来解密/验签失败，那就是「被主动篡改」而非「磁盘出错」。
            var plaintext = DecodePayload(payload, metadata, document == null, slot);
            var envelope = ParseEnvelope(plaintext, slot);
            // 信封与元信息必须完全一致。二者的字段几乎重复，正是为了让
            // 「只改其中一个」的攻击或 bug 暴露出来。
            ValidateEnvelope(metadata, envelope, slot, expectedFormatVersion);
            return new ValidatedSave(document, metadata, payload, plaintext, envelope);
        }

        /// <summary>
        /// 尝试把字节解析成当前格式的单文件文档。
        /// </summary>
        /// <param name="bytes">文件全部字节。</param>
        /// <returns>文档；不是当前格式时返回 null。</returns>
        /// <remarks>
        /// 判定标准是「能解析出非 null 的 <c>Payload</c>」。
        /// 旧布局的文件内容是加密后的二进制或一段信封 JSON，都不含 <c>Payload</c> 字段，
        /// 因此会自然返回 null，从而触发旧格式回退分支。
        /// <para>
        /// 只捕获 <see cref="ArgumentException"/> 与 <see cref="InvalidOperationException"/>：
        /// 这两类是 <see cref="JsonUtilitySerializer"/> 在输入非法时的典型表现。
        /// 其它异常（如 <see cref="OutOfMemoryException"/>）不应被当作「格式不对」吞掉。
        /// </para>
        /// </remarks>
        private SaveFileDocument? TryReadDocument(byte[] bytes)
        {
            try
            {
                // slot 传空串：这里只是探测，「这不是新格式」并非错误，
                // 不该在错误信息里报出具体槽位。
                var document = _json.Deserialize<SaveFileDocument>(DecodeUtf8(bytes, string.Empty, "document"));
                return document?.Payload == null ? null : document;
            }
            catch (ArgumentException)
            {
                return null;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }

        /// <summary>解析元信息 JSON，把解析失败统一转成 <see cref="InvalidDataException"/>。</summary>
        /// <param name="json">元信息 JSON 文本。</param>
        /// <param name="slot">槽位名，用于错误信息。</param>
        /// <returns>元信息对象。</returns>
        /// <exception cref="InvalidDataException">内容为 null 或 JSON 非法。</exception>
        /// <remarks>
        /// 统一异常类型是有意为之：调用方只关心「这份存档不可用」，
        /// 不该被迫处理 <see cref="JsonUtilitySerializer"/> 抛出的各种底层异常。
        /// 原始异常作为 inner 保留，便于排查。
        /// </remarks>
        private SaveMetadata ParseMetadata(string json, string slot)
        {
            try
            {
                return _json.Deserialize<SaveMetadata>(json) ?? throw new InvalidDataException($"Save slot '{slot}' has null metadata.");
            }
            catch (InvalidDataException)
            {
                // 自己抛的异常原样穿透，避免被下面的 catch 再包一层。
                throw;
            }
            catch (Exception exception) when (exception is ArgumentException || exception is InvalidOperationException)
            {
                throw new InvalidDataException($"Save slot '{slot}' has invalid metadata JSON.", exception);
            }
        }

        /// <summary>解析信封 JSON，把解析失败统一转成 <see cref="InvalidDataException"/>。</summary>
        /// <param name="json">信封 JSON 文本。</param>
        /// <param name="slot">槽位名，用于错误信息。</param>
        /// <returns>信封对象。</returns>
        /// <exception cref="InvalidDataException">内容为 null 或 JSON 非法。</exception>
        /// <remarks>
        /// 与 <see cref="ParseMetadata(string, string)"/> 同构。迁移函数也会调用它，
        /// 因此必须保证「非法输入 → InvalidDataException」这个稳定契约。
        /// </remarks>
        private SaveEnvelope ParseEnvelope(string json, string slot)
        {
            try
            {
                return _json.Deserialize<SaveEnvelope>(json) ?? throw new InvalidDataException($"Save slot '{slot}' has a null envelope.");
            }
            catch (InvalidDataException)
            {
                throw;
            }
            catch (Exception exception) when (exception is ArgumentException || exception is InvalidOperationException)
            {
                throw new InvalidDataException($"Save slot '{slot}' has an invalid envelope.", exception);
            }
        }

        /// <summary>把业务数据 JSON 反序列化为目标类型。</summary>
        /// <typeparam name="T">目标类型。</typeparam>
        /// <param name="json">业务数据 JSON。</param>
        /// <param name="slot">槽位名，用于错误信息。</param>
        /// <returns>反序列化结果。</returns>
        /// <exception cref="InvalidDataException">JSON 缺失、为 null 或无法解析。</exception>
        /// <remarks>
        /// 结果为 null 也视为错误：一份「能解析但得到 null」的存档，
        /// 说明业务数据结构与代码不匹配（例如字段全被移除）。
        /// 若放行 null，调用方会在后续使用处抛出空引用，丢失「存档不兼容」这个关键信息。
        /// </remarks>
        private T DeserializeData<T>(string? json, string slot)
        {
            if (json == null)
                throw new InvalidDataException($"Save slot '{slot}' has no data JSON.");
            try
            {
                var result = _json.Deserialize<T>(json);
                if (result is null)
                    throw new InvalidDataException($"Save slot '{slot}' has null data.");
                return result;
            }
            catch (InvalidDataException)
            {
                throw;
            }
            catch (Exception exception) when (exception is ArgumentException || exception is InvalidOperationException)
            {
                throw new InvalidDataException($"Save slot '{slot}' has invalid data JSON.", exception);
            }
        }

        /// <summary>
        /// 把载荷字节解码成信封 JSON 文本，必要时先解密。
        /// </summary>
        /// <param name="payload">载荷字节（可能已加密）。</param>
        /// <param name="metadata">元信息，提供解密所需的槽位与版本。</param>
        /// <param name="isLegacy">是否为旧两文件布局。</param>
        /// <param name="slot">槽位名，用于错误信息。</param>
        /// <returns>信封 JSON 文本。</returns>
        /// <remarks>
        /// 新格式的解密要区分「有认证适配器」与「无认证适配器」两条路径：
        /// 前者传槽位与版本，让密文与存档身份绑定；后者只能调无参版本。
        /// 没有加密适配器则载荷本身就是明文 JSON。
        /// <para>
        /// 旧格式需要额外处理「历史明文存档」：旧版曾支持不加密写入，
        /// 因此这里先尝试把它当明文信封解析，成功就直接用；
        /// 失败才走解密路径。这个顺序不能反——对明文调解密会直接抛异常。
        /// </para>
        /// </remarks>
        private string DecodePayload(byte[] payload, SaveMetadata metadata, bool isLegacy, string slot)
        {
            if (!isLegacy)
            {
                // 三态：认证加密 → 传统加密 → 明文。用 ?: 与 ?? 串起来保持线性。
                var plaintext = _authenticatedCrypto != null
                    ? _authenticatedCrypto.Unprotect(payload, metadata.Slot, metadata.SchemaVersion)
                    : _crypto?.Unprotect(payload) ?? payload;
                return DecodeUtf8(plaintext, slot, "payload");
            }

            // 旧格式且完全没有加密适配器：载荷必然是明文。
            if (_crypto == null)
                return DecodeUtf8(payload, slot, "payload");

            // 旧格式但有加密适配器：可能加密也可能没加密，先按明文试。
            if (TryReadLegacyPlaintext(payload, out var plaintextJson))
                return plaintextJson;
            return DecodeUtf8(_crypto.Unprotect(payload), slot, "payload");
        }

        /// <summary>探测旧格式载荷是否其实是未加密的信封 JSON。</summary>
        /// <param name="payload">载荷字节。</param>
        /// <param name="json">探测成功时输出解析到的文本。</param>
        /// <returns>是明文信封返回 <c>true</c>。</returns>
        /// <remarks>
        /// 判定条件刻意严格（版本号为正、槽位非空、数据非 null）：
        /// 密文被误判成 UTF-8 明文的概率虽低，但一旦发生就会得到
        /// 一个「能解析成对象、字段全默认」的信封，从而掩盖真正的问题。
        /// 三条约束让误判几乎不可能发生。
        /// <para>
        /// 捕获 <see cref="InvalidDataException"/> 也包含在过滤条件里：
        /// 它来自 <see cref="DecodeUtf8(byte[], string, string)"/> 的严格解码失败，
        /// 在这里属于「不是明文」的正常情形。
        /// </para>
        /// </remarks>
        private bool TryReadLegacyPlaintext(byte[] payload, out string json)
        {
            json = string.Empty;
            try
            {
                var candidate = DecodeUtf8(payload, string.Empty, "legacy payload");
                var envelope = _json.Deserialize<SaveEnvelope>(candidate);
                if (envelope == null || envelope.SchemaVersion <= 0 || string.IsNullOrEmpty(envelope.Slot) || envelope.DataJson == null)
                    return false;
                json = candidate;
                return true;
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or InvalidDataException)
            {
                return false;
            }
        }

        /// <summary>校验元信息各字段的合法性与自洽性。</summary>
        /// <param name="metadata">元信息。</param>
        /// <param name="slot">期望的槽位名。</param>
        /// <param name="expectedFormatVersion">期望的格式版本（当前格式或旧格式）。</param>
        /// <exception cref="InvalidDataException">任一字段不合法。</exception>
        /// <remarks>
        /// 这是在「碰载荷字节」之前的最后一道元信息检查，
        /// 因此要尽可能把能判的都判掉，避免把明显无效的文件送进解密流程。
        /// <para>
        /// 槽位比对用 <see cref="SlotComparer"/> 而不是序数比较：
        /// 在大小写不敏感的文件系统上，<c>Save1.json</c> 与配置里的 <c>save1</c>
        /// 指的是同一个文件，严格比较会误报。
        /// </para>
        /// <para>
        /// 哈希格式用 <see cref="Uri.IsHexDigit(char)"/> 逐字符校验：
        /// 长度与字符集都对了，才可能是一次有效的比较。
        /// </para>
        /// </remarks>
        private static void ValidateMetadata(SaveMetadata metadata, string slot, int expectedFormatVersion)
        {
            if (metadata.FormatVersion != expectedFormatVersion)
                throw new InvalidDataException($"Save slot '{slot}' has a FormatVersion mismatch.");
            // 版本必须为正：0 会让迁移逻辑无法区分「无版本」与「版本 0」。
            if (metadata.SchemaVersion <= 0)
                throw new InvalidDataException($"Save slot '{slot}' has no valid SchemaVersion.");
            // 元信息里的槽位必须与请求的槽位一致，否则就是「把 A 的文件当成 B」。
            if (!SlotComparer.Equals(metadata.Slot, slot))
                throw new InvalidDataException($"Save slot '{slot}' metadata identifies '{metadata.Slot}'.");
            if (string.IsNullOrEmpty(metadata.SavedAtUtc))
                throw new InvalidDataException($"Save slot '{slot}' has no SavedAtUtc value.");
            // 长度不能为负：后面要与实际字节数比较，负值意味着文件被构造过。
            if (metadata.PayloadLength < 0)
                throw new InvalidDataException($"Save slot '{slot}' has a negative PayloadLength.");
            // SHA-256 必须是 64 个十六进制字符。
            if (string.IsNullOrEmpty(metadata.Sha256) || metadata.Sha256.Length != 64 || metadata.Sha256.Any(value => !Uri.IsHexDigit(value)))
                throw new InvalidDataException($"Save slot '{slot}' has an invalid SHA-256 value.");
        }

        /// <summary>校验信封与元信息的一致性。</summary>
        /// <param name="metadata">元信息。</param>
        /// <param name="envelope">解密后得到的信封。</param>
        /// <param name="slot">期望的槽位名。</param>
        /// <param name="expectedFormatVersion">期望的格式版本。</param>
        /// <exception cref="InvalidDataException">任一字段不一致或缺失。</exception>
        /// <remarks>
        /// 元信息与信封里的字段高度重复（版本、槽位、保存时间），这是刻意的冗余：
        /// 元信息在明文中（可廉价读取），信封在密文中（受认证保护）。
        /// 两者必须一致，才说明「明文部分描述的」与「密文部分实际包含的」是同一份存档。
        /// 攻击者若只改明文元信息（例如把版本号改小以跳过迁移），这里立刻会暴露。
        /// </remarks>
        private static void ValidateEnvelope(
            SaveMetadata metadata,
            SaveEnvelope envelope,
            string slot,
            int expectedFormatVersion)
        {
            // 三方比对：期望值 vs 信封 vs 元信息，任何一个不一致都说明文件被拼装过。
            if (envelope.FormatVersion != expectedFormatVersion || metadata.FormatVersion != envelope.FormatVersion)
                throw new InvalidDataException($"Save slot '{slot}' envelope and metadata disagree on FormatVersion.");
            if (!SlotComparer.Equals(envelope.Slot, slot) || !SlotComparer.Equals(metadata.Slot, envelope.Slot))
                throw new InvalidDataException($"Save slot '{slot}' envelope and metadata disagree on Slot.");
            if (envelope.SchemaVersion != metadata.SchemaVersion)
                throw new InvalidDataException($"Save slot '{slot}' envelope and metadata disagree on SchemaVersion.");
            // 时间戳用序数比较：它是固定格式的字符串，不需要考虑文化差异。
            if (!string.Equals(envelope.SavedAtUtc, metadata.SavedAtUtc, StringComparison.Ordinal))
                throw new InvalidDataException($"Save slot '{slot}' envelope and metadata disagree on SavedAtUtc.");
            if (string.IsNullOrEmpty(envelope.DataJson))
                throw new InvalidDataException($"Save slot '{slot}' envelope has no data JSON.");
        }

        /// <summary>校验迁移前后未被允许改动的字段确实没变。</summary>
        /// <param name="original">迁移前的信封。</param>
        /// <param name="migrated">迁移后的信封。</param>
        /// <param name="slot">槽位名，用于错误信息。</param>
        /// <exception cref="InvalidDataException">某个稳定字段被改动。</exception>
        /// <remarks>
        /// 迁移函数的职责边界是「只改 <c>DataJson</c>（与 <c>SchemaVersion</c>）」。
        /// 格式版本、槽位、保存时间属于存档的身份信息，一旦被迁移改掉：
        /// <list type="bullet">
        /// <item>改 FormatVersion 会让后续解析走错分支；</item>
        /// <item>改 Slot 会让存档「变成另一个槽位的」，可能覆盖别的存档；</item>
        /// <item>改 SavedAtUtc 会让「最近存档」的排序与展示全部失真。</item>
        /// </list>
        /// 这些都不是迁移该做的事，因此宁可让迁移失败，也不能让脏数据进入下游。
        /// </remarks>
        private static void ValidateStableEnvelopeFields(SaveEnvelope original, SaveEnvelope migrated, string slot)
        {
            if (migrated.FormatVersion != original.FormatVersion)
                throw new InvalidDataException($"Migration for save slot '{slot}' changed FormatVersion.");
            if (!SlotComparer.Equals(migrated.Slot, original.Slot))
                throw new InvalidDataException($"Migration for save slot '{slot}' changed Slot.");
            if (!string.Equals(migrated.SavedAtUtc, original.SavedAtUtc, StringComparison.Ordinal))
                throw new InvalidDataException($"Migration for save slot '{slot}' changed SavedAtUtc.");
        }

        /// <summary>
        /// 由信封构建完整的单文件文档（含加密后的载荷与元信息）。
        /// </summary>
        /// <param name="source">源信封。</param>
        /// <returns>可直接序列化落盘的文档。</returns>
        /// <exception cref="InvalidDataException">信封无法被序列化。</exception>
        /// <remarks>
        /// 这里是「加密适配器的调用点」：本方法只知道要调 <c>Protect</c>，
        /// 不知道算法细节。三态选择与 <see cref="DecodePayload"/> 严格对称——
        /// 加密与解密必须走同一条分支，否则会写出自己读不回来的存档。
        /// <para>
        /// 明文先转成<b>严格 UTF-8</b> 字节再加密：先序列化后编码的顺序不能反，
        /// 否则加密的是 .NET 字符串的 UTF-16 内存表示，跨平台会不一致。
        /// </para>
        /// <para>
        /// 元信息里的 <see cref="SaveMetadata.PayloadLength"/> 与哈希都基于<b>加密后</b>的载荷计算：
        /// 这样在解密之前就能验证文件完整性，且元信息不需要保密。
        /// </para>
        /// </remarks>
        private SaveFileDocument BuildDocument(SaveEnvelope source)
        {
            // 重新构造一个信封而不是直接复用入参：确保落盘的信封格式版本一定是最新的，
            // 即使入参来自旧版存档（例如备份/恢复时需要把旧格式升级为新格式）。
            var envelope = new SaveEnvelope
            {
                FormatVersion = CurrentFormatVersion,
                SchemaVersion = source.SchemaVersion,
                Slot = source.Slot,
                SavedAtUtc = source.SavedAtUtc,
                DataJson = source.DataJson
            };
            var envelopeJson = _json.Serialize(envelope)
                ?? throw new InvalidDataException("The save envelope could not be serialized.");
            var plaintext = StrictUtf8.GetBytes(envelopeJson);
            // 三态加密。注意无加密时直接把明文当载荷，元信息与文档仍然成立。
            var payload = _authenticatedCrypto != null
                ? _authenticatedCrypto.Protect(plaintext, envelope.Slot, envelope.SchemaVersion)
                : _crypto?.Protect(plaintext) ?? plaintext;
            var metadata = new SaveMetadata
            {
                FormatVersion = CurrentFormatVersion,
                // 元信息里的版本取自信封，保证两者天然一致（不需要额外同步逻辑）。
                SchemaVersion = envelope.SchemaVersion,
                Slot = envelope.Slot,
                SavedAtUtc = envelope.SavedAtUtc,
                // 长度与哈希都针对最终载荷，是「解密前可验证」的基础。
                PayloadLength = payload.LongLength,
                Sha256 = ComputeSha256(payload)
            };
            return new SaveFileDocument
            {
                FormatVersion = CurrentFormatVersion,
                Metadata = metadata,
                Payload = payload
            };
        }

        /// <summary>把文档序列化为字节，并检查大小上限。</summary>
        /// <param name="document">待序列化的文档。</param>
        /// <returns>UTF-8 字节。</returns>
        /// <exception cref="InvalidDataException">文档无法序列化。</exception>
        /// <exception cref="SaveSizeLimitException">超过单文件上限。</exception>
        /// <remarks>
        /// 上限检查放在<b>序列化之后、写盘之前</b>：
        /// 这是唯一能知道最终字节数的时刻，同时也避免了「先写盘再发现太大」的白费 IO。
        /// <para>
        /// 注意这里的上限针对的是「整个文档文件」，而
        /// <see cref="BuildDocument"/> 里统计的 <c>PayloadLength</c> 只针对载荷，
        /// 两者相差一层 JSON 包装与 base64 膨胀，因此不能互相替代。
        /// </para>
        /// </remarks>
        private byte[] SerializeDocument(SaveFileDocument document)
        {
            var json = _json.Serialize(document) ?? throw new InvalidDataException("The save document could not be serialized.");
            var bytes = StrictUtf8.GetBytes(json);
            if (bytes.LongLength > _maxFileBytes)
                throw new SaveSizeLimitException(document.Metadata?.Slot ?? string.Empty, _maxFileBytes, bytes.LongLength);
            return bytes;
        }

        /// <summary>轻量存在性判断，不做完整校验。</summary>
        /// <param name="slot">槽位名。</param>
        /// <returns>存在返回 <c>true</c>。</returns>
        /// <remarks>
        /// 判定分三种情况：
        /// <list type="number">
        /// <item>数据文件不存在 → 不存在。</item>
        /// <item>旧布局的元信息文件存在 → 视为存在（数据 + 元信息齐了）。</item>
        /// <item>单文件格式且能解析出载荷 → 视为存在。</item>
        /// </list>
        /// <para>
        /// 文件超过上限时直接返回 <c>true</c>：它是一个真实存在的存档文件，
        /// 只是内容不可用。返回 <c>false</c> 会让 UI 把它当成「空槽位」，
        /// 玩家一旦在这个槽位保存就会<b>覆盖掉</b>原本可能有救的数据。
        /// 保守地认为「存在」，交给读取流程去报详细的错误更安全。
        /// </para>
        /// <para>
        /// 读取失败（IO 错误、权限不足）返回 <c>false</c>：此时确实无法访问，
        /// 且不应该让一次 UI 刷新因为权限问题抛异常。
        /// </para>
        /// </remarks>
        private bool ExistsCore(string slot)
        {
            var dataPath = GetDataPath(slot);
            if (!File.Exists(dataPath))
                return false;
            // 旧布局：有元信息就认为是一份完整存档，无需读数据文件。
            if (File.Exists(GetMetadataPath(slot)))
                return true;
            try
            {
                // 超大文件不再读取内容（读了也解析不了，还浪费内存）。
                if (new FileInfo(dataPath).Length > _maxFileBytes)
                    return true;
                return TryReadDocument(File.ReadAllBytes(dataPath)) != null;
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
            catch (InvalidDataException)
            {
                // 能读到数据但格式不对：文件确实存在，只是内容无效。
                return true;
            }
        }

        /// <summary>登记一次操作开始，返回租约对象。</summary>
        /// <returns>必须在结束时 Dispose 的租约。</returns>
        /// <exception cref="ObjectDisposedException">服务已请求释放。</exception>
        /// <remarks>
        /// 计数与拒绝判断必须在同一把锁内完成，否则会出现
        /// 「检查时未释放 → 计数前被释放 → 资源已清理但操作仍在跑」的竞态。
        /// </remarks>
        private OperationLease BeginOperation()
        {
            lock (_gate)
            {
                ThrowIfDisposedCore();
                _activeOperations++;
            }
            return new OperationLease(this);
        }

        /// <summary>登记一次操作结束，并在空闲时触发资源清理。</summary>
        /// <exception cref="InvalidOperationException">计数出现负数（内部错误）。</exception>
        /// <remarks>
        /// 计数为负意味着「Dispose 被多调了一次」或「租约被重复释放」。
        /// 这不是可以忽略的小问题：它会让 <see cref="CleanupIfIdle"/> 永远等不到 0，
        /// 资源就永远不会被释放。因此直接抛异常暴露 bug。
        /// </remarks>
        private void EndOperation()
        {
            lock (_gate)
            {
                if (_activeOperations <= 0)
                    throw new InvalidOperationException("Save operation tracking became inconsistent.");
                _activeOperations--;
            }
            // 释放判断放在锁外：CleanupIfIdle 内部会重新加锁，避免重入。
            CleanupIfIdle();
        }

        /// <summary>创建「外部取消令牌 + 关闭令牌」的链接源。</summary>
        /// <param name="cancellationToken">调用方传入的令牌。</param>
        /// <returns>随租约释放的链接源。</returns>
        /// <remarks>
        /// 链接的必要性：即使调用方不传令牌，也必须能在 <see cref="Dispose"/> 时中断 IO。
        /// 否则关闭游戏时可能卡在一个正在读写的存档操作上。
        /// </remarks>
        private CancellationTokenSource CreateLinkedCancellationSource(CancellationToken cancellationToken)
            => CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token);

        /// <summary>异步获取槽位锁。</summary>
        /// <param name="slot">槽位名。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>槽位锁租约。</returns>
        /// <remarks>
        /// 用「引用计数 + 信号量」而不是 <c>lock</c>：持锁期间要执行 await（读写文件），
        /// 而 <c>lock</c> 不允许跨 await 持有。
        /// <para>
        /// 失败路径必须调用 <see cref="ReleaseLockReference"/> 把引用计数还回去，
        /// 否则字典里的条目永远不会被清理（见 <see cref="AddLockReference"/> 的说明）。
        /// </para>
        /// </remarks>
        private async Task<SlotLockLease> AcquireSlotLockAsync(string slot, CancellationToken cancellationToken)
        {
            var entry = AddLockReference(slot);
            var entered = false;
            try
            {
                await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                entered = true;
                return new SlotLockLease(this, slot, entry, entered);
            }
            catch
            {
                // 取消/异常时：引用计数已加但信号量未持有，必须显式归还。
                ReleaseLockReference(slot, entry, entered);
                throw;
            }
        }

        /// <summary>同步获取槽位锁（供 <see cref="Delete"/> 与 <see cref="Exists"/> 使用）。</summary>
        /// <param name="slot">槽位名。</param>
        /// <returns>槽位锁租约。</returns>
        /// <remarks>
        /// 用 <c>WaitAsync(...).GetAwaiter().GetResult()</c> 而不是 <c>Wait()</c>：
        /// 前者不会把异常包成 <see cref="AggregateException"/>，调用方拿到的是原始异常。
        /// <para>
        /// 同步等待里不使用调用方的令牌，只受关闭令牌影响：
        /// 这两个方法本身执行极快，等锁的时间也很短，没必要引入超时语义。
        /// </para>
        /// </remarks>
        private SlotLockLease AcquireSlotLock(string slot)
        {
            var entry = AddLockReference(slot);
            var entered = false;
            try
            {
                entry.Semaphore.WaitAsync(_shutdownCts.Token).ConfigureAwait(false).GetAwaiter().GetResult();
                entered = true;
                return new SlotLockLease(this, slot, entry, entered);
            }
            catch
            {
                ReleaseLockReference(slot, entry, entered);
                throw;
            }
        }

        /// <summary>
        /// 增加槽位锁条目的引用计数，必要时创建新条目。
        /// </summary>
        /// <param name="slot">槽位名。</param>
        /// <returns>锁条目。</returns>
        /// <remarks>
        /// 引用计数的意义：条目的生命周期必须覆盖「所有等待者」，而不只是持有信号量的那个。
        /// 若没有计数，第一个释放者会把条目从字典移除并 Dispose 信号量，
        /// 而其它线程还握着同一个信号量的引用在等待——那会导致
        /// <see cref="ObjectDisposedException"/> 或更隐蔽的竞态。
        /// </remarks>
        private SlotLockEntry AddLockReference(string slot)
        {
            lock (_gate)
            {
                if (!_locks.TryGetValue(slot, out var entry))
                {
                    entry = new SlotLockEntry();
                    _locks.Add(slot, entry);
                }
                entry.ReferenceCount++;
                return entry;
            }
        }

        /// <summary>释放槽位锁：按需 Release 信号量，并在引用归零时销毁条目。</summary>
        /// <param name="slot">槽位名。</param>
        /// <param name="entry">条目。</param>
        /// <param name="entered">是否真的成功持有过信号量（未持有则不能 Release）。</param>
        /// <remarks>
        /// 两步操作放在 <c>try/finally</c> 里：即使 <c>Release</c> 抛异常
        /// （例如信号量已被误释放），引用计数也必须照常递减，否则条目会永久泄漏。
        /// <para>
        /// <c>ReferenceEquals(current, entry)</c> 的双重检查：理论上引用归零时字典里必然还是这个条目，
        /// 但加一层校验能防止「条目被意外替换」时误删新条目。
        /// </para>
        /// <para>
        /// <c>Dispose</c> 放在锁外：销毁信号量可能触发内核对象释放，不宜在持锁时进行。
        /// </para>
        /// </remarks>
        private void ReleaseLockReference(string slot, SlotLockEntry entry, bool entered)
        {
            try
            {
                if (entered)
                    entry.Semaphore.Release();
            }
            finally
            {
                SemaphoreSlim? disposable = null;
                lock (_gate)
                {
                    entry.ReferenceCount--;
                    if (entry.ReferenceCount == 0)
                    {
                        // 只有确认字典里还是同一个条目才移除，避免竞态下误删。
                        if (_locks.TryGetValue(slot, out var current) && ReferenceEquals(current, entry))
                            _locks.Remove(slot);
                        disposable = entry.Semaphore;
                    }
                }
                disposable?.Dispose();
            }
        }

        /// <summary>
        /// 执行一级迁移，并对结果做完整校验。
        /// </summary>
        /// <param name="json">当前版本的信封 JSON。</param>
        /// <param name="original">当前版本的信封对象。</param>
        /// <param name="migration">迁移规则。</param>
        /// <param name="slot">槽位名。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>迁移后的 JSON 与信封。</returns>
        /// <exception cref="SaveMigrationException">迁移函数抛异常、返回 null、产出非法信封或版本不符。</exception>
        /// <remarks>
        /// 所有失败都统一包装成 <see cref="SaveMigrationException"/>，
        /// 因为对上层而言「迁移不成功」是一件事，不需要区分是函数抛错还是产物非法——
        /// 原始异常作为 inner 保留即可。
        /// <para>
        /// 唯一的例外是 <see cref="OperationCanceledException"/>：取消不是失败，
        /// 必须原样穿透，否则调用方无法区分「迁移坏了」与「玩家点了取消」。
        /// </para>
        /// <para>
        /// 过滤条件里的 <c>not OutOfMemoryException and not AccessViolationException</c>
        /// 表示这两类系统性故障不该被包装：它们说明进程状态已不可信，继续按业务逻辑处理无意义。
        /// </para>
        /// <para>
        /// 迁移前后各检查一次取消令牌：迁移函数可能耗时较长（处理大存档），
        /// 期间玩家退出应当能及时中断。
        /// </para>
        /// </remarks>
        private (string Json, SaveEnvelope Envelope) ApplyMigration(
            string json,
            SaveEnvelope original,
            (int ToVersion, Func<string, string> Migrate) migration,
            string slot,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string migratedJson;
            try
            {
                migratedJson = migration.Migrate(json);
            }
            catch (OperationCanceledException)
            {
                // 取消语义必须保持，不能被包装成迁移失败。
                throw;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not AccessViolationException)
            {
                throw new SaveMigrationException(slot, original.SchemaVersion, migration.ToVersion, "The transform threw an exception.", exception);
            }

            cancellationToken.ThrowIfCancellationRequested();
            // 返回 null 是迁移函数的实现错误，必须显式报出，
            // 否则下一步会在解析时空引用。
            if (migratedJson == null)
                throw new SaveMigrationException(slot, original.SchemaVersion, migration.ToVersion, "The transform returned null.");

            try
            {
                var migrated = ParseEnvelope(migratedJson, slot);
                // 迁移必须真的把版本推到声明的目标：否则循环会卡在同一个版本上，
                // 靠步数上限兜底虽然能终止，但报错信息会非常难懂。
                if (migrated.SchemaVersion != migration.ToVersion)
                    throw new InvalidDataException($"Migration wrote schema {migrated.SchemaVersion} instead of {migration.ToVersion}.");
                // 身份字段不允许被迁移改动（见 ValidateStableEnvelopeFields 的说明）。
                ValidateStableEnvelopeFields(original, migrated, slot);
                return (migratedJson, migrated);
            }
            catch (InvalidDataException exception)
            {
                // 迁移产出非法：包装成迁移异常，让上层能定位到具体是哪一步。
                throw new SaveMigrationException(slot, original.SchemaVersion, migration.ToVersion, "The transformed envelope is invalid.", exception);
            }
        }

        /// <summary>复制一份当前迁移规则表。</summary>
        /// <returns>规则快照。</returns>
        /// <remarks>
        /// 迁移过程可能很长，期间 <see cref="RegisterMigration"/> 可能被调用。
        /// 用快照既避免「边遍历边修改字典」的异常，也保证本次迁移的
        /// 「步数上限」与「可用规则」来自同一时刻，不会自相矛盾。
        /// </remarks>
        private Dictionary<int, (int ToVersion, Func<string, string> Migrate)> SnapshotMigrations()
        {
            lock (_gate)
                return new Dictionary<int, (int, Func<string, string>)>(_migrations);
        }

        /// <summary>
        /// 原子写入：先暂存，再替换，最后清理临时文件。
        /// </summary>
        /// <param name="path">目标文件路径。</param>
        /// <param name="bytes">要写入的完整内容。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>写入完成的任务。</returns>
        /// <remarks>
        /// 这是「崩溃安全」的核心。三步各自的作用：
        /// <list type="number">
        /// <item><see cref="StageWriteAsync"/>：把内容完整写入同目录的临时文件并 fsync 到物理介质。</item>
        /// <item><see cref="CommitStagedWrite"/>：用一次原子操作把临时文件换成目标文件。</item>
        /// <item><see cref="TryDeleteFile"/>：清理失败路径下残留的临时文件。</item>
        /// </list>
        /// <para>
        /// 若在步骤 1 崩溃：目标文件完好，只多一个临时文件（下次写入前会被删除）。
        /// 若在步骤 2 崩溃：文件系统保证「替换」是原子的，目标要么旧要么新。
        /// 因此在任何时刻断电，玩家都不会得到一份半截存档。
        /// </para>
        /// <para>
        /// 取消检查放在步骤 1 与步骤 2 之间：一旦开始替换就必须做完，
        /// 中途放弃会留下「临时文件已删、目标未更新」的中间状态（虽然不致命，但没必要）。
        /// </para>
        /// </remarks>
        private async Task WriteAtomicAsync(string path, byte[] bytes, CancellationToken cancellationToken)
        {
            var temporary = await StageWriteAsync(path, bytes, cancellationToken).ConfigureAwait(false);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                CommitStagedWrite(path, temporary);
            }
            finally
            {
                // 替换成功后临时文件已不存在，这里主要清理失败路径的残留。
                TryDeleteFile(temporary);
            }
        }

        /// <summary>
        /// 写入最新一代备份，并把原有内容轮转到第二代。
        /// </summary>
        /// <param name="slot">槽位名。</param>
        /// <param name="bytes">新备份内容。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>备份完成的任务。</returns>
        /// <remarks>
        /// 轮转顺序是<b>先写旧代、再写新代</b>：这样任何一步失败都不会让「最新的那一份」丢失。
        /// 具体流程：
        /// <list type="number">
        /// <item>把当前第一代读出、重新序列化，写入第二代（旧的第一代被推到第二位置）。</item>
        /// <item>再把新内容写入第一代。</item>
        /// </list>
        /// <para>
        /// 若步骤 2 失败，代码会把第二代还原成轮转前的字节（或删除它，如果之前不存在），
        /// 保证「轮转」这个动作要么完整生效、要么完全没发生。
        /// 这一步是必要的：否则会出现「第一代还是旧的、第二代却已经被覆盖」，
        /// 数据看似没丢，但两个备份变成同一份内容，等于少了一代。
        /// </para>
        /// <para>
        /// 第一代备份若自身已损坏（<see cref="InvalidDataException"/> 或
        /// <see cref="CryptographicException"/>），则跳过轮转，直接用新内容覆盖第一代——
        /// 保留一份坏备份没有任何价值，反而会占用唯一的回退点。
        /// </para>
        /// <para>
        /// 轮转相关的 IO 一律使用 <see cref="CancellationToken.None"/>：
        /// 这属于「一致性修复」动作，中途取消会把备份区留在不一致状态。
        /// 只有最终提交新一代时才响应取消。
        /// </para>
        /// </remarks>
        private async Task WriteNewestBackupAsync(string slot, byte[] bytes, CancellationToken cancellationToken)
        {
            var newestPath = GetBackupPath(slot, 1);
            var olderPath = GetBackupPath(slot, 2);
            // 先把新内容暂存到磁盘，但不提交。这样后面无论走哪条分支，都已有一份可用的成品。
            var newestTemporary = await StageWriteAsync(newestPath, bytes, cancellationToken).ConfigureAwait(false);
            string? olderTemporary = null;
            var rotatedOlder = false;
            try
            {
                if (File.Exists(newestPath))
                {
                    try
                    {
                        // 读并校验当前第一代，确认它值得被保留为第二代。
                        var previous = await ReadValidatedSaveAsync(newestPath, GetBackupMetadataPath(slot, 1), slot, cancellationToken).ConfigureAwait(false);
                        var previousDocument = previous.Document ?? BuildDocument(previous.Envelope);
                        // 先记下第二代原有的字节，用于提交失败时回滚。
                        var olderExisted = File.Exists(olderPath);
                        var olderBytes = olderExisted ? await ReadFileBoundedAsync(olderPath, slot, CancellationToken.None).ConfigureAwait(false) : null;
                        olderTemporary = await StageWriteAsync(olderPath, SerializeDocument(previousDocument), cancellationToken).ConfigureAwait(false);

                        // 提交第二代：此时第二位置上是「原来的第一代」。
                        CommitStagedWrite(olderPath, olderTemporary);
                        olderTemporary = null;
                        rotatedOlder = true;
                        try
                        {
                            // 提交第一代：新内容就位。
                            CommitStagedWrite(newestPath, newestTemporary);
                            newestTemporary = null;
                        }
                        catch (Exception rotationException)
                        {
                            // 新一代提交失败：必须撤销刚才的轮转，否则备份区少了一代。
                            try
                            {
                                if (olderBytes != null)
                                {
                                    // 第二代原本有内容：写回原样。
                                    var rollbackTemporary = await StageWriteAsync(olderPath, olderBytes, CancellationToken.None).ConfigureAwait(false);
                                    try
                                    {
                                        CommitStagedWrite(olderPath, rollbackTemporary);
                                    }
                                    finally
                                    {
                                        TryDeleteFile(rollbackTemporary);
                                    }
                                }
                                else
                                {
                                    // 第二代原本不存在：删掉刚写进去的那份。
                                    DeleteFile(olderPath);
                                }
                            }
                            catch (Exception rollbackException)
                            {
                                // 回滚也失败：两份异常都聚合上报。此时备份区状态不确定，
                                // 调用方需要知道「不仅备份没做成，回滚也没做成」。
                                throw new AggregateException("Backup rotation failed and its older generation could not be restored.", rotationException, rollbackException);
                            }
                            throw;
                        }
                    }
                    catch (Exception exception) when (exception is InvalidDataException or CryptographicException)
                    {
                        // 第一代备份已损坏：跳过轮转，稍后直接用新内容覆盖它。
                        // 这里吞掉异常是安全的，因为「保留一份坏备份」本来就没有价值。
                    }
                }

                if (newestTemporary != null)
                {
                    // 响应取消：走到这里说明轮转已成功或不需要轮转，
                    // 中断只会导致「备份没更新」，不会破坏一致性。
                    cancellationToken.ThrowIfCancellationRequested();
                    CommitStagedWrite(newestPath, newestTemporary);
                    newestTemporary = null;
                }
                // 新布局备份自带元信息，旧的独立 meta 文件已无意义。
                TryDeleteFile(GetBackupMetadataPath(slot, 1));
                if (rotatedOlder)
                    TryDeleteFile(GetBackupMetadataPath(slot, 2));
            }
            finally
            {
                // 两个临时文件都可能因异常路径而未提交，统一清理。
                if (newestTemporary != null)
                    TryDeleteFile(newestTemporary);
                if (olderTemporary != null)
                    TryDeleteFile(olderTemporary);
            }
        }

        /// <summary>把已暂存的文件提交到目标位置。</summary>
        /// <param name="path">目标路径。</param>
        /// <param name="temporary">临时文件路径，必须与目标同目录（同一卷）。</param>
        /// <remarks>
        /// 目标存在时用 <see cref="File.Replace(string, string, string?)"/>：
        /// 它在 Windows 上映射为 <c>ReplaceFile</c>，在 POSIX 上映射为 <c>rename</c>，
        /// 两者都保证「要么旧文件、要么新文件」，不存在中间态。
        /// <para>
        /// 目标不存在时只能 <see cref="File.Move(string, string)"/>：
        /// <c>Replace</c> 要求目标必须存在。此时同样依赖 <c>rename</c> 的原子性。
        /// </para>
        /// <para>
        /// 传 <c>destinationBackupFileName: null</c>：不需要 Replace 附带的备份文件，
        /// 因为备份策略由本类自己管理，多出来的 <c>.bak</c> 只会污染目录。
        /// </para>
        /// </remarks>
        private static void CommitStagedWrite(string path, string temporary)
        {
            if (File.Exists(path))
                File.Replace(temporary, path, destinationBackupFileName: null);
            else
                File.Move(temporary, path);
        }

        /// <summary>
        /// 把字节写入同目录的临时文件，并强制刷到物理介质。
        /// </summary>
        /// <param name="path">最终目标路径（临时文件基于它衍生）。</param>
        /// <param name="bytes">内容。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>临时文件路径。</returns>
        /// <exception cref="SaveSizeLimitException">不在此处抛出，由调用方在序列化阶段负责。</exception>
        /// <remarks>
        /// 临时文件名用 <c>目标名 + GUID + .tmp</c>：
        /// GUID 保证并发写同一目标时不会互相踩（虽然槽位锁已串行化，
        /// 但备份轮转等路径可能交叉）；<c>.tmp</c> 后缀让残留文件一眼可辨。
        /// <para>
        /// <see cref="FileMode.CreateNew"/> 而非 <c>Create</c>：GUID 碰撞时宁可抛异常，
        /// 也不能覆盖别人的文件。
        /// </para>
        /// <para>
        /// <c>Flush(flushToDisk: true)</c> 是崩溃安全的关键一步。前面两次异步 Flush
        /// 只是把托管缓冲交给操作系统，只有这最后一次同步调用才会落盘。
        /// 没有它，崩溃后可能看到一个长度正确但内容全零的文件——
        /// 原子替换保证了「名字指向新文件」，但没保证「新文件的内容真的在磁盘上」。
        /// </para>
        /// <para>
        /// 写入完成后立刻再检查一次取消：若此时已被取消，就在暂存阶段直接放弃，
        /// 不进入提交环节，从而完全不触碰目标文件。
        /// </para>
        /// </remarks>
        private async Task<string> StageWriteAsync(string path, byte[] bytes, CancellationToken cancellationToken)
        {
            var directory = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(directory);
            var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                // useAsync: true 让 WriteAsync 真正走异步 IO，而不是在线程池里同步阻塞。
                // FileShare.None 表示独占：期间任何其它进程都读不到这个半成品。
                await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
                {
                    await stream.WriteAsync(bytes, 0, bytes.Length, cancellationToken).ConfigureAwait(false);
                    await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                    // 同步落盘：这一步不可省略，也不可异步化（.NET 没有异步的 fsync）。
                    stream.Flush(flushToDisk: true);
                }
                cancellationToken.ThrowIfCancellationRequested();
                return temporary;
            }
            catch
            {
                // 任何失败都要清掉半成品，否则目录里会积累一堆无主的 .tmp 文件。
                TryDeleteFile(temporary);
                throw;
            }
        }

        /// <summary>带大小上限的异步整文件读取。</summary>
        /// <param name="path">文件路径。</param>
        /// <param name="slot">槽位名，用于异常信息。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>完整字节。</returns>
        /// <exception cref="SaveSizeLimitException">文件超过上限。</exception>
        /// <remarks>
        /// 做了<b>两重</b>上限检查：
        /// <list type="bullet">
        /// <item>打开后先看 <c>Length</c>：绝大多数情况在这里就能拒绝，避免分配大缓冲。</item>
        /// <item>循环里再按累计长度判断：防止文件在读取过程中被其它进程追加（TOCTOU）。</item>
        /// </list>
        /// <para>
        /// 用固定大小缓冲循环读而不是一次 <c>ReadAsync</c> 读完：
        /// 单次读调用不保证填满缓冲区，循环是唯一正确的写法；
        /// 同时也能在读到一半时因超限及时中断。
        /// </para>
        /// </remarks>
        private async Task<byte[]> ReadFileBoundedAsync(string path, string slot, CancellationToken cancellationToken)
        {
            // FileShare.Read 允许其它读者共享，但不允许写入者（避免读到正在被替换的内容）。
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
            if (stream.Length > _maxFileBytes)
                throw new SaveSizeLimitException(slot, _maxFileBytes, stream.Length);

            using var output = new MemoryStream();
            var buffer = new byte[CopyBufferSize];
            while (true)
            {
                var read = await stream.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false);
                // 读到 0 字节表示文件结束。
                if (read == 0)
                    break;
                // 二次上限检查：应对读取期间文件被增大的情况。
                if (output.Length + read > _maxFileBytes)
                    throw new SaveSizeLimitException(slot, _maxFileBytes, output.Length + read);
                output.Write(buffer, 0, read);
            }
            return output.ToArray();
        }

        /// <summary>严格 UTF-8 解码，失败时转成 <see cref="InvalidDataException"/>。</summary>
        /// <param name="bytes">字节。</param>
        /// <param name="slot">槽位名，用于错误信息（可为空串表示「与槽位无关」）。</param>
        /// <param name="part">出错部分的名称（document/metadata/payload），便于定位。</param>
        /// <returns>解码后的字符串。</returns>
        /// <exception cref="InvalidDataException">含非法 UTF-8 字节序列。</exception>
        /// <remarks>
        /// 把 <see cref="DecoderFallbackException"/> 转成数据异常，
        /// 是为了让「存档文件不是有效 UTF-8」统一表现为「数据损坏」，
        /// 而不是一个含义模糊的编码异常。
        /// </remarks>
        private static string DecodeUtf8(byte[] bytes, string slot, string part)
        {
            try
            {
                return StrictUtf8.GetString(bytes);
            }
            catch (DecoderFallbackException exception)
            {
                throw new InvalidDataException($"Save slot '{slot}' has invalid UTF-8 in its {part}.", exception);
            }
        }

        /// <summary>删除文件（不存在则忽略），异常向上传播。</summary>
        /// <param name="path">文件路径。</param>
        /// <remarks>
        /// 与 <see cref="TryDeleteFile"/> 分开：<see cref="Delete"/> 这类「用户明确要求删除」
        /// 的路径必须让失败可见，否则会造成「以为删了其实还在」的隐私问题。
        /// </remarks>
        private static void DeleteFile(string path)
        {
            if (File.Exists(path))
                File.Delete(path);
        }

        /// <summary>尽力删除文件，吞掉 IO 与权限异常。</summary>
        /// <param name="path">文件路径。</param>
        /// <remarks>
        /// 用于清理临时文件、陈旧元信息等「删不掉也不影响正确性」的场景。
        /// 这些位置抛异常只会让主流程失败，却解决不了任何问题。
        /// </remarks>
        private static void TryDeleteFile(string path)
        {
            try
            {
                DeleteFile(path);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        /// <summary>计算 SHA-256 并输出小写十六进制串。</summary>
        /// <param name="payload">字节数组。</param>
        /// <returns>64 字符十六进制哈希。</returns>
        /// <remarks>
        /// 手工拼十六进制（而不是 <see cref="BitConverter"/> + 去横线 + 转小写）：
        /// 一次分配、无中间字符串，且输出格式与清单工具保持一致的小写形式，
        /// 便于直接做字符串比较。
        /// <para>
        /// 「每字节固定两位」（<c>x2</c>）很重要：用 <c>x</c> 会让 0x05 变成 "5"，
        /// 导致哈希长度不定，比较逻辑全错。
        /// </para>
        /// </remarks>
        private static string ComputeSha256(byte[] payload)
        {
            using var algorithm = SHA256.Create();
            var hash = algorithm.ComputeHash(payload);
            var builder = new StringBuilder(hash.Length * 2);
            foreach (var value in hash)
                builder.Append(value.ToString("x2"));
            return builder.ToString();
        }

        /// <summary>主数据文件路径：<c>&lt;root&gt;/&lt;slot&gt;.json</c>。</summary>
        /// <param name="slot">槽位名（已通过白名单校验）。</param>
        /// <returns>绝对路径。</returns>
        private string GetDataPath(string slot) => Path.Combine(SaveRoot, $"{slot}.json");

        /// <summary>旧布局元信息文件路径：<c>&lt;root&gt;/&lt;slot&gt;.meta.json</c>。</summary>
        /// <param name="slot">槽位名。</param>
        /// <returns>绝对路径。</returns>
        /// <remarks>
        /// 当前格式不再写这个文件，仅用于读取历史存档与清理残留。
        /// </remarks>
        private string GetMetadataPath(string slot) => Path.Combine(SaveRoot, $"{slot}.meta.json");

        /// <summary>第 N 代备份数据路径：<c>&lt;root&gt;/Backups/&lt;slot&gt;/&lt;N&gt;.json</c>。</summary>
        /// <param name="slot">槽位名。</param>
        /// <param name="generation">代数（1 为最新）。</param>
        /// <returns>绝对路径。</returns>
        private string GetBackupPath(string slot, int generation) => Path.Combine(SaveRoot, "Backups", slot, $"{generation}.json");

        /// <summary>第 N 代备份的旧布局元信息路径；仅用于清理。</summary>
        /// <param name="slot">槽位名。</param>
        /// <param name="generation">代数。</param>
        /// <returns>绝对路径。</returns>
        private string GetBackupMetadataPath(string slot, int generation) => Path.Combine(SaveRoot, "Backups", slot, $"{generation}.meta.json");

        /// <summary>旧布局备份数据路径：<c>&lt;root&gt;/Backups/&lt;slot&gt;.json</c>。</summary>
        /// <param name="slot">槽位名。</param>
        /// <returns>绝对路径。</returns>
        /// <remarks>
        /// 旧布局把所有槽位的备份平铺在 <c>Backups/</c> 下，与新布局的
        /// 「每槽位一个子目录」不同。保留读取能力是为了让老玩家能恢复进度。
        /// </remarks>
        private string GetLegacyBackupDataPath(string slot) => Path.Combine(SaveRoot, "Backups", $"{slot}.json");

        /// <summary>旧布局备份的元信息路径；仅用于读取与清理。</summary>
        /// <param name="slot">槽位名。</param>
        /// <returns>绝对路径。</returns>
        private string GetLegacyBackupMetadataPath(string slot) => Path.Combine(SaveRoot, "Backups", $"{slot}.meta.json");

        /// <summary>校验槽位名，非法则抛异常。</summary>
        /// <param name="slot">槽位名。</param>
        /// <exception cref="ArgumentException">不满足 <see cref="IsValidSlotName"/>。</exception>
        /// <remarks>
        /// 所有对外方法的第一行都是它。槽位名会被拼进文件路径，
        /// 这是唯一能阻止 <c>../</c> 穿越与系统保留设备名（CON、NUL、COM1…）的关口。
        /// </remarks>
        private static void ValidateSlot(string slot)
        {
            if (!IsValidSlotName(slot))
                throw new ArgumentException("Save slots must contain 1-64 portable letters, digits, dots, underscores or hyphens.", nameof(slot));
        }

        /// <summary>判断槽位名是否合法。</summary>
        /// <param name="slot">槽位名。</param>
        /// <returns>合法返回 <c>true</c>。</returns>
        /// <remarks>
        /// 四道检查，缺一不可：
        /// <list type="number">
        /// <item>正则白名单：只允许可移植的文件名字符，1–64 长度。</item>
        /// <item>拒绝 <c>.</c> / <c>..</c>：它们会让路径指向目录自身或父级。</item>
        /// <item>拒绝以 <c>.</c> 结尾：Windows 会自动去掉结尾的点，导致 <c>"a."</c> 与 <c>"a"</c> 指向同一文件。</item>
        /// <item>拒绝 <c>.meta</c> 结尾与系统保留名：前者会与元信息文件混淆，后者在 Windows 上无法创建。</item>
        /// </list>
        /// </remarks>
        private static bool IsValidSlotName(string slot)
            => !string.IsNullOrEmpty(slot)
                && SlotPattern.IsMatch(slot)
                && slot is not "." and not ".."
                && !slot.EndsWith(".", StringComparison.Ordinal)
                && !slot.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)
                && !IsReservedSlotName(slot);

        /// <summary>判断是否为 Windows 系统保留设备名。</summary>
        /// <param name="slot">槽位名。</param>
        /// <returns>是保留名返回 <c>true</c>。</returns>
        /// <remarks>
        /// Windows 上 <c>CON.json</c>、<c>NUL.json</c> 这类名字无法创建（会被解释为设备），
        /// 在别的平台上又能创建——于是同一份存档代码在不同平台行为不同，极难排查。
        /// 统一禁掉最省事。
        /// <para>
        /// 只看第一个点之前的部分：<c>NUL.txt</c> 与 <c>NUL</c> 一样是设备名。
        /// 因此取分隔符前的主干再转大写作比较。
        /// </para>
        /// <para>
        /// COM/LPT 只禁 <c>COM1</c>–<c>COM9</c>（四位长度判断）：
        /// 从 Windows 10 起 <c>COM10</c> 以上可以作为普通文件名，不必过度限制。
        /// </para>
        /// </remarks>
        private static bool IsReservedSlotName(string slot)
        {
            var separator = slot.IndexOf('.');
            var baseName = (separator < 0 ? slot : slot.Substring(0, separator)).ToUpperInvariant();
            return baseName is "CON" or "PRN" or "AUX" or "NUL"
                || (baseName.Length == 4
                    && (baseName.StartsWith("COM", StringComparison.Ordinal) || baseName.StartsWith("LPT", StringComparison.Ordinal))
                    && baseName[3] is >= '1' and <= '9');
        }

        /// <summary>置位释放标记并取消所有进行中的操作。</summary>
        /// <remarks>
        /// 标记与取消分两步：先在锁内完成「是否首次释放」的判断（幂等），
        /// 再在锁外取消。取消会同步触发大量回调，放在锁内极易造成死锁。
        /// <para>
        /// <see cref="ObjectDisposedException"/> 的捕获是必要的：
        /// <see cref="Dispose"/> 可能被调用两次，第二次时 <c>_shutdownCts</c> 已被销毁，
        /// 此时「已经取消过了」，静默忽略即可。
        /// </para>
        /// </remarks>
        private void RequestDisposal()
        {
            lock (_gate)
            {
                if (_disposeRequested)
                    return;
                _disposeRequested = true;
            }

            try
            {
                _shutdownCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        /// <summary>
        /// 若已请求释放且没有进行中的操作，则真正清理资源。
        /// </summary>
        /// <remarks>
        /// 这是「延迟释放」的收口点：它会被 <see cref="EndOperation"/>（最后一个操作退出时）
        /// 与 <see cref="Dispose"/> / <see cref="DisposeAsync"/> 共同调用，
        /// 因此无论从哪条路径到达，清理都只会发生一次。
        /// <para>
        /// 三个条件必须同时满足：已请求释放、无进行中操作、尚未清理。
        /// 缺第一条会在仍在使用时销毁资源；缺第二条会在 IO 进行中销毁信号量（崩溃）；
        /// 缺第三条会重复 Dispose。
        /// </para>
        /// <para>
        /// 先在锁内一次性取走所有信号量并清空字典，再在锁外逐个 Dispose：
        /// 这样清理过程不需要持锁，也不会与新来的操作（已被 <c>ThrowIfDisposedCore</c> 拒绝）竞争。
        /// </para>
        /// <para>
        /// 异常不向上抛，而是写进 <see cref="_disposeCompletion"/>：
        /// 因为本方法可能从 <see cref="EndOperation"/> 里被调用，
        /// 在那里抛异常会污染一个完全不相关的业务操作。让 <see cref="DisposeAsync"/>
        /// 的等待者收到异常才是正确的传播路径。
        /// </para>
        /// </remarks>
        private void CleanupIfIdle()
        {
            List<SemaphoreSlim> locks;
            lock (_gate)
            {
                if (!_disposeRequested || _activeOperations != 0 || _resourcesDisposed)
                    return;
                _resourcesDisposed = true;
                locks = _locks.Values.Select(entry => entry.Semaphore).ToList();
                _locks.Clear();
            }

            Exception? failure = null;
            try
            {
                foreach (var slotLock in locks)
                    slotLock.Dispose();
                _shutdownCts.Dispose();
            }
            catch (Exception exception)
            {
                // 记录第一个失败：后续清理可能继续，但结论已经确定。
                failure = exception;
            }

            // 用 Try 而非 Set：并发路径可能已经设置过结果。
            if (failure == null)
                _disposeCompletion.TrySetResult(true);
            else
                _disposeCompletion.TrySetException(failure);
        }

        /// <summary>已请求释放则抛出异常，阻止新操作进入。</summary>
        /// <exception cref="ObjectDisposedException">已请求释放。</exception>
        /// <remarks>
        /// 检查的是 <c>_disposeRequested</c> 而不是 <c>_resourcesDisposed</c>：
        /// 从「请求释放」那一刻起就不该再有新操作，否则会出现
        /// 「资源已清理但操作才开始」的窗口。
        /// </remarks>
        private void ThrowIfDisposedCore()
        {
            if (_disposeRequested)
                throw new ObjectDisposedException(nameof(SaveService));
        }

        /// <summary>创建统一的完成源（异步续延不内联执行）。</summary>
        /// <returns>新的完成源。</returns>
        /// <remarks>
        /// <see cref="TaskCreationOptions.RunContinuationsAsynchronously"/> 防止
        /// <c>SetResult</c> 的调用线程直接执行等待者的续延。若不加，
        /// 释放完成的回调可能在 <see cref="EndOperation"/> 的调用栈上同步执行，
        /// 从而在持锁或敏感状态下运行用户代码，引发死锁。
        /// </remarks>
        private static TaskCompletionSource<bool> NewCompletionSource()
            => new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>操作租约。保证 <see cref="EndOperation"/> 恰好执行一次。</summary>
        private sealed class OperationLease : IDisposable
        {
            /// <summary>所属服务。</summary>
            private readonly SaveService _owner;

            /// <summary>是否已释放（0 = 未释放，1 = 已释放）。用原子操作保证并发安全。</summary>
            private int _disposed;

            /// <summary>构造租约。</summary>
            /// <param name="owner">所属服务。</param>
            public OperationLease(SaveService owner) => _owner = owner;

            /// <summary>结束操作。重复调用无副作用。</summary>
            /// <remarks>
            /// 用 <see cref="Interlocked.Exchange(ref int, int)"/> 而不是 bool 标记：
            /// <c>using</c> 与显式 Dispose 可能同时发生，需要原子性的「仅第一次生效」。
            /// </remarks>
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                    _owner.EndOperation();
            }
        }

        /// <summary>单个槽位的锁条目：一个二值信号量加引用计数。</summary>
        private sealed class SlotLockEntry
        {
            /// <summary>槽位互斥信号量。初值 1、上限 1，即互斥锁语义。</summary>
            public SemaphoreSlim Semaphore { get; } = new(1, 1);

            /// <summary>当前持有或等待该槽位的操作数。归零时条目可从字典移除。</summary>
            public int ReferenceCount { get; set; }
        }

        /// <summary>槽位锁租约。负责在释放时归还信号量并递减引用计数。</summary>
        private sealed class SlotLockLease : IDisposable
        {
            /// <summary>所属服务，用于回调释放逻辑。</summary>
            private readonly SaveService _owner;

            /// <summary>槽位名。</summary>
            private readonly string _slot;

            /// <summary>对应的锁条目。</summary>
            private readonly SlotLockEntry _entry;

            /// <summary>是否真的持有过信号量。等待被取消时为 <c>false</c>，此时不能 Release。</summary>
            private readonly bool _entered;

            /// <summary>是否已释放（0/1，原子操作）。</summary>
            private int _disposed;

            /// <summary>构造租约。</summary>
            /// <param name="owner">所属服务。</param>
            /// <param name="slot">槽位名。</param>
            /// <param name="entry">锁条目。</param>
            /// <param name="entered">是否已持有信号量。</param>
            public SlotLockLease(SaveService owner, string slot, SlotLockEntry entry, bool entered)
            {
                _owner = owner;
                _slot = slot;
                _entry = entry;
                _entered = entered;
            }

            /// <summary>归还槽位锁。重复调用无副作用。</summary>
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                    _owner.ReleaseLockReference(_slot, _entry, _entered);
            }
        }

        /// <summary>
        /// 一次完整校验的结果。把读取过程中的所有中间表示都留住，
        /// 让上层按需使用而不必重复解析。
        /// </summary>
        /// <remarks>
        /// 同时保留 <see cref="Document"/>、<see cref="Payload"/> 与 <see cref="EnvelopeJson"/>：
        /// <list type="bullet">
        /// <item><see cref="Document"/> 非 null 表示是当前格式，备份时可直接复用其载荷字节，
        /// 避免「解密再加密」带来的无谓开销与潜在的格式漂移。</item>
        /// <item><see cref="Payload"/> 是磁盘上的原始字节，用于长度与哈希比对。</item>
        /// <item><see cref="EnvelopeJson"/> 是迁移的输入。</item>
        /// </list>
        /// 用不可变对象而非在方法之间传一堆 out 参数，可读性与安全性都更好。
        /// </remarks>
        private sealed class ValidatedSave
        {
            /// <summary>构造结果。</summary>
            /// <param name="document">单文件文档；旧格式时为 null。</param>
            /// <param name="metadata">元信息。</param>
            /// <param name="payload">原始载荷字节。</param>
            /// <param name="envelopeJson">信封 JSON 文本。</param>
            /// <param name="envelope">信封对象。</param>
            public ValidatedSave(
                SaveFileDocument? document,
                SaveMetadata metadata,
                byte[] payload,
                string envelopeJson,
                SaveEnvelope envelope)
            {
                Document = document;
                Metadata = metadata;
                Payload = payload;
                EnvelopeJson = envelopeJson;
                Envelope = envelope;
            }

            /// <summary>单文件文档；旧两文件布局下为 null。</summary>
            public SaveFileDocument? Document { get; }

            /// <summary>元信息。</summary>
            public SaveMetadata Metadata { get; }

            /// <summary>磁盘上的原始载荷字节（可能已加密）。</summary>
            public byte[] Payload { get; }

            /// <summary>解密后的信封 JSON，作为迁移的输入。</summary>
            public string EnvelopeJson { get; }

            /// <summary>解析后的信封。</summary>
            public SaveEnvelope Envelope { get; }
        }
    }
}
