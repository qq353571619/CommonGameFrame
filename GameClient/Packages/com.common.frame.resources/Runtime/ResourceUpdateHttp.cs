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

[assembly: InternalsVisibleTo("Frame.Resources.Addressables")]
[assembly: InternalsVisibleTo("Frame.Resources.YooAsset")]
[assembly: InternalsVisibleTo("Frame.Tests")]

namespace Frame.Resources
{
    internal static class ResourceUpdateHttp
    {
        public static async Task<byte[]> GetAsync(
            string url,
            int timeoutSeconds,
            int retryCount,
            int maximumBytes,
            CancellationToken cancellationToken)
        {
            ValidateUrl(url, allowQuery: true);
            if (maximumBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(maximumBytes));
            var uri = new Uri(url);
            if (Application.isEditor && uri.Scheme == Uri.UriSchemeFile)
                return ReadLocalFile(uri.LocalPath, maximumBytes, cancellationToken);
            Exception? lastError = null;
            for (var attempt = 0; attempt <= retryCount; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var currentUrl = url;
                var redirectCount = 0;
                try
                {
                    while (true)
                    {
                        ValidateUrl(currentUrl, allowQuery: true);
                        using var handler = new BoundedDownloadHandler(maximumBytes);
                        using var request = new UnityWebRequest(currentUrl, UnityWebRequest.kHttpVerbGET, handler, null);
                        request.timeout = timeoutSeconds;
                        request.redirectLimit = 0;
                        request.SetRequestHeader("Cache-Control", "no-cache");
                        using var registration = cancellationToken.Register(request.Abort);
                        var operation = request.SendWebRequest();
                        while (!operation.isDone)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (handler.ExceededMaximum)
                            {
                                request.Abort();
                                throw new InvalidDataException("Resource response exceeds the configured size limit.");
                            }
                            await Task.Yield();
                        }

                        cancellationToken.ThrowIfCancellationRequested();
                        if (handler.ExceededMaximum)
                            throw new InvalidDataException("Resource response exceeds the configured size limit.");
                        if (IsRedirect(request.responseCode))
                        {
                            if (redirectCount++ >= 5)
                                throw new InvalidDataException("Resource request exceeded the redirect limit.");
                            var location = request.GetResponseHeader("Location");
                            currentUrl = ResolveRedirect(new Uri(currentUrl), location).AbsoluteUri;
                            continue;
                        }
                        if (request.result == UnityWebRequest.Result.ConnectionError ||
                            request.result == UnityWebRequest.Result.ProtocolError)
                        {
                            throw new ResourceUpdateException(
                                ResourceUpdateErrorCode.Network,
                                $"Resource request failed with HTTP {(int)request.responseCode}: {request.error}");
                        }
                        if (request.responseCode < 200 || request.responseCode >= 300)
                        {
                            throw new ResourceUpdateException(
                                ResourceUpdateErrorCode.Network,
                                $"Resource request returned HTTP {(int)request.responseCode}.");
                        }
                        return handler.ToArray();
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    lastError = exception;
                    if (attempt == retryCount || exception is InvalidDataException)
                        throw;
                    await Task.Delay(TimeSpan.FromMilliseconds(200 * (attempt + 1)), cancellationToken);
                }
            }
            throw lastError ?? new ResourceUpdateException(ResourceUpdateErrorCode.Network, "Resource request failed.");
        }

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

        internal static Uri ResolveRedirect(Uri currentUrl, string? location)
        {
            if (string.IsNullOrWhiteSpace(location) ||
                !Uri.TryCreate(currentUrl, location, out var next) ||
                (currentUrl.Scheme == Uri.UriSchemeHttps && next.Scheme == Uri.UriSchemeHttp))
                throw new InvalidDataException("Resource request returned an invalid or insecure redirect.");
            return next;
        }

        private static bool IsRedirect(long responseCode)
            => responseCode == 301 || responseCode == 302 || responseCode == 303 || responseCode == 307 || responseCode == 308;

        private static byte[] ReadLocalFile(string path, int maximumBytes, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > maximumBytes)
                throw new InvalidDataException("Resource response exceeds the configured size limit.");
            var bytes = new byte[(int)stream.Length];
            var offset = 0;
            while (offset < bytes.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = stream.Read(bytes, offset, bytes.Length - offset);
                if (read == 0)
                    throw new InvalidDataException("Resource response ended before the expected file length.");
                offset += read;
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (stream.ReadByte() >= 0)
                throw new InvalidDataException("Resource response exceeds the configured size limit.");
            return bytes;
        }

        private sealed class BoundedDownloadHandler : DownloadHandlerScript
        {
            private readonly int _maximumBytes;
            private readonly MemoryStream _buffer = new();

            public BoundedDownloadHandler(int maximumBytes)
            {
                _maximumBytes = maximumBytes;
            }

            public bool ExceededMaximum { get; private set; }

            protected override void ReceiveContentLengthHeader(ulong contentLength)
            {
                ExceededMaximum |= contentLength > (ulong)_maximumBytes;
            }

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

            public byte[] ToArray()
            {
                if (ExceededMaximum || _buffer.Length > _maximumBytes)
                    throw new InvalidDataException("Resource response exceeds the configured size limit.");
                return _buffer.ToArray();
            }
        }

        public static void ValidateUrl(string url, bool allowQuery)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp &&
                 !(Application.isEditor && uri.Scheme == Uri.UriSchemeFile)) ||
                string.IsNullOrEmpty(uri.Host) && uri.Scheme != Uri.UriSchemeFile ||
                !allowQuery && (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)) ||
                !string.IsNullOrEmpty(uri.Fragment))
                throw new InvalidOperationException($"Resource update URL '{url}' is invalid.");
            if (uri.Scheme == Uri.UriSchemeHttp && !Application.isEditor &&
                uri.Host != "localhost" && uri.Host != "127.0.0.1" && uri.Host != "::1")
                throw new InvalidOperationException("Production resource update URLs must use HTTPS.");
        }

        public static string Combine(string baseUrl, string fileName)
        {
            ValidateUrl(baseUrl, allowQuery: false);
            if (string.IsNullOrWhiteSpace(fileName) || fileName.Contains('/') || fileName.Contains('\\') ||
                fileName.Contains("..", StringComparison.Ordinal))
                throw new InvalidOperationException($"Resource file name '{fileName}' is invalid.");
            return baseUrl.TrimEnd('/') + "/" + Uri.EscapeDataString(fileName);
        }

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

        public static string FileUrl(string path)
        {
            if (path.StartsWith("jar:file:", StringComparison.OrdinalIgnoreCase))
                return path;
            var uri = new Uri(Path.GetFullPath(path));
            return uri.AbsoluteUri;
        }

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
