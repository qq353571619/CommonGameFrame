#nullable enable

using System;
using System.IO;

namespace Frame.Core
{
    public static class HotUpdatePackageVerifier
    {
        public static void Verify(HotUpdateManifest manifest, string packageDirectory)
        {
            if (manifest == null)
                throw new ArgumentNullException(nameof(manifest));
            if (string.IsNullOrWhiteSpace(packageDirectory))
                throw new ArgumentNullException(nameof(packageDirectory));

            foreach (var metadata in manifest.Metadata)
                VerifyFile(packageDirectory, metadata.FileName, metadata.Sha256, metadata.AssemblyName);
            foreach (var assembly in manifest.Assemblies)
                VerifyFile(packageDirectory, assembly.FileName, assembly.Sha256, assembly.AssemblyName);
        }

        private static void VerifyFile(string packageDirectory, string fileName, string expectedHash, string assemblyName)
        {
            var path = HotUpdatePackagePaths.ResolvePackageFile(packageDirectory, fileName);
            if (!File.Exists(path))
                throw new FileNotFoundException($"Hot update file for assembly '{assemblyName}' was not found.", path);
            var actualHash = HotUpdatePackagePaths.ComputeSha256(path);
            if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"SHA256 verification failed for hot update assembly '{assemblyName}'.");
        }
    }
}
