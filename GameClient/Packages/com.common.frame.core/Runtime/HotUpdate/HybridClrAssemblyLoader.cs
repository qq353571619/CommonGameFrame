#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace Frame.Core
{
    public sealed class LoadedHotUpdateAssembly
    {
        public LoadedHotUpdateAssembly(string assemblyName, string sha256)
        {
            AssemblyName = assemblyName;
            Sha256 = sha256;
        }

        public string AssemblyName { get; }
        public string Sha256 { get; }
    }

    public interface IHybridClrLoadBackend
    {
        void LoadMetadata(byte[] bytes, string assemblyName);
        Assembly LoadAssembly(byte[] bytes, string assemblyName);
    }

    public sealed class HotUpdateAssemblyLoadException : InvalidOperationException
    {
        public HotUpdateAssemblyLoadException(
            string assemblyName,
            Exception innerException,
            IReadOnlyList<LoadedHotUpdateAssembly>? loadedAssemblies = null)
            : base($"Failed to load hot update assembly '{assemblyName}'.", innerException)
        {
            AssemblyName = assemblyName;
            LoadedAssemblies = (loadedAssemblies ?? Array.Empty<LoadedHotUpdateAssembly>()).ToArray();
        }

        public string AssemblyName { get; }
        public IReadOnlyList<LoadedHotUpdateAssembly> LoadedAssemblies { get; }
    }

    public interface IHotUpdateAssemblyLoader
    {
        Task<IReadOnlyList<LoadedHotUpdateAssembly>> LoadAsync(
            HotUpdateManifest manifest,
            string packageDirectory,
            CancellationToken cancellationToken = default);
    }

    public sealed class HybridClrAssemblyLoaderOptions
    {
        public string MetadataMode { get; set; } = "SuperSet";
    }

    public sealed class HybridClrAssemblyLoader : IHotUpdateAssemblyLoader
    {
        private static readonly ConcurrentDictionary<string, LoadedHotUpdateAssembly> LoadedAssemblies = new(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, (string Sha256, string MetadataMode)> LoadedMetadata = new(StringComparer.OrdinalIgnoreCase);
        private static readonly object LoadGate = new();
        private IHybridClrLoadBackend? _backend;
        private readonly HybridClrAssemblyLoaderOptions _options;
        private readonly string _metadataMode;

        public HybridClrAssemblyLoader(IHybridClrLoadBackend? backend = null, HybridClrAssemblyLoaderOptions? options = null)
        {
            _options = options ?? new HybridClrAssemblyLoaderOptions();
            _metadataMode = _options.MetadataMode;
            _backend = backend;
        }

        internal static bool HasLoadedAssemblies => !LoadedAssemblies.IsEmpty;

        public Task<IReadOnlyList<LoadedHotUpdateAssembly>> LoadAsync(
            HotUpdateManifest manifest,
            string packageDirectory,
            CancellationToken cancellationToken = default)
        {
            if (manifest == null)
                throw new ArgumentNullException(nameof(manifest));
            HotUpdatePackageVerifier.Verify(manifest, packageDirectory);
            lock (LoadGate)
            {
                var backend = _backend ??= new HybridClrReflectionBackend(_options);
                var loaded = new List<LoadedHotUpdateAssembly>();
                foreach (var metadata in manifest.Metadata)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    LoadMetadata(backend, metadata, packageDirectory);
                }

                var byName = manifest.Assemblies.ToDictionary(assembly => assembly.AssemblyName, StringComparer.OrdinalIgnoreCase);
                var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                HotUpdateAssemblyLoadException? failure = null;
                foreach (var assembly in manifest.Assemblies)
                {
                    try
                    {
                        LoadAssembly(backend, assembly, byName, visited, packageDirectory, cancellationToken, loaded);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        if (failure != null)
                            continue;
                        var loadException = exception as HotUpdateAssemblyLoadException;
                        failure = new HotUpdateAssemblyLoadException(
                            loadException?.AssemblyName ?? assembly.AssemblyName,
                            loadException?.InnerException ?? exception);
                    }
                }
                if (failure != null)
                {
                    var availableAssemblies = manifest.Assemblies
                        .Where(candidate => LoadedAssemblies.TryGetValue(candidate.AssemblyName, out var record) &&
                            string.Equals(record.Sha256, candidate.Sha256, StringComparison.OrdinalIgnoreCase))
                        .Select(candidate => LoadedAssemblies[candidate.AssemblyName])
                        .ToArray();
                    throw new HotUpdateAssemblyLoadException(failure.AssemblyName, failure.InnerException, availableAssemblies);
                }
                return Task.FromResult<IReadOnlyList<LoadedHotUpdateAssembly>>(loaded);
            }
        }

        private void LoadMetadata(IHybridClrLoadBackend backend, HotUpdateMetadataManifest metadata, string packageDirectory)
        {
            if (LoadedMetadata.TryGetValue(metadata.AssemblyName, out var existing))
            {
                if (!string.Equals(existing.Sha256, metadata.Sha256, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(existing.MetadataMode, _metadataMode, StringComparison.Ordinal))
                    throw new InvalidOperationException($"AOT metadata assembly '{metadata.AssemblyName}' is already loaded with different content or mode. Restart the application to change it.");
                return;
            }

            var path = HotUpdatePackagePaths.ResolvePackageFile(packageDirectory, metadata.FileName);
            backend.LoadMetadata(File.ReadAllBytes(path), metadata.AssemblyName);
            LoadedMetadata.Add(metadata.AssemblyName, (metadata.Sha256, _metadataMode));
        }

        private void LoadAssembly(
            IHybridClrLoadBackend backend,
            HotUpdateAssemblyManifest assembly,
            IReadOnlyDictionary<string, HotUpdateAssemblyManifest> byName,
            HashSet<string> visited,
            string packageDirectory,
            CancellationToken cancellationToken,
            List<LoadedHotUpdateAssembly> loaded)
        {
            if (!visited.Add(assembly.AssemblyName))
                return;
            foreach (var dependency in assembly.Dependencies)
                LoadAssembly(backend, byName[dependency], byName, visited, packageDirectory, cancellationToken, loaded);
            cancellationToken.ThrowIfCancellationRequested();

            if (LoadedAssemblies.TryGetValue(assembly.AssemblyName, out var existing))
            {
                if (!string.Equals(existing.Sha256, assembly.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new HotUpdateAssemblyLoadException(
                        assembly.AssemblyName,
                        new InvalidOperationException($"Hot update assembly '{assembly.AssemblyName}' is already loaded with different content. Restart the application to change it."));
                return;
            }

            var path = HotUpdatePackagePaths.ResolvePackageFile(packageDirectory, assembly.FileName);
            var bytes = File.ReadAllBytes(path);
            Assembly runtimeAssembly;
            try
            {
                runtimeAssembly = backend.LoadAssembly(bytes, assembly.AssemblyName);
            }
            catch (Exception exception)
            {
                throw new HotUpdateAssemblyLoadException(assembly.AssemblyName, exception);
            }
            if (runtimeAssembly == null || !string.Equals(runtimeAssembly.GetName().Name, assembly.AssemblyName, StringComparison.OrdinalIgnoreCase))
                throw new HotUpdateAssemblyLoadException(
                    assembly.AssemblyName,
                    new InvalidOperationException($"Loaded assembly name does not match manifest entry '{assembly.AssemblyName}'."));
            var record = new LoadedHotUpdateAssembly(assembly.AssemblyName, assembly.Sha256);
            LoadedAssemblies.TryAdd(assembly.AssemblyName, record);
            loaded.Add(record);
        }

        private sealed class HybridClrReflectionBackend : IHybridClrLoadBackend
        {
            private readonly Type _runtimeApi;
            private readonly MethodInfo _loadMetadata;
            private readonly object _metadataMode;

            public HybridClrReflectionBackend(HybridClrAssemblyLoaderOptions options)
            {
                _runtimeApi = ResolveType("HybridCLR.RuntimeApi")
                    ?? throw new InvalidOperationException("HybridCLR.RuntimeApi was not found. Install and initialize HybridCLR, or inject a loader backend for tests.");
                _loadMetadata = _runtimeApi.GetMethod("LoadMetadataForAOTAssembly", BindingFlags.Public | BindingFlags.Static)
                    ?? throw new InvalidOperationException("HybridCLR.RuntimeApi.LoadMetadataForAOTAssembly was not found.");
                var parameters = _loadMetadata.GetParameters();
                if (parameters.Length != 2 || parameters[0].ParameterType != typeof(byte[]) ||
                    !parameters[1].ParameterType.IsEnum || !_loadMetadata.ReturnType.IsEnum)
                    throw new InvalidOperationException("HybridCLR.RuntimeApi.LoadMetadataForAOTAssembly has an unsupported signature.");
                if (!Enum.TryParse(parameters[1].ParameterType, options.MetadataMode, ignoreCase: false, out var mode) || !Enum.IsDefined(parameters[1].ParameterType, mode!))
                    throw new InvalidOperationException($"HybridCLR metadata mode '{options.MetadataMode}' is invalid.");
                _metadataMode = mode!;
            }

            public void LoadMetadata(byte[] bytes, string assemblyName)
            {
                try
                {
                    var result = _loadMetadata.Invoke(null, new[] { bytes, _metadataMode });
                    if (Convert.ToInt32(result) != 0)
                        throw new InvalidOperationException($"HybridCLR returned error code {result}.");
                }
                catch (TargetInvocationException exception) when (exception.InnerException != null)
                {
                    throw new InvalidOperationException($"Failed to load AOT metadata for '{assemblyName}'.", exception.InnerException);
                }
            }

            public Assembly LoadAssembly(byte[] bytes, string assemblyName) => Assembly.Load(bytes);

            private static Type? ResolveType(string fullName)
            {
                var type = Type.GetType(fullName, throwOnError: false);
                if (type != null)
                    return type;
                foreach (var assemblyName in new[] { "HybridCLR.Runtime", "HybridCLR" })
                {
                    type = Type.GetType($"{fullName}, {assemblyName}", throwOnError: false);
                    if (type != null)
                        return type;
                }
                return null;
            }
        }
    }
}
