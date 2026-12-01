#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using UnityEngine;

namespace Frame.Core
{
    /// <summary>已激活的热更包：指向某个版本目录，并附带已解析的清单。</summary>
    public sealed class HotUpdateActivatedPackage
    {
        internal HotUpdateActivatedPackage(string versionDirectory, HotUpdateManifest manifest)
        {
            PackageDirectory = versionDirectory;
            Manifest = manifest;
        }

        /// <summary>版本目录的绝对路径（包内所有文件都在这里）。</summary>
        public string PackageDirectory { get; }

        /// <summary>该版本的清单。</summary>
        public HotUpdateManifest Manifest { get; }
    }

    /// <summary>
    /// 暂存包。新包先下载到 staging 目录，校验通过后才会被「升格」为正式版本。
    /// </summary>
    /// <remarks>
    /// 它实现了 <see cref="IDisposable"/> 并且 Dispose 时<b>删除整个目录</b>，
    /// 因此必须配合 <c>using</c> 使用：激活失败或中途异常时，半成品包会被自动清掉，不留垃圾。
    /// 一旦 <see cref="MarkCommitted"/> 被调用，Dispose 就不再删除——目录已经属于正式版本了。
    /// </remarks>
    public sealed class HotUpdateStagedPackage : IDisposable
    {
        /// <summary>保护状态位的锁。</summary>
        private readonly object _gate = new();

        /// <summary>是否已升格为正式版本。已升格的目录不能再被删除。</summary>
        private bool _committed;

        /// <summary>是否已释放，保证幂等。</summary>
        private bool _disposed;

        internal HotUpdateStagedPackage(string directoryPath)
        {
            DirectoryPath = directoryPath;
            ManifestPath = Path.Combine(directoryPath, HotUpdatePackagePaths.ManifestFileName);
        }

        /// <summary>暂存目录的绝对路径。</summary>
        public string DirectoryPath { get; }

        /// <summary>暂存清单的完整路径。</summary>
        public string ManifestPath { get; }

        /// <summary>标记为已升格。此后 Dispose 不再删除目录。</summary>
        internal void MarkCommitted()
        {
            lock (_gate)
                _committed = true;
        }

        /// <summary>释放暂存包。未升格的目录会被递归删除。</summary>
        public void Dispose()
        {
            lock (_gate)
            {
                // 已释放或已升格，都不该删目录。
                if (_disposed || _committed)
                    return;
                _disposed = true;
            }

            // 删除放在锁外：IO 可能较慢，不该阻塞其他线程的状态查询。
            if (Directory.Exists(DirectoryPath))
                Directory.Delete(DirectoryPath, recursive: true);
        }
    }

    /// <summary>
    /// 热更包存储。管理磁盘上的版本目录、暂存区与「当前激活版本」指针。
    /// </summary>
    /// <remarks>
    /// 目录布局（<c>persistentDataPath/HotUpdate</c> 为根）：
    /// <code>
    /// &lt;root&gt;/&lt;包名&gt;/active-package.txt     ← 指向当前激活的版本目录名
    /// &lt;root&gt;/&lt;包名&gt;/staging/&lt;guid&gt;/         ← 下载中的临时包
    /// &lt;root&gt;/&lt;包名&gt;/versions/&lt;版本&gt;-b&lt;构建号&gt;/ ← 已提交的正式版本
    /// </code>
    /// 关键点是「先落盘、再校验、最后改指针」：任何一步失败，旧指针仍然可用，
    /// 因此玩家永远不会因为更新失败而无法启动。
    /// </remarks>
    public sealed class HotUpdatePackageStore
    {
        /// <summary>记录当前激活版本目录名的指针文件名。</summary>
        private const string ActivePointerFileName = "active-package.txt";

        /// <summary>保护目录操作与指针写入的锁。</summary>
        private readonly object _gate = new();

        /// <summary>存储根目录（绝对路径）。</summary>
        private readonly string _rootDirectory;

        /// <param name="rootDirectory">自定义根目录，默认 <c>persistentDataPath/HotUpdate</c>。</param>
        public HotUpdatePackageStore(string? rootDirectory = null)
        {
            _rootDirectory = Path.GetFullPath(rootDirectory ?? Path.Combine(Application.persistentDataPath, "HotUpdate"));

            // 构造即建目录，后续操作不必处处判空。
            Directory.CreateDirectory(_rootDirectory);
        }

        /// <summary>创建一个新的暂存包目录，供下载写入。</summary>
        /// <param name="codePackageName">代码包名。</param>
        public HotUpdateStagedPackage CreateStagedPackage(string codePackageName)
        {
            var name = HotUpdatePackagePaths.ValidateCodePackageName(codePackageName);
            var stagingRoot = Path.Combine(GetPackageRoot(name), "staging");
            Directory.CreateDirectory(stagingRoot);

            // 用 GUID 命名：允许多个下载任务并存，也不会互相覆盖。
            var path = Path.Combine(stagingRoot, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return new HotUpdateStagedPackage(path);
        }

        /// <summary>提交暂存包并立即标记为激活版本。</summary>
        /// <returns>已激活的包。</returns>
        public HotUpdateActivatedPackage Commit(HotUpdateStagedPackage stagedPackage, HotUpdateManifest manifest)
        {
            if (stagedPackage == null)
                throw new ArgumentNullException(nameof(stagedPackage));
            if (manifest == null)
                throw new ArgumentNullException(nameof(manifest));

            // 校验在升格之前：哈希不符的包绝不能进入 versions 目录。
            HotUpdatePackageVerifier.Verify(manifest, stagedPackage.DirectoryPath);

            var codePackageName = HotUpdatePackagePaths.ValidateCodePackageName(manifest.CodePackageName);
            var packageRoot = GetPackageRoot(codePackageName);
            lock (_gate)
            {
                // 升格 + 改指针放在同一把锁里，保证「目录就绪」与「指向它」是一个整体。
                var activated = PromoteCore(stagedPackage, manifest, packageRoot);
                WriteActivePointer(packageRoot, Path.GetFileName(activated.PackageDirectory));
                return activated;
            }
        }

        /// <summary>
        /// 只升格为正式版本，<b>不</b>修改激活指针。
        /// 用于「下载好了但还没到切换时机」的场景，例如等玩家重启后再生效。
        /// </summary>
        public HotUpdateActivatedPackage Promote(HotUpdateStagedPackage stagedPackage, HotUpdateManifest manifest)
        {
            if (stagedPackage == null)
                throw new ArgumentNullException(nameof(stagedPackage));
            if (manifest == null)
                throw new ArgumentNullException(nameof(manifest));

            HotUpdatePackageVerifier.Verify(manifest, stagedPackage.DirectoryPath);

            var codePackageName = HotUpdatePackagePaths.ValidateCodePackageName(manifest.CodePackageName);
            lock (_gate)
                return PromoteCore(stagedPackage, manifest, GetPackageRoot(codePackageName));
        }

        /// <summary>把一个已存在于 versions 目录的包设为激活版本（例如版本回滚）。</summary>
        public void Activate(string codePackageName, HotUpdateActivatedPackage package)
        {
            var name = HotUpdatePackagePaths.ValidateCodePackageName(codePackageName);
            if (package == null)
                throw new ArgumentNullException(nameof(package));

            // 包名不匹配说明调用方拿错了包，直接拒绝，避免把 A 游戏的包指给 B。
            if (!string.Equals(package.Manifest.CodePackageName, name, StringComparison.Ordinal))
                throw new InvalidDataException("Hot update package belongs to another code package.");

            var packageRoot = GetPackageRoot(name);
            var expectedDirectory = Path.Combine(packageRoot, "versions", GetVersionDirectoryName(package.Manifest));

            // 双重确认：目录必须正好是「该版本的规范位置」且真实存在。
            // 这样即使调用方传入了任意路径的 ActivatedPackage，也无法把指针指向包外。
            if (!string.Equals(Path.GetFullPath(package.PackageDirectory), expectedDirectory, StringComparison.OrdinalIgnoreCase) ||
                !Directory.Exists(expectedDirectory))
                throw new InvalidDataException("Hot update package is not stored in its version directory.");

            lock (_gate)
                WriteActivePointer(packageRoot, Path.GetFileName(expectedDirectory));
        }

        /// <summary>
        /// 升格核心逻辑：把暂存目录移动到 versions 下的版本目录。
        /// </summary>
        /// <remarks>
        /// 目标目录已存在时不再移动，而是比对清单哈希：
        /// 内容一致视为「同包重装」直接复用；内容不一致则报错——
        /// 因为同一个版本号对应两份不同内容会让线上排查彻底失去基准。
        /// </remarks>
        private static HotUpdateActivatedPackage PromoteCore(
            HotUpdateStagedPackage stagedPackage,
            HotUpdateManifest manifest,
            string packageRoot)
        {
            var versionDirectoryName = GetVersionDirectoryName(manifest);
            var versionsRoot = Path.Combine(packageRoot, "versions");
            Directory.CreateDirectory(versionsRoot);
            var versionDirectory = Path.Combine(versionsRoot, versionDirectoryName);

            if (Directory.Exists(versionDirectory))
            {
                // 已存在：先确认它自身是完整可用的。
                HotUpdatePackageVerifier.Verify(manifest, versionDirectory);

                // 再比对清单内容是否与本次要提交的一致。
                if (!string.Equals(
                        HotUpdatePackagePaths.ComputeSha256(Path.Combine(versionDirectory, HotUpdatePackagePaths.ManifestFileName)),
                        HotUpdatePackagePaths.ComputeSha256(stagedPackage.ManifestPath),
                        StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Hot update version '{manifest.Version}-b{manifest.BuildNumber}' already exists with different content.");

                // 内容相同：丢弃暂存目录，复用已有版本。
                if (Directory.Exists(stagedPackage.DirectoryPath))
                    Directory.Delete(stagedPackage.DirectoryPath, recursive: true);

                // 必须先标记再 Dispose 之前的语义：这里已手动删除，标记防止 using 时重复删除。
                stagedPackage.MarkCommitted();
                return new HotUpdateActivatedPackage(versionDirectory, manifest);
            }

            // 常规路径：整体移动（同卷内是原子目录重命名，比逐文件拷贝快且安全）。
            Directory.Move(stagedPackage.DirectoryPath, versionDirectory);

            // 目录已归正式版本所有，阻止 Dispose 时把它删掉。
            stagedPackage.MarkCommitted();
            return new HotUpdateActivatedPackage(versionDirectory, manifest);
        }

        /// <summary>读取当前激活版本。无激活版本时返回 null。</summary>
        public HotUpdateActivatedPackage? GetActive(string codePackageName)
        {
            var name = HotUpdatePackagePaths.ValidateCodePackageName(codePackageName);
            var packageRoot = GetPackageRoot(name);
            var pointerPath = Path.Combine(packageRoot, ActivePointerFileName);
            lock (_gate)
            {
                // 指针不存在 = 从未热更过，属于正常情况（首装用户）。
                if (!File.Exists(pointerPath))
                    return null;

                var versionDirectoryName = File.ReadAllText(pointerPath).Trim();

                // 指针内容为空：回滚时写入空串表示「回到包内版本」。
                if (versionDirectoryName.Length == 0)
                    return null;

                // 指针文件也可能被外部改坏，这里按不可信输入校验，防止路径穿越。
                if (versionDirectoryName != Path.GetFileName(versionDirectoryName) ||
                    versionDirectoryName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    throw new InvalidDataException("Hot update active-package pointer is invalid.");

                var versionDirectory = Path.Combine(packageRoot, "versions", versionDirectoryName);
                if (!Directory.Exists(versionDirectory))
                    throw new DirectoryNotFoundException("Hot update active package directory is missing.");

                // 重新解析清单而不缓存：清单里含校验信息，必须以磁盘上的为准。
                var manifest = HotUpdateManifestReader.Read(
                    Path.Combine(versionDirectory, HotUpdatePackagePaths.ManifestFileName),
                    Application.platform);

                // 再核一次包名，防止指针被手工改成另一个包。
                if (!string.Equals(manifest.CodePackageName, name, StringComparison.Ordinal))
                    throw new InvalidDataException("Hot update active package pointer references another code package.");

                return new HotUpdateActivatedPackage(versionDirectory, manifest);
            }
        }

        /// <summary>回滚激活指针。<paramref name="previousPackage"/> 为 null 时表示回到包内版本。</summary>
        public void Rollback(string codePackageName, HotUpdateActivatedPackage? previousPackage)
        {
            var name = HotUpdatePackagePaths.ValidateCodePackageName(codePackageName);
            lock (_gate)
                WriteActivePointer(GetPackageRoot(name), previousPackage == null ? string.Empty : Path.GetFileName(previousPackage.PackageDirectory));
        }

        /// <summary>某个代码包的存储根目录。</summary>
        private string GetPackageRoot(string codePackageName)
            => Path.Combine(_rootDirectory, codePackageName);

        /// <summary>版本目录命名规则：语义化版本 + 构建号，构建号可区分「同版本重发」。</summary>
        private static string GetVersionDirectoryName(HotUpdateManifest manifest)
            => $"{HotUpdatePackagePaths.ValidateVersion(manifest.Version)}-b{manifest.BuildNumber}";

        /// <summary>
        /// 原子写激活指针。先写临时文件再替换，避免写到一半崩溃导致指针内容残缺、
        /// 下次启动既读不出有效版本、也无法回退。
        /// </summary>
        private static void WriteActivePointer(string packageRoot, string versionDirectoryName)
        {
            Directory.CreateDirectory(packageRoot);
            var pointerPath = Path.Combine(packageRoot, ActivePointerFileName);
            var temporaryPath = pointerPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporaryPath, versionDirectoryName);

                // File.Replace 是原子的「替换并保留备份」；目标不存在时只能用 Move。
                if (File.Exists(pointerPath))
                    File.Replace(temporaryPath, pointerPath, null);
                else
                    File.Move(temporaryPath, pointerPath);
            }
            finally
            {
                // 替换成功后临时文件已不存在，这里主要清理失败路径的残留。
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
        }
    }
}
