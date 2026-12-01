#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace Frame.Core
{
    public sealed class HotUpdateActivationResult
    {
        public HotUpdateActivationResult(
            bool succeeded,
            bool degraded,
            bool usedBundledFallback,
            HotUpdateActivatedPackage? package,
            IReadOnlyList<string> rejectedModuleIds,
            bool restartRequired,
            int loadedAssemblyCount)
        {
            Succeeded = succeeded;
            Degraded = degraded;
            UsedBundledFallback = usedBundledFallback;
            Package = package;
            RejectedModuleIds = rejectedModuleIds;
            RestartRequired = restartRequired;
            LoadedAssemblyCount = loadedAssemblyCount;
        }

        public bool Succeeded { get; }
        public bool Degraded { get; }
        public bool UsedBundledFallback { get; }
        public HotUpdateActivatedPackage? Package { get; }
        public IReadOnlyList<string> RejectedModuleIds { get; }
        public bool RestartRequired { get; }
        public int LoadedAssemblyCount { get; }
    }

    public sealed class HotUpdateRuntimeOptions
    {
        public HotUpdateFailurePolicy FailurePolicy { get; set; } = HotUpdateFailurePolicy.FailFast;
        public IHotUpdatePackageSource? BundledPackageSource { get; set; }
        public HotUpdatePackageStore? PackageStore { get; set; }
        public IHotUpdateAssemblyLoader? AssemblyLoader { get; set; }
    }

    public sealed class HotUpdateRuntime
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly string _codePackageName;
        private readonly HotUpdateFailurePolicy _failurePolicy;
        private readonly IHotUpdatePackageSource? _bundledSource;
        private readonly HotUpdatePackageStore _store;
        private readonly IHotUpdateAssemblyLoader _loader;
        private readonly HotUpdateModuleRegistry _registry;
        private readonly Func<IReadOnlyList<ModuleDescriptor>> _baseModules;
        private readonly CommonKernel _kernel;
        private bool _hotAssembliesLoaded;

        public HotUpdateRuntime(
            string codePackageName,
            Func<IReadOnlyList<ModuleDescriptor>> baseModules,
            HotUpdateRuntimeOptions? options = null)
        {
            _codePackageName = HotUpdatePackagePaths.ValidateCodePackageName(codePackageName);
            _baseModules = baseModules ?? throw new ArgumentNullException(nameof(baseModules));
            options ??= new HotUpdateRuntimeOptions();
            _failurePolicy = options.FailurePolicy;
            _bundledSource = options.BundledPackageSource;
            _store = options.PackageStore ?? new HotUpdatePackageStore();
            _loader = options.AssemblyLoader ?? new HybridClrAssemblyLoader();
            _registry = new HotUpdateModuleRegistry();
            _kernel = CommonKernel.Instance;
        }

        public HotUpdateModuleRegistry Modules => _registry;

        public HotUpdateActivatedPackage? GetActivePackage() => _store.GetActive(_codePackageName);

        public async Task<HotUpdateActivationResult?> ResumeAsync(CancellationToken cancellationToken = default)
        {
            HotUpdateActivatedPackage? active;
            try
            {
                active = GetActivePackage();
            }
            catch (Exception exception) when (_failurePolicy != HotUpdateFailurePolicy.FailFast && exception is not OperationCanceledException)
            {
                Debug.LogException(exception);
                return null;
            }
            if (active == null)
                return null;
            return await ActivateAsync(new HotUpdateDirectoryPackageSource(active.PackageDirectory), cancellationToken);
        }

        public async Task<HotUpdateActivationResult> ActivateAsync(
            IHotUpdatePackageSource source,
            CancellationToken cancellationToken = default)
        {
            if (source == null)
                throw new ArgumentNullException(nameof(source));
            await _gate.WaitAsync(cancellationToken);
            try
            {
                var events = CaptureEvents();
                var previousPackage = GetRecoverableActivePackage();
                var previousModules = _registry.Modules;
                events?.Publish(new HotUpdateCheckStarted(_codePackageName));
                Exception? lastException = null;
                Exception? rollbackFailure = null;
                var sources = new List<(IHotUpdatePackageSource Source, bool Bundled)>
                {
                    (source, false)
                };
                if (_failurePolicy == HotUpdateFailurePolicy.BundledFallback && _bundledSource != null)
                    sources.Add((_bundledSource, true));

                for (var index = 0; index < sources.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    HotUpdateStagedPackage? staged = null;
                    HotUpdateActivatedPackage? activated = null;
                    IReadOnlyList<LoadedHotUpdateAssembly> loadedAssemblies = Array.Empty<LoadedHotUpdateAssembly>();
                    IReadOnlyList<ModuleDescriptor> descriptors = Array.Empty<ModuleDescriptor>();
                    var rejected = new List<string>();
                    try
                    {
                        staged = _store.CreateStagedPackage(_codePackageName);
                        await sources[index].Source.CopyManifestAsync(staged.ManifestPath, cancellationToken);
                        var manifest = HotUpdateManifestReader.Read(staged.ManifestPath, Application.platform);
                        if (!string.Equals(manifest.CodePackageName, _codePackageName, StringComparison.Ordinal))
                            throw new InvalidDataException($"Manifest code package '{manifest.CodePackageName}' does not match '{_codePackageName}'.");
                        if (manifest.FailurePolicy != _failurePolicy.ToString())
                            throw new InvalidDataException($"Manifest failure policy '{manifest.FailurePolicy}' does not match configured policy '{_failurePolicy}'.");
                        foreach (var metadata in manifest.Metadata)
                            await sources[index].Source.CopyFileAsync(metadata.FileName, Path.Combine(staged.DirectoryPath, metadata.FileName), cancellationToken);
                        foreach (var assembly in manifest.Assemblies)
                            await sources[index].Source.CopyFileAsync(assembly.FileName, Path.Combine(staged.DirectoryPath, assembly.FileName), cancellationToken);
                        HotUpdatePackageVerifier.Verify(manifest, staged.DirectoryPath);
                        activated = _store.Promote(staged, manifest);
                        events?.Publish(new HotUpdateCheckSucceeded(manifest.Version, manifest.BuildNumber, manifest.CodePackageName));
                        events?.Publish(new HotUpdateActivationStarted(manifest.Version, manifest.BuildNumber));

                        loadedAssemblies = await _loader.LoadAsync(manifest, activated.PackageDirectory, cancellationToken);
                        _hotAssembliesLoaded |= loadedAssemblies.Count > 0;
                        descriptors = manifest.Assemblies.SelectMany(assembly => assembly.Modules).ToArray();
                        if (!TryValidateModuleTypes(descriptors, out var unresolved))
                        {
                            if (_failurePolicy != HotUpdateFailurePolicy.ContinueWithoutOptionalFeatures)
                                throw new InvalidOperationException($"Hot update modules could not be resolved: {string.Join(", ", unresolved)}.");
                            var filtered = FilterRejected(descriptors, unresolved);
                            rejected = descriptors.Where(descriptor => filtered.All(module => module.Id != descriptor.Id)).Select(descriptor => descriptor.Id).ToList();
                            descriptors = filtered;
                        }

                        _registry.Replace(descriptors);
                        await RestartKernelAsync(ComposeModules(descriptors), cancellationToken);
                        _store.Activate(_codePackageName, activated);
                        events?.Publish(new HotUpdateActivationSucceeded(manifest.Version, manifest.BuildNumber));
                        return new HotUpdateActivationResult(
                            succeeded: true,
                            degraded: rejected.Count > 0,
                            usedBundledFallback: sources[index].Bundled,
                            activated,
                            rejected,
                            restartRequired: false,
                            loadedAssemblyCount: loadedAssemblies.Count);
                    }
                    catch (Exception exception)
                    {
                        lastException = exception;
                        var partiallyLoaded = (exception as HotUpdateAssemblyLoadException)?.LoadedAssemblies;
                        if (partiallyLoaded != null && partiallyLoaded.Count > 0)
                        {
                            loadedAssemblies = partiallyLoaded;
                            _hotAssembliesLoaded = true;
                        }
                        events?.Publish(new HotUpdateActivationFailed(
                            activated?.Manifest.Version ?? "unknown",
                            activated?.Manifest.BuildNumber ?? 0,
                            exception.Message));
                        if (staged != null)
                        {
                            try
                            {
                                staged.Dispose();
                            }
                            catch (Exception cleanupException)
                            {
                                Debug.LogException(cleanupException);
                            }
                        }

                        if (_failurePolicy == HotUpdateFailurePolicy.ContinueWithoutOptionalFeatures && activated != null)
                        {
                            var recoveryRejected = rejected
                                .Concat(GetRejectedModules(activated.Manifest, exception))
                                .Distinct(StringComparer.Ordinal)
                                .ToList();
                            if (recoveryRejected.Count > 0)
                            {
                                var manifest = activated.Manifest;
                                var candidates = descriptors.Count > 0
                                    ? descriptors
                                    : manifest.Assemblies.SelectMany(assembly => assembly.Modules).ToArray();
                                var recovered = FilterRejected(candidates, recoveryRejected);
                                if (partiallyLoaded != null)
                                {
                                    var loadedAssemblyNames = partiallyLoaded.Select(assembly => assembly.AssemblyName).ToArray();
                                    recovered = recovered.Where(descriptor => loadedAssemblyNames.Contains(descriptor.AssemblyName, StringComparer.OrdinalIgnoreCase)).ToArray();
                                }
                                rejected = recoveryRejected
                                    .Concat(candidates.Where(descriptor => recovered.All(module => module.Id != descriptor.Id)).Select(descriptor => descriptor.Id))
                                    .Distinct(StringComparer.Ordinal)
                                    .ToList();
                                descriptors = recovered;
                                var retainedModules = previousModules.Count > 0 ? previousModules : descriptors;
                                var restoreFailure = await RollbackAsync(events, activated.Manifest, previousPackage, retainedModules);
                                if (exception is OperationCanceledException)
                                {
                                    if (restoreFailure != null)
                                        throw new AggregateException("Hot update activation cancellation and rollback failed.", exception, restoreFailure);
                                    throw;
                                }
                                if (restoreFailure != null)
                                    throw restoreFailure;
                                return new HotUpdateActivationResult(true, true, sources[index].Bundled, previousPackage, rejected, restartRequired: HasLoadedHotAssemblies, loadedAssemblyCount: loadedAssemblies.Count);
                            }
                        }

                        if (activated != null)
                        {
                            var restoreFailure = await RollbackAsync(events, activated.Manifest, previousPackage, previousModules);
                            rollbackFailure ??= restoreFailure;
                        }
                        if (exception is OperationCanceledException)
                        {
                            if (rollbackFailure != null)
                                throw new AggregateException("Hot update activation cancellation and rollback failed.", exception, rollbackFailure);
                            throw;
                        }
                        if (_failurePolicy == HotUpdateFailurePolicy.FailFast)
                        {
                            if (rollbackFailure != null)
                                throw new AggregateException("Hot update activation and rollback failed.", exception, rollbackFailure);
                            throw;
                        }
                    }
                }

                if (lastException is OperationCanceledException)
                    throw lastException;
                if (rollbackFailure != null)
                {
                    var failures = lastException == null || ReferenceEquals(lastException, rollbackFailure)
                        ? new Exception[] { rollbackFailure }
                        : new Exception[] { lastException, rollbackFailure };
                    throw new AggregateException("Hot update activation and rollback failed.", failures);
                }
                if (_failurePolicy == HotUpdateFailurePolicy.FailFast)
                    throw lastException ?? new InvalidOperationException("Hot update activation failed.");
                return new HotUpdateActivationResult(false, true, false, previousPackage, Array.Empty<string>(), HasLoadedHotAssemblies, loadedAssemblyCount: 0);
            }
            finally
            {
                _gate.Release();
            }
        }

        private IReadOnlyList<ModuleDescriptor> ComposeModules(IReadOnlyList<ModuleDescriptor> hotModules)
            => ModuleGraph.Validate(_baseModules().Concat(hotModules));

        private HotUpdateActivatedPackage? GetRecoverableActivePackage()
        {
            try
            {
                return GetActivePackage();
            }
            catch (Exception exception) when (_failurePolicy != HotUpdateFailurePolicy.FailFast && exception is not OperationCanceledException)
            {
                Debug.LogException(exception);
                return null;
            }
        }

        private async Task<Exception?> RollbackAsync(
            IEventBus? events,
            HotUpdateManifest activatedManifest,
            HotUpdateActivatedPackage? previousPackage,
            IReadOnlyList<ModuleDescriptor> previousModules)
        {
            events?.Publish(new HotUpdateRollbackStarted(activatedManifest.Version, activatedManifest.BuildNumber));
            Exception? failure = null;
            try
            {
                _registry.Replace(previousModules);
                await RestartKernelAsync(ComposeModules(previousModules), CancellationToken.None);
            }
            catch (Exception exception)
            {
                failure = exception;
                Debug.LogException(exception);
            }
            try
            {
                _store.Rollback(_codePackageName, previousPackage);
            }
            catch (Exception exception)
            {
                failure = failure == null
                    ? exception
                    : new AggregateException("Hot update rollback failed.", failure, exception);
                Debug.LogException(exception);
            }
            events?.Publish(new HotUpdateRollbackCompleted(
                activatedManifest.Version,
                activatedManifest.BuildNumber,
                restartRequired: HasLoadedHotAssemblies));
            return failure;
        }

        private async Task RestartKernelAsync(IReadOnlyList<ModuleDescriptor> modules, CancellationToken cancellationToken)
        {
            if (_kernel.State is not (KernelState.Created or KernelState.Stopped))
                await _kernel.ShutdownAsync(CancellationToken.None);
            await _kernel.BootstrapAsync(modules, cancellationToken);
        }

        private IEventBus CaptureEvents() => _kernel.Events;

        private static bool TryValidateModuleTypes(IReadOnlyList<ModuleDescriptor> descriptors, out List<string> rejected)
        {
            rejected = new List<string>();
            foreach (var descriptor in descriptors)
            {
                try
                {
                    descriptor.ResolveType();
                }
                catch (Exception)
                {
                    rejected.Add(descriptor.Id);
                }
            }
            return rejected.Count == 0;
        }

        private List<string> GetRejectedModules(HotUpdateManifest manifest, Exception exception)
        {
            var rejected = new HashSet<string>(StringComparer.Ordinal);
            var failedAssembly = (exception as HotUpdateAssemblyLoadException)?.AssemblyName;
            if (failedAssembly != null)
            {
                rejected.UnionWith(manifest.Assemblies
                    .Where(assembly => DependsOn(manifest, assembly.AssemblyName, failedAssembly))
                    .SelectMany(assembly => assembly.Modules.Select(module => module.Id)));
            }
            else if (_kernel.LastFailedModuleId is { } moduleId)
            {
                rejected.Add(moduleId);
            }
            return rejected.ToList();
        }

        private static bool DependsOn(HotUpdateManifest manifest, string assemblyName, string dependencyName)
        {
            var byName = manifest.Assemblies.ToDictionary(assembly => assembly.AssemblyName, StringComparer.OrdinalIgnoreCase);
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            return Visit(assemblyName);

            bool Visit(string current)
            {
                if (!visited.Add(current))
                    return false;
                if (string.Equals(current, dependencyName, StringComparison.OrdinalIgnoreCase))
                    return true;
                return byName[current].Dependencies.Any(Visit);
            }
        }

        private static IReadOnlyList<ModuleDescriptor> FilterRejected(
            IReadOnlyList<ModuleDescriptor> descriptors,
            IReadOnlyList<string> rejectedModuleIds)
        {
            var registry = new HotUpdateModuleRegistry();
            var filtered = registry.FilterDependents(descriptors, rejectedModuleIds);
            return ModuleGraph.ValidateHotUpdateDescriptors(filtered);
        }

        private bool HasLoadedHotAssemblies => _hotAssembliesLoaded || HybridClrAssemblyLoader.HasLoadedAssemblies;
    }
}
