#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Frame.Resources;
using UnityEditor;

namespace Frame.Resources.Editor
{
    /// <summary>
    /// 一次资源构建的上下文。所有构建入口（编辑器窗口、命令行、CI）都通过它传参。
    /// </summary>
    /// <remarks>
    /// 设计成不可变对象：构建过程会把它传给多个组件（钩子、清单生成器），
    /// 任何一处就地修改都会让其他组件看到不一致的版本信息，进而产出自相矛盾的清单。
    /// </remarks>
    public sealed class ResourceUpdateBuildContext
    {
        /// <summary>构造上下文。</summary>
        /// <param name="backend">资源后端。</param>
        /// <param name="packageName">资源包名。</param>
        /// <param name="target">构建目标平台。</param>
        /// <param name="version">语义化版本号。</param>
        /// <param name="buildNumber">构建号。</param>
        /// <param name="revision">修订号。</param>
        /// <param name="remoteOutputDirectory">远端输出根目录。</param>
        /// <param name="managedUpdates">是否启用受管热更。</param>
        public ResourceUpdateBuildContext(
            ResourceBackend backend,
            string packageName,
            BuildTarget target,
            string version,
            int buildNumber,
            int revision,
            string remoteOutputDirectory,
            bool managedUpdates)
        {
            Backend = backend;
            PackageName = packageName;
            Target = target;
            Version = version;
            BuildNumber = buildNumber;
            Revision = revision;
            RemoteOutputDirectory = remoteOutputDirectory;
            ManagedUpdates = managedUpdates;
        }

        /// <summary>资源后端。</summary>
        public ResourceBackend Backend { get; }
        /// <summary>资源包名。</summary>
        public string PackageName { get; }
        /// <summary>构建目标平台。</summary>
        public BuildTarget Target { get; }
        /// <summary>语义化版本号。</summary>
        public string Version { get; }
        /// <summary>构建号。同一版本内每次构建递增。</summary>
        public int BuildNumber { get; }
        /// <summary>修订号。发布后的小修补递增。</summary>
        public int Revision { get; }
        /// <summary>远端输出根目录。所有版本目录都建在它下面。</summary>
        public string RemoteOutputDirectory { get; }
        /// <summary>是否启用受管热更。影响钩子选择文件系统与开关。</summary>
        public bool ManagedUpdates { get; }
        /// <summary>由版本三元组推导的原生版本标识，也是本地目录名与 catalog 文件名的一部分。</summary>
        public string NativeVersion => ResourceVersionManifest.CreateNativeVersion(Version, BuildNumber, Revision);
        /// <summary>由版本三元组推导的远端内容目录名。</summary>
        public string ContentPath => ResourceVersionManifest.CreateContentPath(Version, BuildNumber, Revision);
    }

    /// <summary>构建结果：内容目录与当前版本清单的路径。</summary>
    public sealed class ResourceUpdateBuildResult
    {
        /// <summary>构造结果。</summary>
        /// <param name="remoteDirectory">版本内容目录的绝对路径。</param>
        /// <param name="manifestPath">当前版本指针清单的绝对路径。</param>
        public ResourceUpdateBuildResult(string remoteDirectory, string manifestPath)
        {
            RemoteDirectory = remoteDirectory;
            ManifestPath = manifestPath;
        }

        /// <summary>本次构建产物的版本目录。</summary>
        public string RemoteDirectory { get; }
        /// <summary>写好后的 <c>resource-version.json</c> 路径，即「当前版本指针」。</summary>
        public string ManifestPath { get; }
    }

    /// <summary>
    /// 版本清单生成器。把一次后端构建的产物整理成可发布的目录结构 + 清单文件。
    /// </summary>
    /// <remarks>
    /// 这里的规则与运行时 <see cref="ResourceVersionManifestReader.Validate"/> 一一对应：
    /// 目录必须位于远端根下、文件名必须扁平且唯一、必须包含元数据文件、大小与哈希必须自洽。
    /// 换句话说，构建期就把运行期的校验规则先跑一遍，避免把一份「客户端一定会拒绝」的清单推上线。
    /// </remarks>
    public static class ResourceUpdateManifestGenerator
    {
        /// <summary>
        /// 就地生成清单：适用于产物已经在最终目录里的后端（构建器直接输出到目标位置的场景）。
        /// </summary>
        /// <param name="context">构建上下文。</param>
        /// <param name="outputDirectory">已包含可用产物的目录。</param>
        /// <param name="metadataFileName">元数据（catalog）文件名。</param>
        /// <returns>构建结果。</returns>
        /// <remarks>不移动目录，只写清单与当前版本指针。</remarks>
        public static ResourceUpdateBuildResult Write(ResourceUpdateBuildContext context, string outputDirectory, string metadataFileName)
        {
            var manifest = WriteVersionManifest(context, outputDirectory, metadataFileName);
            var manifestPath = PublishCurrentManifest(context, manifest);
            return new ResourceUpdateBuildResult(Path.GetFullPath(outputDirectory), manifestPath);
        }

        /// <summary>
        /// 发布构建产物：先写清单，再把 staging 目录整体移动到版本目录，最后更新当前版本指针。
        /// </summary>
        /// <param name="context">构建上下文。</param>
        /// <param name="stagingDirectory">构建产物所在的临时目录。</param>
        /// <param name="metadataFileName">元数据文件名。</param>
        /// <returns>构建结果。</returns>
        /// <exception cref="InvalidOperationException">目标版本目录已存在时抛出。</exception>
        /// <remarks>
        /// 三个顺序都是刻意安排的：
        /// 1) 先写清单 —— 清单里的文件名/大小都基于 staging 里的实际内容；
        /// 2) 再移动目录 —— 用 Move 而不是 Copy，保证版本目录的出现是原子的；
        /// 3) 最后更新指针 —— 指针指向已经完整就位的目录，避免客户端读到「有清单没文件」的版本。
        /// 版本目录已存在时直接拒绝：允许覆盖会让线上已经下载过的客户端拿到内容不同的同一版本。
        /// </remarks>
        public static ResourceUpdateBuildResult Publish(ResourceUpdateBuildContext context, string stagingDirectory, string metadataFileName)
        {
            var remoteRoot = Path.GetFullPath(context.RemoteOutputDirectory);
            var releaseDirectory = Path.GetFullPath(Path.Combine(remoteRoot, context.ContentPath));
            // 版本目录必须是一次性的：同名版本被覆盖会破坏「版本不可变」的前提。
            if (Directory.Exists(releaseDirectory))
                throw new InvalidOperationException($"Resource release '{context.ContentPath}' already exists and cannot be overwritten.");
            var manifest = WriteVersionManifest(context, stagingDirectory, metadataFileName);
            // 根目录可能还不存在（首次发布）。
            Directory.CreateDirectory(remoteRoot);
            // 整体移动：比逐个文件拷贝快，且对使用者而言是原子的。
            Directory.Move(Path.GetFullPath(stagingDirectory), releaseDirectory);
            var manifestPath = PublishCurrentManifest(context, manifest);
            // 刷新资产数据库，让产物立刻出现在 Project 窗口里（便于人工检查）。
            AssetDatabase.Refresh();
            return new ResourceUpdateBuildResult(releaseDirectory, manifestPath);
        }

        /// <summary>
        /// 根据目录内容生成清单对象并做一次完整校验。
        /// </summary>
        /// <param name="context">构建上下文。</param>
        /// <param name="outputDirectory">产物目录。</param>
        /// <param name="metadataFileName">元数据文件名。</param>
        /// <returns>生成的清单（尚未写入磁盘）。</returns>
        /// <exception cref="ArgumentNullException">context 为 null 时抛出。</exception>
        /// <exception cref="InvalidDataException">版本非法、目录越界、文件名不扁平或已存在旧清单时抛出。</exception>
        /// <exception cref="FileNotFoundException">元数据文件缺失时抛出。</exception>
        /// <remarks>
        /// 「文件名必须扁平且唯一」是本方法最核心的约束：客户端把整个版本目录平铺落盘，
        /// 若产物里有两个同名文件（不同子目录），后写入的会覆盖前面的，最终哈希校验必然失败。
        /// 因此在构建期就报错，而不是让玩家下载到一个坏版本。
        /// </remarks>
        public static ResourceVersionManifest WriteVersionManifest(
            ResourceUpdateBuildContext context,
            string outputDirectory,
            string metadataFileName)
        {
            if (context == null)
                throw new ArgumentNullException(nameof(context));
            // 版本三元组必须合法：它会被直接用于目录名与文件名。
            if (!ResourceVersion.TryParse(context.Version, out _) || context.BuildNumber <= 0 || context.Revision <= 0)
                throw new InvalidDataException("Resource build version, build number and revision must be valid.");
            // 包名会进入路径，必须非空。
            if (string.IsNullOrWhiteSpace(context.PackageName))
                throw new InvalidDataException("A resource package name is required.");
            // 构建目标 → 运行时平台。清单里的 Target 就是用它填的。
            var platform = ResourceUpdatePlatform.FromBuildTarget(context.Target);
            var remoteRoot = Path.GetFullPath(context.RemoteOutputDirectory);
            // 归一化输出目录，便于做前缀校验。
            outputDirectory = Path.GetFullPath(outputDirectory);
            // 关键防护：产物必须位于配置的远端根目录内，否则「发布」会写到任意路径。
            if (!outputDirectory.StartsWith(remoteRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Versioned resource content must be written inside the configured remote output directory.");
            // 目录不存在说明构建器根本没产出内容，继续下去会生成一份空清单。
            if (!Directory.Exists(outputDirectory))
                throw new DirectoryNotFoundException($"Resource build output '{outputDirectory}' does not exist.");
            // 产物目录里不允许残留旧的当前清单，否则会被下面的扫描当成普通文件写进新清单，造成自引用。
            if (File.Exists(Path.Combine(outputDirectory, ResourceVersionManifest.ManifestFileName)))
                throw new InvalidDataException("Resource build output must not contain a previous current manifest.");
            // 元数据文件名同样要做扁平化校验：它会参与 URL 拼接。
            ValidateFlatFileName(metadataFileName);
            var metadataPath = Path.Combine(outputDirectory, metadataFileName);
            // 元数据（catalog）必须存在。它是客户端唯一用来解析资源索引的文件。
            if (!File.Exists(metadataPath))
                throw new FileNotFoundException("Resource catalog or manifest metadata is missing.", metadataPath);
            // 流式计算元数据哈希，避免大 catalog 一次性读入内存。
            string metadataHash;
            using (var metadataStream = File.OpenRead(metadataPath))
                metadataHash = ResourceVersionManifest.ComputeSha256(metadataStream);
            // 递归扫描所有文件，但下面会强制要求它们都在同一层。
            var files = Directory.GetFiles(outputDirectory, "*", SearchOption.AllDirectories)
                .Select(path =>
                {
                    // 扁平化校验：任何子目录里的文件都说明产物结构不符合客户端约定。
                    if (!string.Equals(Path.GetDirectoryName(path), outputDirectory, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Resource build output must contain unique flat file names.");
                    return path;
                })
                // 过滤构建器产生的中间文件与旧清单，不把它们纳入版本。
                .Where(path =>
                    !path.EndsWith(".report", StringComparison.OrdinalIgnoreCase) &&
                    !path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(Path.GetFileName(path), ResourceVersionManifest.ManifestFileName, StringComparison.OrdinalIgnoreCase))
                // 按文件名排序：清单内容因此稳定可复现，便于 diff 与排查。
                .OrderBy(path => Path.GetFileName(path), StringComparer.Ordinal)
                .ToArray();
            // 逐个文件计算大小与哈希。
            var entries = files.Select(path =>
            {
                using var stream = File.OpenRead(path);
                return new ResourceVersionFile
                {
                    FileName = Path.GetFileName(path),
                    SizeBytes = stream.Length,
                    Sha256 = ResourceVersionManifest.ComputeSha256(stream)
                };
            }).ToArray();
            // 组装清单。PublishedAtUtcTicks 用当前时间，仅用于展示与排查。
            var manifest = new ResourceVersionManifest
            {
                SchemaVersion = ResourceVersionManifest.CurrentSchemaVersion,
                Backend = context.Backend.ToString(),
                PackageName = context.PackageName,
                Target = platform.ToString(),
                Version = context.Version,
                BuildNumber = context.BuildNumber,
                Revision = context.Revision,
                NativeVersion = context.NativeVersion,
                ContentPath = context.ContentPath,
                PublishedAtUtcTicks = DateTime.UtcNow.Ticks,
                // 最低应用版本取资源版本号：资源与客户端版本同名发布是当前流水线的约定。
                MinimumApplicationVersion = context.Version,
                MetadataFileName = metadataFileName,
                ManifestSha256 = metadataHash,
                DownloadSizeBytes = entries.Sum(file => file.SizeBytes),
                FileCount = entries.Length,
                Files = entries
            };
            // 用运行期同一套校验器再验一遍，确保「构建成功 = 客户端一定接受」。
            // checkApplicationCompatibility: false —— 构建机上的 Application.version 无意义。
            ResourceVersionManifestReader.Validate(
                manifest, context.Backend, context.PackageName, platform, string.Empty,
                checkApplicationCompatibility: false);
            return manifest;
        }

        /// <summary>
        /// 写出「当前版本指针」清单（<c>resource-version.json</c>）。
        /// </summary>
        /// <param name="context">构建上下文。</param>
        /// <param name="manifest">已生成的清单。</param>
        /// <returns>清单文件路径。</returns>
        /// <exception cref="ArgumentNullException">任一参数为 null 时抛出。</exception>
        /// <exception cref="InvalidDataException">清单与上下文不匹配时抛出。</exception>
        /// <remarks>
        /// 这个文件是客户端「检查更新」时唯一请求的地址，因此它是整个发布流程的提交点：
        /// 只要它被更新，所有客户端下次启动都会看到新版本。
        /// 先校验清单与上下文一致，再原子写入，避免写出一份指向错误版本的指针。
        /// </remarks>
        public static string PublishCurrentManifest(ResourceUpdateBuildContext context, ResourceVersionManifest manifest)
        {
            if (context == null)
                throw new ArgumentNullException(nameof(context));
            if (manifest == null)
                throw new ArgumentNullException(nameof(manifest));
            // 四项身份必须完全对应：不一致的指针会让客户端去下载一个不存在的版本目录。
            if (manifest.Backend != context.Backend.ToString() || manifest.PackageName != context.PackageName ||
                manifest.NativeVersion != context.NativeVersion || manifest.ContentPath != context.ContentPath)
                throw new InvalidDataException("The current resource pointer does not match the selected build context.");
            // 写盘前再校验一次清单本身，防止被外部修改后写入。
            ResourceVersionManifestReader.Validate(
                manifest, context.Backend, context.PackageName, ResourceUpdatePlatform.FromBuildTarget(context.Target), string.Empty,
                checkApplicationCompatibility: false);
            var remoteRoot = Path.GetFullPath(context.RemoteOutputDirectory);
            // 远端根目录可能还不存在。
            Directory.CreateDirectory(remoteRoot);
            // 指针文件固定放在根目录，文件名与运行时的常量一致。
            var manifestPath = Path.Combine(remoteRoot, ResourceVersionManifest.ManifestFileName);
            // 原子写入：指针文件被写坏会让所有客户端更新失败，代价极高。
            AtomicWriteText(manifestPath, manifest.ToJson());
            AssetDatabase.Refresh();
            return manifestPath;
        }

        /// <summary>
        /// 原子写文本：先写临时文件再替换。
        /// </summary>
        /// <param name="path">目标路径。</param>
        /// <param name="text">文本内容。</param>
        /// <returns>无返回值。</returns>
        /// <remarks>
        /// 不用 <c>File.WriteAllText</c> 直接覆盖：中途失败（磁盘满、进程被杀）会留下半个文件，
        /// 而半个 JSON 对客户端来说等同于「版本指针损坏」。
        /// 用不带 BOM 的 UTF-8：运行时的严格 UTF-8 解码不接受 BOM 之外的任何杂质，
        /// 保持与运行时写出格式一致最省事。
        /// </remarks>
        private static void AtomicWriteText(string path, string text)
        {
            // 固定后缀的临时文件：构建是单进程串行的，不需要随机名。
            var temporaryPath = path + ".tmp";
            try
            {
                // 先写临时文件。
                File.WriteAllText(temporaryPath, text, new UTF8Encoding(false));
                // 已有文件走原子替换，否则直接改名。
                if (File.Exists(path))
                    File.Replace(temporaryPath, path, null);
                else
                    File.Move(temporaryPath, path);
            }
            finally
            {
                // 兜底清理临时文件，避免失败后残留垃圾。
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
        }

        /// <summary>
        /// 校验元数据文件名是否是安全的扁平文件名。
        /// </summary>
        /// <param name="fileName">待校验的文件名。</param>
        /// <exception cref="InvalidDataException">非法时抛出。</exception>
        /// <remarks>规则与客户端侧完全一致，保证构建产出的名字一定能被客户端接受。</remarks>
        private static void ValidateFlatFileName(string? fileName)
        {
            // 长度上限、非法字符与路径分隔符、.. 片段，逐项检查。
            if (fileName is null || string.IsNullOrWhiteSpace(fileName) || fileName.Length > 240 ||
                fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                fileName.Contains('/') || fileName.Contains('\\') || fileName.Contains("..", StringComparison.Ordinal) ||
                fileName is "." or "..")
                throw new InvalidDataException("Resource metadata file name is not a safe flat file name.");
        }

    }
}
