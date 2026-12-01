#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine.Scripting;

namespace Frame.Config
{
    /// <summary>
    /// 内置的 Luban 导入器：通过反射适配 Luban 生成表类的几种常见形态。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 支持两种构造方式，按优先级尝试：
    /// 一是「无参构造 + 公有 <c>LoadFromJson(string | 节点类型)</c>」，
    /// 二是「单参构造：接受 JSON 字符串、接受可 <c>Parse(string)</c> 的节点类型、
    /// 或接受 <c>Func&lt;string, 节点类型&gt;</c> 作为多文件加载器」。
    /// </para>
    /// <para>
    /// 为什么全部用反射而不是直接引用 Luban 运行时：生成代码的命名空间与构造函数签名随版本与配置变化，
    /// 直接引用会把包与某个具体版本绑死，且在没有表的项目里也会引入无用依赖。
    /// 代价是错误只能在加载时暴露，所以 <see cref="Validate"/> 会尽量在静态阶段就把「不支持的表类型」指出来。
    /// </para>
    /// <para>
    /// 映射边界：导入器只负责「把 JSON 变成对象」，不解析具体字段语义，也不加载任何资产引用；
    /// 表内的资源键由业务自行解析。这样 Luban 的 schema 变化不会波及框架代码。
    /// </para>
    /// </remarks>
    [Preserve]
    public sealed class LubanConfigImporter : IConfigTableImporter
    {
        /// <summary>查找实例公有成员的标志。生成代码的字段/方法通常是 public 实例成员。</summary>
        private const BindingFlags PublicInstance = BindingFlags.Instance | BindingFlags.Public;

        /// <summary>查找静态公有成员的标志。JSON 节点类型的 Parse/Load/FromJson 都是静态方法。</summary>
        private const BindingFlags PublicStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.FlattenHierarchy;

        /// <summary>导入器标识，固定为 <see cref="ConfigImporterIds.Luban"/>。</summary>
        public string Id => ConfigImporterIds.Luban;

        /// <summary>静态校验：表类型必须能被本导入器构造。</summary>
        /// <param name="definition">表定义。</param>
        /// <param name="errors">错误收集表。</param>
        [Preserve]
        public void Validate(ConfigTableDefinition definition, ICollection<string> errors)
        {
            // 表类型没解析出来，说明清单里的类型名/程序集名写错了，这在结构校验阶段已经报过一次，
            // 这里再报一条是为了让「只做导入器自检」的调用方也能看到原因。
            if (definition.TableType == null)
            {
                errors.Add($"Table '{definition.Name}' has no resolvable Luban type.");
                return;
            }

            // 把支持的三种形态写进错误信息里，用户照着改即可，不必去翻导入器源码。
            if (!Supports(definition.TableType))
            {
                errors.Add($"Luban type '{definition.TableType.FullName}' needs a parameterless constructor with public LoadFromJson, a string/JSON-node constructor, or a Tables(Func<string, JSONNode>) constructor.");
            }
        }

        /// <summary>执行导入。</summary>
        /// <param name="context">导入上下文。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>表实例。</returns>
        /// <remarks>
        /// 整个导入是同步的（JSON 已在内存里，反射调用也是同步的），
        /// 因此直接返回 <see cref="Task.FromResult{TResult}"/>，不为「可能异步」付出状态机开销。
        /// </remarks>
        [Preserve]
        public Task<object> ImportAsync(ConfigImportContext context, CancellationToken cancellationToken)
        {
            // 同步方法也要响应取消：大批量加载时调用方可能已经放弃，没必要继续反射构造。
            cancellationToken.ThrowIfCancellationRequested();

            // 与 Validate 保持同一套判定，避免「校验通过但导入失败」这种自相矛盾的结果。
            if (!Supports(context.TableType))
                throw new InvalidOperationException($"Luban type '{context.TableType.FullName}' is not supported by the built-in importer.");

            try
            {
                return Task.FromResult(Import(context));
            }

            // 反射调用的异常会被包成 TargetInvocationException，直接往上抛会让调用方看到无意义的包装层；
            // 这里拆出内部异常，保留真正的错误信息与堆栈。
            catch (TargetInvocationException exception) when (exception.InnerException != null)
            {
                throw exception.InnerException;
            }
        }

        /// <summary>判断某个类型能否被本导入器处理。</summary>
        /// <param name="type">表类型。</param>
        /// <returns>能处理返回 <c>true</c>。</returns>
        /// <remarks>
        /// 两条路径的顺序与 <see cref="Import"/> 完全一致：先看「无参构造 + LoadFromJson」，
        /// 再看「单参构造」。两处必须同步修改，否则会出现判定与执行不一致。
        /// </remarks>
        private static bool Supports(Type type)
        {
            // 形态一：无参构造 + 单参 LoadFromJson。参数要么是 string，要么是可 Parse 的节点类型。
            var constructor = type.GetConstructor(Type.EmptyTypes);
            var loadMethod = FindLoadMethod(type);
            if (constructor != null && loadMethod != null && IsSupportedLoadParameter(loadMethod.GetParameters()[0].ParameterType))
                return true;

            // 形态二：单参构造。遍历所有公有构造函数，找到第一个参数可识别的即可。
            foreach (var candidate in type.GetConstructors(PublicInstance))
            {
                var parameters = candidate.GetParameters();
                if (parameters.Length != 1)
                    continue;

                var parameterType = parameters[0].ParameterType;

                // 参数是 string：直接把 JSON 文本传进去，这是最直接的形态。
                if (parameterType == typeof(string) || FindParseMethod(parameterType) != null)
                    return true;

                // 参数是 Func<string, TNode>：多文件表（Luban Tables）用它按文件名向外部要数据。
                if (TryGetJsonLoaderType(parameterType, out _))
                    return true;
            }

            return false;
        }

        /// <summary>实际的导入实现：按支持的形态择一构造出表对象。</summary>
        /// <param name="context">导入上下文。</param>
        /// <returns>表实例。</returns>
        /// <exception cref="InvalidOperationException">找不到任何受支持的构造方式时抛出。</exception>
        private static object Import(ConfigImportContext context)
        {
            // 先尝试「无参构造 + LoadFromJson」，与 Supports 的判定顺序保持一致。
            var type = context.TableType;
            var constructor = type.GetConstructor(Type.EmptyTypes);
            var loadMethod = FindLoadMethod(type);

            // 判定成立才走这条路径，否则继续尝试单参构造。
            if (constructor != null && loadMethod != null && IsSupportedLoadParameter(loadMethod.GetParameters()[0].ParameterType))
            {
                // 生成代码里 LoadFromJson 有可能返回新实例（而不是填充 this），因此两种返回值都要接受。
                var table = constructor.Invoke(null);
                var parameterType = loadMethod.GetParameters()[0].ParameterType;

                // 参数是 string 就传原文；否则先把文本解析成该节点类型（如 JSONNode / JObject）。
                var argument = parameterType == typeof(string)
                    ? context.JsonText
                    : ParseJson(parameterType, context.JsonText);

                // 返回 null 或返回了别的类型时，认为方法只是填充了 this，返回构造出来的 table。
                var result = loadMethod.Invoke(table, new[] { argument });
                return result is object returnedTable && type.IsInstanceOfType(returnedTable)
                    ? returnedTable
                    : table;
            }

            // 形态二：逐个尝试单参构造函数。
            foreach (var candidate in type.GetConstructors(PublicInstance))
            {
                var parameters = candidate.GetParameters();
                if (parameters.Length != 1)
                    continue;

                // 取参数类型，按 string → Func<string,TNode> → 可 Parse 节点 的顺序判断。
                var parameterType = parameters[0].ParameterType;
                object argument;
                if (parameterType == typeof(string))
                {
                    argument = context.JsonText;
                }

                // Func<string, TNode>：构造一个加载器委托，让 Luban 在需要时按文件名回调我们。
                else if (TryGetJsonLoaderType(parameterType, out var nodeType))
                {
                    // 加载器持有「本表声明的全部 JSON」，因此 Luban 请求任何已配置的文件都能命中。
                    var loader = new JsonNodeLoader(context.JsonFiles, nodeType);

                    // 先取开放泛型方法，再为具体节点类型做一次 MakeGenericMethod，得到可直接绑定的签名。
                    var typedLoadMethod = typeof(JsonNodeLoader)
                        .GetMethod(nameof(JsonNodeLoader.LoadTyped), PublicInstance)!
                        .MakeGenericMethod(nodeType);

                    // 用 Delegate.CreateDelegate 生成委托，比每次反射调用快，也更符合 Luban 对回调的使用方式。
                    argument = Delegate.CreateDelegate(parameterType, loader, typedLoadMethod);
                }

                // 节点类型自身有静态 Parse/Load/FromJson：直接把主文件文本解析进去。
                else if (FindParseMethod(parameterType) != null)
                {
                    argument = ParseJson(parameterType, context.JsonText);
                }

                // 参数类型无法识别（例如 int、自定义接口），跳过这个构造函数，继续尝试下一个。
                else
                {
                    continue;
                }

                // 走到这里说明构造成功；直接返回，不再尝试其余构造函数。
                return candidate.Invoke(new[] { argument });
            }

            // 所有形态都不匹配：给出明确的失败信息，并指向 Validate 阶段本应报出的问题。
            throw new InvalidOperationException($"No supported Luban JSON constructor or load method was found on '{type.FullName}'.");
        }

        /// <summary>在类型上查找可用的 <c>LoadFromJson</c> 方法。</summary>
        /// <param name="type">表类型。</param>
        /// <returns>可用的方法；没有时返回 <c>null</c>。</returns>
        /// <remarks>
        /// 生成代码可能同时存在多个重载（string、JSONNode、Stream），这里只挑参数类型能被我们构造的那一个。
        /// </remarks>
        private static MethodInfo? FindLoadMethod(Type type)
        {
            // 先按名字与参数个数筛一遍，再按参数类型确认可用性，避免对每个重载都做反射解析。
            var methods = type.GetMethods(PublicInstance)
                .Where(method => method.Name == "LoadFromJson")
                .Where(method => method.GetParameters().Length == 1)
                .ToArray();

            return methods.FirstOrDefault(method => IsSupportedLoadParameter(method.GetParameters()[0].ParameterType));
        }

        /// <summary>判断 LoadFromJson 的参数类型是否可用：字符串，或任何能 Parse 的节点类型。</summary>
        /// <param name="type">参数类型。</param>
        /// <returns>可用返回 <c>true</c>。</returns>
        private static bool IsSupportedLoadParameter(Type type)
            => type == typeof(string) || FindParseMethod(type) != null;

        /// <summary>把 JSON 文本解析成指定节点类型的实例。</summary>
        /// <param name="nodeType">节点类型。</param>
        /// <param name="json">JSON 文本。</param>
        /// <returns>节点实例。</returns>
        /// <exception cref="InvalidOperationException">找不到解析方法或解析返回 <c>null</c> 时抛出。</exception>
        private static object ParseJson(Type nodeType, string json)
        {
            var parseMethod = FindParseMethod(nodeType)
                ?? throw new InvalidOperationException($"JSON node type '{nodeType.FullName}' has no public static Parse(string), Load(string) or FromJson(string) method.");

            // 反射调用可能返回 null，这里是「JSON 解析失败」最直接的信号，必须立刻报错而不是往下传 null。
            return parseMethod.Invoke(null, new object[] { json })
                ?? throw new InvalidOperationException($"JSON parser '{parseMethod.DeclaringType?.FullName}.{parseMethod.Name}' returned null.");
        }

        /// <summary>沿继承链查找静态的 <c>Parse/Load/FromJson(string)</c> 方法。</summary>
        /// <param name="type">节点类型。</param>
        /// <returns>找到的方法；没有时返回 <c>null</c>。</returns>
        /// <remarks>
        /// 之所以沿继承链手动查找：不同 JSON 库的入口方法名不同（SimpleJSON 用 Parse，Newtonsoft 用 Parse，
        /// 自研库常见 Load/FromJson），而且可能定义在基类上。三个名字都试一遍，覆盖面更广。
        /// 另外排除泛型方法定义——它们需要额外指定类型参数，不能直接 Invoke。
        /// </remarks>
        private static MethodInfo? FindParseMethod(Type type)
        {
            for (var current = type; current != null; current = current.BaseType)
            {
                foreach (var name in new[] { "Parse", "Load", "FromJson" })
                {
                    var method = current.GetMethod(name, PublicStatic, binder: null, types: new[] { typeof(string) }, modifiers: null);

                    // 泛型方法定义不能直接调用，跳过，让后面的名字继续匹配。
                    if (method != null && !method.IsGenericMethodDefinition)
                        return method;
                }
            }

            return null;
        }

        /// <summary>判断类型是否为 <c>Func&lt;string, TNode&gt;</c> 形式，并取出节点类型。</summary>
        /// <param name="type">待判断的类型。</param>
        /// <param name="nodeType">取出的节点类型。</param>
        /// <returns>是这种委托形式返回 <c>true</c>。</returns>
        private static bool TryGetJsonLoaderType(Type type, out Type nodeType)
        {
            nodeType = null!;

            // 只认单参数的 Func<string, T>：Luban 的 Tables 构造函数就是按文件名要数据的回调。
            if (!type.IsGenericType || type.GetGenericTypeDefinition() != typeof(Func<,>))
                return false;

            var arguments = type.GetGenericArguments();

            // 第一个参数必须是 string（文件名），第二个参数必须能 Parse —— 否则这个委托对我们没有可用实现。
            if (arguments[0] != typeof(string) || FindParseMethod(arguments[1]) == null)
                return false;

            nodeType = arguments[1];
            return true;
        }

        /// <summary>
        /// 多文件加载器：把 Luban 的「按文件名取 JSON 节点」回调桥接到我们已加载的文本字典上。
        /// </summary>
        /// <remarks>
        /// 单独抽成类而不是用闭包，是因为需要 <c>MakeGenericMethod</c> + <c>CreateDelegate</c> 绑定到实例方法，
        /// 闭包无法提供可反射的强类型签名。这个类只被反射使用，因此必须标 <see cref="Preserve"/> 防止被裁剪。
        /// </remarks>
        [Preserve]
        private sealed class JsonNodeLoader
        {
            /// <summary>本表声明的全部 JSON 文本（路径 → 内容）。只读。</summary>
            private readonly IReadOnlyDictionary<string, string> _jsonFiles;

            /// <summary>需要产出的 JSON 节点类型。</summary>
            private readonly Type _nodeType;

            /// <summary>创建加载器。</summary>
            /// <param name="jsonFiles">本表声明的全部 JSON 文本。</param>
            /// <param name="nodeType">目标节点类型。</param>
            internal JsonNodeLoader(IReadOnlyDictionary<string, string> jsonFiles, Type nodeType)
            {
                _jsonFiles = jsonFiles;
                _nodeType = nodeType;
            }

            /// <summary>强类型版本的加载入口，供 <c>CreateDelegate</c> 绑定。</summary>
            /// <typeparam name="TNode">节点类型。</typeparam>
            /// <param name="file">Luban 请求的文件名。</param>
            /// <returns>解析后的节点。</returns>
            [Preserve]
            public TNode LoadTyped<TNode>(string file)
                => (TNode)Load(file);

            /// <summary>按文件名找到 JSON 文本并解析成节点。</summary>
            /// <param name="file">Luban 请求的文件名，可能是完整路径、带或不带扩展名。</param>
            /// <returns>解析后的节点。</returns>
            /// <exception cref="InvalidOperationException">文件未配置、存在歧义或解析失败时抛出。</exception>
            /// <remarks>
            /// 文件名匹配刻意做得比较宽松（见 <see cref="FileNamesMatch"/>）：Luban 生成代码里写的文件名
            /// 与项目实际的资源路径经常不一致（有无 <c>Assets/</c> 前缀、有无 <c>.json</c>），
            /// 只要能在本表声明的文件里唯一确定一个，就认为是同一个文件。
            /// </remarks>
            [Preserve]
            public object Load(string file)
            {
                // 空文件名说明生成代码或配置有问题，早报错比下面拿到一堆「歧义」更好定位。
                if (string.IsNullOrWhiteSpace(file))
                    throw new InvalidOperationException("Luban requested a JSON file with an empty name.");

                // 精确命中优先：路径完全一致时不需要做任何模糊匹配。
                if (_jsonFiles.TryGetValue(file, out var exact))
                    return Parse(file, exact);

                // 模糊匹配后再去重：多个路径可能指向同一份文本（例如同一文件被声明了两种写法）。
                var matches = _jsonFiles
                    .Where(pair => FileNamesMatch(pair.Key, file))
                    .Select(pair => pair.Value)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();

                // 唯一匹配才接受：这是「宽松但不猜」的边界，避免把两张表的数据混在一起。
                if (matches.Length == 1)
                    return Parse(file, matches[0]);

                // 多个候选说明配置里存在同名的 JSON，必须由人决定用哪一个。
                if (matches.Length > 1)
                    throw new InvalidOperationException($"Luban requested ambiguous JSON file '{file}'.");

                // 把已配置的路径列出来，用户一眼就能看出少配了哪个文件。
                throw new InvalidOperationException($"Luban requested JSON file '{file}', but it is not listed in the catalog entry. Configured paths: {string.Join(", ", _jsonFiles.Keys)}.");
            }

            /// <summary>用目标节点类型的解析方法解析文本。</summary>
            /// <param name="file">文件名，仅用于错误信息。</param>
            /// <param name="json">JSON 文本。</param>
            /// <returns>节点实例。</returns>
            private object Parse(string file, string json)
            {
                // 解析方法在 Supports 阶段已经验证过存在，这里的 null 判断只是防御性兜底。
                var parse = FindParseMethod(_nodeType)
                    ?? throw new InvalidOperationException($"JSON node type '{_nodeType.FullName}' has no supported parser.");
                return parse.Invoke(null, new object[] { json })
                    ?? throw new InvalidOperationException($"JSON parser failed for '{file}'.");
            }

            /// <summary>判断清单里的路径是否对应 Luban 请求的文件名。</summary>
            /// <param name="path">清单里配置的路径。</param>
            /// <param name="requested">Luban 请求的文件名。</param>
            /// <returns>匹配返回 <c>true</c>。</returns>
            /// <remarks>
            /// 四级放宽：完整路径相等 → 补 <c>.json</c> 后相等 → 仅文件名相等 → 去掉扩展名后相等。
            /// 全部按 <see cref="StringComparison.OrdinalIgnoreCase"/> 比较，因为 Linux 打包后路径大小写敏感，
            /// 但策划在 Windows 上写的文件名大小写往往不规范，这里选择宽容以免「编辑器里能跑、包里崩」。
            /// </remarks>
            private static bool FileNamesMatch(string path, string requested)
            {
                // 统一斜杠方向再比较：清单里可能被手写成反斜杠（虽然校验器会拦，但运行期不该再因此失败）。
                var normalizedPath = path.Replace('\\', '/');
                var normalizedRequest = requested.Replace('\\', '/');
                if (string.Equals(normalizedPath, normalizedRequest, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (string.Equals(normalizedPath + ".json", normalizedRequest, StringComparison.OrdinalIgnoreCase))
                    return true;

                // 退到「只比文件名」：Luban 常写 `defines/item.json` 而我们配置的是 `Config/Item`。
                var pathFile = normalizedPath[(normalizedPath.LastIndexOf('/') + 1)..];
                var requestFile = normalizedRequest[(normalizedRequest.LastIndexOf('/') + 1)..];
                if (string.Equals(pathFile, requestFile, StringComparison.OrdinalIgnoreCase))
                    return true;

                var pathWithoutExtension = RemoveJsonExtension(pathFile);
                var requestWithoutExtension = RemoveJsonExtension(requestFile);
                return string.Equals(pathWithoutExtension, requestWithoutExtension, StringComparison.OrdinalIgnoreCase);
            }

            /// <summary>去掉末尾的 <c>.json</c> 扩展名。</summary>
            /// <param name="fileName">文件名。</param>
            /// <returns>去扩展名后的名字。</returns>
            private static string RemoveJsonExtension(string fileName)
                => fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)

                    // 只裁掉 5 个字符（".json"），用范围运算符比 Substring 少一次分配。
                    ? fileName[..^5]
                    : fileName;
        }
    }
}
