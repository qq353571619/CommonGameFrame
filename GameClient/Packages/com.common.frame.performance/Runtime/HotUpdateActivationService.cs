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
    /// <summary>
    /// 热更新激活的性能观测装饰器：包一层 <see cref="HotUpdateRuntime.ActivateAsync"/>，
    /// 在激活前后各采一次快照，并把结果（无论成功、失败还是取消）写成报告。
    /// </summary>
    /// <remarks>
    /// 之所以做成独立服务而不是塞进运行时：热更属于低频但高风险操作，
    /// 观测逻辑必须能在不改动运行时核心流程的前提下被替换或关闭。
    /// <para>
    /// 报告本身失败不会影响激活结果 —— 观测是旁路职责，不能反过来把主流程拖垮。
    /// </para>
    /// </remarks>
    public sealed class HotUpdateActivationService
    {
        /// <summary>被观测的热更新运行时。</summary>
        private readonly HotUpdateRuntime _runtime;

        /// <summary>性能监控器；可为 null，表示只记录耗时与结果，不采快照。</summary>
        private readonly IPerformanceMonitor? _monitor;

        /// <summary>支持热更快照的报告器；不支持时为 null。</summary>
        private readonly IHotUpdatePerformanceReporter? _reporter;

        /// <summary>创建观测服务。</summary>
        /// <param name="runtime">热更新运行时，不能为 null。</param>
        /// <param name="monitor">可选的性能监控器。</param>
        /// <param name="reporter">可选的报告器；仅当其实现 <see cref="IHotUpdatePerformanceReporter"/> 时才会记录热更报告。</param>
        /// <exception cref="ArgumentNullException"><paramref name="runtime"/> 为 null。</exception>
        public HotUpdateActivationService(
            HotUpdateRuntime runtime,
            IPerformanceMonitor? monitor = null,
            IPerformanceReporter? reporter = null)
        {
            _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
            _monitor = monitor;

            // 报告器可能只支持普通快照；这里用类型检测决定是否具备热更报告能力。
            _reporter = reporter as IHotUpdatePerformanceReporter;
            if (reporter != null && _reporter == null)
                UnityEngine.Debug.LogWarning("The configured performance reporter does not support hot update snapshots.");
        }

        /// <summary>执行激活并记录性能结果。</summary>
        /// <param name="source">热更包来源。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>激活结果。</returns>
        public async Task<HotUpdateActivationResult> ActivateAsync(
            IHotUpdatePackageSource source,
            CancellationToken cancellationToken = default)
        {
            // 基线必须在激活开始前抓取，否则「激活后的内存」会被当成对比起点。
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
                // 先记下异常再原样抛出：finally 里需要它来填充失败原因。
                failure = exception;
                throw;
            }
            finally
            {
                stopwatch.Stop();

                // 只有在报告器支持热更快照时才走落盘；否则连快照都不必构造。
                if (_reporter != null)
                {
                    var snapshot = new HotUpdatePerformanceSnapshot
                    {
                        // 失败时 result 为 null，用空值兜底，保证报告字段完整。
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

                        // 结束时再采一次，与基线形成前后对比；激活失败的路径同样有值。
                        Result = _monitor?.Capture()
                    };
                    try
                    {
                        await _reporter.SaveAsync(snapshot, "hotupdate-activation", cancellationToken);
                    }
                    catch (Exception reportException)
                    {
                        // 报告失败只记日志，绝不覆盖激活本身的异常或返回值。
                        UnityEngine.Debug.LogException(reportException);
                    }
                }
            }
        }
    }
}
