#nullable enable

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;

namespace Frame.Core
{
    /// <summary>
    /// 从 StreamingAssets 读取随包内置的热更包，作为「远端不可用时的保底版本」。
    /// </summary>
    /// <remarks>
    /// 为什么不能直接用 <see cref="File"/> 读：Android 上 StreamingAssets 位于 APK（jar）内部，
    /// 根本没有可用文件路径，必须通过 <see cref="UnityWebRequest"/> 走 <c>jar:file://</c> 协议。
    /// 因此这里做了双路径：能用目录读就用目录读（PC/编辑器快得多），否则走网络请求。
    /// </remarks>
    public sealed class HotUpdateStreamingAssetsPackageSource : IHotUpdatePackageSource
    {
        /// <summary>包目录路径。在 Android 上可能是 URL 而非真实目录。</summary>
        private readonly string _packageDirectory;

        /// <param name="codePackageName">代码包名，会拼在 StreamingAssets 之下。</param>
        public HotUpdateStreamingAssetsPackageSource(string codePackageName)
        {
            // 包名先做安全校验；这里虽然来自本地配置，但保持与远端一致的严格标准。
            _packageDirectory = Path.Combine(Application.streamingAssetsPath, HotUpdatePackagePaths.ValidateCodePackageName(codePackageName));
        }

        /// <summary>拷贝清单文件。</summary>
        public Task CopyManifestAsync(string destinationPath, CancellationToken cancellationToken = default)
            => CopyAsync(HotUpdatePackagePaths.ManifestFileName, destinationPath, cancellationToken);

        /// <summary>拷贝指定文件。</summary>
        public Task CopyFileAsync(string fileName, string destinationPath, CancellationToken cancellationToken = default)
            => CopyAsync(fileName, destinationPath, cancellationToken);

        /// <summary>拷贝逻辑：优先走本地目录，其次走 UnityWebRequest。</summary>
        private async Task CopyAsync(string fileName, string destinationPath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // 能当目录访问（PC、Mac、编辑器）就直接复用目录实现，避免走一遍 HTTP 栈。
            if (Directory.Exists(_packageDirectory))
            {
                await new HotUpdateDirectoryPackageSource(_packageDirectory).CopyFileAsync(fileName, destinationPath, cancellationToken);
                return;
            }

            // ---- Android / WebGL 路径：拼 URL 后用 UnityWebRequest 读取 ----
            // 文件名要转义，避免空格或特殊字符破坏 URL 结构。
            var sourceUrl = _packageDirectory.TrimEnd('/') + "/" + Uri.EscapeDataString(fileName);

            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);

            using var request = UnityWebRequest.Get(sourceUrl);

            // 取消时直接中止请求，让下面的等待循环尽快退出。
            using var registration = cancellationToken.Register(request.Abort);
            var operation = request.SendWebRequest();

            // 轮询等待。这里用 Task.Yield 而非 Task.Delay：Yield 每帧回到主线程，
            // 既保持 WebGL 单线程下的推进，又能及时响应取消。
            while (!operation.isDone)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
            }

            // Abort 之后 isDone 也会变 true，需要再检查一次取消状态才能正确报取消而不是报网络错误。
            cancellationToken.ThrowIfCancellationRequested();
            if (request.result != UnityWebRequest.Result.Success)
                throw new InvalidDataException($"Bundled hot update file '{fileName}' could not be read: {request.error}");

            // 先写临时文件再原子改名：避免写到一半崩溃留下半截文件，下次启动被当成完整包。
            var temporaryPath = destinationPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temporaryPath, request.downloadHandler.data, cancellationToken);

                // File.Move 在同分区内是原子操作，目标已存在时会抛异常（符合「不应覆盖」的预期）。
                File.Move(temporaryPath, destinationPath);
            }
            finally
            {
                // 无论成功或异常，临时文件都不能残留。
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
        }
    }
}
