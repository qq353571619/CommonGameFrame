#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using Frame.Core;
using Frame.Resources;
using UnityEngine.Assemblies;

namespace Frame.UI
{
    /// <summary>
    /// UI 后端工厂注册表：在运行时扫描全部已加载程序集，找出带 <see cref="UIBackendFactoryAttribute"/> 的工厂，
    /// 并按后端种类建立索引。
    /// </summary>
    /// <remarks>
    /// 用「运行时扫描」而不是「编译期静态注册表」，是本包能同时兼容「装了 FairyGUI」与「没装 FairyGUI」两种工程的关键：
    /// FairyGUI 后端整个文件被 <c>#if FAIRYGUI_SDK</c> 包住，没装 SDK 时它根本不存在于任何程序集里，
    /// 扫描自然找不到，于是只有 UGUI 一个候选，不会产生任何编译或运行期错误。
    ///
    /// 扫描结果用 <see cref="Lazy{T}"/> 缓存：反射遍历所有类型开销不小，而配置在进程内不会变，
    /// 重复扫描纯属浪费启动时间。ExecutionAndPublication 保证多线程并发调用时只真正执行一次。
    ///
    /// 已知取舍：热更程序集在扫描之后才加载进来的话，其中的新后端不会被发现。
    /// 这是可接受的 —— 后端属于「启动基础设施」，不该是热更内容。
    /// </remarks>
    public static class UIBackendRegistry
    {
        /// <summary>按需构建的工厂列表。进程内只计算一次。</summary>
        private static readonly Lazy<FactoryRegistration[]> Factories = new(
            () => DiscoverFactories(), LazyThreadSafetyMode.ExecutionAndPublication);

        /// <summary>去重并排序后的可用后端种类列表，同样只计算一次。</summary>
        /// <remarks>
        /// 单独缓存而不是每次从 <see cref="Factories"/> 现算，是因为 <see cref="AvailableBackends"/> 会被 UI 设置面板、
        /// 诊断日志等地方高频读取，而它的内容与工厂列表一样恒定。
        /// 排序是为了让 UI 下拉框的顺序稳定可预期，不受程序集加载顺序影响。
        /// </remarks>
        private static readonly Lazy<IReadOnlyList<UIBackendKind>> Available = new(
            () => Array.AsReadOnly(Factories.Value.Select(entry => entry.Backend).Distinct().OrderBy(backend => backend).ToArray()),
            LazyThreadSafetyMode.ExecutionAndPublication);

        /// <summary>当前工程里实际可用的后端种类，按枚举值升序排列。</summary>
        public static IReadOnlyList<UIBackendKind> AvailableBackends => Available.Value;

        /// <summary>
        /// 读取配置并创建配置中指定的后端。这是 UI 模块启动时的默认入口。
        /// </summary>
        /// <param name="resources">资源服务。</param>
        /// <param name="services">服务解析器，供后端解析自身依赖。</param>
        /// <returns>新建的后端实例，所有权归调用方。</returns>
        /// <exception cref="InvalidOperationException">配置的后端没有对应工厂，或存在多个工厂。</exception>
        public static IUIBackend CreateDefault(IResourceService resources, IServiceResolver services)
        {
            var settings = UIBackendConfiguration.LoadOrDefault();
            return Create(settings.Backend, settings, resources, services);
        }

        /// <summary>
        /// 按后端种类创建实例。
        /// </summary>
        /// <param name="backend">目标后端种类。</param>
        /// <param name="settings">后端配置，不可为 null。</param>
        /// <param name="resources">资源服务。</param>
        /// <param name="services">服务解析器。</param>
        /// <returns>新建的后端实例，所有权归调用方。</returns>
        /// <exception cref="ArgumentNullException"><paramref name="settings"/> 为 null。</exception>
        /// <exception cref="InvalidOperationException">该后端没有工厂，或存在多个工厂。</exception>
        /// <exception cref="ArgumentException">配置内容不合法。</exception>
        /// <remarks>
        /// 「多个工厂」被当作错误而非「取第一个」：两个工厂同时声明同一个后端，
        /// 说明要么有重复实现要么有残留代码，取第一个会让实际行为取决于程序集加载顺序，问题极难复现。
        /// </remarks>
        public static IUIBackend Create(UIBackendKind backend, UIBackendSettings settings, IResourceService resources, IServiceResolver services)
        {
            settings = settings ?? throw new ArgumentNullException(nameof(settings));

            // 先校验再找工厂：配置错了就没必要继续，而且校验异常比「找不到工厂」更能指向真正的问题。
            settings.Validate();
            var matches = Factories.Value.Where(entry => entry.Backend == backend).ToArray();
            if (matches.Length == 0)
                throw new InvalidOperationException($"UI backend '{backend}' is not available. For FairyGUI, install the SDK, reference its assembly and define FAIRYGUI_SDK.");
            if (matches.Length > 1)
                throw new InvalidOperationException($"Multiple UI backend factories were found for '{backend}'.");

            return matches[0].Factory.Create(resources, settings, services);
        }

        /// <summary>
        /// 扫描全部已加载程序集，构建工厂索引。
        /// </summary>
        /// <returns>每个合格工厂一条记录。</returns>
        /// <remarks>
        /// 过滤条件是「非抽象类 + 带特性」：接口与抽象基类无法实例化，必须排除；
        /// 用无参构造（<c>nonPublic: true</c>）实例化，允许工厂把构造函数设为 private，强制外部只能通过注册表获取。
        /// </remarks>
        private static FactoryRegistration[] DiscoverFactories()
            => CurrentAssemblies.GetLoadedAssemblies()
                .SelectMany(GetLoadableTypes)
                .Where(type => type.IsClass && !type.IsAbstract && type.GetCustomAttribute<UIBackendFactoryAttribute>() != null)
                .Select(type => new FactoryRegistration(
                    type.GetCustomAttribute<UIBackendFactoryAttribute>()!.Backend,
                    (IUIBackendFactory)Activator.CreateInstance(type, nonPublic: true)!))
                .ToArray();

        /// <summary>
        /// 安全地取出程序集里的全部类型。
        /// </summary>
        /// <param name="assembly">目标程序集。</param>
        /// <returns>能成功加载的类型集合。</returns>
        /// <remarks>
        /// 必须吞掉 <see cref="ReflectionTypeLoadException"/>：当一个程序集里有部分类型依赖缺失的第三方库时，
        /// <c>GetTypes()</c> 会整体抛异常。若因此让扫描失败，一个无关程序集的缺失就会导致整个 UI 后端不可用。
        /// 这里退化为「能加载多少算多少」，正好符合「找得到就用、找不到就算」的语义。
        /// </remarks>
        private static IEnumerable<Type> GetLoadableTypes(Assembly assembly)
        {
            try
            {
                return assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException exception)
            {
                // Types 数组里对加载失败的项是 null，用 OfType 顺手过滤掉。
                return exception.Types.OfType<Type>();
            }
        }

        /// <summary>一条工厂记录：后端种类 + 已实例化的工厂。</summary>
        /// <remarks>用 struct 避免为几十条记录额外分配堆对象；工厂实例本身仍需在堆上，所以收益有限，但语义更贴切。</remarks>
        private readonly struct FactoryRegistration
        {
            /// <summary>创建一条记录。</summary>
            /// <param name="backend">该工厂负责的后端。</param>
            /// <param name="factory">已实例化的工厂。</param>
            public FactoryRegistration(UIBackendKind backend, IUIBackendFactory factory)
            {
                Backend = backend;
                Factory = factory;
            }

            /// <summary>该工厂负责的后端种类。</summary>
            public UIBackendKind Backend { get; }

            /// <summary>工厂实例。进程内复用，因此工厂实现必须无状态或自行保证线程安全。</summary>
            public IUIBackendFactory Factory { get; }
        }
    }
}
