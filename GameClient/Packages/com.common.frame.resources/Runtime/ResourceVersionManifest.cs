#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using UnityEngine;

namespace Frame.Resources
{
    [Serializable]
    public sealed class ResourceVersionManifest
    {
        public const int CurrentSchemaVersion = 1;
        public const string ManifestFileName = "resource-version.json";

        public int SchemaVersion = CurrentSchemaVersion;
        public string Backend = string.Empty;
        public string PackageName = string.Empty;
        public string Target = string.Empty;
        public string Version = string.Empty;
        public int BuildNumber;
        public int Revision;
        public string NativeVersion = string.Empty;
        public string ContentPath = string.Empty;
        public long PublishedAtUtcTicks;
        public string MinimumApplicationVersion = string.Empty;
        public bool Required;
        public string MetadataFileName = string.Empty;
        public string ManifestSha256 = string.Empty;
        public long DownloadSizeBytes;
        public int FileCount;
        public ResourceVersionFile[] Files = Array.Empty<ResourceVersionFile>();

        public ResourceVersionManifest Clone()
        {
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
                Files = Files == null ? Array.Empty<ResourceVersionFile>() : Files.Select(file => file?.Clone()!).ToArray()
            };
        }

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

        public bool SameIdentity(ResourceVersionManifest other)
            => Revision == other.Revision && BuildNumber == other.BuildNumber && Version == other.Version;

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

        public static string CreateNativeVersion(string version, int buildNumber, int revision)
            => $"{version}-b{buildNumber}-r{revision}";

        public static string CreateContentPath(string version, int buildNumber, int revision)
            => CreateNativeVersion(version, buildNumber, revision);

        public static string ComputeSha256(Stream stream)
        {
            using var hash = SHA256.Create();
            var bytes = hash.ComputeHash(stream);
            return ToHex(bytes);
        }

        public static string ComputeSha256(byte[] bytes)
        {
            using var hash = SHA256.Create();
            return ToHex(hash.ComputeHash(bytes));
        }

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

        private static string ToHex(byte[] bytes)
        {
            var builder = new StringBuilder(bytes.Length * 2);
            foreach (var value in bytes)
                builder.Append(value.ToString("x2"));
            return builder.ToString();
        }

        public string ToJson() => JsonUtility.ToJson(this, prettyPrint: true);

        public static ResourceVersionManifest FromJson(
            string json,
            ResourceBackend backend,
            string packageName,
            RuntimePlatform platform)
            => ResourceVersionManifestReader.Read(json, backend, packageName, platform, string.Empty);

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

        public static void Validate(ResourceVersionManifest manifest, ResourceBackend backend, string packageName, RuntimePlatform platform, string minimumApplicationVersion)
            => ResourceVersionManifestReader.Validate(manifest, backend, packageName, platform, minimumApplicationVersion);
    }

    [Serializable]
    public sealed class ResourceVersionFile
    {
        public string FileName = string.Empty;
        public long SizeBytes;
        public string Sha256 = string.Empty;

        public ResourceVersionFile Clone() => new()
        {
            FileName = FileName,
            SizeBytes = SizeBytes,
            Sha256 = Sha256
        };
    }
}
