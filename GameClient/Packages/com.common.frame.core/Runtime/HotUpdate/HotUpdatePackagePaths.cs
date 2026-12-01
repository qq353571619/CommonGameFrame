#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Frame.Core
{
    /// <summary>
    /// 热更包的路径、命名与哈希工具。集中处理所有「外部输入拼进文件路径」的地方。
    /// </summary>
    /// <remarks>
    /// 这个类本质上是安全边界：包名、版本号、文件名都可能来自远端清单（不可信输入），
    /// 一旦直接拼进路径就可能被 <c>../</c> 穿越到包外，甚至覆盖系统文件。
    /// 因此所有校验都采取白名单策略——不满足就抛异常，不做「尽量修复」。
    /// </remarks>
    public static class HotUpdatePackagePaths
    {
        /// <summary>清单文件名。固定不变，运行期无需从配置读取。</summary>
        public const string ManifestFileName = "hotupdate-manifest.json";

        /// <summary>
        /// 语义化版本正则（SemVer 2.0.0）：主.次.修订，可选 -预发布标识，可选 +构建元数据。
        /// 各段数字都禁止前导零（除了单独的 0）。
        /// </summary>
        private static readonly Regex SemanticVersionPattern = new(
            "^(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)(?:-(?<pre>[0-9A-Za-z-]+(?:\\.[0-9A-Za-z-]+)*))?(?:\\+[0-9A-Za-z-]+(?:\\.[0-9A-Za-z-]+)*)?$",
            RegexOptions.CultureInvariant);

        /// <summary>
        /// 校验代码包名必须是「单层安全目录名」。
        /// </summary>
        /// <param name="codePackageName">待校验的包名。</param>
        /// <returns>去除首尾空白后的包名。</returns>
        /// <exception cref="InvalidDataException">为空或包含路径分隔符、非法字符。</exception>
        public static string ValidateCodePackageName(string codePackageName)
        {
            if (string.IsNullOrWhiteSpace(codePackageName))
                throw new InvalidDataException("Hot update code package name is required.");

            var name = codePackageName.Trim();

            // 三重拦截：
            // 1) "." / ".." 会让目录指向自身或父级；
            // 2) 操作系统非法文件名字符（Windows 下含 : * ? " < > | 等）；
            // 3) 显式禁止两种分隔符——Path.GetInvalidFileNameChars 在不同平台覆盖范围不同，必须自己补。
            if (name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                name.Contains('/') || name.Contains('\\'))
                throw new InvalidDataException($"Hot update code package name '{name}' is not a single safe directory name.");
            return name;
        }

        /// <summary>校验版本号符合语义化版本规范。</summary>
        /// <param name="version">待校验的版本字符串。</param>
        /// <returns>原版本号。</returns>
        /// <exception cref="InvalidDataException">格式非法。</exception>
        public static string ValidateVersion(string? version)
        {
            // 长度上限先卡住：正则回溯在超长输入上可能非常慢，这是廉价的防护。
            if (string.IsNullOrEmpty(version) || version.Length > 128)
                throw new InvalidDataException("Hot update version must be a valid semantic version.");

            var match = SemanticVersionPattern.Match(version);
            if (!match.Success)
                throw new InvalidDataException("Hot update version must be a valid semantic version.");

            // 正则已保证主体结构，这里再补一条 SemVer 细则：
            // 预发布标识若是纯数字则不得有前导零（01 不合法，0 合法）。
            var prerelease = match.Groups["pre"];
            if (prerelease.Success)
            {
                foreach (var identifier in prerelease.Value.Split('.'))
                {
                    if (identifier.Length > 1 && identifier[0] == '0' && identifier.All(char.IsDigit))
                        throw new InvalidDataException("Hot update version has a numeric prerelease identifier with a leading zero.");
                }
            }
            return version;
        }

        /// <summary>
        /// 把包内相对文件名解析为绝对路径，并确保结果仍在包目录内。
        /// </summary>
        /// <param name="packageDirectory">包根目录。</param>
        /// <param name="fileName">清单中声明的文件名。</param>
        /// <returns>安全的绝对路径。</returns>
        /// <exception cref="InvalidDataException">文件名非法或越出包目录。</exception>
        public static string ResolvePackageFile(string packageDirectory, string fileName)
        {
            // 要求「传入的名字 == 它自己的文件名部分」，等价于必须是单段文件名，不含任何目录成分。
            if (string.IsNullOrWhiteSpace(fileName) || fileName != Path.GetFileName(fileName) ||
                fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                fileName.Contains('/') || fileName.Contains('\\'))
                throw new InvalidDataException($"Hot update file name '{fileName}' is not a safe file name.");

            // 规范化后再比较，避免 a/../b、符号链接式写法绕过下面的前缀检查。
            var root = Path.GetFullPath(packageDirectory);
            var path = Path.GetFullPath(Path.Combine(root, fileName));

            // Windows 文件系统不区分大小写，比较方式要跟着平台走，否则合法路径会被误判越界。
            var comparison = Path.DirectorySeparatorChar == '\\'
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            // 前缀必须带分隔符：否则 "/packages2/x.dll" 会被误判成在 "/packages" 之内。
            if (!path.StartsWith(root.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                    ? root
                    : root + Path.DirectorySeparatorChar, comparison))
                throw new InvalidDataException($"Hot update file '{fileName}' escapes its package directory.");
            return path;
        }

        /// <summary>计算文件的 SHA-256，返回小写十六进制字符串。</summary>
        public static string ComputeSha256(string path)
        {
            // 流式读取：程序集可能几十 MB，不整块读进内存。
            using var stream = File.OpenRead(path);
            using var sha256 = SHA256.Create();
            return ToHex(sha256.ComputeHash(stream));
        }

        /// <summary>计算字节数组的 SHA-256，返回小写十六进制字符串。</summary>
        public static string ComputeSha256(byte[] bytes)
        {
            using var sha256 = SHA256.Create();
            return ToHex(sha256.ComputeHash(bytes));
        }

        /// <summary>判断字符串是否是合法的 SHA-256 十六进制表示（64 位、大小写均可）。</summary>
        public static bool IsSha256(string? value)
        {
            if (value == null || value.Length != 64)
                return false;

            // 手工逐字符校验，比正则快且不产生额外分配。
            foreach (var character in value)
            {
                if (!((character >= '0' && character <= '9') ||
                      (character >= 'a' && character <= 'f') ||
                      (character >= 'A' && character <= 'F')))
                    return false;
            }
            return true;
        }

        /// <summary>字节数组转小写十六进制。与清单生成工具保持同一格式，便于直接字符串比较。</summary>
        private static string ToHex(byte[] bytes)
        {
            // 每字节固定两位，预分配正好够用的容量。
            var builder = new StringBuilder(bytes.Length * 2);
            foreach (var value in bytes)
                builder.Append(value.ToString("x2"));
            return builder.ToString();
        }
    }
}
