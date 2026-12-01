#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace Frame.Config
{
    /// <summary>
    /// 配置表在编辑器里的描述项，直接对应 <see cref="ConfigCatalog"/> 面板上的一行。
    /// </summary>
    /// <remarks>
    /// 这里全部使用「字符串 + 布尔 + 列表」这类 Unity 能序列化的简单类型，
    /// 而不是直接持有 <see cref="Type"/> 或委托：<see cref="UnityEngine.ScriptableObject"/> 的资源文件
    /// 必须能跨域重载（脚本编译）存活，Type/委托在域重载后都会变成空引用。
    /// 真正的类型在运行时由 <see cref="ToDefinition"/> 用字符串反查得到。
    /// </remarks>
    [Serializable]
    public sealed class ConfigTableDescriptor
    {
        /// <summary>表名。既作为面板上的显示名，也是 <see cref="IConfigService.GetTable(string)"/> 的键，必须唯一。</summary>
        public string Name = string.Empty;

        /// <summary>该表依赖的 JSON 资源路径（不含 Assets 前缀、扩展名可省略）。多文件表（Luban 的 Tables）会列多个。</summary>
        public List<string> JsonPaths = new();

        /// <summary>表类型的完整类型名（含命名空间）。运行时由它反查 <see cref="System.Type"/>。</summary>
        public string TableTypeName = string.Empty;

        /// <summary>表类型所在程序集名。留空则只在当前已加载的程序集里查找，配合热更程序集时通常必须显式填写。</summary>
        public string TableAssemblyName = string.Empty;

        /// <summary>导入器标识，默认走内置的 Luban 导入器。自定义导入器需要先注册到 <c>ConfigService</c>。</summary>
        public string ImporterId = ConfigImporterIds.Luban;

        /// <summary>导入器类型的完整名。仅当导入器不在默认注册表里时才需要填写，用于按类型动态创建并注册。</summary>
        public string ImporterTypeName = string.Empty;

        /// <summary>导入器类型所在程序集名。与 <see cref="ImporterTypeName"/> 配合使用。</summary>
        public string ImporterAssemblyName = string.Empty;

        /// <summary>是否启用。关闭后该表会被校验器跳过，既不会加载也不会报错，适合临时屏蔽一张还没接入的表。</summary>
        public bool Enabled = true;

        /// <summary>把编辑器描述转换成运行时定义（同时解析表类型）。校验器与加载流程都只认转换后的定义。</summary>
        /// <returns>运行时定义。<see cref="TableType"/> 可能为 <c>null</c>，表示类型解析失败。</returns>
        internal ConfigTableDefinition ToDefinition()
        {
            // JsonPaths 允许为 null（旧资源或手改的资产），这里统一成空数组，避免后续处处判空。
            var paths = JsonPaths?.ToArray() ?? Array.Empty<string>();
            return new ConfigTableDefinition(
                Name,
                paths,
                TableTypeName,
                TableAssemblyName,
                ImporterId,
                // 类型解析放在最后：即使解析失败也要把定义建出来，好让校验器能报出「哪张表、哪个类型」而不是直接崩。
                ImporterTypeName,
                ImporterAssemblyName,
                ConfigTypeUtility.ResolveType(TableTypeName, TableAssemblyName));
        }
    }

    /// <summary>
    /// 校验通过后的运行时表定义：不可变、已完成类型解析，供加载流程直接消费。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="ConfigTableDescriptor"/> 的区别是「可信」：这里的字段一定经过校验
    /// （路径合法、类型可用、导入器存在），因此加载流程里不需要再做防御性判断。
    /// 构造函数是 internal 的——外部只能通过校验器或 <see cref="ConfigTableDescriptor.ToDefinition"/> 得到实例。
    /// </remarks>
    public sealed class ConfigTableDefinition
    {
        internal ConfigTableDefinition(
            string name,
            IReadOnlyList<string> jsonPaths,
            string tableTypeName,
            string tableAssemblyName,
            string importerId,
            string importerTypeName,
            string importerAssemblyName,
            Type? tableType)
        {
            Name = name;
            JsonPaths = jsonPaths;
            TableTypeName = tableTypeName;
            TableAssemblyName = tableAssemblyName;
            ImporterId = importerId;
            ImporterTypeName = importerTypeName;
            ImporterAssemblyName = importerAssemblyName;
            TableType = tableType;
        }

        /// <summary>表名，唯一。</summary>
        public string Name { get; }

        /// <summary>JSON 资源路径列表，至少一项。</summary>
        public IReadOnlyList<string> JsonPaths { get; }

        /// <summary>表类型名（原始字符串，便于日志里显示人类可读的名字）。</summary>
        public string TableTypeName { get; }

        /// <summary>表类型所在程序集名。</summary>
        public string TableAssemblyName { get; }

        /// <summary>导入器标识。</summary>
        public string ImporterId { get; }

        /// <summary>导入器类型名（可为空）。</summary>
        public string ImporterTypeName { get; }

        /// <summary>导入器所在程序集名（可为空）。</summary>
        public string ImporterAssemblyName { get; }

        /// <summary>已解析的表类型；为 <c>null</c> 表示解析失败，这种定义不会通过校验。</summary>
        public Type? TableType { get; }
    }

    /// <summary>
    /// 配置表清单：一份 <see cref="UnityEngine.ScriptableObject"/> 资产，放在 Resources 下随包发布。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 选 ScriptableObject 而不是 JSON/CSV 清单，是为了三件事：能在 Inspector 里直接编辑、
    /// 能被 Unity 的资源依赖系统跟踪（改了清单会触发重新打包）、以及不依赖任何第三方解析器。
    /// </para>
    /// <para>
    /// 运行时只用 <see cref="Load"/> 从 Resources 读一次，不参与热更：清单描述的是「这个版本里有哪些表」，
    /// 属于构建期事实，运行期不应该变化，否则加载逻辑与包体内容会不一致。
    /// </para>
    /// </remarks>
    [CreateAssetMenu(menuName = "Common Frame/Config Catalog", fileName = "ConfigCatalog")]
    public sealed class ConfigCatalog : ScriptableObject
    {
        /// <summary>Resources 下的资源路径（不含扩展名）。必须与编辑器工具创建资产的位置保持一致。</summary>
        public const string ResourcePath = "ConfigCatalog";

        /// <summary>表描述列表。允许留空——空清单意味着「本版本没有配置表」，加载会成功但表数为 0。</summary>
        public List<ConfigTableDescriptor> Tables = new();

        /// <summary>从 Resources 加载清单。</summary>
        /// <returns>清单资产；项目里没有放置该资产时返回 <c>null</c>。</returns>
        /// <remarks>
        /// 这里用同步加载：清单本身很小，且加载它发生在模块初始化阶段，异步化只会把错误推迟到更晚。
        /// </remarks>
        public static ConfigCatalog? Load()
            => UnityEngine.Resources.Load<ConfigCatalog>(ResourcePath);
    }

    /// <summary>
    /// 校验结果：通过校验的表定义 + 人类可读的错误列表。
    /// </summary>
    /// <remarks>
    /// 校验器不抛异常而是「收集错误」，因为配置错误往往一次出现多条（路径写错、类型改了名、导入器没注册），
    /// 一次性全部报出来比修一条跑一次的体验好得多。
    /// </remarks>
    public sealed class ConfigCatalogValidationResult
    {
        internal ConfigCatalogValidationResult(IReadOnlyList<ConfigTableDefinition> tables, IReadOnlyList<string> errors)
        {
            Tables = tables;
            Errors = errors;
        }

        /// <summary>通过校验、可以参与加载的表定义。错误不为空时这个列表可能只包含部分表。</summary>
        public IReadOnlyList<ConfigTableDefinition> Tables { get; }

        /// <summary>错误描述列表。为空表示校验通过。</summary>
        public IReadOnlyList<string> Errors { get; }

        /// <summary>是否没有任何错误。</summary>
        public bool IsValid => Errors.Count == 0;
    }

    /// <summary>类型解析工具。专门处理「程序集名可能为空」与「类型找不到」这两种常见情况。</summary>
    internal static class ConfigTypeUtility
    {
        /// <summary>按「类型全名 + 程序集名」解析类型。</summary>
        /// <param name="typeName">类型全名；为空时直接返回 <c>null</c>。</param>
        /// <param name="assemblyName">程序集名，可为空。</param>
        /// <returns>解析到的类型；找不到或程序集缺失时返回 <c>null</c>，不抛异常。</returns>
        /// <remarks>
        /// 之所以把 <see cref="Type.GetType(string, bool)"/> 包一层：它内部会抛
        /// <see cref="TypeLoadException"/>、<see cref="FileNotFoundException"/> 等，
        /// 而「配置里写了一个不存在的类型」是本模块的常规输入，不应该让调用方到处写 try。
        /// </remarks>
        internal static Type? ResolveType(string typeName, string assemblyName)
        {
            if (string.IsNullOrWhiteSpace(typeName))
                return null;

            try
            {
                // 组装程序集限定名：只有同时给出程序集名时 Type.GetType 才能跨程序集查找。
                var qualifiedName = string.IsNullOrWhiteSpace(assemblyName)
                    ? typeName
                    : $"{typeName}, {assemblyName}";

                // throwOnError: false —— 找不到就返回 null，让校验器把「哪张表解析失败」汇总到错误列表里。
                return Type.GetType(qualifiedName, throwOnError: false);
            }

            // 只吞这三类「输入问题」；其他异常（例如 OOM）应当继续往上抛，不能被静默掩盖。
            catch (Exception exception) when (exception is ArgumentException or TypeLoadException or FileNotFoundException)
            {
                return null;
            }
        }
    }

    /// <summary>资源路径的合法性校验。规则与 Unity 的 Resources 路径约定一致。</summary>
    internal static class ConfigPathUtility
    {
        /// <summary>判断一个配置里的 JSON 路径是否可用。</summary>
        /// <param name="path">待校验路径，形如 <c>Config/Item</c>。</param>
        /// <returns>合法返回 <c>true</c>。</returns>
        /// <remarks>
        /// 拒绝的情况都是有实际事故背景的：首尾空格会让资源键对不上（人眼看着一样）、
        /// 反斜杠在 Windows 上很自然但 Unity 资源键只认正斜杠、冒号会被当成驱动器或协议前缀、
        /// <c>..</c> 会逃出 Resources 目录。这些错误在运行时只表现为「加载不到」，排查成本很高。
        /// </remarks>
        internal static bool IsValid(string path)
        {
            // 空、首尾带空格、含反斜杠或冒号：一律视为配置错误，不做「帮忙修正」。
            if (string.IsNullOrWhiteSpace(path) || path != path.Trim() || path.Contains('\\') || path.Contains(':'))
                return false;

            // 按段校验：拒绝空段（连续斜杠）、当前目录与上级目录，保证路径只能向下收敛。
            var segments = path.Split('/');
            if (segments.Length == 0)
                return false;

            foreach (var segment in segments)
            {
                if (segment.Length == 0 || segment is "." or "..")
                    return false;
            }

            return true;
        }
    }
}
