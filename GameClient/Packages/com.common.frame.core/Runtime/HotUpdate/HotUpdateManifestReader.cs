#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;

namespace Frame.Core
{
    /// <summary>
    /// 热更清单读取与校验。
    /// </summary>
    /// <remarks>
    /// 为什么不直接 <see cref="JsonUtility.FromJson{T}(string)"/> 就完事？
    /// 因为清单来自远端（不可信），而 JsonUtility 的行为过于宽松：未知字段静默忽略、重复字段取其一、
    /// 数字类型不匹配自动归零。这些「宽容」在校验场景恰恰是风险——攻击者可以塞入冗余字段
    /// 让不同解析器得到不同结果。所以这里先用 <see cref="JsonSchemaScanner"/> 做严格结构校验，
    /// 再交给 JsonUtility 做反序列化，最后跑一遍业务规则校验。
    ///
    /// 三层校验的分工：
    /// 1) 结构层：是不是合法 JSON、字段名是否在白名单内、有无重复键；
    /// 2) 语义层：版本号格式、目标平台、程序集与文件名的对应关系、哈希格式；
    /// 3) 图结构层：程序集依赖无环、模块依赖无环。
    /// </remarks>
    public static class HotUpdateManifestReader
    {
        /// <summary>清单体积上限 8MB。正常清单只有几 KB，超限基本可判定为异常输入。</summary>
        private const int MaximumManifestBytes = 8 * 1024 * 1024;

        /// <summary>读取并完整校验清单。</summary>
        /// <param name="manifestPath">清单文件路径。</param>
        /// <param name="platform">当前运行平台，用于校验清单的 Target。</param>
        /// <returns>校验通过的清单对象。</returns>
        /// <exception cref="FileNotFoundException">文件不存在。</exception>
        /// <exception cref="InvalidDataException">体积超限、编码非法、结构或语义校验失败。</exception>
        public static HotUpdateManifest Read(string manifestPath, RuntimePlatform platform)
        {
            if (string.IsNullOrWhiteSpace(manifestPath))
                throw new ArgumentNullException(nameof(manifestPath));

            var info = new FileInfo(manifestPath);
            if (!info.Exists)
                throw new FileNotFoundException("Hot update manifest was not found.", manifestPath);

            // 先看体积再看内容：避免把一个几百 MB 的文件读进内存才开始校验。
            if (info.Length > MaximumManifestBytes)
                throw new InvalidDataException("Hot update manifest exceeds the maximum supported size.");

            // throwOnInvalidBytes: true —— 遇到非法 UTF-8 序列直接抛异常，
            // 而不是静默替换成 U+FFFD 让后面的校验基于「被篡改过的内容」进行。
            // 不写 BOM 也与构建工具的产出保持严格一致。
            var json = File.ReadAllText(manifestPath, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true));

            // 第一层：结构校验。
            JsonSchemaScanner.Validate(json);

            // 第二层前置：反序列化。经结构校验后，此处不会遇到未知/重复字段。
            var manifest = JsonUtility.FromJson<HotUpdateManifest>(json);
            if (manifest == null)
                throw new InvalidDataException("Hot update manifest could not be deserialized.");

            // 第二、三层：语义与图结构校验。
            Validate(manifest, platform);
            return manifest;
        }

        /// <summary>对清单做语义与图结构校验。结构校验已由调用方完成。</summary>
        /// <param name="manifest">待校验清单。</param>
        /// <param name="platform">当前运行平台。</param>
        public static void Validate(HotUpdateManifest manifest, RuntimePlatform platform)
        {
            if (manifest == null)
                throw new ArgumentNullException(nameof(manifest));

            // 结构版本必须精确匹配：将来升级 schema 时需要显式改这里，避免旧客户端误读新清单。
            if (manifest.SchemaVersion != 1)
                throw new InvalidDataException($"Unsupported hot update manifest schema version '{manifest.SchemaVersion}'.");

            // 版本号会参与目录命名，必须是合法 SemVer。
            HotUpdatePackagePaths.ValidateVersion(manifest.Version);

            // 构建号从 1 开始，0 视为未设置。
            if (manifest.BuildNumber <= 0)
                throw new InvalidDataException("Hot update manifest BuildNumber must be greater than zero.");

            // 平台校验：防止把 Android 编译的程序集加载到 iOS 上，那必然崩溃且难以归因。
            if (!string.Equals(manifest.Target, platform.ToString(), StringComparison.Ordinal))
                throw new InvalidDataException($"Hot update manifest target '{manifest.Target}' does not match runtime platform '{platform}'.");

            // 包名会拼进路径，必须过安全校验。
            HotUpdatePackagePaths.ValidateCodePackageName(manifest.CodePackageName);

            // 策略字段只接受枚举的三个名字，防止出现拼写错误导致运行期落到默认分支。
            if (manifest.FailurePolicy != nameof(HotUpdateFailurePolicy.FailFast) &&
                manifest.FailurePolicy != nameof(HotUpdateFailurePolicy.BundledFallback) &&
                manifest.FailurePolicy != nameof(HotUpdateFailurePolicy.ContinueWithoutOptionalFeatures))
                throw new InvalidDataException($"Hot update manifest has an invalid failure policy '{manifest.FailurePolicy}'.");

            // 至少要有一个业务程序集，否则这份热更包没有任何意义。
            if (manifest.Assemblies == null || manifest.Assemblies.Length == 0)
                throw new InvalidDataException("Hot update manifest must declare at least one assembly.");

            // Metadata 允许为空，但不允许为 null（null 通常是序列化出错）。
            if (manifest.Metadata == null)
                throw new InvalidDataException("Hot update manifest Metadata must be an array.");

            // ---- 第一轮：单条目内部的一致性 ----
            // 程序集名与文件名都用忽略大小写比较，因为文件系统（Windows）和 CLR 的程序集标识都是这样。
            var assemblies = new Dictionary<string, HotUpdateAssemblyManifest>(StringComparer.OrdinalIgnoreCase);
            var fileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var assembly in manifest.Assemblies)
            {
                if (assembly == null)
                    throw new InvalidDataException("Hot update manifest contains a null assembly entry.");

                ValidateAssemblyName(assembly.AssemblyName);

                // 同名程序集出现两次会导致「加载哪一个」不确定。
                if (!assemblies.TryAdd(assembly.AssemblyName, assembly))
                    throw new InvalidDataException($"Duplicate hot update assembly '{assembly.AssemblyName}'.");

                // 文件名必须是「程序集名 + .dll」且哈希合法。
                ValidateFile(assembly, assembly.AssemblyName + ".dll");

                // 两个程序集声明同一个文件名会互相覆盖。
                if (!fileNames.Add(assembly.FileName))
                    throw new InvalidDataException($"Duplicate hot update file name '{assembly.FileName}'.");

                if (assembly.Dependencies == null)
                    throw new InvalidDataException($"Hot update assembly '{assembly.AssemblyName}' Dependencies must be an array.");
                if (assembly.Modules == null)
                    throw new InvalidDataException($"Hot update assembly '{assembly.AssemblyName}' Modules must be an array.");
            }

            // ---- 第二轮：依赖引用是否有效 ----
            // 单独一轮是为了此时 assemblies 字典已完整，能判断依赖是否存在。
            foreach (var assembly in manifest.Assemblies)
            {
                var dependencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var dependency in assembly.Dependencies)
                {
                    ValidateAssemblyName(dependency);

                    // 自依赖会让后面的环检测把每个节点都判成环，这里提前给出更准确的错误。
                    if (string.Equals(dependency, assembly.AssemblyName, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"Hot update assembly '{assembly.AssemblyName}' cannot depend on itself.");

                    // 重复声明同一依赖属于清单生成错误。
                    if (!dependencies.Add(dependency))
                        throw new InvalidDataException($"Hot update assembly '{assembly.AssemblyName}' repeats dependency '{dependency}'.");

                    // 依赖必须是本包内的热更程序集；依赖基础包内的 AOT 程序集不需要在此声明。
                    if (!assemblies.ContainsKey(dependency))
                        throw new InvalidDataException($"Hot update assembly '{assembly.AssemblyName}' depends on missing hot update assembly '{dependency}'.");
                }
            }

            // ---- 第三轮：程序集依赖不许成环 ----
            ValidateAssemblyGraph(manifest.Assemblies);

            // ---- 第四轮：元数据程序集 ----
            // 元数据是 HybridCLR 用于泛型实例化的补充程序集，命名与业务程序集共享命名空间。
            foreach (var metadata in manifest.Metadata)
            {
                if (metadata == null)
                    throw new InvalidDataException("Hot update manifest contains a null metadata entry.");

                ValidateAssemblyName(metadata.AssemblyName);

                // 同一名字既被声明为业务程序集又被声明为元数据，会造成加载歧义。
                if (assemblies.ContainsKey(metadata.AssemblyName))
                    throw new InvalidDataException($"AOT metadata assembly '{metadata.AssemblyName}' is also declared as a hot update assembly.");

                ValidateFile(metadata, metadata.AssemblyName + ".dll");

                // 文件集合共用：元数据与业务程序集也不能重名。
                if (!fileNames.Add(metadata.FileName))
                    throw new InvalidDataException($"Duplicate hot update file name '{metadata.FileName}'.");
            }

            // ---- 第五轮：模块声明 ----
            var moduleIds = new HashSet<string>(StringComparer.Ordinal);
            var modulesById = new Dictionary<string, ModuleDescriptor>(StringComparer.Ordinal);
            foreach (var assembly in manifest.Assemblies)
            {
                foreach (var module in assembly.Modules)
                {
                    if (module == null || string.IsNullOrWhiteSpace(module.Id))
                        throw new InvalidDataException($"Hot update assembly '{assembly.AssemblyName}' contains a module without an Id.");

                    // 模块 Id 在整个包内唯一，否则内核注册表会冲突。
                    if (!moduleIds.Add(module.Id))
                        throw new InvalidDataException($"Duplicate hot update module Id '{module.Id}'.");

                    // 模块必须由声明它的程序集实现，防止「A 程序集声称提供 B 程序集里的模块」
                    // 而实际加载时类型根本找不到。
                    if (!string.Equals(module.AssemblyName, assembly.AssemblyName, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"Hot update module '{module.Id}' must reference its owning assembly '{assembly.AssemblyName}'.");

                    if (string.IsNullOrWhiteSpace(module.TypeName))
                        throw new InvalidDataException($"Hot update module '{module.Id}' has no serialized type.");
                    if (module.Dependencies == null)
                        throw new InvalidDataException($"Hot update module '{module.Id}' Dependencies must be an array.");

                    modulesById.Add(module.Id, module);
                }
            }

            // ---- 第六轮：热更模块之间不许成环 ----
            // 允许依赖基础包模块，所以只在本集合内递归。
            ValidateHotModuleCycles(modulesById);
        }

        /// <summary>校验程序集名：必须是不含扩展名、不含路径成分的合法文件名。</summary>
        private static void ValidateAssemblyName(string? name)
        {
            // 带 .dll 后缀会导致后面拼 ".dll" 时变成 a.dll.dll；
            // 含路径成分则会带来目录穿越风险。
            if (string.IsNullOrWhiteSpace(name) || name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains('/') || name.Contains('\\'))
                throw new InvalidDataException($"Hot update assembly name '{name}' is invalid.");
        }

        /// <summary>校验业务程序集的文件名与哈希。</summary>
        private static void ValidateFile(HotUpdateAssemblyManifest assembly, string expectedFileName)
        {
            // 强制「文件名 == 程序集名.dll」：这样包内文件名完全由程序集名决定，
            // 不给清单留任意指定路径的空间。
            if (!string.Equals(assembly.FileName, expectedFileName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Hot update assembly '{assembly.AssemblyName}' must use file name '{expectedFileName}'.");

            if (!HotUpdatePackagePaths.IsSha256(assembly.Sha256))
                throw new InvalidDataException($"Hot update assembly '{assembly.AssemblyName}' has an invalid SHA256 hash.");
        }

        /// <summary>校验元数据程序集的文件名与哈希。</summary>
        private static void ValidateFile(HotUpdateMetadataManifest metadata, string expectedFileName)
        {
            if (!string.Equals(metadata.FileName, expectedFileName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"AOT metadata assembly '{metadata.AssemblyName}' must use file name '{expectedFileName}'.");

            if (!HotUpdatePackagePaths.IsSha256(metadata.Sha256))
                throw new InvalidDataException($"AOT metadata assembly '{metadata.AssemblyName}' has an invalid SHA256 hash.");
        }

        /// <summary>用 DFS 三色标记检测程序集依赖环。</summary>
        private static void ValidateAssemblyGraph(IReadOnlyList<HotUpdateAssemblyManifest> assemblies)
        {
            var byName = assemblies.ToDictionary(assembly => assembly.AssemblyName, StringComparer.OrdinalIgnoreCase);

            // 0/不存在 = 未访问，1 = 当前递归栈上，2 = 已完成。
            var state = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            // 从每个节点出发各跑一次：图可能不连通，只从一个起点探不到所有环。
            foreach (var name in byName.Keys)
                VisitAssembly(name, byName, state);
        }

        /// <summary>程序集依赖图递归访问。</summary>
        private static void VisitAssembly(
            string name,
            IReadOnlyDictionary<string, HotUpdateAssemblyManifest> byName,
            Dictionary<string, int> state)
        {
            // 已完成，无需重复。
            if (state.TryGetValue(name, out var current) && current == 2)
                return;

            // 仍在栈上 —— 撞回自己，说明成环。
            if (state.TryGetValue(name, out current) && current == 1)
                throw new InvalidDataException($"Hot update assembly dependency cycle includes '{name}'.");

            state[name] = 1;
            foreach (var dependency in byName[name].Dependencies)
                VisitAssembly(dependency, byName, state);
            state[name] = 2;
        }

        /// <summary>检测热更模块之间的依赖环。</summary>
        private static void ValidateHotModuleCycles(IReadOnlyDictionary<string, ModuleDescriptor> modulesById)
        {
            var state = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var id in modulesById.Keys)
                VisitModule(id, modulesById, state);
        }

        /// <summary>模块依赖图递归访问。</summary>
        private static void VisitModule(
            string id,
            IReadOnlyDictionary<string, ModuleDescriptor> modulesById,
            Dictionary<string, int> state)
        {
            if (state.TryGetValue(id, out var current) && current == 2)
                return;
            if (state.TryGetValue(id, out current) && current == 1)
                throw new InvalidDataException($"Hot update module dependency cycle includes '{id}'.");

            state[id] = 1;
            foreach (var dependency in modulesById[id].Dependencies)
            {
                // 依赖可能指向基础包模块（不在本集合内），此时无法也不需要在热更侧校验。
                if (modulesById.ContainsKey(dependency))
                    VisitModule(dependency, modulesById, state);
            }
            state[id] = 2;
        }

        /// <summary>
        /// 极简 JSON 结构校验器。不做数值/类型转换，只保证：
        /// 括号配对正确、字符串闭合、无尾随内容、对象字段名在白名单内且不重复。
        /// </summary>
        /// <remarks>
        /// 之所以自己写而不引第三方库：热更链路最早期就要跑，此时依赖越少越好；
        /// 而且需求很窄（只校验形状），几百行足够，不引入版本与体积负担。
        /// </remarks>
        private sealed class JsonSchemaScanner
        {
            /// <summary>待扫描的 JSON 文本。</summary>
            private readonly string _json;

            /// <summary>当前读取位置。</summary>
            private int _index;

            private JsonSchemaScanner(string json) => _json = json;

            /// <summary>校验整份文档。</summary>
            public static void Validate(string json)
            {
                var scanner = new JsonSchemaScanner(json);
                scanner.ScanDocument();
            }

            /// <summary>校验整个文档：一个值 + 不允许尾随内容。</summary>
            private void ScanDocument()
            {
                SkipWhitespace();
                ScanValue(string.Empty);
                SkipWhitespace();

                // 有剩余内容说明是 "{...}{...}" 这类非法输入，直接拒绝。
                if (_index != _json.Length)
                    throw new InvalidDataException("Hot update manifest contains trailing JSON content.");
            }

            /// <summary>按首字符分派扫描对应类型的值。</summary>
            /// <param name="path">当前所处路径，用于报错定位，如 ".Assemblies[].Modules[]"。</param>
            private void ScanValue(string path)
            {
                SkipWhitespace();

                // 提前结束说明括号或逗号缺失。
                if (_index >= _json.Length)
                    throw new InvalidDataException("Hot update manifest contains incomplete JSON.");

                if (_json[_index] == '{')
                {
                    ScanObject(path);
                    return;
                }
                if (_json[_index] == '[')
                {
                    ScanArray(path);
                    return;
                }
                if (_json[_index] == '"')
                {
                    ReadString();
                    return;
                }

                // 其余按标量处理（数字、true/false/null）。
                ScanPrimitive();
            }

            /// <summary>扫描对象：校验字段名白名单与去重。</summary>
            private void ScanObject(string path)
            {
                Expect('{');

                // 同一对象内的字段名集合，用于发现重复键。
                var names = new HashSet<string>(StringComparer.Ordinal);
                SkipWhitespace();

                // 空对象。
                if (Consume('}'))
                    return;

                while (true)
                {
                    SkipWhitespace();
                    var name = ReadString();

                    // 重复键是最典型的解析歧义来源，必须拒绝。
                    if (!names.Add(name))
                        throw new InvalidDataException($"Hot update manifest contains duplicate field '{name}'.");

                    // 白名单校验：未知字段一律拒绝，不给「附加字段」留下操作空间。
                    if (!AllowedFields(path).Contains(name))
                        throw new InvalidDataException($"Hot update manifest contains unknown field '{name}' at '{path}'.");

                    SkipWhitespace();
                    Expect(':');

                    // 路径拼接用于报错。顶层字段加 "." 前缀，嵌套时继续追加。
                    ScanValue(path.Length == 0 ? "." + name : path + "." + name);
                    SkipWhitespace();

                    // 对象结束。
                    if (Consume('}'))
                        return;

                    // 否则必须有逗号继续下一个字段。
                    Expect(',');
                }
            }

            /// <summary>扫描数组。元素路径统一以 "[]" 结尾，与白名单表对应。</summary>
            private void ScanArray(string path)
            {
                Expect('[');
                SkipWhitespace();

                // 空数组。
                if (Consume(']'))
                    return;

                while (true)
                {
                    ScanValue(path + "[]");
                    SkipWhitespace();

                    if (Consume(']'))
                        return;
                    Expect(',');
                }
            }

            /// <summary>读取一个字符串，返回不含引号的内容。</summary>
            private string ReadString()
            {
                Expect('"');
                var start = _index;
                while (_index < _json.Length)
                {
                    var character = _json[_index++];

                    // 转义序列跳过下一个字符即可 —— 本扫描器不解析转义语义，
                    // 只需要正确跳过 \" 以免误判字符串结束。
                    if (character == '\\')
                    {
                        // 反斜杠位于末尾，说明转义不完整。
                        if (_index >= _json.Length)
                            break;
                        _index++;
                        continue;
                    }

                    // 遇到未转义的引号，字符串结束。减去首尾引号即为内容长度。
                    if (character == '"')
                        return _json.Substring(start, _index - start - 1);
                }
                throw new InvalidDataException("Hot update manifest contains an unterminated string.");
            }

            /// <summary>扫描标量值（数字/布尔/null），只校验非空。</summary>
            private void ScanPrimitive()
            {
                var start = _index;

                // 遇到结构性字符即视为标量结束。
                while (_index < _json.Length && ",]} \t\r\n".IndexOf(_json[_index]) < 0)
                    _index++;

                // 一个字符都没读到，说明这里根本没有值（例如 "{}" 里多写了个逗号）。
                if (_index == start)
                    throw new InvalidDataException("Hot update manifest contains an invalid JSON value.");
            }

            /// <summary>跳过空白字符。</summary>
            private void SkipWhitespace()
            {
                while (_index < _json.Length && " \t\r\n".IndexOf(_json[_index]) >= 0)
                    _index++;
            }

            /// <summary>若下一个字符匹配则消费并返回 true。</summary>
            private bool Consume(char character)
            {
                if (_index < _json.Length && _json[_index] == character)
                {
                    _index++;
                    return true;
                }
                return false;
            }

            /// <summary>要求下一个字符必须匹配，否则报错。</summary>
            private void Expect(char character)
            {
                if (!Consume(character))
                    throw new InvalidDataException($"Hot update manifest expected '{character}' at JSON offset {_index}.");
            }

            /// <summary>
            /// 各层对象允许出现的字段表。用路径而非类型来标识对象，
            /// 因为同一个类型（如 ModuleDescriptor）可能出现在不同位置却需要不同规则。
            /// </summary>
            private static HashSet<string> AllowedFields(string path) => path switch
            {
                // 顶层清单。
                "" => new(StringComparer.Ordinal)
                {
                    "SchemaVersion", "Version", "BuildNumber", "Target", "CodePackageName", "FailurePolicy", "Assemblies", "Metadata"
                },

                // 程序集条目。
                ".Assemblies[]" => new(StringComparer.Ordinal)
                {
                    "AssemblyName", "FileName", "Sha256", "Dependencies", "Modules"
                },

                // 程序集内的模块声明。注意这里没有 AssemblyName 之外的扩展字段——
                // 模块归属由所在程序集决定，减少清单可被注入的自由度。
                ".Assemblies[].Modules[]" => new(StringComparer.Ordinal)
                {
                    "Id", "TypeName", "AssemblyName", "InitializeOrder", "Dependencies"
                },

                // 元数据条目。
                ".Metadata[]" => new(StringComparer.Ordinal)
                {
                    "AssemblyName", "FileName", "Sha256"
                },

                // 其他路径都不认识，说明结构超出预期。
                _ => throw new InvalidDataException($"Hot update manifest contains an unexpected object at '{path}'.")
            };
        }
    }
}
