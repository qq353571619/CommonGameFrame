#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;

// 允许后端实现与测试访问 internal 辅助方法（URL 拼接、哈希计算等），
// 但不对业务程序集公开：这些都是「用错就会出安全事故」的底层能力。
[assembly: InternalsVisibleTo("Frame.Resources.Addressables")]
[assembly: InternalsVisibleTo("Frame.Resources.YooAsset")]
[assembly: InternalsVisibleTo("Frame.Tests")]

namespace Frame.Resources
{
    /// <summary>
    /// 热更专用的 HTTP 工具。所有网络请求都必须经过这里，以便统一施加超时、重试、大小限制与协议校验。
    /// </summary>
    /// <remarks>
    /// 不用 <c>HttpClient</c> 而用 <see cref="UnityWebRequest"/>，是因为后者能复用 Unity 的连接池、
    /// 遵循平台的网络策略（代理、证书），并且在 WebGL 上是唯一可用的实现。
    /// 每个请求都新建 <see cref="UnityWebRequest"/> 而不是复用：它的实例不支持并发，
    /// 复用一个实例是移动端崩溃的常见原因。
    /// 安全上做了三件事：强制 HTTPS（真机）、拒绝跨协议降级重定向、限制响应体大小。
    /// </remarks>
    internal static class ResourceUpdateHttp
    {
        /// <summary>
        /// 以字节数组形式 GET 一个 URL，带重试与大小限制。
        /// </summary>
        /// <param name="url">绝对地址，允许带查询串。</param>
        /// <param name="timeoutSeconds">单次请求超时秒数。</param>
        /// <param name="retryCount">重试次数（不含首次），总请求次数为 retryCount + 1。</param>
        /// <param name="maximumBytes">响应体大小上限，超出即中断。</param>
        /// <param name="cancellationToken">取消令牌，取消会立即中止底层请求。</param>
        /// <returns>响应体字节。</returns>
        /// <exception cref="InvalidOperationException">URL 非法或使用明文 HTTP 时抛出。</exception>
        /// <exception cref="InvalidDataException">响应超限、重定向过多、重定向不安全时抛出（不重试）。</exception>
        /// <exception cref="ResourceUpdateException">HTTP 失败或状态码非 2xx 时抛出。</exception>
        /// <exception cref="OperationCanceledException">被取消时抛出，不重试。</exception>
        /// <remarks>
        /// 校验类异常（<see cref="InvalidDataException"/>）不重试：内容超限或重定向不合法说明服务端配置有问题，
        /// 重试只会让玩家多等几秒再失败。
        /// </remarks>
        public static async Task<byte[]> GetAsync(
            string url,
            int timeoutSeconds,
            int retryCount,
            int maximumBytes,
            CancellationToken cancellationToken)
        {
            // 入口先校验一次，避免明显非法的 URL 进入重试循环。
            ValidateUrl(url, allowQuery: true);
            if (maximumBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(maximumBytes));
            // file:// 只在编辑器里放行，用于本地模拟 CDN；真机上不允许读本地文件绕过更新。
            var uri = new Uri(url);
            if (Application.isEditor && uri.Scheme == Uri.UriSchemeFile)
                return ReadLocalFile(uri.LocalPath, maximumBytes, cancellationToken);
            // 重试循环从 0 开始，attempt == retryCount 时是最后一次尝试。
            Exception? lastError = null;
            for (var attempt = 0; attempt <= retryCount; attempt++)
            {
                // 每轮开始都要检查取消：重试等待期间可能已被取消。
                cancellationToken.ThrowIfCancellationRequested();
                var currentUrl = url;
                var redirectCount = 0;
                try
                {
                    // 手动跟随重定向而不是交给 UnityWebRequest：需要校验每一跳的协议，防止 HTTPS 被降级成 HTTP。
                    // 因此下面把 redirectLimit 设为 0，由我们自己处理 3xx。
                    while (true)
                    {
                        ValidateUrl(currentUrl, allowQuery: true);
                        // 用自定义 DownloadHandler 而不是 DownloadHandlerBuffer：只有流式接收才能在超限时立刻掐断，
                        // 否则恶意/错误的超大响应会先把内存吃满。
                        using var handler = new BoundedDownloadHandler(maximumBytes);
                        using var request = new UnityWebRequest(currentUrl, UnityWebRequest.kHttpVerbGET, handler, null);
                        // 超时按秒设：UnityWebRequest 的单位就是秒，设 0 表示永不超时（坚决不用）。
                        request.timeout = timeoutSeconds;
                        request.redirectLimit = 0;
                        // 强制不走缓存：热更必须拿到服务端的最新清单，缓存命中会导致版本判断错误。
                        // 这也顺便绕开了部分 CDN 对 3xx 的缓存。
                        request.SetRequestHeader("Cache-Control", "no-cache");
                        // 取消令牌直接绑定到 Abort：UnityWebRequest 自身不感知 CancellationToken，必须手动桥接。
                        using var registration = cancellationToken.Register(request.Abort);
                        var operation = request.SendWebRequest();
                        // 不能用 await operation：SendWebRequest 返回的 AsyncOperation 在 Unity 里不能直接 await（部分版本会死锁），
                        // 因此用轮询 + Task.Yield 的方式推进，代价是每帧最多一次唤醒，对下载场景完全够用。
                        while (!operation.isDone)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            // 传输途中就检查是否超限：等传完再判断，磁盘与内存可能已经被写爆了。
                            if (handler.ExceededMaximum)
                            {
                                request.Abort();
                                throw new InvalidDataException("Resource response exceeds the configured size limit.");
                            }
                            // Task.Yield 而非 Task.Delay：Yield 回到主线程的下一帧，保证轮询不消耗时间片，
                            // 也保证 UnityWebRequest 的进度回调能在主线程被正常触发。
                            await Task.Yield();
                        }

                        // operation 结束后再检查一次：最后一帧的数据可能刚好把上限撑破。
                        cancellationToken.ThrowIfCancellationRequested();
                        if (handler.ExceededMaximum)
                            throw new InvalidDataException("Resource response exceeds the configured size limit.");
                        // 3xx 由我们手动跟随，因此不会进入下面的 Result 判断。
                        if (IsRedirect(request.responseCode))
                        {
                            // 重定向上限 5 跳：正常 CDN 顶多 1~2 跳，超过说明配置有问题或存在重定向环。
                            if (redirectCount++ >= 5)
                                throw new InvalidDataException("Resource request exceeded the redirect limit.");
                            // Location 可能是相对地址，必须基于当前 URL 解析；ResolveRedirect 同时校验了协议。
                            var location = request.GetResponseHeader("Location");
                            currentUrl = ResolveRedirect(new Uri(currentUrl), location).AbsoluteUri;
                            continue;
                        }
                        // UnityWebRequest 把网络错误与协议错误分开上报，两者都要转成统一的热更错误码，
                        // 否则上层要同时处理两种异常类型。
                        if (request.result == UnityWebRequest.Result.ConnectionError ||
                            request.result == UnityWebRequest.Result.ProtocolError)
                        {
                            throw new ResourceUpdateException(
                                ResourceUpdateErrorCode.Network,
                                $"Resource request failed with HTTP {(int)request.responseCode}: {request.error}");
                        }
                        // 兜底：有些平台在 4xx/5xx 时不置 Result 为 ProtocolError，必须显式检查状态码。
                        if (request.responseCode < 200 || request.responseCode >= 300)
                        {
                            throw new ResourceUpdateException(
                                ResourceUpdateErrorCode.Network,
                                $"Resource request returned HTTP {(int)request.responseCode}.");
                        }
                        return handler.ToArray();
                    }
                }
                // 取消是调用方的主动行为，不能当成失败重试。
                catch (OperationCanceledException)
                {
                    throw;
                }
                // 这里吞掉异常继续循环，异常本身留到最后一轮再抛，避免中间轮次的错误信息盖住真正的根因。
                catch (Exception exception)
                {
                    lastError = exception;
                    // 内容非法不重试（见方法注释）；次数耗尽也不再重试。
                    if (attempt == retryCount || exception is InvalidDataException)
                        throw;
                    // 线性退避（200ms 起，每轮 +200ms）而不是固定间隔：网络拥塞时固定间隔会持续加剧拥塞。
                    // 用乘法而非指数是为了让总等待时间可控，玩家等不了指数退避那么久。
                    await Task.Delay(TimeSpan.FromMilliseconds(200 * (attempt + 1)), cancellationToken);
                }
            }
            // 理论不可达（循环里要么 return 要么 throw），保留是为了让编译器确认所有路径都有返回，
            // 也防止未来改动 retryCount 的语义时静默返回 null。
            throw lastError ?? new ResourceUpdateException(ResourceUpdateErrorCode.Network, "Resource request failed.");
        }

        /// <summary>
        /// GET 一个 URL 并按 UTF-8 解码成文本。
        /// </summary>
        /// <param name="url">绝对地址。</param>
        /// <param name="timeoutSeconds">单次请求超时秒数。</param>
        /// <param name="retryCount">重试次数。</param>
        /// <param name="maximumBytes">响应体大小上限。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>响应文本。</returns>
        /// <exception cref="InvalidDataException">响应不是合法 UTF-8 时抛出。</exception>
        /// <remarks>
        /// 用 <c>throwOnInvalidBytes: true</c> 的严格解码：CDN 返回 HTML 错误页时，
        /// 宽松解码会得到一堆看起来像正常文本的乱码，后续 JSON 解析报错的位置会离真正原因很远。
        /// 严格解码能在这里就明确指出「这不是文本」。
        /// </remarks>
        public static async Task<string> GetTextAsync(
            string url,
            int timeoutSeconds,
            int retryCount,
            int maximumBytes,
            CancellationToken cancellationToken)
        {
            var bytes = await GetAsync(url, timeoutSeconds, retryCount, maximumBytes, cancellationToken);
            try
            {
                return new UTF8Encoding(false, true).GetString(bytes);
            }
            catch (DecoderFallbackException exception)
            {
                throw new InvalidDataException("Resource response is not valid UTF-8.", exception);
            }
        }

        /// <summary>
        /// 基于当前地址解析重定向目标，并校验其安全性。
        /// </summary>
        /// <param name="currentUrl">当前地址。</param>
        /// <param name="location">响应头里的 Location，可为 null。</param>
        /// <returns>解析后的绝对地址。</returns>
        /// <exception cref="InvalidDataException">Location 缺失、无法解析，或从 HTTPS 降级到 HTTP 时抛出。</exception>
        /// <remarks>
        /// 只禁止「HTTPS → HTTP」的降级，允许 HTTP → HTTPS（升级方向是安全的）。
        /// 不做同源限制：资源 CDN 与清单服务常常不同域，限制同源会让部署失去灵活性。
        /// </remarks>
        internal static Uri ResolveRedirect(Uri currentUrl, string? location)
        {
            if (string.IsNullOrWhiteSpace(location) ||
                !Uri.TryCreate(currentUrl, location, out var next) ||
                (currentUrl.Scheme == Uri.UriSchemeHttps && next.Scheme == Uri.UriSchemeHttp))
                throw new InvalidDataException("Resource request returned an invalid or insecure redirect.");
            return next;
        }

        /// <summary>判断状态码是否为需要手动跟随的重定向。</summary>
        /// <param name="responseCode">HTTP 状态码。</param>
        /// <returns>是重定向时返回 true。</returns>
        /// <remarks>
        /// 只列这几项：300（多选）与 304（未修改）没有可用于跳转的 Location 语义，
        /// 把它们当重定向处理会导致死循环。
        /// </remarks>
        private static bool IsRedirect(long responseCode)
            => responseCode == 301 || responseCode == 302 || responseCode == 303 || responseCode == 307 || responseCode == 308;

        /// <summary>
        /// 读取本地文件，模拟一次网络响应。仅供编辑器下用 file:// 验证更新流程。
        /// </summary>
        /// <param name="path">本地绝对路径。</param>
        /// <param name="maximumBytes">大小上限。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>文件内容。</returns>
        /// <exception cref="InvalidDataException">文件超限或读取长度与文件长度不符时抛出。</exception>
        private static byte[] ReadLocalFile(string path, int maximumBytes, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            // 先看长度再做分配：直接 new byte[stream.Length] 遇到超大文件会瞬间 OOM。
            if (stream.Length > maximumBytes)
                throw new InvalidDataException("Resource response exceeds the configured size limit.");
            var bytes = new byte[(int)stream.Length];
            var offset = 0;
            // 循环读到凑满长度为止：单次 Read 不保证读满，尤其是网络盘与大文件。
            while (offset < bytes.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = stream.Read(bytes, offset, bytes.Length - offset);
                // 读到的字节比预期少，说明文件在读取过程中被截断，必须报错而不是返回半截数据。
                if (read == 0)
                    throw new InvalidDataException("Resource response ended before the expected file length.");
                offset += read;
            }
            cancellationToken.ThrowIfCancellationRequested();
            // 再试着读一个字节：能读到说明文件在打开后变长了（被别的进程追加），
            // 这种情况下返回的是截断内容，会让哈希校验失败，不如在这里直接报错。
            if (stream.ReadByte() >= 0)
                throw new InvalidDataException("Resource response exceeds the configured size limit.");
            return bytes;
        }

        /// <summary>
        /// 带大小上限的流式下载处理器。数据边到边写，超限即标记并丢弃后续数据。
        /// </summary>
        /// <remarks>
        /// 继承 <see cref="DownloadHandlerScript"/> 而不是 <see cref="DownloadHandlerBuffer"/>，
        /// 是因为后者无论如何都会把完整响应读进内存，无法防御超大响应。
        /// 标记超限后仍然返回 true 继续接收：返回 false 会在 Unity 内部抛出异常，
        /// 反而让错误信息变得不可控，由调用方检测标记后主动 Abort 更清晰。
        /// </remarks>
        private sealed class BoundedDownloadHandler : DownloadHandlerScript
        {
            /// <summary>允许接收的最大字节数。</summary>
            private readonly int _maximumBytes;
            /// <summary>累积缓冲区。用 <see cref="MemoryStream"/> 避免手写扩容逻辑。</summary>
            private readonly MemoryStream _buffer = new();

            /// <summary>构造处理器。</summary>
            /// <param name="maximumBytes">最大字节数。</param>
            public BoundedDownloadHandler(int maximumBytes)
            {
                _maximumBytes = maximumBytes;
            }

            /// <summary>是否已判定超限。一旦置位就不再接收数据，只保留标记供调用方中断请求。</summary>
            public bool ExceededMaximum { get; private set; }

        /// <summary>
            /// 收到 Content-Length 时的前置检查。能在传输开始前就拒绝明显超限的响应，省掉无谓的流量。
        /// </summary>
            /// <param name="contentLength">响应头声明的内容长度。</param>
        /// <remarks>
            /// 头部的长度可以缺省或撒谎（分块传输），所以这个方法只是第一道关，<see cref="ReceiveData"/> 才是真正的防线。
        /// </remarks>
            protected override void ReceiveContentLengthHeader(ulong contentLength)
            {
                ExceededMaximum |= contentLength > (ulong)_maximumBytes;
            }

        /// <summary>
            /// 接收一段数据。这里做真正的大小校验。
        /// </summary>
            /// <param name="data">数据缓冲。</param>
            /// <param name="dataLength">本次有效长度。</param>
            /// <returns>恒为 true，表示继续接收（超限由调用方根据 <see cref="ExceededMaximum"/> 主动中断）。</returns>
        /// <remarks>
            /// 先用减法判断再相加，避免 <c>_buffer.Length + dataLength</c> 在极端情况下整数溢出成负数而绕过校验。
        /// </remarks>
            protected override bool ReceiveData(byte[] data, int dataLength)
            {
                if (dataLength > _maximumBytes - _buffer.Length)
                {
                    ExceededMaximum = true;
                    return true;
                }
                _buffer.Write(data, 0, dataLength);
                return true;
            }

            /// <summary>导出完整响应体。</summary>
            /// <returns>响应字节。</returns>
            /// <exception cref="InvalidDataException">已超限或实际长度超限时抛出。</exception>
        /// <remarks>
            /// 这里再校验一次：<see cref="ExceededMaximum"/> 只反映「曾经超限」，
            /// 而缓冲区长度可能因为边界条件刚好卡在上限，双重确认后才交给上层解析。
        /// </remarks>
            public byte[] ToArray()
            {
                if (ExceededMaximum || _buffer.Length > _maximumBytes)
                    throw new InvalidDataException("Resource response exceeds the configured size limit.");
                return _buffer.ToArray();
            }
        }

        /// <summary>
        /// 校验 URL 的合法性与安全性。
        /// </summary>
        /// <param name="url">待校验的 URL。</param>
        /// <param name="allowQuery">是否允许查询串与片段。基础目录类 URL 不允许，因为它们要参与拼接。</param>
        /// <exception cref="InvalidOperationException">URL 非法、协议不在白名单、真机使用明文 HTTP 时抛出。</exception>
        /// <remarks>
        /// 这是所有网络入口的第一道闸门：上游配置、远端清单里的地址都会过这里，
        /// 确保即便服务端被入侵也无法把客户端指向 <c>file://</c> 或任意自定义协议。
        /// 明文 HTTP 在真机上只允许 localhost，方便对接本机调试服务。
        /// </remarks>
        public static void ValidateUrl(string url, bool allowQuery)
        {
            // 必须是绝对地址：相对地址在运行时没有可靠的基准，拼接后极易指向错误的主机。
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp &&
                 !(Application.isEditor && uri.Scheme == Uri.UriSchemeFile)) ||
                string.IsNullOrEmpty(uri.Host) && uri.Scheme != Uri.UriSchemeFile ||
                !allowQuery && (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)) ||
                !string.IsNullOrEmpty(uri.Fragment))
                throw new InvalidOperationException($"Resource update URL '{url}' is invalid.");
            // 生产环境的强制约束：明文 HTTP 可被中间人替换资源，等同于任意代码/资源注入。
            // 保留 localhost 例外是为了本地调试服务不必配证书。
            if (uri.Scheme == Uri.UriSchemeHttp && !Application.isEditor &&
                uri.Host != "localhost" && uri.Host != "127.0.0.1" && uri.Host != "::1")
                throw new InvalidOperationException("Production resource update URLs must use HTTPS.");
        }

        /// <summary>
        /// 把基础地址与文件名拼成完整 URL。
        /// </summary>
        /// <param name="baseUrl">基础地址，不允许带查询串。</param>
        /// <param name="fileName">文件名，不允许含路径分隔符。</param>
        /// <returns>完整 URL。</returns>
        /// <exception cref="InvalidOperationException">基础地址或文件名非法时抛出。</exception>
        /// <remarks>
        /// 文件名做了与包名同级的穿越校验：清单是外部输入，如果允许 <c>../</c>，
        /// 攻击者就能让客户端从任意路径（甚至是别的包）拉取文件，进而覆盖可执行资源。
        /// </remarks>
        public static string Combine(string baseUrl, string fileName)
        {
            ValidateUrl(baseUrl, allowQuery: false);
            if (string.IsNullOrWhiteSpace(fileName) || fileName.Contains('/') || fileName.Contains('\\') ||
                fileName.Contains("..", StringComparison.Ordinal))
                throw new InvalidOperationException($"Resource file name '{fileName}' is invalid.");
            return baseUrl.TrimEnd('/') + "/" + Uri.EscapeDataString(fileName);
        }

        /// <summary>
        /// 把基础地址、内容目录与文件名拼成完整 URL。
        /// </summary>
        /// <param name="baseUrl">基础地址。</param>
        /// <param name="contentPath">内容目录，允许用 <c>/</c> 分多级；为空时退化为两级拼接。</param>
        /// <param name="fileName">文件名。</param>
        /// <returns>完整 URL。</returns>
        /// <exception cref="InvalidOperationException">内容目录非法（含 <c>..</c>、空段、反斜杠、过长）时抛出。</exception>
        /// <remarks>
        /// 逐段校验并逐段转义：只整体转义会把 <c>/</c> 也转义掉，导致目录结构被压平成文件名。
        /// 200 字符上限来自对 CDN 与代理的保守假设，避免过长的 URL 被中间设备截断。
        /// </remarks>
        public static string Combine(string baseUrl, string contentPath, string fileName)
        {
            if (string.IsNullOrEmpty(contentPath))
                return Combine(baseUrl, fileName);
            if (contentPath.Length > 200 || contentPath.Contains('\\') ||
                contentPath.Split('/').Any(segment => string.IsNullOrWhiteSpace(segment) ||
                    segment is "." or ".." || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
                throw new InvalidOperationException("Resource content path is invalid.");
            return Combine(baseUrl.TrimEnd('/') + "/" + string.Join("/", contentPath.Split('/').Select(Uri.EscapeDataString)), fileName);
        }

        /// <summary>
        /// 把本地文件路径转成 <c>file://</c> URL。
        /// </summary>
        /// <param name="path">本地路径。</param>
        /// <returns>可用于 <see cref="UnityWebRequest"/> 的 URL。</returns>
        /// <remarks>
        /// <c>jar:file:</c> 开头的路径（Android 的 StreamingAssets）不能交给 <see cref="Uri"/> 解析，
        /// 否则会抛异常或把 <c>:</c> 转义掉，因此原样返回。
        /// </remarks>
        public static string FileUrl(string path)
        {
            if (path.StartsWith("jar:file:", StringComparison.OrdinalIgnoreCase))
                return path;
            var uri = new Uri(Path.GetFullPath(path));
            return uri.AbsoluteUri;
        }

        /// <summary>
        /// 在本地目录下拼接文件名。
        /// </summary>
        /// <param name="root">根目录，可以是普通路径或 <c>jar:file:</c> 前缀的路径。</param>
        /// <param name="fileName">文件名，不允许含路径分隔符。</param>
        /// <returns>拼好的路径。</returns>
        /// <exception cref="InvalidOperationException">文件名非法时抛出。</exception>
        /// <remarks>
        /// 与 <see cref="Combine(string, string)"/> 分开的原因：本地路径必须用平台分隔符，
        /// 而 <see cref="Path.Combine"/> 在 Android 的 jar 路径上会得到错误结果，需要单独分支。
        /// </remarks>
        public static string AppendPath(string root, string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName) || fileName.Contains('/') || fileName.Contains('\\') ||
                fileName.Contains("..", StringComparison.Ordinal))
                throw new InvalidOperationException($"Resource file name '{fileName}' is invalid.");
            if (root.StartsWith("jar:file:", StringComparison.OrdinalIgnoreCase))
                return root.TrimEnd('/') + "/" + Uri.EscapeDataString(fileName);
            return Path.Combine(root, fileName);
        }
    }
}
