#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Frame.Core;
using UnityEditor;
using UnityEngine;

namespace Frame.Editor.HotUpdate
{
    public sealed class HotUpdateBuildContext
    {
        public HotUpdateBuildContext(
            HotUpdateProfile profile,
            ModuleCatalog baseCatalog,
            BuildTarget target,
            bool development,
            ScriptingImplementation scriptingBackend,
            string version,
            int buildNumber)
        {
            Profile = profile ?? throw new ArgumentNullException(nameof(profile));
            BaseCatalog = baseCatalog ?? throw new ArgumentNullException(nameof(baseCatalog));
            Target = target;
            Development = development;
            ScriptingBackend = scriptingBackend;
            Version = version;
            BuildNumber = buildNumber;
        }

        public HotUpdateProfile Profile { get; }
        public ModuleCatalog BaseCatalog { get; }
        public BuildTarget Target { get; }
        public bool Development { get; }
        public ScriptingImplementation ScriptingBackend { get; }
        public string Version { get; }
        public int BuildNumber { get; }
    }

    public sealed class HotUpdateBuildArtifacts : IDisposable
    {
        private readonly Action? _restore;

        public HotUpdateBuildArtifacts(
            IReadOnlyList<string> hotUpdateAssemblyPaths,
            IReadOnlyList<string> metadataPaths,
            string? manifestPath,
            string? codePackagePath,
            Action? restore = null)
        {
            HotUpdateAssemblyPaths = hotUpdateAssemblyPaths.ToArray();
            MetadataPaths = metadataPaths.ToArray();
            ManifestPath = manifestPath;
            CodePackagePath = codePackagePath;
            _restore = restore;
        }

        public IReadOnlyList<string> HotUpdateAssemblyPaths { get; }
        public IReadOnlyList<string> MetadataPaths { get; }
        public string? ManifestPath { get; }
        public string? CodePackagePath { get; }

        public void Dispose() => _restore?.Invoke();

        internal HotUpdateBuildArtifacts WithManifestPath(string manifestPath)
            => new(HotUpdateAssemblyPaths, MetadataPaths, manifestPath, CodePackagePath, _restore);
    }

    public interface IHotUpdateBuildHook
    {
        string Id { get; }
        void Validate(HotUpdateBuildContext context);
        HotUpdateBuildArtifacts Generate(HotUpdateBuildContext context);
        void Disable();
    }

    public static class HotUpdateBuildHooks
    {
        public static IHotUpdateBuildHook? Resolve(HotUpdateProfile profile)
        {
            if (profile == null || !profile.Enabled)
                return null;
            if (string.IsNullOrWhiteSpace(profile.BuildHookId))
                throw new InvalidOperationException("Hot Update Profile requires a BuildHookId.");

            var matches = TypeCache.GetTypesDerivedFrom<IHotUpdateBuildHook>()
                .Where(type => !type.IsAbstract && !type.ContainsGenericParameters)
                .Select(type => (IHotUpdateBuildHook)Activator.CreateInstance(type, nonPublic: true)!)
                .Where(hook => string.Equals(hook.Id, profile.BuildHookId, StringComparison.Ordinal))
                .ToArray();
            if (matches.Length != 1)
                throw new InvalidOperationException($"Hot update build hook '{profile.BuildHookId}' resolved to {matches.Length} implementations. Install and configure exactly one adapter.");
            return matches[0];
        }

        public static void Validate(HotUpdateProfile profile, HotUpdateBuildContext context)
            => Resolve(profile)?.Validate(context);

        public static HotUpdateBuildArtifacts? Generate(HotUpdateProfile profile, HotUpdateBuildContext context)
        {
            var artifacts = Resolve(profile)?.Generate(context);
            if (artifacts == null)
                return null;
            try
            {
                return HotUpdateManifestGenerator.Write(context, artifacts);
            }
            catch
            {
                artifacts.Dispose();
                throw;
            }
        }

        public static void DisableAll()
        {
            foreach (var type in TypeCache.GetTypesDerivedFrom<IHotUpdateBuildHook>()
                         .Where(type => !type.IsAbstract && !type.ContainsGenericParameters))
            {
                var hook = (IHotUpdateBuildHook)Activator.CreateInstance(type, nonPublic: true)!;
                hook.Disable();
            }
        }
    }
}
