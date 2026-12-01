#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Frame.Resources;
using UnityEditor;

namespace Frame.Resources.Editor
{
    public sealed class ResourceUpdateBuildContext
    {
        public ResourceUpdateBuildContext(
            ResourceBackend backend,
            string packageName,
            BuildTarget target,
            string version,
            int buildNumber,
            int revision,
            string remoteOutputDirectory,
            bool managedUpdates)
        {
            Backend = backend;
            PackageName = packageName;
            Target = target;
            Version = version;
            BuildNumber = buildNumber;
            Revision = revision;
            RemoteOutputDirectory = remoteOutputDirectory;
            ManagedUpdates = managedUpdates;
        }

        public ResourceBackend Backend { get; }
        public string PackageName { get; }
        public BuildTarget Target { get; }
        public string Version { get; }
        public int BuildNumber { get; }
        public int Revision { get; }
        public string RemoteOutputDirectory { get; }
        public bool ManagedUpdates { get; }
        public string NativeVersion => ResourceVersionManifest.CreateNativeVersion(Version, BuildNumber, Revision);
        public string ContentPath => ResourceVersionManifest.CreateContentPath(Version, BuildNumber, Revision);
    }

    public sealed class ResourceUpdateBuildResult
    {
        public ResourceUpdateBuildResult(string remoteDirectory, string manifestPath)
        {
            RemoteDirectory = remoteDirectory;
            ManifestPath = manifestPath;
        }

        public string RemoteDirectory { get; }
        public string ManifestPath { get; }
    }

    public static class ResourceUpdateManifestGenerator
    {
        public static ResourceUpdateBuildResult Write(ResourceUpdateBuildContext context, string outputDirectory, string metadataFileName)
        {
            var manifest = WriteVersionManifest(context, outputDirectory, metadataFileName);
            var manifestPath = PublishCurrentManifest(context, manifest);
            return new ResourceUpdateBuildResult(Path.GetFullPath(outputDirectory), manifestPath);
        }

        public static ResourceUpdateBuildResult Publish(ResourceUpdateBuildContext context, string stagingDirectory, string metadataFileName)
        {
            var remoteRoot = Path.GetFullPath(context.RemoteOutputDirectory);
            var releaseDirectory = Path.GetFullPath(Path.Combine(remoteRoot, context.ContentPath));
            if (Directory.Exists(releaseDirectory))
                throw new InvalidOperationException($"Resource release '{context.ContentPath}' already exists and cannot be overwritten.");
            var manifest = WriteVersionManifest(context, stagingDirectory, metadataFileName);
            Directory.CreateDirectory(remoteRoot);
            Directory.Move(Path.GetFullPath(stagingDirectory), releaseDirectory);
            var manifestPath = PublishCurrentManifest(context, manifest);
            AssetDatabase.Refresh();
            return new ResourceUpdateBuildResult(releaseDirectory, manifestPath);
        }

        public static ResourceVersionManifest WriteVersionManifest(
            ResourceUpdateBuildContext context,
            string outputDirectory,
            string metadataFileName)
        {
            if (context == null)
                throw new ArgumentNullException(nameof(context));
            if (!ResourceVersion.TryParse(context.Version, out _) || context.BuildNumber <= 0 || context.Revision <= 0)
                throw new InvalidDataException("Resource build version, build number and revision must be valid.");
            if (string.IsNullOrWhiteSpace(context.PackageName))
                throw new InvalidDataException("A resource package name is required.");
            var platform = ResourceUpdatePlatform.FromBuildTarget(context.Target);
            var remoteRoot = Path.GetFullPath(context.RemoteOutputDirectory);
            outputDirectory = Path.GetFullPath(outputDirectory);
            if (!outputDirectory.StartsWith(remoteRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Versioned resource content must be written inside the configured remote output directory.");
            if (!Directory.Exists(outputDirectory))
                throw new DirectoryNotFoundException($"Resource build output '{outputDirectory}' does not exist.");
            if (File.Exists(Path.Combine(outputDirectory, ResourceVersionManifest.ManifestFileName)))
                throw new InvalidDataException("Resource build output must not contain a previous current manifest.");
            ValidateFlatFileName(metadataFileName);
            var metadataPath = Path.Combine(outputDirectory, metadataFileName);
            if (!File.Exists(metadataPath))
                throw new FileNotFoundException("Resource catalog or manifest metadata is missing.", metadataPath);
            string metadataHash;
            using (var metadataStream = File.OpenRead(metadataPath))
                metadataHash = ResourceVersionManifest.ComputeSha256(metadataStream);
            var files = Directory.GetFiles(outputDirectory, "*", SearchOption.AllDirectories)
                .Select(path =>
                {
                    if (!string.Equals(Path.GetDirectoryName(path), outputDirectory, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Resource build output must contain unique flat file names.");
                    return path;
                })
                .Where(path =>
                    !path.EndsWith(".report", StringComparison.OrdinalIgnoreCase) &&
                    !path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(Path.GetFileName(path), ResourceVersionManifest.ManifestFileName, StringComparison.OrdinalIgnoreCase))
                .OrderBy(path => Path.GetFileName(path), StringComparer.Ordinal)
                .ToArray();
            var entries = files.Select(path =>
            {
                using var stream = File.OpenRead(path);
                return new ResourceVersionFile
                {
                    FileName = Path.GetFileName(path),
                    SizeBytes = stream.Length,
                    Sha256 = ResourceVersionManifest.ComputeSha256(stream)
                };
            }).ToArray();
            var manifest = new ResourceVersionManifest
            {
                SchemaVersion = ResourceVersionManifest.CurrentSchemaVersion,
                Backend = context.Backend.ToString(),
                PackageName = context.PackageName,
                Target = platform.ToString(),
                Version = context.Version,
                BuildNumber = context.BuildNumber,
                Revision = context.Revision,
                NativeVersion = context.NativeVersion,
                ContentPath = context.ContentPath,
                PublishedAtUtcTicks = DateTime.UtcNow.Ticks,
                MinimumApplicationVersion = context.Version,
                MetadataFileName = metadataFileName,
                ManifestSha256 = metadataHash,
                DownloadSizeBytes = entries.Sum(file => file.SizeBytes),
                FileCount = entries.Length,
                Files = entries
            };
            ResourceVersionManifestReader.Validate(
                manifest, context.Backend, context.PackageName, platform, string.Empty,
                checkApplicationCompatibility: false);
            return manifest;
        }

        public static string PublishCurrentManifest(ResourceUpdateBuildContext context, ResourceVersionManifest manifest)
        {
            if (context == null)
                throw new ArgumentNullException(nameof(context));
            if (manifest == null)
                throw new ArgumentNullException(nameof(manifest));
            if (manifest.Backend != context.Backend.ToString() || manifest.PackageName != context.PackageName ||
                manifest.NativeVersion != context.NativeVersion || manifest.ContentPath != context.ContentPath)
                throw new InvalidDataException("The current resource pointer does not match the selected build context.");
            ResourceVersionManifestReader.Validate(
                manifest, context.Backend, context.PackageName, ResourceUpdatePlatform.FromBuildTarget(context.Target), string.Empty,
                checkApplicationCompatibility: false);
            var remoteRoot = Path.GetFullPath(context.RemoteOutputDirectory);
            Directory.CreateDirectory(remoteRoot);
            var manifestPath = Path.Combine(remoteRoot, ResourceVersionManifest.ManifestFileName);
            AtomicWriteText(manifestPath, manifest.ToJson());
            AssetDatabase.Refresh();
            return manifestPath;
        }

        private static void AtomicWriteText(string path, string text)
        {
            var temporaryPath = path + ".tmp";
            try
            {
                File.WriteAllText(temporaryPath, text, new UTF8Encoding(false));
                if (File.Exists(path))
                    File.Replace(temporaryPath, path, null);
                else
                    File.Move(temporaryPath, path);
            }
            finally
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
        }

        private static void ValidateFlatFileName(string? fileName)
        {
            if (fileName is null || string.IsNullOrWhiteSpace(fileName) || fileName.Length > 240 ||
                fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                fileName.Contains('/') || fileName.Contains('\\') || fileName.Contains("..", StringComparison.Ordinal) ||
                fileName is "." or "..")
                throw new InvalidDataException("Resource metadata file name is not a safe flat file name.");
        }

    }
}
