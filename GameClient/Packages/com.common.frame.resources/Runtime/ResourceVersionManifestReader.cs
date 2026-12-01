#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;

namespace Frame.Resources
{
    /// <summary>
    /// 版本清单的解析与校验器。把「一段不可信的 JSON」变成「一份可以放心执行的清单」。
    /// </summary>
    /// <remarks>
    /// 清单来自网络，是整个热更链路中唯一的不可信输入，因此这里的校验是防御性的、逐项穷举的：
    /// 结构（字段白名单、重复字段、嵌套深度）→ 身份（后端、包名、平台）→ 一致性（目录名由版本三元组推导）→
    /// 安全性（文件名不能穿越）→ 完整性（文件总数、总字节、元数据哈希）→ 兼容性（最低应用版本）。
    ///
    /// 之所以先跑一遍手写扫描再交给 <see cref="JsonUtility"/>，是因为 <see cref="JsonUtility"/> 非常宽容：
    /// 它会静默忽略未知字段、把重复字段当成后者覆盖、把类型不符的值变成默认值。
    /// 对于「决定客户端下载并执行什么」的配置文件，静默容错等于把攻击面交给服务端。
    /// </remarks>
    public static class ResourceVersionManifestReader
    {
        /// <summary>
        /// 解析并校验清单 JSON。
        /// </summary>
        /// <param name="json">清单 JSON 文本。</param>
        /// <param name="backend">当前资源后端，必须与清单声明一致。</param>
        /// <param name="packageName">当前资源包名，必须与清单声明一致。</param>
        /// <param name="platform">当前运行平台，必须与清单声明一致。</param>
        /// <param name="minimumApplicationVersion">当前应用版本，用于兼容性判断；传空字符串表示跳过。</param>
        /// <param name="maximumBytes">JSON 字节数上限，默认 2 MiB。</param>
        /// <param name="checkApplicationCompatibility">是否真正比较应用版本；导入工具类场景可关掉以便离线预览。</param>
        /// <returns>通过全部校验的清单对象。</returns>
        /// <exception cref="ArgumentNullException">json 为 null 时抛出。</exception>
        /// <exception cref="InvalidDataException">体积超限、结构非法或任一字段校验失败时抛出。</exception>
        /// <remarks>
        /// 体积检查放在最前面，且用 <c>GetByteCount</c> 而不是 <c>Length</c>：
        /// 中文字符在 UTF-8 下占 3 字节，用字符数判断会让实际内存占用达到上限的三倍。
        /// </remarks>
        public static ResourceVersionManifest Read(
            string json,
            ResourceBackend backend,
            string packageName,
            RuntimePlatform platform,
            string minimumApplicationVersion,
            int maximumBytes = 2 * 1024 * 1024,
            bool checkApplicationCompatibility = true)
        {
            if (json == null)
                throw new ArgumentNullException(nameof(json));
            // 先按字节数拦截，避免把超大字符串喂给扫描器与 JsonUtility（两者都会产生额外拷贝）。
            if (Encoding.UTF8.GetByteCount(json) > maximumBytes)
                throw new InvalidDataException("Resource version manifest exceeds the configured size limit.");
            // 结构扫描必须在反序列化之前：JsonUtility 会静默吞掉重复字段与未知字段，等它解析完就再也看不出问题了。
            new JsonSchemaScanner(json).Validate();
            // FromJson 对损坏输入返回 null 而不是抛异常，必须显式判断，否则后续全是空引用。
            var manifest = JsonUtility.FromJson<ResourceVersionManifest>(json)
                ?? throw new InvalidDataException("Resource version manifest could not be deserialized.");
            // 结构与体积都过了才做语义校验；此时对象图已经可信（至少类型是对的）。
            Validate(manifest, backend, packageName, platform, minimumApplicationVersion, maximumBytes, checkApplicationCompatibility);
            return manifest;
        }

        /// <summary>
        /// 校验一个已反序列化的清单对象。与 <see cref="Read(string, ResourceBackend, string, RuntimePlatform, string, int, bool)"/>
        /// 共用同一套规则，方便本地读取磁盘清单时复用。
        /// </summary>
        /// <param name="manifest">待校验清单。</param>
        /// <param name="backend">期望后端。</param>
        /// <param name="packageName">期望包名。</param>
        /// <param name="platform">期望平台。</param>
        /// <param name="minimumApplicationVersion">当前应用版本；为空表示不做兼容性比较。</param>
        /// <param name="maximumBytes">序列化后的体积上限，默认 16 MiB（比网络入口宽松，因为这里用于本地文件）。</param>
        /// <param name="checkApplicationCompatibility">是否执行版本兼容性比较。</param>
        /// <exception cref="ArgumentNullException">manifest 为 null 时抛出。</exception>
        /// <exception cref="InvalidDataException">任一项校验不通过时抛出，消息里带具体字段。</exception>
        public static void Validate(
            ResourceVersionManifest manifest,
            ResourceBackend backend,
            string packageName,
            RuntimePlatform platform,
            string minimumApplicationVersion,
            int maximumBytes = 16 * 1024 * 1024,
            bool checkApplicationCompatibility = true)
        {
            if (manifest == null)
                throw new ArgumentNullException(nameof(manifest));
            // 版本号不匹配就直接拒绝：字段结构变化后继续解析只会得到一个半对半错的对象，
            // 与其带着不可信的状态继续运行，不如在这里明确失败。
            if (manifest.SchemaVersion != ResourceVersionManifest.CurrentSchemaVersion)
                throw new InvalidDataException($"Unsupported resource manifest schema '{manifest.SchemaVersion}'.");
            // 用 Ordinal 精确比较：清单是构建工具按枚举名生成的，大小写不同一定意味着配置错了。
            if (!string.Equals(manifest.Backend, backend.ToString(), StringComparison.Ordinal))
                throw new InvalidDataException($"Resource manifest backend '{manifest.Backend}' does not match '{backend}'.");
            if (!string.Equals(manifest.PackageName, packageName, StringComparison.Ordinal))
                throw new InvalidDataException($"Resource manifest package '{manifest.PackageName}' does not match '{packageName}'.");
            if (!string.Equals(manifest.Target, platform.ToString(), StringComparison.Ordinal))
                throw new InvalidDataException($"Resource manifest target '{manifest.Target}' does not match '{platform}'.");
            if (!ResourceVersion.TryParse(manifest.Version, out _))
                throw new InvalidDataException("Resource manifest Version must be a semantic version such as 1.2.0.");
            if (manifest.BuildNumber <= 0 || manifest.Revision <= 0)
                throw new InvalidDataException("Resource manifest BuildNumber and Revision must be greater than zero.");
            // 目录名不允许清单自己声明，必须由版本三元组推导出来。
            // 否则服务端可以指定任意目录，客户端就会去读取本地其他版本甚至其他包的文件。
            var nativeVersion = ResourceVersionManifest.CreateNativeVersion(manifest.Version, manifest.BuildNumber, manifest.Revision);
            var contentPath = ResourceVersionManifest.CreateContentPath(manifest.Version, manifest.BuildNumber, manifest.Revision);
            if (manifest.NativeVersion != nativeVersion || manifest.ContentPath != contentPath)
                throw new InvalidDataException("Resource manifest NativeVersion and ContentPath do not match its immutable release identity.");
            // 接下来逐个校验所有会参与路径拼接的字段，任何一个放过都可能变成路径穿越。
            ValidateFileName(manifest.NativeVersion, nameof(manifest.NativeVersion));
            ValidateContentPath(manifest.ContentPath);
            ValidateFileName(manifest.MetadataFileName, nameof(manifest.MetadataFileName));
            // Addressables 的 catalog 命名由构建流水线固定，这里强制校验，防止不同版本的 catalog 互相覆盖。
            if (backend == ResourceBackend.Addressables && manifest.MetadataFileName != $"catalog_{nativeVersion}.json")
                throw new InvalidDataException("Addressables resource metadata must use the versioned JSON catalog name.");
            // 发布时间只用于展示，但仍要求非零：缺省值是 0，说明构建工具漏填了字段。
            if (manifest.PublishedAtUtcTicks <= 0)
                throw new InvalidDataException("Resource manifest PublishedAtUtcTicks is required.");
            // 元数据文件自身的哈希。它与 Files 里对应条目的一致性在下面才校验。
            if (!ResourceVersionManifest.IsSha256(manifest.ManifestSha256))
                throw new InvalidDataException("Resource manifest ManifestSha256 is invalid.");
            // 空清单没有意义：热更至少要有一个元数据文件。
            if (manifest.Files == null || manifest.Files.Length == 0)
                throw new InvalidDataException("Resource manifest must contain at least one file.");
            // 两道防御：文件条数上限挡住「百万个空文件」这类让遍历卡死/内存爆掉的输入，
            // 体积上限挡住「字段内容超长」的情况。重新序列化一次是为了得到与实际写入磁盘等价的体积。
            if (manifest.Files.Length > 100_000 || Encoding.UTF8.GetByteCount(JsonUtility.ToJson(manifest)) > maximumBytes)
                throw new InvalidDataException("Resource manifest contains too many files or exceeds the size limit.");

            // 忽略大小写建索引：Windows 与 macOS 文件系统不区分大小写，若允许 foo 与 FOO 并存，
            // 在真机上会静默覆盖，最终只有一个文件，哈希校验必然失败且极难定位。
            var files = new Dictionary<string, ResourceVersionFile>(StringComparer.OrdinalIgnoreCase);
            // 累加总字节，稍后与清单声明的 DownloadSizeBytes 比对，防止进度条按错误的总量计算。
            long totalBytes = 0;
            foreach (var file in manifest.Files)
            {
                if (file == null)
                    throw new InvalidDataException("Resource manifest contains a null file entry.");
                ValidateFileName(file.FileName, nameof(file.FileName));
                // 大小必须为正：0 字节的文件没有意义，负数则会让进度计算出现倒退。
                if (file.SizeBytes <= 0)
                    throw new InvalidDataException($"Resource file '{file.FileName}' has an invalid size.");
                if (!ResourceVersionManifest.IsSha256(file.Sha256))
                    throw new InvalidDataException($"Resource file '{file.FileName}' has an invalid SHA256 hash.");
                if (!files.TryAdd(file.FileName, file))
                    throw new InvalidDataException($"Resource manifest contains duplicate file '{file.FileName}'.");
                // checked：文件数量多且大小接近 long 上限时，加法溢出会得到负数，绕过后面的总量校验。
                totalBytes = checked(totalBytes + file.SizeBytes);
            }

            // 元数据文件必须存在于文件列表中，且其哈希与清单声明的 ManifestSha256 一致，
            // 否则后端加载 catalog 时才会发现缺文件，那时的错误信息与真正原因相距甚远。
            if (!files.TryGetValue(manifest.MetadataFileName, out var metadata) ||
                !string.Equals(metadata.Sha256, manifest.ManifestSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Resource manifest metadata file does not match ManifestSha256.");
            // 冗余字段与实际列表必须完全吻合：进度条依赖这两个数，对不上会导致「下载到 100% 但一直不结束」。
            if (manifest.FileCount != manifest.Files.Length || manifest.DownloadSizeBytes != totalBytes)
                throw new InvalidDataException("Resource manifest file totals do not match its file list.");

            // 最低应用版本是可选的：为空表示向后兼容所有客户端。
            if (!string.IsNullOrWhiteSpace(manifest.MinimumApplicationVersion))
            {
                if (!ResourceVersion.TryParse(manifest.MinimumApplicationVersion, out var minimum))
                    throw new InvalidDataException("Resource manifest MinimumApplicationVersion is invalid.");
                if (checkApplicationCompatibility)
                {
                    // 应用版本可能带后缀（1.2.0-beta / 1.2.0+meta），截断到第一个分隔符再做语义版本比较，
                    // 否则 TryParse 会失败，把「版本正常」误判成「版本不兼容」。
                    var applicationVersion = Application.version.Split('-', '+')[0];
                    // 解析失败也视为不兼容：宁可拒绝热更，也不能让客户端加载为更高版本准备的资源。
                    if (!ResourceVersion.TryParse(applicationVersion, out var current) || current < minimum)
                        throw new InvalidDataException(
                            $"Resource content requires application {minimum} or newer; current application is {Application.version}.");
                }
            }
        }

        /// <summary>
        /// 校验单个文件名是否可以安全地拼进路径。
        /// </summary>
        /// <param name="value">待校验的文件名。</param>
        /// <param name="field">字段名，仅用于异常消息定位。</param>
        /// <exception cref="InvalidDataException">文件名为空、超长、含非法字符或路径穿越片段时抛出。</exception>
        /// <remarks>
        /// 240 字符上限：多数文件系统的单文件名上限是 255 字节，留出余量给扩展名与转义后的差异。
        /// 反斜杠与 <c>..</c> 即使在 Unix 上也要拦，因为同一份清单会被多平台共用。
        /// </remarks>
        private static void ValidateFileName(string? value, string field)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 240 ||
                value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                value.Contains('/') || value.Contains('\\') || value.Contains("..", StringComparison.Ordinal) ||
                value is "." or "..")
                throw new InvalidDataException($"Resource manifest {field} '{value}' is not a safe file name.");
        }

        /// <summary>
        /// 校验内容目录是否是可安全拼接的相对路径。
        /// </summary>
        /// <param name="contentPath">待校验的相对目录。</param>
        /// <exception cref="InvalidDataException">路径为空、含反斜杠、含空段或穿越段、超长时抛出。</exception>
        /// <remarks>
        /// 允许 <c>/</c> 分段（CDN 常按版本分目录），但每段都必须独立合法；
        /// 拒绝空段是为了防止 <c>a//b</c> 这类写法在不同拼接实现下产生不同结果。
        /// </remarks>
        private static void ValidateContentPath(string? contentPath)
        {
            if (string.IsNullOrEmpty(contentPath) || contentPath.Length > 200 || contentPath.Contains('\\') ||
                contentPath.Split('/').Any(segment => string.IsNullOrWhiteSpace(segment) ||
                    segment is "." or ".." || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
                throw new InvalidDataException("Resource manifest ContentPath is not a safe relative directory path.");
        }

        /// <summary>
        /// 手写的 JSON 结构扫描器。只做校验、不构建对象图，因此比完整解析器轻得多。
        /// </summary>
        /// <remarks>
        /// 它要解决的问题只有三个：拒绝未知字段、拒绝重复字段、拒绝非法值。
        /// 这三点恰好是 <see cref="JsonUtility"/> 会静默容忍的地方，而它们又都能被用来干扰版本判断
        /// （例如重复的 DownloadSizeBytes 让服务端与客户端计算出不同的总量）。
        /// 只接受整数、布尔与字符串三种标量：清单里不存在浮点数，限制住可以避免
        /// <c>1e999</c>、<c>-0</c> 这类解析差异带来的兼容性问题。
        /// </remarks>
        private sealed class JsonSchemaScanner
        {
            /// <summary>根对象允许的字段白名单。任何新增字段都必须同步加到这里，否则旧客户端会直接拒绝新清单。</summary>
            private const string RootFields =
                "SchemaVersion,Backend,PackageName,Target,Version,BuildNumber,Revision,NativeVersion,ContentPath,PublishedAtUtcTicks," +
                "MinimumApplicationVersion,Required,MetadataFileName,ManifestSha256,DownloadSizeBytes,FileCount,Files";
            /// <summary>文件条目允许的字段白名单。</summary>
            private const string FileFields = "FileName,SizeBytes,Sha256";
            /// <summary>最大嵌套深度。清单只有两层（根 → 数组 → 元素），8 已非常宽松，用于挡住深度攻击。</summary>
            private const int MaximumDepth = 8;
            /// <summary>待扫描的 JSON 原文。扫描过程中只读。</summary>
            private readonly string _json;
            /// <summary>当前扫描位置。</summary>
            private int _index;

            /// <summary>构造扫描器。</summary>
            /// <param name="json">待扫描的 JSON。</param>
            public JsonSchemaScanner(string json) => _json = json;

        /// <summary>
            /// 执行完整扫描：必须恰好是一个完整的 JSON 值，且后面不能有多余内容。
        /// </summary>
            /// <exception cref="InvalidDataException">结构非法或存在尾随内容时抛出。</exception>
        /// <remarks>
            /// 尾随内容检查很重要：<c>{...}{...}</c> 这类输入在部分解析器里只取第一段，
            /// 攻击者可以借此构造「客户端看到 A、服务端签名 B」的分歧。
        /// </remarks>
            public void Validate()
            {
                SkipWhitespace();
                ScanValue(string.Empty, 0);
                SkipWhitespace();
                if (_index != _json.Length)
                    throw new InvalidDataException("Resource manifest contains trailing JSON content.");
            }

            /// <summary>根据首字符分派到对象、数组、字符串或标量四类扫描。</summary>
            /// <param name="path">当前所处的字段路径，用于构造可读的错误消息与字段校验。</param>
            /// <param name="depth">当前嵌套深度。</param>
            /// <exception cref="InvalidDataException">深度超限、内容截断或值非法时抛出。</exception>
            private void ScanValue(string path, int depth)
            {
                if (depth > MaximumDepth)
                    throw new InvalidDataException("Resource manifest JSON nesting exceeds the supported depth.");
                // 每进入一层都判断深度，保证递归不会因为恶意输入而栈溢出。
                SkipWhitespace();
                if (_index >= _json.Length)
                    throw new InvalidDataException("Resource manifest contains incomplete JSON.");
                if (_json[_index] == '{')
                {
                    ScanObject(path, depth);
                    return;
                }
                if (_json[_index] == '[')
                {
                    ScanArray(path, depth);
                    return;
                }
                if (_json[_index] == '"')
                {
                    ReadString();
                    return;
                }
                ScanPrimitive(path);
            }

            /// <summary>扫描一个对象：字段名去重、白名单校验、递归扫描值。</summary>
            /// <param name="path">对象所在的路径。</param>
            /// <param name="depth">当前深度。</param>
            /// <exception cref="InvalidDataException">出现重复字段、未知字段或语法错误时抛出。</exception>
            private void ScanObject(string path, int depth)
            {
                Expect('{');
                // 白名单按路径决定：只有根对象和 Files 数组元素是允许出现字段的对象，
                // 其它位置出现对象一定是格式错误。
                var allowed = AllowedFields(path);
                // 用 HashSet 记录已出现的字段名。Ordinal 精确比较，避免大小写变体绕过重复检测。
                var names = new HashSet<string>(StringComparer.Ordinal);
                SkipWhitespace();
                if (Consume('}'))
                    return;
                while (true)
                {
                    SkipWhitespace();
                    var name = ReadString(decoded: true);
                    if (!names.Add(name))
                        throw new InvalidDataException($"Resource manifest contains duplicate field '{name}'.");
                    if (!allowed.Contains(name))
                        throw new InvalidDataException($"Resource manifest contains unknown field '{name}' at '{path}'.");
                    SkipWhitespace();
                    Expect(':');
                    // 路径用 .Name 逐级拼接，数组元素记作 []，最终形如 .Files[].FileName，便于报错时直接定位。
                    ScanValue(path.Length == 0 ? "." + name : path + "." + name, depth + 1);
                    SkipWhitespace();
                    if (Consume('}'))
                        return;
                    Expect(',');
                }
            }

            /// <summary>扫描一个数组：逐元素递归，兼容空数组。</summary>
            /// <param name="path">数组所在路径。</param>
            /// <param name="depth">当前深度。</param>
            /// <exception cref="InvalidDataException">语法错误时抛出。</exception>
            private void ScanArray(string path, int depth)
            {
                Expect('[');
                SkipWhitespace();
                if (Consume(']'))
                    return;
                while (true)
                {
                    ScanValue(path + "[]", depth + 1);
                    SkipWhitespace();
                    if (Consume(']'))
                        return;
                    Expect(',');
                }
            }

        /// <summary>
            /// 读取一个字符串字面量。
        /// </summary>
            /// <param name="decoded">是否需要返回解码后的内容。字段名需要解码，值的内容不需要。</param>
            /// <returns>解码后的字符串；<paramref name="decoded"/> 为 false 时返回空串。</returns>
            /// <exception cref="InvalidDataException">出现未转义控制字符、非法转义或字符串未闭合时抛出。</exception>
        /// <remarks>
            /// 转义必须在这里解开：否则 <c>\u0041</c> 与 <c>A</c> 会被当成两个不同的字段名，
            /// 从而绕过重复字段检测。
        /// </remarks>
            private string ReadString(bool decoded = false)
            {
                Expect('"');
                var builder = decoded ? new StringBuilder() : null;
                while (_index < _json.Length)
                {
                    var character = _json[_index++];
                    if (character == '"')
                        return builder?.ToString() ?? string.Empty;
                    // 控制字符（小于 0x20）在 JSON 字符串里必须转义，出现即说明输入被破坏。
                    if (character < 0x20)
                        throw new InvalidDataException("Resource manifest contains an unescaped control character.");
                    if (character != '\\')
                    {
                        builder?.Append(character);
                        continue;
                    }
                    if (_index >= _json.Length)
                        break;
                    var escape = _json[_index++];
                    // \uXXXX 只处理基本多文种平面：代理对会被当成两个独立字符依次追加，
                    // 对本场景（文件名、版本号）足够，且不会因为半个代理对而抛异常。
                    if (escape == 'u')
                    {
                        var value = 0;
                        for (var index = 0; index < 4; index++)
                        {
                            if (_index >= _json.Length)
                                throw new InvalidDataException("Resource manifest contains an incomplete Unicode escape.");
                            var digit = _json[_index++];
                            var hex = digit is >= '0' and <= '9' ? digit - '0' :
                                digit is >= 'a' and <= 'f' ? digit - 'a' + 10 :
                                digit is >= 'A' and <= 'F' ? digit - 'A' + 10 : -1;
                            if (hex < 0)
                                throw new InvalidDataException("Resource manifest contains an invalid Unicode escape.");
                            value = value * 16 + hex;
                        }
                        builder?.Append((char)value);
                        continue;
                    }
                    var unescaped = escape switch
                    {
                        '"' => '"',
                        '\\' => '\\',
                        '/' => '/',
                        'b' => '\b',
                        'f' => '\f',
                        'n' => '\n',
                        'r' => '\r',
                        't' => '\t',
                        _ => throw new InvalidDataException("Resource manifest contains an invalid string escape.")
                    };
                    builder?.Append(unescaped);
                }
                throw new InvalidDataException("Resource manifest contains an unterminated string.");
            }

            /// <summary>扫描一个标量（数字 / 布尔 / null）。</summary>
            /// <param name="path">标量所在的字段路径。</param>
            /// <exception cref="InvalidDataException">标量不是合法整数、布尔或允许的 null 时抛出。</exception>
        /// <remarks>
            /// 只允许 64 位有符号整数，不支持浮点与指数写法：清单里的数值都是计数与大小，
            /// 放开浮点会引入「1e3 与 1000 是否相等」这类平台差异。
        /// </remarks>
            private void ScanPrimitive(string path)
            {
                var start = _index;
                // 标量不含引号，一直读到分隔符为止；分隔符集合覆盖了 }, ], 逗号与各类空白。
                while (_index < _json.Length && ",]} \t\r\n".IndexOf(_json[_index]) < 0)
                    _index++;
                var token = _json.Substring(start, _index - start);
                bool numeric = IsJsonInteger(token) && long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);
                bool boolean = token is "true" or "false";
                // 只有 Files 相关位置允许 null：老版本构建工具可能把空数组写成 null，
                // 后续 Validate 会把 null 当成「没有文件」而拒绝，但至少要能走进这段逻辑给出有意义的消息。
                if (token == "null" && (path.EndsWith("[]", StringComparison.Ordinal) || path.EndsWith("Files", StringComparison.Ordinal)))
                    return;
                if (!numeric && !boolean)
                    throw new InvalidDataException($"Resource manifest contains invalid JSON value '{token}'.");
            }

        /// <summary>
            /// 判断一个 token 是否符合 JSON 整数语法（不接受前导零、正号、小数点与指数）。
        /// </summary>
            /// <param name="token">待检查的 token。</param>
            /// <returns>符合 JSON 整数文法时返回 true。</returns>
        /// <remarks>
            /// 先做文法检查再交给 <c>long.TryParse</c>：后者会接受 <c>+1</c>、<c>007</c> 这些 JSON 不允许的写法，
            /// 只靠它会把非法输入放进来。
        /// </remarks>
            private static bool IsJsonInteger(string token)
            {
                var index = 0;
                if (index < token.Length && token[index] == '-')
                    index++;
                if (index >= token.Length)
                    return false;
                if (token[index] == '0')
                    index++;
                else if (token[index] is >= '1' and <= '9')
                {
                    while (index < token.Length && token[index] is >= '0' and <= '9')
                        index++;
                }
                else
                    return false;
                return index == token.Length;
            }

            /// <summary>跳过空白字符。JSON 只允许空格、制表、回车、换行四种空白。</summary>
            private void SkipWhitespace()
            {
                while (_index < _json.Length && " \t\r\n".IndexOf(_json[_index]) >= 0)
                    _index++;
            }

            /// <summary>若当前位置是指定字符则前进一步。</summary>
            /// <param name="character">期望的字符。</param>
            /// <returns>是否匹配并已前进。</returns>
            private bool Consume(char character)
            {
                if (_index >= _json.Length || _json[_index] != character)
                    return false;
                _index++;
                return true;
            }

            /// <summary>强制消费指定字符，否则抛异常。</summary>
            /// <param name="character">期望的字符。</param>
            /// <exception cref="InvalidDataException">字符不匹配时抛出，消息里带偏移量便于对照原文。</exception>
            private void Expect(char character)
            {
                if (!Consume(character))
                    throw new InvalidDataException($"Resource manifest expected '{character}' at JSON offset {_index}.");
            }

        /// <summary>
            /// 返回某个路径下允许出现的字段集合。
        /// </summary>
            /// <param name="path">对象路径。</param>
            /// <returns>允许的字段名集合。</returns>
            /// <exception cref="InvalidDataException">该路径下不允许出现对象时抛出。</exception>
        /// <remarks>
            /// 用 switch 表达式穷举路径，新增嵌套结构时必须在这里显式登记，
            /// 这是一种「默认拒绝」的设计：忘了登记会直接失败，而不是悄悄放行。
        /// </remarks>
            private static IReadOnlyCollection<string> AllowedFields(string path) => path switch
            {
                // 根对象。字段顺序与 ResourceVersionManifest 的声明顺序无关，只做集合校验。
                "" => RootFields.Split(','),
                // 文件条目：数组元素路径统一记作 .Files[]。
                ".Files[]" => FileFields.Split(','),
                // 其它路径一律拒绝。
                _ => throw new InvalidDataException($"Resource manifest contains an unexpected object at '{path}'.")
            };
        }
    }
}
