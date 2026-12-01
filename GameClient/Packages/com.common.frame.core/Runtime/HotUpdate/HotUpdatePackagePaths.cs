#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Frame.Core
{
    public static class HotUpdatePackagePaths
    {
        public const string ManifestFileName = "hotupdate-manifest.json";

        private static readonly Regex SemanticVersionPattern = new(
            "^(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)(?:-(?<pre>[0-9A-Za-z-]+(?:\\.[0-9A-Za-z-]+)*))?(?:\\+[0-9A-Za-z-]+(?:\\.[0-9A-Za-z-]+)*)?$",
            RegexOptions.CultureInvariant);

        public static string ValidateCodePackageName(string codePackageName)
        {
            if (string.IsNullOrWhiteSpace(codePackageName))
                throw new InvalidDataException("Hot update code package name is required.");
            var name = codePackageName.Trim();
            if (name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                name.Contains('/') || name.Contains('\\'))
                throw new InvalidDataException($"Hot update code package name '{name}' is not a single safe directory name.");
            return name;
        }

        public static string ValidateVersion(string? version)
        {
            if (string.IsNullOrEmpty(version) || version.Length > 128)
                throw new InvalidDataException("Hot update version must be a valid semantic version.");
            var match = SemanticVersionPattern.Match(version);
            if (!match.Success)
                throw new InvalidDataException("Hot update version must be a valid semantic version.");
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

        public static string ResolvePackageFile(string packageDirectory, string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName) || fileName != Path.GetFileName(fileName) ||
                fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                fileName.Contains('/') || fileName.Contains('\\'))
                throw new InvalidDataException($"Hot update file name '{fileName}' is not a safe file name.");

            var root = Path.GetFullPath(packageDirectory);
            var path = Path.GetFullPath(Path.Combine(root, fileName));
            var comparison = Path.DirectorySeparatorChar == '\\'
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            if (!path.StartsWith(root.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                    ? root
                    : root + Path.DirectorySeparatorChar, comparison))
                throw new InvalidDataException($"Hot update file '{fileName}' escapes its package directory.");
            return path;
        }

        public static string ComputeSha256(string path)
        {
            using var stream = File.OpenRead(path);
            using var sha256 = SHA256.Create();
            return ToHex(sha256.ComputeHash(stream));
        }

        public static string ComputeSha256(byte[] bytes)
        {
            using var sha256 = SHA256.Create();
            return ToHex(sha256.ComputeHash(bytes));
        }

        public static bool IsSha256(string? value)
        {
            if (value == null || value.Length != 64)
                return false;
            foreach (var character in value)
            {
                if (!((character >= '0' && character <= '9') ||
                      (character >= 'a' && character <= 'f') ||
                      (character >= 'A' && character <= 'F')))
                    return false;
            }
            return true;
        }

        private static string ToHex(byte[] bytes)
        {
            var builder = new StringBuilder(bytes.Length * 2);
            foreach (var value in bytes)
                builder.Append(value.ToString("x2"));
            return builder.ToString();
        }
    }
}
