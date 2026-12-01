#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;

namespace Frame.Resources
{
    /// <summary>
    /// 资源后端注册表。通过扫描 <see cref="ResourceProviderFactoryAttribute"/> 发现已编译进来的工厂，
    /// 使「支持哪些后端」在编译期由程序集决定，而不是运行期靠字符串配置。
    /// </summary>
    /// <remarks>
    /// 采用特性 + 反射而非显式注册表，是为了让 Addressables 与 YooAsset 两个后端可以各自独立存在：
    /// 项目只装了其中一个包时，另一个后端对应的程序集根本不存在，显式注册表就得靠宏去裁剪，
    /// 而如今的方案不需要任何条件编译。
    /// 扫描结果用 <see cref="Lazy{T}"/> 缓存：反射遍历所有程序集在移动端要几十毫秒，绝不能每次调用都做。
    /// </remarks>
    public static class ResourceProviderRegistry
    {
        /// <summary>已发现的工厂列表。首次访问时扫描一次并永久缓存（<c>ExecutionAndPublication</c> 保证只执行一次）。</summary>
        private static readonly Lazy<IReadOnlyList<ProviderFactoryRegistration>> Registrations =
            new(DiscoverFactories, LazyThreadSafetyMode.ExecutionAndPublication);

        /// <summary>
        /// 当前已编译进项目的后端列表，按枚举值排序后返回。供编辑器窗口展示与默认后端选择使用。
        /// </summary>
        /// <remarks>
        /// 每次都从缓存结果投影出新数组：调用方可能持有并修改返回值，不能把内部缓存直接暴露出去。
        /// </remarks>
        public static IReadOnlyList<ResourceBackend> AvailableBackends
            => Registrations.Value.Select(entry => entry.Backend).Distinct().OrderBy(backend => backend).ToArray();

        /// <summary>
        /// 按配置创建默认 Provider。这是运行时唯一的创建入口。
        /// </summary>
        /// <returns>创建好的 Provider；若它同时实现了 <see cref="IResourceUpdateProvider"/>，会顺便注入配置副本。</returns>
        /// <exception cref="InvalidOperationException">没有任何可用后端，或同一后端存在多个工厂时抛出。</exception>
        /// <remarks>
        /// 注入的是 <see cref="ResourceUpdateConfig.Clone"/> 而非配置对象本身，
        /// 因为 Provider 持有的是长期引用，而 ScriptableObject 里的字段可能被编辑器在运行期改掉。
        /// </remarks>
        public static IResourceProvider CreateDefault()
        {
            var config = ResourceProviderConfig.Load();
            var backend = config?.Backend ?? SelectDefaultBackend();
            var packageName = config == null || string.IsNullOrWhiteSpace(config.PackageName)
                ? ResourceProviderConfig.DefaultPackageName
                : config.PackageName;
            // 工厂返回的可能是纯加载 Provider（不实现热更接口），此时跳过配置注入。
            var provider = Create(backend, packageName);
            if (provider is IResourceUpdateProvider updateProvider)
                updateProvider.Configure((config?.Update ?? new ResourceUpdateConfig()).Clone());
            return provider;
        }

        /// <summary>
        /// 按后端与包名创建 Provider。
        /// </summary>
        /// <param name="backend">目标后端。</param>
        /// <param name="packageName">资源包名，会先做路径安全校验。</param>
        /// <returns>新建的 Provider 实例。</returns>
        /// <exception cref="ArgumentException">包名非法时抛出。</exception>
        /// <exception cref="InvalidOperationException">该后端没有工厂或存在多个工厂时抛出。</exception>
        /// <remarks>
        /// 校验包名放在最前面：Provider 构造时会用它拼目录，晚于创建再校验就来不及了。
        /// 这里对「多个工厂」采取直接失败而非取第一个，理由见 <see cref="ResourceProviderFactoryAttribute"/>。
        /// </remarks>
        public static IResourceProvider Create(ResourceBackend backend, string packageName)
        {
            ResourceUpdateStateStore.ValidatePackageName(packageName);

            var matches = Registrations.Value.Where(entry => entry.Backend == backend).ToArray();
            if (matches.Length == 0)
                throw new InvalidOperationException($"Resource backend '{backend}' is not available. Select it in Common Frame > Resources and recompile.");
            if (matches.Length > 1)
                throw new InvalidOperationException($"Multiple resource provider factories were found for '{backend}'.");

            return matches[0].Factory.Create(packageName);
        }

        /// <summary>
        /// 在没有配置文件时挑选默认后端。优先级 Addressables &gt; YooAsset。
        /// </summary>
        /// <returns>可用的后端。</returns>
        /// <exception cref="InvalidOperationException">两个后端都没有编译进项目时抛出。</exception>
        /// <remarks>
        /// 固定优先级而不是「随便选一个」：两个后端同时存在时若无序选择，表现会随程序集加载顺序变化，
        /// 表现为「换个机器就跑不起来」，这类问题在 CI 上极难复现。
        /// </remarks>
        private static ResourceBackend SelectDefaultBackend()
        {
            var available = AvailableBackends;
            if (available.Contains(ResourceBackend.Addressables))
                return ResourceBackend.Addressables;
            if (available.Contains(ResourceBackend.YooAsset))
                return ResourceBackend.YooAsset;
            throw new InvalidOperationException("No resource backend is compiled. Select Addressables or YooAsset in Common Frame > Resources.");
        }

        /// <summary>
        /// 扫描所有已加载程序集，找出带工厂特性的类型并按后端分组。
        /// </summary>
        /// <returns>每个后端一条注册记录。</returns>
        /// <exception cref="InvalidOperationException">同一后端出现多个工厂，或工厂类型无法实例化时抛出。</exception>
        /// <remarks>
        /// 只扫描「已加载」程序集：Unity 的托管代码在启动时基本都已加载，热更程序集若在这一步之后才加载，
        /// 需要显式触发 <see cref="Registrations"/> 重建，否则新增后端不会被发现。
        /// </remarks>
        // 用 CurrentAssemblies 而不是 AppDomain.GetAssemblies：后者在 Unity 的增量式编辑器下会包含已卸载的程序集，
        // 反射出类型后拿到的可能是失效的 Type，进而抛出难以理解的异常。
        private static IReadOnlyList<ProviderFactoryRegistration> DiscoverFactories()
            => UnityEngine.Assemblies.CurrentAssemblies.GetLoadedAssemblies()
                .SelectMany(GetLoadableTypes)
                .Where(type => type.IsClass && !type.IsAbstract && type.GetCustomAttribute<ResourceProviderFactoryAttribute>() != null)
                .Select(type => new
                {
                    Type = type,
                    Backend = type.GetCustomAttribute<ResourceProviderFactoryAttribute>()!.Backend
                })
                .GroupBy(entry => entry.Backend)
                .Select(group => CreateFactory(group.Key, group.Select(entry => entry.Type).ToArray()))
                .ToArray();

        /// <summary>把一个后端的候选类型转成注册记录，并完成类型校验与实例化。</summary>
        /// <param name="backend">该组对应的后端。</param>
        /// <param name="types">候选类型，必须恰好一个。</param>
        /// <returns>注册记录。</returns>
        /// <exception cref="InvalidOperationException">类型数量不为 1、未实现工厂接口或无法实例化时抛出。</exception>
        private static ProviderFactoryRegistration CreateFactory(ResourceBackend backend, Type[] types)
        {
            if (types.Length != 1)
                throw new InvalidOperationException($"Multiple resource provider factories were found for '{backend}'.");
            var type = types[0];
            if (!typeof(IResourceProviderFactory).IsAssignableFrom(type))
                throw new InvalidOperationException($"Resource provider factory '{type.FullName}' must implement {nameof(IResourceProviderFactory)}.");
            // nonPublic: true 允许工厂使用私有构造函数（常见于单例式写法）。
            // 这里不 catch 构造函数抛出的异常：工厂构造失败属于致命配置错误，应当尽早暴露。
            var factory = Activator.CreateInstance(type, nonPublic: true) as IResourceProviderFactory;
            if (factory == null)
                throw new InvalidOperationException($"Resource provider factory '{type.FullName}' could not be created.");
            return new ProviderFactoryRegistration(backend, factory);
        }

        /// <summary>后端与其工厂的绑定。用结构体是为了让缓存数组紧凑，且天然不可变。</summary>
        /// <remarks>
        /// 只读结构体避免了外部拿到引用后改动导致缓存被污染。
        /// </remarks>
        private readonly struct ProviderFactoryRegistration
        {
            /// <summary>构造注册记录。</summary>
            /// <param name="backend">后端类型。</param>
            /// <param name="factory">工厂实例。</param>
            public ProviderFactoryRegistration(ResourceBackend backend, IResourceProviderFactory factory)
            {
                Backend = backend;
                Factory = factory;
            }

            /// <summary>该记录对应的后端。</summary>
            public ResourceBackend Backend { get; }
            /// <summary>工厂实例。被全局复用，因此实现必须无状态（线程安全亦由此保证）。</summary>
            public IResourceProviderFactory Factory { get; }
        }

        /// <summary>
        /// 安全地枚举程序集的类型。
        /// </summary>
        /// <param name="assembly">目标程序集。</param>
        /// <returns>能成功加载的类型序列。</returns>
        /// <remarks>
        /// <c>GetTypes</c> 在存在「引用了缺失程序集」的类型时会整体抛 <see cref="ReflectionTypeLoadException"/>，
        /// 连能用的类型都拿不到。这里退化成只取加载成功的部分——
        /// 一个项目里只要有一个可选包缺失就会触发该异常，不兜底整个注册表就彻底失效了。
        /// </remarks>
        private static IEnumerable<Type> GetLoadableTypes(Assembly assembly)
        {
            try
            {
                return assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException exception)
            {
                return exception.Types.OfType<Type>();
            }
        }
    }
}
