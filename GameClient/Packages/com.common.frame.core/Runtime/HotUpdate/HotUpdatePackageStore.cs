#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using UnityEngine;

namespace Frame.Core
{
    public sealed class HotUpdateActivatedPackage
    {
        internal HotUpdateActivatedPackage(string versionDirectory, HotUpdateManifest manifest)
        {
            PackageDirectory = versionDirectory;
            Manifest = manifest;
        }

        public string PackageDirectory { get; }
        public HotUpdateManifest Manifest { get; }
    }

    public sealed class HotUpdateStagedPackage : IDisposable
    {
        private readonly object _gate = new();
        private bool _committed;
        private bool _disposed;

        internal HotUpdateStagedPackage(string directoryPath)
        {
            DirectoryPath = directoryPath;
            ManifestPath = Path.Combine(directoryPath, HotUpdatePackagePaths.ManifestFileName);
        }

        public string DirectoryPath { get; }
        public string ManifestPath { get; }

        internal void MarkCommitted()
        {
            lock (_gate)
                _committed = true;
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed || _committed)
                    return;
                _disposed = true;
            }
            if (Directory.Exists(DirectoryPath))
                Directory.Delete(DirectoryPath, recursive: true);
        }
    }

    public sealed class HotUpdatePackageStore
    {
        private const string ActivePointerFileName = "active-package.txt";
        private readonly object _gate = new();
        private readonly string _rootDirectory;

        public HotUpdatePackageStore(string? rootDirectory = null)
        {
            _rootDirectory = Path.GetFullPath(rootDirectory ?? Path.Combine(Application.persistentDataPath, "HotUpdate"));
            Directory.CreateDirectory(_rootDirectory);
        }

        public HotUpdateStagedPackage CreateStagedPackage(string codePackageName)
        {
            var name = HotUpdatePackagePaths.ValidateCodePackageName(codePackageName);
            var stagingRoot = Path.Combine(GetPackageRoot(name), "staging");
            Directory.CreateDirectory(stagingRoot);
            var path = Path.Combine(stagingRoot, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return new HotUpdateStagedPackage(path);
        }

        public HotUpdateActivatedPackage Commit(HotUpdateStagedPackage stagedPackage, HotUpdateManifest manifest)
        {
            if (stagedPackage == null)
                throw new ArgumentNullException(nameof(stagedPackage));
            if (manifest == null)
                throw new ArgumentNullException(nameof(manifest));
            HotUpdatePackageVerifier.Verify(manifest, stagedPackage.DirectoryPath);
            var codePackageName = HotUpdatePackagePaths.ValidateCodePackageName(manifest.CodePackageName);
            var packageRoot = GetPackageRoot(codePackageName);
            lock (_gate)
            {
                var activated = PromoteCore(stagedPackage, manifest, packageRoot);
                WriteActivePointer(packageRoot, Path.GetFileName(activated.PackageDirectory));
                return activated;
            }
        }

        public HotUpdateActivatedPackage Promote(HotUpdateStagedPackage stagedPackage, HotUpdateManifest manifest)
        {
            if (stagedPackage == null)
                throw new ArgumentNullException(nameof(stagedPackage));
            if (manifest == null)
                throw new ArgumentNullException(nameof(manifest));
            HotUpdatePackageVerifier.Verify(manifest, stagedPackage.DirectoryPath);
            var codePackageName = HotUpdatePackagePaths.ValidateCodePackageName(manifest.CodePackageName);
            lock (_gate)
                return PromoteCore(stagedPackage, manifest, GetPackageRoot(codePackageName));
        }

        public void Activate(string codePackageName, HotUpdateActivatedPackage package)
        {
            var name = HotUpdatePackagePaths.ValidateCodePackageName(codePackageName);
            if (package == null)
                throw new ArgumentNullException(nameof(package));
            if (!string.Equals(package.Manifest.CodePackageName, name, StringComparison.Ordinal))
                throw new InvalidDataException("Hot update package belongs to another code package.");
            var packageRoot = GetPackageRoot(name);
            var expectedDirectory = Path.Combine(packageRoot, "versions", GetVersionDirectoryName(package.Manifest));
            if (!string.Equals(Path.GetFullPath(package.PackageDirectory), expectedDirectory, StringComparison.OrdinalIgnoreCase) ||
                !Directory.Exists(expectedDirectory))
                throw new InvalidDataException("Hot update package is not stored in its version directory.");
            lock (_gate)
                WriteActivePointer(packageRoot, Path.GetFileName(expectedDirectory));
        }

        private static HotUpdateActivatedPackage PromoteCore(
            HotUpdateStagedPackage stagedPackage,
            HotUpdateManifest manifest,
            string packageRoot)
        {
            var versionDirectoryName = GetVersionDirectoryName(manifest);
            var versionsRoot = Path.Combine(packageRoot, "versions");
            Directory.CreateDirectory(versionsRoot);
            var versionDirectory = Path.Combine(versionsRoot, versionDirectoryName);

            if (Directory.Exists(versionDirectory))
            {
                HotUpdatePackageVerifier.Verify(manifest, versionDirectory);
                if (!string.Equals(
                        HotUpdatePackagePaths.ComputeSha256(Path.Combine(versionDirectory, HotUpdatePackagePaths.ManifestFileName)),
                        HotUpdatePackagePaths.ComputeSha256(stagedPackage.ManifestPath),
                        StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Hot update version '{manifest.Version}-b{manifest.BuildNumber}' already exists with different content.");
                if (Directory.Exists(stagedPackage.DirectoryPath))
                    Directory.Delete(stagedPackage.DirectoryPath, recursive: true);
                stagedPackage.MarkCommitted();
                return new HotUpdateActivatedPackage(versionDirectory, manifest);
            }

            Directory.Move(stagedPackage.DirectoryPath, versionDirectory);
            stagedPackage.MarkCommitted();
            return new HotUpdateActivatedPackage(versionDirectory, manifest);
        }

        public HotUpdateActivatedPackage? GetActive(string codePackageName)
        {
            var name = HotUpdatePackagePaths.ValidateCodePackageName(codePackageName);
            var packageRoot = GetPackageRoot(name);
            var pointerPath = Path.Combine(packageRoot, ActivePointerFileName);
            lock (_gate)
            {
                if (!File.Exists(pointerPath))
                    return null;
                var versionDirectoryName = File.ReadAllText(pointerPath).Trim();
                if (versionDirectoryName.Length == 0)
                    return null;
                if (versionDirectoryName != Path.GetFileName(versionDirectoryName) ||
                    versionDirectoryName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    throw new InvalidDataException("Hot update active-package pointer is invalid.");
                var versionDirectory = Path.Combine(packageRoot, "versions", versionDirectoryName);
                if (!Directory.Exists(versionDirectory))
                    throw new DirectoryNotFoundException("Hot update active package directory is missing.");
                var manifest = HotUpdateManifestReader.Read(
                    Path.Combine(versionDirectory, HotUpdatePackagePaths.ManifestFileName),
                    Application.platform);
                if (!string.Equals(manifest.CodePackageName, name, StringComparison.Ordinal))
                    throw new InvalidDataException("Hot update active package pointer references another code package.");
                return new HotUpdateActivatedPackage(versionDirectory, manifest);
            }
        }

        public void Rollback(string codePackageName, HotUpdateActivatedPackage? previousPackage)
        {
            var name = HotUpdatePackagePaths.ValidateCodePackageName(codePackageName);
            lock (_gate)
                WriteActivePointer(GetPackageRoot(name), previousPackage == null ? string.Empty : Path.GetFileName(previousPackage.PackageDirectory));
        }

        private string GetPackageRoot(string codePackageName)
            => Path.Combine(_rootDirectory, codePackageName);

        private static string GetVersionDirectoryName(HotUpdateManifest manifest)
            => $"{HotUpdatePackagePaths.ValidateVersion(manifest.Version)}-b{manifest.BuildNumber}";

        private static void WriteActivePointer(string packageRoot, string versionDirectoryName)
        {
            Directory.CreateDirectory(packageRoot);
            var pointerPath = Path.Combine(packageRoot, ActivePointerFileName);
            var temporaryPath = pointerPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporaryPath, versionDirectoryName);
                if (File.Exists(pointerPath))
                    File.Replace(temporaryPath, pointerPath, null);
                else
                    File.Move(temporaryPath, pointerPath);
            }
            finally
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
        }
    }
}
