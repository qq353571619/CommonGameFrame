#nullable enable

using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using UnityEngine;

namespace Frame.Performance
{
    public sealed class HotUpdateActivationService
    {
        private readonly HotUpdateRuntime _runtime;
        private readonly IPerformanceMonitor? _monitor;
        private readonly IHotUpdatePerformanceReporter? _reporter;

        public HotUpdateActivationService(
            HotUpdateRuntime runtime,
            IPerformanceMonitor? monitor = null,
            IPerformanceReporter? reporter = null)
        {
            _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
            _monitor = monitor;
            _reporter = reporter as IHotUpdatePerformanceReporter;
            if (reporter != null && _reporter == null)
                UnityEngine.Debug.LogWarning("The configured performance reporter does not support hot update snapshots.");
        }

        public async Task<HotUpdateActivationResult> ActivateAsync(
            IHotUpdatePackageSource source,
            CancellationToken cancellationToken = default)
        {
            var baseline = _monitor?.Capture();
            var stopwatch = Stopwatch.StartNew();
            HotUpdateActivationResult? result = null;
            Exception? failure = null;
            try
            {
                result = await _runtime.ActivateAsync(source, cancellationToken);
                return result;
            }
            catch (Exception exception)
            {
                failure = exception;
                throw;
            }
            finally
            {
                stopwatch.Stop();
                if (_reporter != null)
                {
                    var snapshot = new HotUpdatePerformanceSnapshot
                    {
                        Version = result?.Package?.Manifest.Version ?? string.Empty,
                        BuildNumber = result?.Package?.Manifest.BuildNumber ?? 0,
                        Succeeded = result?.Succeeded == true,
                        Degraded = result?.Degraded == true,
                        UsedBundledFallback = result?.UsedBundledFallback == true,
                        FailureReason = failure?.Message ?? string.Empty,
                        DurationMilliseconds = stopwatch.Elapsed.TotalMilliseconds,
                        LoadedAssemblyCount = result?.LoadedAssemblyCount ?? 0,
                        RejectedModuleIds = result?.RejectedModuleIds.ToArray() ?? Array.Empty<string>(),
                        Baseline = baseline,
                        Result = _monitor?.Capture()
                    };
                    try
                    {
                        await _reporter.SaveAsync(snapshot, "hotupdate-activation", cancellationToken);
                    }
                    catch (Exception reportException)
                    {
                        UnityEngine.Debug.LogException(reportException);
                    }
                }
            }
        }
    }
}
