#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

namespace Frame.Config
{
    /// <summary>
    /// 导入器注册表：id → 导入器实例。线程安全，允许在加载过程中注册。
    /// </summary>
    /// <remarks>
    /// 「自定义导入器」存在的意义在于：Luban 生成代码的形态随版本变化很大（有的版本提供
    /// <c>LoadFromJson</c>，有的只有字符串构造函数，有的要求传入 <c>Func&lt;string, JSONNode&gt;</c>），
    /// 也可能项目根本不用 Luban。把「JSON → 对象」这一步抽象成接口，
    /// 配置服务就不必知道任何具体格式，新增格式只需要注册一个新的导入器。
    /// </remarks>
    public sealed class ConfigImporterRegistry
    {
        /// <summary>保护字典的锁。注册与解析都可能来自不同线程（例如后台热重载）。</summary>
        private readonly object _gate = new();

        /// <summary>id → 导入器。Ordinal 比较，id 大小写敏感。</summary>
        private readonly Dictionary<string, IConfigTableImporter> _importers = new(StringComparer.Ordinal);

        /// <summary>创建注册表，并内置 Luban 导入器——绝大多数项目只需要这一种。</summary>
        public ConfigImporterRegistry()
        {
            Register(new LubanConfigImporter());
        }

        /// <summary>创建注册表并注册一批附加导入器。</summary>
        /// <param name="importers">要额外注册的导入器。</param>
        /// <exception cref="ArgumentNullException">集合为 <c>null</c> 时抛出。</exception>
        /// <exception cref="InvalidOperationException">id 与已注册项冲突时抛出。</exception>
        /// <remarks>
        /// 先调用无参构造函数确保 Luban 导入器在位，再叠加自定义项：
        /// 这样即便调用方漏传，配置清单里的默认 Luban 表也不会因为「导入器未注册」而校验失败。
        /// </remarks>
        public ConfigImporterRegistry(IEnumerable<IConfigTableImporter> importers)
            : this()
        {
            if (importers == null)
                throw new ArgumentNullException(nameof(importers));

            foreach (var importer in importers)
                Register(importer);
        }

        /// <summary>已注册的全部导入器 id。返回的是快照数组，遍历期间注册不会影响它。</summary>
        public IReadOnlyCollection<string> ImporterIds
        {
            get
            {
                lock (_gate)
                    return _importers.Keys.ToArray();
            }
        }

        /// <summary>注册一个导入器。</summary>
        /// <param name="importer">导入器实例。</param>
        /// <exception cref="ArgumentNullException">导入器为 <c>null</c> 时抛出。</exception>
        /// <exception cref="ArgumentException">id 为空时抛出。</exception>
        /// <exception cref="InvalidOperationException">id 已被注册时抛出。</exception>
        /// <remarks>
        /// 重复 id 直接抛而不是覆盖：两个导入器抢同一个 id 一定是配置或初始化顺序出了问题，
        /// 静默覆盖会表现为「解析结果莫名其妙变了」，非常难排查。
        /// </remarks>
        public void Register(IConfigTableImporter importer)
        {
            if (importer == null)
                throw new ArgumentNullException(nameof(importer));
            if (string.IsNullOrWhiteSpace(importer.Id))
                throw new ArgumentException("An importer id cannot be empty.", nameof(importer));

            // 检查与写入在同一把锁内完成，避免两个线程同时通过「不存在」判断后互相覆盖。
            lock (_gate)
            {
                if (!_importers.TryAdd(importer.Id, importer))
                    throw new InvalidOperationException($"Config importer '{importer.Id}' is already registered.");
            }
        }

        /// <summary>按 id 尝试取导入器。</summary>
        /// <param name="id">导入器 id。</param>
        /// <param name="importer">取到的导入器；未注册时为 <c>null</c>。</param>
        /// <returns>是否存在该 id。</returns>
        public bool TryGet(string id, out IConfigTableImporter importer)
        {
            lock (_gate)
                return _importers.TryGetValue(id, out importer!);
        }

        /// <summary>按 id 取导入器。</summary>
        /// <param name="id">导入器 id。</param>
        /// <returns>导入器实例。</returns>
        /// <exception cref="InvalidOperationException">未注册时抛出。</exception>
        public IConfigTableImporter Resolve(string id)
            => TryGet(id, out var importer)
                ? importer
                : throw new InvalidOperationException($"Config importer '{id}' is not registered.");

        /// <summary>
        /// 按表定义解析导入器：先按 id 查表，查不到再用定义里的类型名动态创建一个。
        /// </summary>
        /// <param name="definition">表定义。</param>
        /// <param name="importer">解析到的导入器。</param>
        /// <returns>是否解析成功。</returns>
        /// <exception cref="InvalidOperationException">类型不可用、无法构造或 id 不匹配时抛出。</exception>
        /// <remarks>
        /// 动态创建路径让「不想改初始化代码」的项目也能用自定义导入器：
        /// 只要在清单里填写类型名，第一次用到时就会自动实例化并注册，后续走缓存。
        /// 注意这里返回 <c>false</c> 表示「配置里根本没提供类型名」，属于「没有这个导入器」；
        /// 而提供了类型名却创建失败则抛异常——那是配置错误，不该被当成「未注册」静默忽略。
        /// </remarks>
        public bool TryResolve(ConfigTableDefinition definition, out IConfigTableImporter importer)
        {
            // 已注册过就直接返回，这是热路径：每张表每次加载都会走一次。
            if (TryGet(definition.ImporterId, out importer))
                return true;

            // 没给类型名 = 既没注册也没法创建，交给调用方（校验器）决定是报「未注册」还是忽略。
            if (string.IsNullOrWhiteSpace(definition.ImporterTypeName))
                return false;

            // 解析失败时 type 为 null（ConfigTypeUtility 不抛异常），下面统一报错。
            var type = ConfigTypeUtility.ResolveType(definition.ImporterTypeName, definition.ImporterAssemblyName);

            // 必须是非抽象类且实现了接口，否则实例化出来的东西根本不能当导入器用。
            if (type == null || !type.IsClass || type.IsAbstract || !typeof(IConfigTableImporter).IsAssignableFrom(type))
                throw new InvalidOperationException($"Table '{definition.Name}' cannot resolve a concrete IConfigTableImporter type '{definition.ImporterTypeName}' in assembly '{definition.ImporterAssemblyName}'.");

            // 用 Activator 而不是 DI：导入器是无状态工具，不依赖容器，也不该把容器拖进这个层次。
            var instance = Activator.CreateInstance(type) as IConfigTableImporter
                ?? throw new InvalidOperationException($"Importer type '{type.FullName}' requires a public parameterless constructor.");

            // 校验 id 一致性：清单里写 id="Foo" 却指向一个 Id="Bar" 的类型，说明配置抄错了，
            // 若不拦下，注册进去的 id 与表引用的 id 会永远对不上，表现为「明明创建成功了却还是找不到导入器」。
            if (!string.Equals(instance.Id, definition.ImporterId, StringComparison.Ordinal))
                throw new InvalidOperationException($"Configured importer id '{definition.ImporterId}' does not match '{type.FullName}.Id' ('{instance.Id}').");

            // 注册后即可被其他使用同一 id 的表复用，避免每张表都反射创建一次。
            Register(instance);
            importer = instance;
            return true;
        }

        /// <summary>按表定义取导入器，取不到时抛异常。</summary>
        /// <param name="definition">表定义。</param>
        /// <returns>导入器实例。</returns>
        /// <exception cref="InvalidOperationException">未注册且无法创建时抛出。</exception>
        public IConfigTableImporter Resolve(ConfigTableDefinition definition)
            => TryResolve(definition, out var importer)
                ? importer
                : throw new InvalidOperationException($"Config importer '{definition.ImporterId}' is not registered or configured for table '{definition.Name}'.");
    }
}
