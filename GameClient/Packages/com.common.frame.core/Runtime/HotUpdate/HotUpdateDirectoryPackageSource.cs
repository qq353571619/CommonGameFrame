#nullable enable

using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Frame.Core
{
    /// <summary>
    /// 热更包来源抽象。把「包从哪来」与「包怎么校验、怎么加载」解耦，
    /// 因此同一套运行期流程可以对接本地目录、CDN 下载、内置 StreamingAssets、甚至是编辑器模拟源。
    /// </summary>
    /// <remarks>
    /// 接口刻意只提供「拷贝到指定路径」而不提供「读取字节」：
    /// 让实现方可以流式处理大文件，也便于运行期统一按 SHA-256 对落地文件做校验。
    /// </remarks>
    public interface IHotUpdatePackageSource
    {
        /// <summary>把清单文件拷贝到 <paramref name="destinationPath"/>。</summary>
        Task CopyManifestAsync(string destinationPath, CancellationToken cancellationToken = default);

        /// <summary>把指定文件拷贝到 <paramref name="destinationPath"/>。</summary>
        /// <param name="fileName">包内相对文件名。</param>
        Task CopyFileAsync(string fileName, string destinationPath, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// 从本地目录读取热更包。主要用于编辑器调试、内部测试包、以及已下载到本地的缓存包。
    /// </summary>
    public sealed class HotUpdateDirectoryPackageSource : IHotUpdatePackageSource
    {
        /// <summary>包根目录的绝对路径。</summary>
        private readonly string _packageDirectory;

        /// <param name="packageDirectory">包所在目录。</param>
        public HotUpdateDirectoryPackageSource(string packageDirectory)
        {
            if (string.IsNullOrWhiteSpace(packageDirectory))
                throw new System.ArgumentNullException(nameof(packageDirectory));

            // 构造时即规范化为绝对路径：后续所有取文件操作都基于它做越界判断。
            _packageDirectory = Path.GetFullPath(packageDirectory);
        }

        /// <summary>拷贝清单文件。</summary>
        public Task CopyManifestAsync(string destinationPath, CancellationToken cancellationToken = default)
            => CopyAsync(HotUpdatePackagePaths.ManifestFileName, destinationPath, cancellationToken);

        /// <summary>拷贝指定的包内文件。</summary>
        public Task CopyFileAsync(string fileName, string destinationPath, CancellationToken cancellationToken = default)
            => CopyAsync(fileName, destinationPath, cancellationToken);

        /// <summary>实际拷贝逻辑。</summary>
        private async Task CopyAsync(string fileName, string destinationPath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // 走统一的路径解析，防止清单里塞入 ../ 之类的文件名读到包外内容。
            var sourcePath = HotUpdatePackagePaths.ResolvePackageFile(_packageDirectory, fileName);
            if (!File.Exists(sourcePath))
                throw new FileNotFoundException($"Hot update package file '{fileName}' was not found.", sourcePath);

            // 目标目录可能还不存在（首次下载），提前创建，避免 File.Create 抛目录不存在。
            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);

            using var source = File.OpenRead(sourcePath);
            using var destination = File.Create(destinationPath);

            // 81920 = 80KB，是 .NET 流拷贝的默认块大小：足够摊薄系统调用开销，又不至于占用过多内存。
            await source.CopyToAsync(destination, 81920, cancellationToken);
        }
    }
}
