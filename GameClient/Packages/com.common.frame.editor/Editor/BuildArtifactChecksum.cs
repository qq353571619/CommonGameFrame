#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Frame.Editor
{
    public static class BuildArtifactChecksum
    {
        public static void Write(string outputPath)
        {
            if (string.IsNullOrWhiteSpace(outputPath))
                throw new ArgumentException("A build artifact path is required.", nameof(outputPath));

            if (File.Exists(outputPath))
            {
                WriteFileChecksum(outputPath);
                return;
            }
            if (!Directory.Exists(outputPath))
                throw new InvalidOperationException($"Build artifact does not exist: {outputPath}");

            var root = Path.GetFullPath(outputPath);
            var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();
            var manifest = new StringBuilder();
            foreach (var file in files)
            {
                var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                manifest.Append(ComputeHash(file)).Append("  ").Append(relative).Append('\n');
            }
            File.WriteAllText(outputPath + ".sha256", manifest.ToString(), new UTF8Encoding(false));
        }

        private static void WriteFileChecksum(string outputPath)
        {
            var manifest = $"{ComputeHash(outputPath)}  {Path.GetFileName(outputPath)}\n";
            File.WriteAllText(outputPath + ".sha256", manifest, new UTF8Encoding(false));
        }

        private static string ComputeHash(string path)
        {
            using var stream = File.OpenRead(path);
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", string.Empty).ToLowerInvariant();
        }
    }
}
