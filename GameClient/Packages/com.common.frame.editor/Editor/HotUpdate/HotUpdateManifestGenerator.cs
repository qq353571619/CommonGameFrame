#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Frame.Core;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;

namespace Frame.Editor.HotUpdate
{
    public static class HotUpdateManifestGenerator
    {
        public const string ManifestFileName = "hotupdate-manifest.json";

        public static HotUpdateBuildArtifacts Write(HotUpdateBuildContext context, HotUpdateBuildArtifacts artifacts)
        {
            if (artifacts.ManifestPath != null)
                return artifacts;

            var outputDirectory = ResolveOutputDirectory(artifacts);
            var assemblyPaths = artifacts.HotUpdateAssemblyPaths.ToDictionary(
                path => Path.GetFileNameWithoutExtension(path),
                path => Path.GetFullPath(path),
                StringComparer.OrdinalIgnoreCase);
            var assemblies = context.Profile.Assemblies
                .Where(assembly => assembly != null && assembly.Enabled)
                .ToArray();
            var assemblyNames = new HashSet<string>(assemblies.Select(assembly => assembly.AssemblyName.Trim()), StringComparer.OrdinalIgnoreCase);
            var compiledAssemblies = CompilationPipeline.GetAssemblies(AssembliesType.Editor)
                .ToDictionary(assembly => assembly.name, StringComparer.OrdinalIgnoreCase);
            var manifestAssemblies = new List<HotUpdateAssemblyManifest>();

            foreach (var assembly in assemblies)
            {
                var name = assembly.AssemblyName.Trim();
                if (!assemblyPaths.TryGetValue(name, out var path))
                    throw new InvalidOperationException($"Hot update artifact for assembly '{name}' was not generated.");
                var dependencies = compiledAssemblies.TryGetValue(name, out var compiled)
                    ? ResolveDependencies(name, compiled.assemblyReferences.Select(reference => reference.name).Concat(compiled.compiledAssemblyReferences), assemblyNames)
                    : Array.Empty<string>();
                manifestAssemblies.Add(new HotUpdateAssemblyManifest
                {
                    AssemblyName = name,
                    FileName = Path.GetFileName(path),
                    Sha256 = ComputeSha256(path),
                    Dependencies = dependencies,
                    Modules = (assembly.Modules ?? new List<ModuleDescriptor>()).ToArray()
                });
            }

            var manifest = new HotUpdateManifest
            {
                SchemaVersion = 1,
                Version = context.Version,
                BuildNumber = context.BuildNumber,
                Target = ResolveTarget(context.Target),
                CodePackageName = context.Profile.CodePackageName,
                FailurePolicy = context.Profile.FailurePolicy.ToString(),
                Assemblies = manifestAssemblies.ToArray(),
                Metadata = artifacts.MetadataPaths.Select(path =>
                {
                    var fullPath = Path.GetFullPath(path);
                    var fileName = Path.GetFileName(fullPath);
                    var destination = Path.Combine(outputDirectory, fileName);
                    if (!string.Equals(fullPath, destination, StringComparison.OrdinalIgnoreCase))
                        File.Copy(fullPath, destination, overwrite: true);
                    return new HotUpdateMetadataManifest
                    {
                        AssemblyName = Path.GetFileNameWithoutExtension(fileName),
                        FileName = fileName,
                        Sha256 = ComputeSha256(destination)
                    };
                }).ToArray()
            };
            var manifestPath = Path.Combine(outputDirectory, ManifestFileName);
            var temporaryPath = manifestPath + ".tmp";
            try
            {
                File.WriteAllText(temporaryPath, JsonUtility.ToJson(manifest, prettyPrint: true), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Copy(temporaryPath, manifestPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
            return artifacts.WithManifestPath(manifestPath);
        }

        public static string[] ResolveDependencies(
            string assemblyName,
            IEnumerable<string> references,
            IEnumerable<string> hotUpdateAssemblyNames)
        {
            var hotAssemblies = new HashSet<string>(hotUpdateAssemblyNames, StringComparer.OrdinalIgnoreCase);
            return references
                .Select(HotUpdatePolicyValidator.ResolveAssemblyReference)
                .OfType<string>()
                .Where(name => hotAssemblies.Contains(name) && !string.Equals(name, assemblyName, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray();
        }

        public static string ResolveTarget(BuildTarget target) => target switch
        {
            BuildTarget.StandaloneWindows or BuildTarget.StandaloneWindows64 => RuntimePlatform.WindowsPlayer.ToString(),
            BuildTarget.StandaloneOSX => RuntimePlatform.OSXPlayer.ToString(),
            BuildTarget.StandaloneLinux64 => RuntimePlatform.LinuxPlayer.ToString(),
            BuildTarget.Android => RuntimePlatform.Android.ToString(),
            BuildTarget.iOS => RuntimePlatform.IPhonePlayer.ToString(),
            BuildTarget.tvOS => RuntimePlatform.tvOS.ToString(),
            BuildTarget.WebGL => RuntimePlatform.WebGLPlayer.ToString(),
            _ => throw new ArgumentOutOfRangeException(nameof(target), target, "Hot update target is not supported.")
        };

        private static string ResolveOutputDirectory(HotUpdateBuildArtifacts artifacts)
        {
            if (!string.IsNullOrWhiteSpace(artifacts.CodePackagePath))
                return Path.GetFullPath(artifacts.CodePackagePath);
            var firstAssembly = artifacts.HotUpdateAssemblyPaths.FirstOrDefault();
            if (string.IsNullOrWhiteSpace(firstAssembly))
                throw new InvalidOperationException("Hot update manifest requires at least one generated assembly or a code package directory.");
            return Path.GetDirectoryName(Path.GetFullPath(firstAssembly))
                ?? throw new InvalidOperationException("Hot update assembly path has no parent directory.");
        }

        private static string ComputeSha256(string path)
        {
            using var stream = File.OpenRead(path);
            using var sha256 = SHA256.Create();
            return BitConverter.ToString(sha256.ComputeHash(stream)).Replace("-", string.Empty);
        }
    }
}
