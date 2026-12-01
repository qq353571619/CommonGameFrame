#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Frame.Config
{
    /// <summary>
    /// 导入上下文：交给导入器的全部输入。构造后不可变。
    /// </summary>
    /// <remarks>
    /// 同时提供 <see cref="JsonText"/>（主文件）与 <see cref="JsonFiles"/>（全部文件）：
    /// 单文件表只用前者；Luban 的 Tables 类需要按名字向多个文件取数据，因此必须能拿到完整字典。
    /// <see cref="TableType"/> 在这里已经是「解析成功」的类型，导入器可以直接 new 或反射调用。
    /// </remarks>
    public sealed class ConfigImportContext
    {
        /// <summary>创建上下文。</summary>
        /// <param name="definition">表定义。</param>
        /// <param name="jsonText">主 JSON 文件的文本。</param>
        /// <param name="jsonFiles">该表声明的全部 JSON 文件（路径 → 文本）。</param>
        /// <exception cref="ArgumentException">表定义里没有可用的类型时抛出。</exception>
        internal ConfigImportContext(
            ConfigTableDefinition definition,
            string jsonText,
            IReadOnlyDictionary<string, string> jsonFiles)
        {
            Definition = definition;

            // 类型必须是已经解析成功的：导入器要拿它 new 实例或反射找方法，null 只会让错误发生在更深的地方。
            TableType = definition.TableType ?? throw new ArgumentException("The table type is invalid.", nameof(definition));
            JsonText = jsonText;
            JsonFiles = jsonFiles;
        }

        /// <summary>表定义（含名字、路径、导入器 id 与类型）。</summary>
        public ConfigTableDefinition Definition { get; }

        /// <summary>已解析的表类型。</summary>
        public Type TableType { get; }

        /// <summary>主 JSON 文本，即 <c>JsonPaths[0]</c> 对应的内容。</summary>
        public string JsonText { get; }

        /// <summary>该表声明的全部 JSON 文本，按路径索引。</summary>
        public IReadOnlyDictionary<string, string> JsonFiles { get; }
    }

    /// <summary>
    /// 配置表导入器：把一份或多份 JSON 文本转换成强类型表对象。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 这一层是「Luban 生成代码」与「配置服务」之间唯一的映射边界：
    /// 服务只保证「JSON 已读进内存、类型已解析、路径已校验」，导入器负责「用什么姿势把这些字节变成对象」。
    /// 因此服务完全不需要引用 Luban 运行时，Luban 换版本也只影响对应的导入器实现。
    /// </para>
    /// <para>
    /// 边界之外的东西（贴图、预制体、音频等资产引用）不属于配置表的职责：
    /// JSON 里只应出现资源键，由业务自行通过资源服务加载。导入器不应尝试在配置阶段加载资产，
    /// 否则配置加载会隐式变成一次大规模资源加载，既慢又容易在热重载时留下悬挂引用。
    /// </para>
    /// </remarks>
    public interface IConfigTableImporter
    {
        /// <summary>导入器标识，必须与清单里的 <c>ImporterId</c> 一致。</summary>
        string Id { get; }

        /// <summary>静态校验：在不加载任何文件的前提下，检查这张表能否被本导入器处理。</summary>
        /// <param name="definition">表定义。</param>
        /// <param name="errors">错误收集表，实现应当往里追加而不是抛异常。</param>
        void Validate(ConfigTableDefinition definition, ICollection<string> errors);

        /// <summary>执行导入。</summary>
        /// <param name="context">导入上下文。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>表实例，类型必须是 <see cref="ConfigImportContext.TableType"/> 或其子类。</returns>
        Task<object> ImportAsync(ConfigImportContext context, CancellationToken cancellationToken);
    }

    /// <summary>内置导入器 id 常量。清单默认使用 <see cref="Luban"/>。</summary>
    public static class ConfigImporterIds
    {
        /// <summary>Luban 生成代码的导入器。对应 <see cref="LubanConfigImporter"/>。</summary>
        public const string Luban = "Luban";
    }
}
