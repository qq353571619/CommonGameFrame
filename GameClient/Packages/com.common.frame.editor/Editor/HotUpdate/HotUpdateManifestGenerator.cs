#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Frame.Core;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;

namespace Frame.Editor.HotUpdate
{
    /// <summary>
    /// 热更清单生成器。把「构建产出的程序集文件」翻译成运行期可消费的
    /// <see cref="HotUpdateManifest"/>（含文件名、SHA-256 与依赖关系）。
    /// </summary>
    /// <remarks>
    /// 清单是热更链路的核心契约：客户端只认清单，不认目录内容。
    /// 因此这里必须做到两件事——<b>哈希与实际文件一致</b>、<b>依赖关系可拓扑排序</b>。
    /// 任何一项出错，客户端要么校验失败要么加载顺序错乱，且都表现为运行时才暴露的诡异崩溃。
    /// <para>
    /// 文件名常量与运行期 <see cref="HotUpdatePackagePaths.ManifestFileName"/> 必须保持一致：
    /// 运行期按固定名查找清单，改名会让已发布的包全部失联。
    /// </para>
    /// </remarks>
    public static class HotUpdateManifestGenerator
    {
        /// <summary>清单文件名。与运行期约定一致，不可随意更改。</summary>
        public const string ManifestFileName = "hotupdate-manifest.json";

        /// <summary>
        /// 为产物生成清单文件；若产物已带清单则直接返回，不重复生成。
        /// </summary>
        /// <param name="context">构建上下文，提供版本、构建号、目标平台与配置。</param>
        /// <param name="artifacts">钩子产出的程序集与元数据列表。</param>
        /// <returns>带清单路径的新产物实例。</returns>
        /// <exception cref="InvalidOperationException">
        /// 某个已启用程序集没有对应产物文件，或无法确定输出目录。
        /// </exception>
        /// <remarks>
        /// 输出目录的确定优先用钩子指定的代码包目录，其次回退到第一个程序集所在目录。
        /// 清单与程序集必须同处一目录，否则拷贝阶段会漏掉文件。
        /// </remarks>
        public static HotUpdateBuildArtifacts Write(HotUpdateBuildContext context, HotUpdateBuildArtifacts artifacts)
        {
            // 幂等：钩子可能已经自己生成过清单（或上层重复调用），此时直接返回。
            if (artifacts.ManifestPath != null)
                return artifacts;

            var outputDirectory = ResolveOutputDirectory(artifacts);

            // 建立「程序集名 → 实际文件路径」的映射。用「不带扩展名的文件名」作键，
            // 因为构建产物文件名就是程序集名（HybridCLR 按程序集名输出 dll）。
            // 大小写不敏感：Windows 文件系统不区分大小写，用 Ordinal 会漏匹配。
            var assemblyPaths = artifacts.HotUpdateAssemblyPaths.ToDictionary(
                path => Path.GetFileNameWithoutExtension(path),
                path => Path.GetFullPath(path),
                StringComparer.OrdinalIgnoreCase);

            // 只处理显式启用的程序集。配置里禁用的条目可能仍有 Modules 列表，
            // 若一并打进清单，客户端会去加载根本不存在的 dll。
            var assemblies = context.Profile.Assemblies
                .Where(assembly => assembly != null && assembly.Enabled)
                .ToArray();

            // 热更程序集名集合，供依赖解析判断「某个引用是否也在热更范围内」。
            var assemblyNames = new HashSet<string>(assemblies.Select(assembly => assembly.AssemblyName.Trim()), StringComparer.OrdinalIgnoreCase);

            // 从 Unity 的编译管线拿真实的程序集依赖信息。这里是 Editor 编译结果，
            // 与打包时的程序集图一致，因此可以直接用来推导运行期的加载顺序。
            var compiledAssemblies = CompilationPipeline.GetAssemblies(AssembliesType.Editor)
                .ToDictionary(assembly => assembly.name, StringComparer.OrdinalIgnoreCase);
            var manifestAssemblies = new List<HotUpdateAssemblyManifest>();

            foreach (var assembly in assemblies)
            {
                var name = assembly.AssemblyName.Trim();

                // 配置里声明要热更，但钩子没产出对应文件——多半是插件设置没生效。
                // 这里必须失败：清单少一项会让客户端在加载时才发现缺文件。
                if (!assemblyPaths.TryGetValue(name, out var path))
                    throw new InvalidOperationException($"Hot update artifact for assembly '{name}' was not generated.");

                // 依赖解析需要两类引用合并：程序集引用（asmdef）与已编译引用（预编译 dll）。
                // 若编译管线里查不到该程序集（例如它不在 Editor 编译范围内），则退化为无依赖，
                // 而不是报错——依赖为空只会影响加载顺序优化，不至于让包不可用。
                var dependencies = compiledAssemblies.TryGetValue(name, out var compiled)
                    ? ResolveDependencies(name, compiled.assemblyReferences.Select(reference => reference.name).Concat(compiled.compiledAssemblyReferences), assemblyNames)
                    : Array.Empty<string>();
                manifestAssemblies.Add(new HotUpdateAssemblyManifest
                {
                    AssemblyName = name,
                    // 只记录文件名不带路径：包内是平铺结构，客户端拼目录即可。
                    FileName = Path.GetFileName(path),
                    // 哈希在清单生成时现算，保证与实际要分发的字节完全对应。
                    Sha256 = ComputeSha256(path),
                    Dependencies = dependencies,
                    // Modules 可能为 null（配置里没填），统一收敛成空数组，避免运行期判空。
                    Modules = (assembly.Modules ?? new List<ModuleDescriptor>()).ToArray()
                });
            }

            var manifest = new HotUpdateManifest
            {
                // SchemaVersion 是清单格式自身的版本，与游戏的资源版本无关。
                // 客户端据此判断能否解析这份清单，格式变更时递增。
                SchemaVersion = 1,
                Version = context.Version,
                BuildNumber = context.BuildNumber,
                // 目标平台用 RuntimePlatform 名而不是 BuildTarget 名：
                // 运行期只有 RuntimePlatform，两边用同一套枚举才能直接比较。
                Target = ResolveTarget(context.Target),
                CodePackageName = context.Profile.CodePackageName,
                // 失败策略以字符串形式落盘，便于客户端按名解析且能容忍新增枚举值。
                FailurePolicy = context.Profile.FailurePolicy.ToString(),
                Assemblies = manifestAssemblies.ToArray(),
                Metadata = artifacts.MetadataPaths.Select(path =>
                {
                    var fullPath = Path.GetFullPath(path);
                    var fileName = Path.GetFileName(fullPath);
                    var destination = Path.Combine(outputDirectory, fileName);
                    // 元数据文件通常由插件产出在 Library 下，必须搬到输出目录才能随包分发。
                    // 若它已经就在输出目录里，跳过拷贝——对同一路径自我覆盖会抛异常。
                    if (!string.Equals(fullPath, destination, StringComparison.OrdinalIgnoreCase))
                        File.Copy(fullPath, destination, overwrite: true);
                    return new HotUpdateMetadataManifest
                    {
                        // 补充元数据按「程序集名」匹配，去掉 .dll 后缀才能对上。
                        AssemblyName = Path.GetFileNameWithoutExtension(fileName),
                        FileName = fileName,
                        // 哈希必须按拷贝后的目标文件算：源文件与目标文件在极端情况下可能不一致
                        // （例如被并发改写），清单必须描述真正会被分发的那一份。
                        Sha256 = ComputeSha256(destination)
                    };
                }).ToArray()
            };
            var manifestPath = Path.Combine(outputDirectory, ManifestFileName);
            // 先写临时文件再拷贝替换：清单可能被外部进程（如正在运行的编辑器或杀毒）短暂占用，
            // 直接覆盖写会有概率留下半截文件。临时文件 + 覆盖拷贝能把「内容不完整」的窗口压到最小。
            var temporaryPath = manifestPath + ".tmp";
            try
            {
                // UTF8 不带 BOM：运行期用严格 UTF-8 解码，BOM 会导致 JSON 解析失败。
                File.WriteAllText(temporaryPath, JsonUtility.ToJson(manifest, prettyPrint: true), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Copy(temporaryPath, manifestPath, overwrite: true);
            }
            finally
            {
                // 无论成功失败都清理临时文件，避免输出目录里出现无法解释的 .tmp 残留。
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
            return artifacts.WithManifestPath(manifestPath);
        }

        /// <summary>
        /// 从原始引用列表中筛出「同样属于热更范围」的程序集名，并去重排序。
        /// </summary>
        /// <param name="assemblyName">当前程序集名，用于排除自引用。</param>
        /// <param name="references">原始引用集合（可能是 GUID 形式，也可能是裸名）。</param>
        /// <param name="hotUpdateAssemblyNames">热更程序集名集合。</param>
        /// <returns>排序后的热更内部依赖名列表。</returns>
        /// <remarks>
        /// 只保留热更内部的依赖：系统程序集与 AOT 程序集在运行时本来就已加载，
        /// 把它们写进依赖表只会增加客户端做拓扑排序的负担。
        /// <para>
        /// 排序是为了让清单稳定——同一份代码重复构建应产出逐字节相同的清单，
        /// 否则每次构建都会产生一个「内容变了的包」，热更系统会误判需要下载。
        /// </para>
        /// </remarks>
        public static string[] ResolveDependencies(
            string assemblyName,
            IEnumerable<string> references,
            IEnumerable<string> hotUpdateAssemblyNames)
        {
            var hotAssemblies = new HashSet<string>(hotUpdateAssemblyNames, StringComparer.OrdinalIgnoreCase);
            return references
                // 引用可能是 "GUID:xxxx" 形式（新式 asmdef），统一解析成程序集名。
                .Select(HotUpdatePolicyValidator.ResolveAssemblyReference)
                .OfType<string>()
                // 排除自引用：某些编译器会把自己的名字也列进引用表。
                .Where(name => hotAssemblies.Contains(name) && !string.Equals(name, assemblyName, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray();
        }

        /// <summary>把构建目标转换为运行期平台名。</summary>
        /// <param name="target">Unity 构建目标。</param>
        /// <returns><see cref="RuntimePlatform"/> 的枚举名。</returns>
        /// <exception cref="ArgumentOutOfRangeException">该平台不支持热更。</exception>
        /// <remarks>
        /// 不做隐式兜底：清单里的 Target 决定客户端是否会使用这份包，
        /// 若对未知平台随意填一个值，可能把 PC 包下发给移动端。
        /// </remarks>
        public static string ResolveTarget(BuildTarget target) => target switch
        {
            // 32 位与 64 位 Windows 在运行期是同一个 RuntimePlatform。
            BuildTarget.StandaloneWindows or BuildTarget.StandaloneWindows64 => RuntimePlatform.WindowsPlayer.ToString(),
            BuildTarget.StandaloneOSX => RuntimePlatform.OSXPlayer.ToString(),
            BuildTarget.StandaloneLinux64 => RuntimePlatform.LinuxPlayer.ToString(),
            BuildTarget.Android => RuntimePlatform.Android.ToString(),
            BuildTarget.iOS => RuntimePlatform.IPhonePlayer.ToString(),
            BuildTarget.tvOS => RuntimePlatform.tvOS.ToString(),
            BuildTarget.WebGL => RuntimePlatform.WebGLPlayer.ToString(),
            _ => throw new ArgumentOutOfRangeException(nameof(target), target, "Hot update target is not supported.")
        };

        /// <summary>
        /// 确定清单与相关文件的输出目录。
        /// </summary>
        /// <param name="artifacts">产物集合。</param>
        /// <returns>绝对目录路径。</returns>
        /// <exception cref="InvalidOperationException">既无代码包目录也无任何程序集。</exception>
        /// <remarks>
        /// 优先用钩子显式声明的代码包目录：那是钩子实际写入的位置，最可信。
        /// 回退到第一个程序集的所在目录，是为了兼容「只产出文件不声明目录」的简单钩子。
        /// </remarks>
        private static string ResolveOutputDirectory(HotUpdateBuildArtifacts artifacts)
        {
            if (!string.IsNullOrWhiteSpace(artifacts.CodePackagePath))
                return Path.GetFullPath(artifacts.CodePackagePath);
            var firstAssembly = artifacts.HotUpdateAssemblyPaths.FirstOrDefault();
            if (string.IsNullOrWhiteSpace(firstAssembly))
                throw new InvalidOperationException("Hot update manifest requires at least one generated assembly or a code package directory.");
            // GetDirectoryName 对根路径会返回 null，必须显式处理而不是让空引用往下传。
            return Path.GetDirectoryName(Path.GetFullPath(firstAssembly))
                ?? throw new InvalidOperationException("Hot update assembly path has no parent directory.");
        }

        /// <summary>流式计算文件 SHA-256，返回<b>大写</b>无分隔符的十六进制串。</summary>
        /// <param name="path">文件路径。</param>
        /// <returns>64 字符哈希。</returns>
        /// <remarks>
        /// 与 <see cref="HotUpdatePackagePaths.ComputeSha256(string)"/>（小写）不同，
        /// 这里保持 <see cref="BitConverter"/> 的默认大写形式。两者格式不一致但校验端
        /// 统一使用大小写不敏感比较，因此不会冲突；改动此处格式前必须确认客户端比较逻辑。
        /// <para>
        /// 流式读取：热更 dll 加上补充元数据可能上百 MB，整块读入会显著抬高构建机的内存峰值。
        /// </para>
        /// </remarks>
        private static string ComputeSha256(string path)
        {
            using var stream = File.OpenRead(path);
            using var sha256 = SHA256.Create();
            return BitConverter.ToString(sha256.ComputeHash(stream)).Replace("-", string.Empty);
        }
    }
}
