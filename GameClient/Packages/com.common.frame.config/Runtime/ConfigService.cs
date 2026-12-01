#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Frame.Resources;
using UnityEngine;

namespace Frame.Config
{
    /// <summary>
    /// 配置服务的只读查询契约。业务层只依赖它，便于测试时替换成固定数据。
    /// </summary>
    /// <remarks>
    /// 注意这里没有「重载配置」的方法：重载是通过再次调用 <see cref="LoadAsync"/> 完成的，
    /// 内部会整体替换快照。这样调用方只有一条路径，不需要区分「首次加载」与「热重载」。
    /// </remarks>
    public interface IConfigService
    {
        /// <summary>是否已经完成过一次加载。加载失败时为 <c>false</c>。</summary>
        bool IsLoaded { get; }

        /// <summary>当前快照里的表数量。</summary>
        int LoadedTableCount { get; }

        /// <summary>当前快照里所有表的名字。来自不可变快照，可以安全遍历。</summary>
        IReadOnlyCollection<string> TableNames { get; }

        /// <summary>加载（或重新加载）全部配置表。</summary>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>加载完成的任务。</returns>
        Task LoadAsync(CancellationToken cancellationToken = default);

        /// <summary>按类型取表。</summary>
        /// <typeparam name="T">表类型（通常是 Luban 生成的强类型表类）。</typeparam>
        /// <returns>表实例。</returns>
        T GetTable<T>() where T : class;

        /// <summary>按类型尝试取表，不抛异常。</summary>
        /// <typeparam name="T">表类型。</typeparam>
        /// <param name="table">取到的表；失败时为 <c>null</c>。</param>
        /// <returns>是否存在该类型的表。</returns>
        bool TryGetTable<T>(out T? table) where T : class;

        /// <summary>按表名取表，返回 <c>object</c>。用于工具与调试面板这类不掌握具体类型的场景。</summary>
        /// <param name="name">表名。</param>
        /// <returns>表实例。</returns>
        object GetTable(string name);
    }

    /// <summary>
    /// 配置加载失败时抛出。异常里带上表名，便于定位是清单里的哪一条出了问题。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="InvalidOperationException"/> 区分开：业务代码可以用「是否 ConfigLoadException」
    /// 判断这属于「配置内容有问题」还是「调用方式错了」。
    /// </remarks>
    public sealed class ConfigLoadException : Exception
    {
        /// <summary>创建异常实例。</summary>
        /// <param name="message">错误描述。</param>
        /// <param name="innerException">底层原因（JSON 加载失败、导入器抛错等）。</param>
        /// <param name="tableName">出问题的表名；不针对具体表时为 <c>null</c>。</param>
        public ConfigLoadException(string message, Exception? innerException = null, string? tableName = null)
            : base(message, innerException)
        {
            TableName = tableName;
        }

        /// <summary>出问题的表名；与具体表无关时为 <c>null</c>（例如清单整体校验失败）。</summary>
        public string? TableName { get; }
    }

    /// <summary>
    /// 配置服务的实现：读取清单 → 校验 → 加载 JSON → 交给导入器转成强类型表 → 原子替换快照。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 原子快照替换：所有表先装配进一个新的 <see cref="ConfigSnapshot"/>，全部成功后才用一次赋值
    /// 替换 <see cref="_snapshot"/>。因此 <see cref="GetTable{T}"/> 永远只会看到「旧的完整集合」或
    /// 「新的完整集合」，不会看到加载到一半、缺了几张表的中间状态。
    /// </para>
    /// <para>
    /// 热重载的引用失效：快照替换后，之前从 <see cref="GetTable{T}"/> 拿到的表实例就变成「上一代」了，
    /// 它们不会被回收，但也不会再被服务返回。调用方如果长期缓存表引用（例如静态字段），
    /// 热重载后就会一直读旧数据；正确做法是每次用时重新 <see cref="GetTable{T}"/>，
    /// 或监听热重载完成事件后主动清理缓存。
    /// </para>
    /// <para>
    /// 并发：加载由 <see cref="_gate"/> 串行化，重复调用只会排队执行而不是并行装配。
    /// 读取路径完全无锁（快照赋值是引用写入），因此查询不会因为加载而阻塞。
    /// </para>
    /// </remarks>
    public sealed class ConfigService : IConfigService, IDisposable, IAsyncDisposable
    {
        /// <summary>配置清单。只读，且整个生命周期内不变。</summary>
        private readonly ConfigCatalog _catalog;

        /// <summary>资源服务。负责读取 JSON 对应的 <see cref="TextAsset"/>。</summary>
        private readonly IResourceService _resources;

        /// <summary>导入器注册表。按 id 把「JSON 文本」翻译成「强类型表对象」。</summary>
        private readonly ConfigImporterRegistry _importers;

        /// <summary>加载互斥信号量（容量 1）。保证装配过程串行，避免两次加载交错替换快照。</summary>
        private readonly SemaphoreSlim _gate = new(1, 1);

        /// <summary>惰性释放任务。与音频服务一样，保证并发 Dispose 只清理一次。</summary>
        private readonly Lazy<Task> _disposeTask;

        /// <summary>当前快照。初始为「空且未加载」，读取接口在加载前会统一表现为「没有表」。</summary>
        private ConfigSnapshot _snapshot = ConfigSnapshot.Empty;

        /// <summary>释放标记。只在持锁路径里读写。</summary>
        private bool _disposed;

        /// <summary>创建配置服务。</summary>
        /// <param name="catalog">配置清单，不能为空。</param>
        /// <param name="resources">资源服务，不能为空。</param>
        /// <param name="importers">导入器注册表；为 <c>null</c> 时新建一个（只含内置 Luban 导入器）。</param>
        /// <exception cref="ArgumentNullException">清单或资源服务为 <c>null</c> 时抛出。</exception>
        /// <remarks>
        /// 构造函数刻意不校验清单内容：校验发生在 <see cref="LoadAsync"/>，
        /// 这样编辑器里可以先创建服务、再增量修改清单并重试加载，不必每次重建服务。
        /// </remarks>
        public ConfigService(ConfigCatalog catalog, IResourceService resources, ConfigImporterRegistry? importers = null)
        {
            _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
            _resources = resources ?? throw new ArgumentNullException(nameof(resources));
            _importers = importers ?? new ConfigImporterRegistry();

            // 惰性任务 + ExecutionAndPublication：并发 Dispose 时只有一个线程真正执行清理。
            _disposeTask = new Lazy<Task>(DisposeCoreAsync, LazyThreadSafetyMode.ExecutionAndPublication);
        }

        /// <summary>是否已完成加载。读快照字段，无锁。</summary>
        public bool IsLoaded => _snapshot.IsLoaded;

        /// <summary>当前快照里的表数量。</summary>
        public int LoadedTableCount => _snapshot.Count;

        /// <summary>当前快照里的表名集合。快照不可变，因此这个集合可以长期持有并安全遍历。</summary>
        public IReadOnlyCollection<string> TableNames => _snapshot.TableNames;

        /// <summary>注册自定义导入器。必须在 <see cref="LoadAsync"/> 之前调用，否则引用它的表会校验失败。</summary>
        /// <param name="importer">导入器实例。</param>
        public void RegisterImporter(IConfigTableImporter importer)
            => _importers.Register(importer);

        /// <summary>加载或重载全部配置表。重复调用是安全的：每次都会重新装配并整体替换快照。</summary>
        /// <param name="cancellationToken">取消令牌。取消只影响本次装配，旧快照保持不变。</param>
        /// <returns>加载完成的任务。</returns>
        /// <exception cref="ConfigLoadException">清单校验失败，或某张表加载/导入失败时抛出。</exception>
        /// <exception cref="OperationCanceledException">取消令牌被触发时抛出。</exception>
        /// <exception cref="ObjectDisposedException">服务已释放时抛出。</exception>
        /// <remarks>
        /// 失败时旧快照保持不变——这是「要么全成功、要么全不动」的语义。
        /// 因此热重载失败不会让正在运行的游戏突然失去配置，只会让新配置不生效（并抛出异常告知调用方）。
        /// </remarks>
        public async Task LoadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // 先抢加载锁再检查状态：这样「加载中」与「释放中」不会交错，检查结果也不会立刻过期。
            await _gate.WaitAsync(cancellationToken);
            try
            {
                ThrowIfDisposed();
                cancellationToken.ThrowIfCancellationRequested();

                // 校验一次拿全量结果：路径合法性、类型可用性、导入器是否存在，全部在真正加载前拦下。
                var validation = ConfigCatalogValidator.Validate(_catalog, _importers);

                // 校验失败直接抛出，把全部错误拼进消息：一次修完比逐条试错快得多。
                if (!validation.IsValid)
                    throw new ConfigLoadException($"Config catalog is invalid:{Environment.NewLine}- {string.Join($"{Environment.NewLine}- ", validation.Errors)}");

                var jsonFiles = new Dictionary<string, string>(StringComparer.Ordinal);

                // 逐表逐路径收集 JSON 文本。用字典按路径去重，多张表共享同一份 JSON 时只读一次。
                foreach (var definition in validation.Tables)
                {
                    foreach (var path in definition.JsonPaths)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        // 同路径已被别的表加载过：直接复用文本，避免重复 IO。
                        if (jsonFiles.ContainsKey(path))
                            continue;

                        try
                        {
                            // using 保证 TextAsset 句柄在读完文本后立即归还：文本已经在内存里，句柄不必长期持有。
                            using var handle = await _resources.LoadAssetAsync<TextAsset>(path, cancellationToken);
                            var text = handle.Asset?.text;

                            // 空文本等同于缺失：多半是资源导入出错或路径指到了占位文件。
                            if (string.IsNullOrWhiteSpace(text))
                                throw new InvalidOperationException("The TextAsset is empty.");
                            jsonFiles.Add(path, text);
                        }

                        // 取消要继续向上传播，不能被下面的通用 catch 包成 ConfigLoadException。
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception exception)
                        {
                            // 其他异常统一包装，并带上路径与表名：原始异常里通常只有资源系统的内部错误码。
                            throw new ConfigLoadException($"Failed to load JSON '{path}' for config table '{definition.Name}'.", exception, definition.Name);
                        }
                    }
                }

                // 第二遍才做导入：先把所有 JSON 读齐，避免「读到一半发现文件缺失」导致前面的解析白做。
                var entries = new Dictionary<string, object>(StringComparer.Ordinal);
                var entriesByType = new Dictionary<Type, object>();

                // 每张表按自己的定义挑出需要的文件，导入器只能看到契约里声明的输入。
                foreach (var definition in validation.Tables)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var definitionFiles = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var path in definition.JsonPaths)
                        definitionFiles.Add(path, jsonFiles[path]);

                    // JsonText 取第一条路径的内容作为「主文件」；多文件表（Luban Tables）通过 JsonFiles 访问其余文件。
                    var context = new ConfigImportContext(definition, definitionFiles[definition.JsonPaths[0]], definitionFiles);
                    try
                    {
                        var importer = _importers.Resolve(definition);

                        // 真正的解析交给导入器：不同版本的 Luban 生成代码差异很大，服务本身不假设任何具体格式。
                        var table = await importer.ImportAsync(context, cancellationToken);

                        // 类型必须严格匹配：导入器返回了错误的类型说明配置写错了（例如两个表配了同一个类型名）。
                        if (table == null || !definition.TableType!.IsInstanceOfType(table))
                            throw new InvalidOperationException($"Importer '{definition.ImporterId}' returned '{table?.GetType().FullName ?? "null"}', expected '{definition.TableType!.FullName}'.");

                        // 双索引：按名字供工具查询，按类型供业务强类型调用，两者指向同一个实例。
                        entries.Add(definition.Name, table);
                        entriesByType.Add(definition.TableType!, table);
                    }

                    // 取消要单独放行，理由同上：它是正常控制流，不是加载失败。
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        throw new ConfigLoadException($"Failed to import config table '{definition.Name}' with importer '{definition.ImporterId}'.", exception, definition.Name);
                    }
                }

                // 全部成功后才替换快照：这一行是「原子替换」的全部实现，读取方要么看到旧集合、要么看到新集合。
                _snapshot = new ConfigSnapshot(entries, entriesByType, isLoaded: true);
            }
            finally
            {
                // 无论成功、失败还是取消都要释放信号量，否则后续加载会永久卡住。
                _gate.Release();
            }
        }

        /// <summary>按类型取表，取不到时抛异常。</summary>
        /// <typeparam name="T">表类型。</typeparam>
        /// <returns>表实例。</returns>
        /// <exception cref="ConfigLoadException">该类型的表未加载时抛出。</exception>
        /// <remarks>
        /// 抛 <see cref="ConfigLoadException"/> 而不是 <see cref="KeyNotFoundException"/>：
        /// 这个调用几乎都写在业务初始化里，需要用「配置加载失败」这一种异常类型统一兜住。
        /// </remarks>
        public T GetTable<T>() where T : class
            => TryGetTable<T>(out var table)
                ? table
                : throw new ConfigLoadException($"Config table '{typeof(T).FullName}' is not loaded.");

        /// <summary>按类型尝试取表。</summary>
        /// <typeparam name="T">表类型。</typeparam>
        /// <param name="table">取到的表；不存在时为 <c>null</c>。</param>
        /// <returns>是否存在该类型的表。</returns>
        /// <remarks>
        /// 直接从不可变快照里查：读取路径不加锁，因此可以在任何线程调用。
        /// 但拿到的实例属于「当前这一代」快照，热重载后请重新获取，不要长期缓存。
        /// </remarks>
        public bool TryGetTable<T>(out T? table) where T : class
        {
            var found = _snapshot.TryGetType(typeof(T), out var value);
            table = found ? (T)value! : null;
            return found;
        }

        /// <summary>按表名取表。</summary>
        /// <param name="name">表名。</param>
        /// <returns>表实例。</returns>
        /// <exception cref="ArgumentNullException">表名为 <c>null</c> 时抛出。</exception>
        /// <exception cref="ConfigLoadException">表未加载时抛出。</exception>
        public object GetTable(string name)
        {
            if (name == null)
                throw new ArgumentNullException(nameof(name));
            return _snapshot.TryGetName(name, out var table)
                ? table
                : throw new ConfigLoadException($"Config table '{name}' is not loaded.");
        }

        /// <summary>异步释放。重复调用返回同一个任务。</summary>
        /// <returns>释放完成的任务。</returns>
        public ValueTask DisposeAsync()
            => new(_disposeTask.Value);

        /// <summary>同步释放入口：触发异步清理但不等待（清理本身需要拿到加载锁）。</summary>
        public void Dispose()
            => _ = _disposeTask.Value;

        /// <summary>释放实现：清空快照并销毁信号量。</summary>
        /// <returns>释放完成的任务。</returns>
        /// <remarks>
        /// 先取锁再置位，保证不会在加载进行到一半时把快照清掉、留下半装配状态被读取方看到。
        /// </remarks>
        private async Task DisposeCoreAsync()
        {
            // 这里必须真正等待锁：若加载还在进行，直接清空快照会让它把结果写回一个已释放的服务。
            await _gate.WaitAsync();
            try
            {
                if (_disposed)
                    return;
                _disposed = true;

                // 换成空快照而不是保留旧数据：释放后任何查询都应表现为「没有表」，而不是「有但不能用」。
                _snapshot = ConfigSnapshot.Empty;
            }
            finally
            {
                // 先释放再销毁信号量：顺序反了会让仍在排队的等待者拿到已销毁的信号量。
                _gate.Release();
                _gate.Dispose();
            }
        }

        /// <summary>释放检查。</summary>
        /// <exception cref="ObjectDisposedException">服务已释放时抛出。</exception>
        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(ConfigService));
        }

        /// <summary>
        /// 不可变快照：一次加载产出的全部表，以及两套索引。
        /// </summary>
        /// <remarks>
        /// 「不可变」是这里最关键的约束：构造完成后不再修改任何字段，因此读取方完全不需要加锁，
        /// 而热重载只需要替换引用即可。若改成「就地清空再填充」，读取方就必须加锁，
        /// 且会看到缺表的中间状态——这正是配置系统最典型的线上事故来源。
        /// </remarks>
        private sealed class ConfigSnapshot
        {
            /// <summary>空快照，表示「尚未加载」。所有查询都会失败，但不会抛空引用。</summary>
            internal static readonly ConfigSnapshot Empty = new(
                new Dictionary<string, object>(StringComparer.Ordinal),
                new Dictionary<Type, object>(),
                isLoaded: false);

            /// <summary>创建快照，并把表名列表固化下来。</summary>
            /// <param name="entries">按表名的索引，构造后所有权归本对象。</param>
            /// <param name="entriesByType">按类型的索引，构造后所有权归本对象。</param>
            /// <param name="isLoaded">是否为「已加载」状态。</param>
            internal ConfigSnapshot(Dictionary<string, object> entries, Dictionary<Type, object> entriesByType, bool isLoaded)
            {
                Entries = entries;
                EntriesByType = entriesByType;

                // 表名一次性拍平成数组：调用方（尤其是 UI 列表）会反复遍历，每次重新取 Keys 会产生垃圾。
                TableNames = entries.Keys.ToArray();
                IsLoaded = isLoaded;
            }

            /// <summary>按表名的索引。构造后不再修改。</summary>
            private Dictionary<string, object> Entries { get; }

            /// <summary>按类型的索引。构造后不再修改。</summary>
            private Dictionary<Type, object> EntriesByType { get; }

            /// <summary>是否已完成加载。空快照为 <c>false</c>。</summary>
            internal bool IsLoaded { get; }

            /// <summary>表数量。</summary>
            internal int Count => Entries.Count;

            /// <summary>表名列表（已拍平）。</summary>
            internal IReadOnlyCollection<string> TableNames { get; }

            /// <summary>按名字查表。</summary>
            /// <param name="name">表名。</param>
            /// <param name="table">查到的表；未命中时为 <c>null</c>。</param>
            /// <returns>是否命中。</returns>
            internal bool TryGetName(string name, out object table)
                => Entries.TryGetValue(name, out table!);

            /// <summary>按类型查表。</summary>
            /// <param name="type">表类型。</param>
            /// <param name="table">查到的表；未命中时为 <c>null</c>。</param>
            /// <returns>是否命中。</returns>
            internal bool TryGetType(Type type, out object table)
                => EntriesByType.TryGetValue(type, out table!);
        }
    }
}
