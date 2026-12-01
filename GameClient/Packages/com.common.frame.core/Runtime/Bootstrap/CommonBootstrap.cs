#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace Frame.Core
{
    [DefaultExecutionOrder(-10000)]
    public sealed class CommonBootstrap : MonoBehaviour
    {
        [SerializeField] private ModuleCatalog catalog = null!;
        [SerializeField] private bool persistAcrossScenes = true;
        [SerializeField] private bool shutdownOnDestroy = true;
        [SerializeField] private bool hotUpdateEnabled;
        [SerializeField] private string hotUpdateCodePackageName = "HotUpdate.Code";
        [SerializeField] private HotUpdateFailurePolicy hotUpdateFailurePolicy = HotUpdateFailurePolicy.FailFast;
        [SerializeField] private bool activateBundledHotUpdate = true;

        private CancellationTokenSource? _shutdown;
        private IReadOnlyList<ModuleDescriptor>? _preparedModules;
        private HotUpdateRuntime? _hotUpdateRuntime;
        private Task? _startupTask;

        public IHotUpdatePackageSource? PackageSource { get; set; }
        public IHotUpdatePackageSource? BundledPackageSource { get; set; }
        public IHotUpdateAssemblyLoader? AssemblyLoader { get; set; }
        public HotUpdatePackageStore? PackageStore { get; set; }
        public HotUpdateModuleRegistry? HotUpdateModules => _hotUpdateRuntime?.Modules;

        public IReadOnlyList<ModuleDescriptor> PreparedModules
        {
            get
            {
                if (_preparedModules == null)
                    throw new InvalidOperationException("Bootstrap preparation has not completed.");
                return _preparedModules;
            }
        }

        public void SetCatalog(ModuleCatalog value)
        {
            catalog = value ?? throw new ArgumentNullException(nameof(value));
            _preparedModules = null;
        }

        public void ConfigureHotUpdate(
            bool enabled,
            string codePackageName,
            HotUpdateFailurePolicy failurePolicy,
            bool activateBundledPackage)
        {
            hotUpdateEnabled = enabled;
            hotUpdateCodePackageName = HotUpdatePackagePaths.ValidateCodePackageName(codePackageName);
            hotUpdateFailurePolicy = failurePolicy;
            activateBundledHotUpdate = activateBundledPackage;
        }

        public Task<HotUpdateActivationResult> ActivateHotUpdateAsync(
            IHotUpdatePackageSource source,
            CancellationToken cancellationToken = default)
        {
            if (source == null)
                throw new ArgumentNullException(nameof(source));
            if (!hotUpdateEnabled)
                throw new InvalidOperationException("Hot update is disabled in CommonBootstrap.");
            if (_preparedModules == null)
                throw new InvalidOperationException("Bootstrap preparation has not completed.");
            return EnsureHotUpdateRuntime().ActivateAsync(source, cancellationToken);
        }

        private void Awake()
        {
            if (persistAcrossScenes && transform.parent == null)
                DontDestroyOnLoad(gameObject);
        }

        private void Start() => _ = StartAsync();

        public Task StartAsync() => _startupTask ??= StartCoreAsync();

        private async Task StartCoreAsync()
        {
            if (catalog == null)
            {
                Debug.LogError("CommonBootstrap requires a ModuleCatalog asset.");
                return;
            }

            _shutdown = new CancellationTokenSource();
            try
            {
                _preparedModules ??= await BootstrapPreparation.PrepareAsync(catalog, _shutdown.Token);
                if (hotUpdateEnabled)
                {
                    var runtime = EnsureHotUpdateRuntime();
                    HotUpdateActivationResult? activation;
                    if (PackageSource != null)
                        activation = await runtime.ActivateAsync(PackageSource, _shutdown.Token);
                    else
                        activation = await runtime.ResumeAsync(_shutdown.Token);
                    if (activation == null && activateBundledHotUpdate)
                    {
                        activation = await runtime.ActivateAsync(
                            BundledPackageSource ?? new HotUpdateStreamingAssetsPackageSource(hotUpdateCodePackageName),
                            _shutdown.Token);
                    }
                    if (activation?.Succeeded == true || CommonKernel.Instance.State == KernelState.Running)
                        return;
                    if (CommonKernel.Instance.State is not (KernelState.Created or KernelState.Stopped))
                        throw new InvalidOperationException($"Hot update recovery left the kernel in state '{CommonKernel.Instance.State}'.");
                }
                await CommonKernel.Instance.BootstrapAsync(_preparedModules, _shutdown.Token);
            }
            catch (OperationCanceledException)
            {
                Debug.Log("Common kernel bootstrap was cancelled.");
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }
            finally
            {
                if (shutdownOnDestroy && _shutdown == null)
                    await CommonKernel.Instance.ShutdownAsync();
            }
        }

        private HotUpdateRuntime EnsureHotUpdateRuntime()
        {
            if (_preparedModules == null)
                throw new InvalidOperationException("Bootstrap preparation has not completed.");
            return _hotUpdateRuntime ??= new HotUpdateRuntime(
                hotUpdateCodePackageName,
                () => _preparedModules,
                new HotUpdateRuntimeOptions
                {
                    FailurePolicy = hotUpdateFailurePolicy,
                    BundledPackageSource = BundledPackageSource ?? (activateBundledHotUpdate
                        ? new HotUpdateStreamingAssetsPackageSource(hotUpdateCodePackageName)
                        : null),
                    AssemblyLoader = AssemblyLoader,
                    PackageStore = PackageStore
                });
        }

        private void OnDestroy()
        {
            var shutdown = _shutdown;
            _shutdown = null;
            try
            {
                shutdown?.Cancel();
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }
            finally
            {
                shutdown?.Dispose();
            }

            if (shutdownOnDestroy && CommonKernel.Instance.State is KernelState.Running or KernelState.Stopping)
                CommonKernel.Instance.Shutdown();
        }
    }
}
