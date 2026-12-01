#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using UnityEngine;

namespace Frame.Resources
{
    /// <summary>
    /// 单个资源版本的完整描述。既是线上分发的元数据，也是本地状态文件里记录的「版本身份证」。
    /// </summary>
    /// <remarks>
    /// 字段全部公开且可序列化，因为 <see cref="JsonUtility"/> 只认字段不认属性，改名等同于破坏资产格式。
    /// 修改任何字段名都必须同时提升 <see cref="CurrentSchemaVersion"/> 并处理旧数据，
    /// 否则已发布的清单会静默解析成空对象，排查成本极高。
    /// 该类可变且会被多处共享引用，凡是跨步骤传递都先用 <see cref="Clone"/> 拷贝，
    /// 避免下游修改污染状态存储里的记录。
    /// </remarks>
    [Serializable]
    public sealed class ResourceVersionManifest
    {
        /// <summary>清单格式版本。读取端只接受与自己一致的值，用于在字段结构变化时明确拒绝旧数据。</summary>
        public const int CurrentSchemaVersion = 1;
        /// <summary>清单在本地与远端使用的固定文件名。CDN 目录结构依赖该命名，不要包含路径分隔符。</summary>
        public const string ManifestFileName = "resource-version.json";

        /// <summary>清单格式版本，参与校验。与 <see cref="CurrentSchemaVersion"/> 不一致的清单会被拒绝。</summary>
        public int SchemaVersion = CurrentSchemaVersion;
        /// <summary>产出该清单的资源后端。读取时会与当前配置比对，防止把 YooAsset 的清单喂给 Addressables。</summary>
        public string Backend = string.Empty;
        /// <summary>资源包名，参与校验与目录拼接。</summary>
        public string PackageName = string.Empty;
        /// <summary>构建目标平台标识（如 Android、iOS）。用于拦截「把 PC 资源下到手机上」这类事故。</summary>
        public string Target = string.Empty;
        /// <summary>语义化版本号，格式为 major.minor.patch。排序时优先级最低。</summary>
        public string Version = string.Empty;
        /// <summary>构建号。同一版本内多次构建递增，用于区分「版本号没变但内容变了」的情况。</summary>
        public int BuildNumber;
        /// <summary>修订号。发布后对同一构建做的小修补，优先级最高（最先比较）。</summary>
        public int Revision;
        /// <summary>原生（安装包）版本号。与安装包不一致时，纯资源热更可能因原生接口变化而崩溃。</summary>
        public string NativeVersion = string.Empty;
        /// <summary>该版本在远端的内容目录。为空表示与 <see cref="NativeVersion"/> 同构。</summary>
        public string ContentPath = string.Empty;
        /// <summary>发布时间（UTC Ticks）。仅用于展示与排查，不参与版本比较，避免客户端时钟不准导致误判。</summary>
        public long PublishedAtUtcTicks;
        /// <summary>允许使用该资源的最低应用版本。低于该版本的客户端必须走强更，不能只更新资源。</summary>
        public string MinimumApplicationVersion = string.Empty;
        /// <summary>是否为必需更新。非必需更新允许玩家跳过，但在线玩法可能因资源不一致而异常。</summary>
        public bool Required;
        /// <summary>后端元数据文件名（如 catalog / package manifest）。与内容文件一起下载。</summary>
        public string MetadataFileName = string.Empty;
        /// <summary>清单文件自身的 SHA256，用于校验远端清单有没有被截断或篡改。</summary>
        public string ManifestSha256 = string.Empty;
        /// <summary>该版本的下载总字节数，用于进度显示与磁盘空间预检。</summary>
        public long DownloadSizeBytes;
        /// <summary>资源文件数量。与 <see cref="Files"/> 长度冗余存储，便于在不反序列化明细时快速判断。</summary>
        public int FileCount;
        /// <summary>资源文件明细。顺序参与校验与比较，不要随意排序。</summary>
        public ResourceVersionFile[] Files = Array.Empty<ResourceVersionFile>();

        /// <summary>
        /// 深拷贝。清单在多处流转（网络层 → 状态存储 → 后端），必须拷贝以免共享引用被就地修改。
        /// </summary>
        /// <returns>字段完全一致的新实例，<see cref="Files"/> 也是新数组。</returns>
        public ResourceVersionManifest Clone()
        {
            // 目标对象由 Files 的浅拷贝兜底：源数组为 null 时给空数组，避免下游遍历时空引用。
            return new ResourceVersionManifest
            {
                SchemaVersion = SchemaVersion,
                Backend = Backend,
                PackageName = PackageName,
                Target = Target,
                Version = Version,
                BuildNumber = BuildNumber,
                Revision = Revision,
                NativeVersion = NativeVersion,
                ContentPath = ContentPath,
                PublishedAtUtcTicks = PublishedAtUtcTicks,
                MinimumApplicationVersion = MinimumApplicationVersion,
                Required = Required,
                MetadataFileName = MetadataFileName,
                ManifestSha256 = ManifestSha256,
                DownloadSizeBytes = DownloadSizeBytes,
                FileCount = FileCount,
                // 用 file?.Clone()! 兼容历史数据里的 null 元素：宁可留下 null 占位也不改变数组长度，
                // 否则长度校验（SameContent）会与写入端不一致。
                Files = Files == null ? Array.Empty<ResourceVersionFile>() : Files.Select(file => file?.Clone()!).ToArray()
            };
        }

        /// <summary>
        /// 判断本清单是否比 <paramref name="other"/> 更新。比较顺序为修订号 → 构建号 → 语义版本。
        /// </summary>
        /// <param name="other">基线清单，为 null 表示没有任何版本，此时本清单视为更新。</param>
        /// <returns>本清单更新时为 true。</returns>
        /// <remarks>
        /// 顺序不能颠倒：发布后的小修补只会动 Revision，此时 BuildNumber 与 Version 都不变，
        /// 若先比版本号会得出「一样新」的错误结论，导致热更被跳过。
        /// </remarks>
        public bool IsNewerThan(ResourceVersionManifest? other)
        {
            if (other == null)
                return true;
            var revision = Revision.CompareTo(other.Revision);
            if (revision != 0)
                return revision > 0;
            var build = BuildNumber.CompareTo(other.BuildNumber);
            if (build != 0)
                return build > 0;
            return ResourceVersion.TryParse(Version, out var version) &&
                   ResourceVersion.TryParse(other.Version, out var otherVersion) &&
                   version > otherVersion;
        }

        /// <summary>判断两个清单是否描述同一个版本（忽略文件明细差异）。用于判断是否需要重新下载。</summary>
        /// <param name="other">对比对象。</param>
        /// <returns>版本三元组完全一致时为 true。</returns>
        public bool SameIdentity(ResourceVersionManifest other)
            => Revision == other.Revision && BuildNumber == other.BuildNumber && Version == other.Version;

        /// <summary>
        /// 判断两个清单的内容是否完全一致（含每个文件的哈希）。用于跳过无意义的重复下载。
        /// </summary>
        /// <remarks>
        /// 只要身份不同就直接返回 false，不再逐文件比较——身份不同意味着后端一定会重新构建，
        /// 逐文件比较纯属浪费。文件比较按索引进行而不是按文件名匹配，因为顺序本身由构建工具保证且更省时；
        /// 代价是顺序变化会被判定为内容变化，这在实践中只会导致一次多余下载，不会出错。
        /// </remarks>
        /// <param name="other">对比对象。</param>
        /// <returns>版本身份、元数据与全部文件哈希都一致时为 true。</returns>
        public bool SameContent(ResourceVersionManifest other)
        {
            if (!SameIdentity(other) ||
                NativeVersion != other.NativeVersion || ContentPath != other.ContentPath ||
                MetadataFileName != other.MetadataFileName ||
                !string.Equals(ManifestSha256, other.ManifestSha256, StringComparison.OrdinalIgnoreCase) ||
                MinimumApplicationVersion != other.MinimumApplicationVersion || Required != other.Required ||
                DownloadSizeBytes != other.DownloadSizeBytes || FileCount != other.FileCount ||
                Files == null || other.Files == null || Files.Length != other.Files.Length)
                return false;
            for (var index = 0; index < Files.Length; index++)
            {
                var left = Files[index];
                var right = other.Files[index];
                if (left == null || right == null || left.FileName != right.FileName ||
                    left.SizeBytes != right.SizeBytes ||
                    !string.Equals(left.Sha256, right.Sha256, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// 生成原生版本标识，形如 <c>1.0.0-b12-r3</c>。该字符串直接参与本地目录命名，
        /// 因此必须保证「不同构建一定不同名」，否则两次构建会互相覆盖已下载的文件。
        /// </summary>
        /// <param name="version">语义化版本。</param>
        /// <param name="buildNumber">构建号。</param>
        /// <param name="revision">修订号。</param>
        /// <returns>版本标识字符串。</returns>
        public static string CreateNativeVersion(string version, int buildNumber, int revision)
            => $"{version}-b{buildNumber}-r{revision}";

        /// <summary>
        /// 生成远端内容目录名。当前实现与原生版本标识相同，单独抽成方法是为了将来允许
        /// 「多个版本共享同一份内容目录」（例如仅修订号不同的补丁），届时只需改这里。
        /// </summary>
        /// <param name="version">语义化版本。</param>
        /// <param name="buildNumber">构建号。</param>
        /// <param name="revision">修订号。</param>
        /// <returns>内容目录名。</returns>
        public static string CreateContentPath(string version, int buildNumber, int revision)
            => CreateNativeVersion(version, buildNumber, revision);

        /// <summary>计算流的 SHA256（小写十六进制）。流不会被回绕，调用方需自行保证位置正确。</summary>
        /// <param name="stream">待计算的流，读取到末尾。</param>
        /// <returns>64 字符的小写十六进制摘要。</returns>
        public static string ComputeSha256(Stream stream)
        {
            using var hash = SHA256.Create();
            var bytes = hash.ComputeHash(stream);
            return ToHex(bytes);
        }

        /// <summary>计算字节数组的 SHA256（小写十六进制）。</summary>
        /// <param name="bytes">待计算的字节。</param>
        /// <returns>64 字符的小写十六进制摘要。</returns>
        public static string ComputeSha256(byte[] bytes)
        {
            using var hash = SHA256.Create();
            return ToHex(hash.ComputeHash(bytes));
        }

        /// <summary>
        /// 校验字符串是否是格式合法的 SHA256（64 个十六进制字符）。只做格式检查，不做内容比对。
        /// </summary>
        /// <param name="value">待检查的字符串，可为 null。</param>
        /// <returns>格式合法时为 true。</returns>
        /// <remarks>
        /// 大小写都接受，是因为不同工具产出的摘要大小写不一致；比较时统一用 <c>OrdinalIgnoreCase</c>。
        /// </remarks>
        public static bool IsSha256(string? value)
        {
            if (value == null || value.Length != 64)
                return false;
            foreach (var character in value)
            {
                if (!(character is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F'))
                    return false;
            }
            return true;
        }

        /// <summary>字节转小写十六进制字符串。手写而不用 <c>Convert.ToHexString</c> 是为了兼容旧版 .NET 运行时。</summary>
        /// <param name="bytes">待转换的字节。</param>
        /// <returns>小写十六进制字符串。</returns>
        private static string ToHex(byte[] bytes)
        {
            var builder = new StringBuilder(bytes.Length * 2);
            foreach (var value in bytes)
                builder.Append(value.ToString("x2"));
            return builder.ToString();
        }

        /// <summary>序列化为带缩进的 JSON。缩进是为了让落盘文件可以直接人工比对。</summary>
        /// <returns>JSON 文本。</returns>
        public string ToJson() => JsonUtility.ToJson(this, prettyPrint: true);

        /// <summary>
        /// 从 JSON 解析并校验清单。校验逻辑全部委托给 <see cref="ResourceVersionManifestReader"/>，
        /// 保证「网络拉取」与「本地读取」两条路径用同一套规则。
        /// </summary>
        /// <param name="json">清单 JSON。</param>
        /// <param name="backend">期望的后端，不匹配会抛异常。</param>
        /// <param name="packageName">期望的包名，不匹配会抛异常。</param>
        /// <param name="platform">期望的运行平台。</param>
        /// <returns>校验通过的清单。</returns>
        /// <exception cref="InvalidDataException">格式错误、后端或包名不匹配、平台不匹配时抛出。</exception>
        public static ResourceVersionManifest FromJson(
            string json,
            ResourceBackend backend,
            string packageName,
            RuntimePlatform platform)
            => ResourceVersionManifestReader.Read(json, backend, packageName, platform, string.Empty);

        /// <summary>
        /// 从磁盘读取并校验清单文件。
        /// </summary>
        /// <param name="path">清单文件绝对路径。</param>
        /// <param name="backend">期望的后端。</param>
        /// <param name="packageName">期望的包名。</param>
        /// <returns>校验通过的清单。</returns>
        /// <exception cref="FileNotFoundException">文件不存在时抛出。</exception>
        /// <exception cref="InvalidDataException">文件过大或内容非法时抛出。</exception>
        /// <remarks>
        /// 先查大小再读内容：清单被写坏成一个巨大的文件时，直接 <c>ReadAllText</c> 会在低端机上直接 OOM。
        /// 读取用的 <see cref="UTF8Encoding"/> 开启了 <c>throwOnInvalidBytes</c>，保证非法字节立刻报错而不是静默替换。
        /// </remarks>
        public static ResourceVersionManifest ReadFile(string path, ResourceBackend backend, string packageName)
        {
            var info = new FileInfo(path);
            if (!info.Exists)
                throw new FileNotFoundException("Resource version manifest was not found.", path);
            if (info.Length > 16 * 1024 * 1024)
                throw new InvalidDataException("Resource version manifest exceeds the size limit.");
            var json = File.ReadAllText(path, new UTF8Encoding(false, true));
            return ResourceVersionManifestReader.Read(json, backend, packageName, ResourceUpdatePlatform.Current, string.Empty);
        }

        /// <summary>校验清单内容。转发到读取器，便于外部在不反序列化的情况下复用同一套规则。</summary>
        /// <param name="manifest">待校验的清单。</param>
        /// <param name="backend">期望后端。</param>
        /// <param name="packageName">期望包名。</param>
        /// <param name="platform">期望平台。</param>
        /// <param name="minimumApplicationVersion">当前应用版本，用于判断是否满足清单要求。</param>
        /// <exception cref="InvalidDataException">任一项校验失败时抛出。</exception>
        public static void Validate(ResourceVersionManifest manifest, ResourceBackend backend, string packageName, RuntimePlatform platform, string minimumApplicationVersion)
            => ResourceVersionManifestReader.Validate(manifest, backend, packageName, platform, minimumApplicationVersion);
    }

    /// <summary>
    /// 清单中的单个文件条目。粒度必须细到文件，才能在增量更新时只下载变化的文件。
    /// </summary>
    /// <remarks>
    /// 不记录相对路径而只记文件名：后端（Addressables / YooAsset）产物的目录结构由后端自己决定，
    /// 客户端只负责把文件放到约定目录，用平铺命名避免路径穿越风险。
    /// </remarks>
    [Serializable]
    public sealed class ResourceVersionFile
    {
        /// <summary>文件名（含扩展名，不含目录）。参与拼接下载 URL 与本地落盘路径。</summary>
        public string FileName = string.Empty;
        /// <summary>文件字节数。用于进度预估与下载后的长度校验。</summary>
        public long SizeBytes;
        /// <summary>文件内容的 SHA256。下载完成后必须逐文件校验，防止 CDN 返回错误页面被当成资源。</summary>
        public string Sha256 = string.Empty;

        /// <summary>拷贝一个文件条目。用于清单深拷贝。</summary>
        /// <returns>字段一致的新实例。</returns>
        public ResourceVersionFile Clone() => new()
        {
            FileName = FileName,
            SizeBytes = SizeBytes,
            Sha256 = Sha256
        };
    }
}
