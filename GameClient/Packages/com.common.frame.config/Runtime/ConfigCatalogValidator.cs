#nullable enable

using System;
using System.Collections.Generic;

namespace Frame.Config
{
    /// <summary>
    /// 配置清单校验器：把「编辑器里配的一堆字符串」变成「可信的运行时定义」，或者给出完整的错误清单。
    /// </summary>
    /// <remarks>
    /// 校验分三层：结构层（名字、路径、重复项）、类型层（能否解析出可用的类）、导入器层（是否存在并自检通过）。
    /// 只有三层都通过的表才会进入返回的 <see cref="ConfigCatalogValidationResult.Tables"/>，
    /// 因此加载流程可以假定这些定义一定可用。
    /// </remarks>
    public static class ConfigCatalogValidator
    {
        /// <summary>校验整份清单。</summary>
        /// <param name="catalog">待校验的清单。</param>
        /// <param name="importers">导入器注册表；为 <c>null</c> 时新建一个只含内置导入器的注册表。</param>
        /// <returns>校验结果，包含可用表定义与全部错误。</returns>
        /// <exception cref="ArgumentNullException">清单为 <c>null</c> 时抛出。</exception>
        public static ConfigCatalogValidationResult Validate(ConfigCatalog catalog, ConfigImporterRegistry? importers = null)
        {
            if (catalog == null)
                throw new ArgumentNullException(nameof(catalog));

            // 允许不传注册表：编辑器里的「快速校验」只需要内置导入器即可，不必先装配完整的服务。
            importers ??= new ConfigImporterRegistry();
            var errors = new List<string>();
            var tables = new List<ConfigTableDefinition>();

            // 名字与类型各自去重：同名的两张表在字典里会互相覆盖，同类型的两个实例则会让 GetTable<T> 产生歧义。
            var names = new HashSet<string>(StringComparer.Ordinal);
            var types = new HashSet<Type>();

            // 整个列表为 null 是资源被手改坏的典型症状，单独给一条明确的错误，而不是在后面逐个空引用。
            if (catalog.Tables == null)
            {
                errors.Add("The catalog Tables list is null.");
                return new ConfigCatalogValidationResult(tables, errors);
            }

            for (var index = 0; index < catalog.Tables.Count; index++)
            {
                var descriptor = catalog.Tables[index];

                // 标签用下标而不是名字：名字本身可能就是错的（为空），此时下标是唯一可靠的定位信息。
                var label = $"Table[{index}]";
                if (descriptor == null)
                {
                    // 空条目直接跳过，但记一条错误——它通常来自 Inspector 里误点了「+」号。
                    errors.Add($"{label} is null.");
                    continue;
                }

                // 未启用的表完全跳过校验：允许先占位、后补齐，不阻塞其他表的加载。
                if (!descriptor.Enabled)
                    continue;

                // 记下进入本条目时的错误数：后面用它判断「这张表到目前为止是否干净」，
                // 只有干净的表才值得继续做导入器自检，也才会被加入可用列表。
                var startErrorCount = errors.Count;
                if (string.IsNullOrWhiteSpace(descriptor.Name))
                    errors.Add($"{label} has no name.");

                // HashSet.Add 的返回值同时完成去重与判重，省掉一次 Contains + Add。
                else if (!names.Add(descriptor.Name))
                    errors.Add($"Table name '{descriptor.Name}' is duplicated.");

                // 没有 JSON 路径的表无法加载任何内容，属于结构性错误。
                if (descriptor.JsonPaths == null || descriptor.JsonPaths.Count == 0)
                {
                    errors.Add($"Table '{descriptor.Name}' has no JSON paths.");
                }
                else
                {
                    // 路径集合按 Ordinal 比较：Unity 的资源键区分大小写，这里也必须区分。
                    var paths = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var path in descriptor.JsonPaths)
                    {
                        // 路径合法性在 ConfigPathUtility 里统一判断（空格、反斜杠、冒号、.. 等）。
                        if (!ConfigPathUtility.IsValid(path))
                            errors.Add($"Table '{descriptor.Name}' has invalid JSON path '{path}'.");
                        else if (!paths.Add(path))
                            errors.Add($"Table '{descriptor.Name}' repeats JSON path '{path}'.");
                    }
                }

                // 转成运行时定义会顺带解析类型；解析失败不抛异常，而是让 TableType 为 null，交给下面报错。
                var definition = descriptor.ToDefinition();
                var type = definition.TableType;

                // 类型解析失败：把「类型名 + 程序集名」原样写进错误里，否则用户只知道「找不到」却不知道该改哪一项。
                if (type == null)
                {
                    errors.Add($"Table '{descriptor.Name}' cannot resolve type '{definition.TableTypeName}' in assembly '{definition.TableAssemblyName}'.");
                }

                // 必须是「可实例化的非泛型类」：抽象类/接口/开放泛型都无法 new，导入器必然失败。
                else if (!type.IsClass || type.IsAbstract || type.ContainsGenericParameters)
                {
                    errors.Add($"Table '{descriptor.Name}' type '{type.FullName}' must be a concrete non-generic class.");
                }

                // 同一类型配了两次：GetTable<T> 会返回后写入的那个，另一张表就被静默忽略，属于必须拦下的配置错误。
                else if (!types.Add(type))
                {
                    errors.Add($"Table type '{type.FullName}' is configured more than once.");
                }

                // 没有导入器 id 的表无法决定「谁来解析 JSON」。
                if (string.IsNullOrWhiteSpace(definition.ImporterId))
                {
                    errors.Add($"Table '{descriptor.Name}' has no importer id.");
                }

                // 导入器必须已注册，或能通过 ImporterTypeName 动态创建；TryResolve 内部会做类型与 id 的一致性校验。
                else if (!importers.TryResolve(definition, out var importer))
                {
                    errors.Add($"Table '{descriptor.Name}' references unknown importer '{definition.ImporterId}'.");
                }

                // 只有前面三层都干净时才让导入器自检：否则它拿到的定义本身就不完整，自检结论没有意义。
                else if (errors.Count == startErrorCount)
                {
                    // 导入器自检可能抛异常（例如反射构造失败），这里必须兜住并转成一条错误，否则整份清单校验会中断。
                    try
                    {
                        importer.Validate(definition, errors);
                    }
                    catch (Exception exception)
                    {
                        errors.Add($"Importer '{definition.ImporterId}' failed validation for table '{descriptor.Name}': {exception.Message}");
                    }
                }

                // 整条都干净才收进可用列表：加载流程据此完全跳过防御性检查。
                if (errors.Count == startErrorCount)
                    tables.Add(definition);
            }

            return new ConfigCatalogValidationResult(tables, errors);
        }
    }
}
