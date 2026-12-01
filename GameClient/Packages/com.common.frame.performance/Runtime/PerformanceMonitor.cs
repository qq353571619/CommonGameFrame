#nullable enable

using System;
using Frame.Core;
using UnityEngine;
using Unity.Profiling;
using Profiler = UnityEngine.Profiling.Profiler;

namespace Frame.Performance
{
    /// <summary>
    /// 默认性能监控器。每帧采样帧时长，维护一个固定长度的环形窗口，周期性计算分位数、内存与线程耗时，
    /// 并按预算发布越界事件。
    /// </summary>
    /// <remarks>
    /// 采样挂在 <c>TimeUnscaled</c> 阶段，且 <see cref="TickOrder"/> 取 <see cref="int.MaxValue"/>，
    /// 保证在所有业务逻辑之后执行，量到的是「本帧真实总耗时」而不是半帧。
    /// <para>
    /// 环形缓冲的意义：只保留最近 <see cref="WindowSize"/> 帧，内存恒定、无需扩容，
    /// 也不会像「全量列表」那样随运行时长无限增长。写入是 O(1)，排序只发生在计算分位数的时刻。
    /// </para>
    /// <para>
    /// 为什么用分位数而不是均值：均值会被大量 16ms 的流畅帧稀释，一次 200ms 的 GC 卡顿
    /// 可能只让均值上升一两毫秒，但 P95 会直接把这类卡顿暴露出来，更贴近体感。
    /// </para>
    /// </remarks>
    public sealed class PerformanceMonitor : Tickable, IPerformanceMonitor, IDisposable
    {
        /// <summary>采样窗口长度（帧）。300 帧在 60fps 下约等于 5 秒。</summary>
        private const int WindowSize = 300;

        /// <summary>Tick 调度器，用于注册自身与释放时解绑。</summary>
        private readonly TickDispatcher _ticks;

        /// <summary>环形缓冲：按写入顺序保存最近若干帧的时长（秒）。</summary>
        private readonly float[] _frameTimes = new float[WindowSize];

        /// <summary>排序用的临时数组，复用避免每次计算分位数都分配。</summary>
        private readonly float[] _samples = new float[WindowSize];

        /// <summary>主线程耗时记录器。</summary>
        private readonly ProfilerRecorder _mainThread;

        /// <summary>渲染线程耗时记录器。</summary>
        private readonly ProfilerRecorder _renderThread;

        /// <summary>当前预算配置。</summary>
        private PerformanceBudget _budget = new();

        /// <summary>环形缓冲的下一个写入位置。</summary>
        private int _frameIndex;

        /// <summary>累计帧数。</summary>
        private long _frame;

        /// <summary>上一次采样时的累计分配字节数，用于算增量。</summary>
        private long _allocatedBytes;

        /// <summary>上一次采样分配量时的真实时间（秒）。</summary>
        private double _lastAllocationTime;

        /// <summary>平滑后的帧率。初值 60 只是为了避免启动首帧显示 0。</summary>
        private float _fps = 60f;

        /// <summary>窗口内帧耗时的 50 分位（毫秒）。</summary>
        private float _p50;

        /// <summary>窗口内帧耗时的 95 分位（毫秒）。</summary>
        private float _p95;

        /// <summary>托管堆已用字节数。</summary>
        private long _managedBytes;

        /// <summary>Mono 堆已用字节数。</summary>
        private long _monoBytes;

        /// <summary>折算后的每分钟分配量（字节）。</summary>
        private long _allocationBytesPerMinute;

        /// <summary>主线程耗时（毫秒）。</summary>
        private float _mainThreadMilliseconds;

        /// <summary>渲染线程耗时（毫秒）。</summary>
        private float _renderThreadMilliseconds;

        /// <summary>上一次越界项拼接出的签名，用于去重，避免重复发事件。</summary>
        private string _violationSignature = string.Empty;

        /// <summary>下一次预算检查的真实时间点（秒）。</summary>
        private float _nextBudgetCheck;

        /// <summary>创建监控器：读取初始内存基线、启动线程记录器并注册 Tick。</summary>
        /// <param name="ticks">Tick 调度器。</param>
        public PerformanceMonitor(TickDispatcher ticks)
        {
            _ticks = ticks;

            // 记录启动基线：首次计算增量时不会把进程启动至今的分配全部算进来。
            _managedBytes = GC.GetTotalMemory(forceFullCollection: false);
            _monoBytes = Profiler.GetMonoUsedSizeLong();
            _allocatedBytes = GC.GetAllocatedBytesForCurrentThread();
            _lastAllocationTime = Time.unscaledTimeAsDouble;

            // capacity 15 表示保留最近 15 个采样，足够覆盖读取延迟，又不会占用太多内存。
            _mainThread = ProfilerRecorder.StartNew(ProfilerCategory.Internal, "Main Thread", 15);
            _renderThread = ProfilerRecorder.StartNew(ProfilerCategory.Internal, "Gfx.Thread", 15);
            ticks.Register(this);
        }

        /// <summary>当前帧指标。读取时按需从环形缓冲取出最近一帧的耗时。</summary>
        /// <remarks>每次访问都新建一个结构体，调用方修改它也影响不到监控器内部状态。</remarks>
        public FrameMetrics Current => new(_frame, _fps, _frameTimes[(_frameIndex - 1 + WindowSize) % WindowSize] * 1000f, _p50, _p95, _managedBytes, _monoBytes, _allocationBytesPerMinute, _mainThreadMilliseconds, _renderThreadMilliseconds);

        /// <summary>Tick 顺序取最大值，确保在所有其他对象之后采样，量到完整帧。</summary>
        public override int TickOrder => int.MaxValue;

        /// <summary>替换预算配置。</summary>
        /// <param name="budget">新的预算，不能为 null。</param>
        /// <exception cref="ArgumentNullException"><paramref name="budget"/> 为 null。</exception>
        public void SetBudget(PerformanceBudget budget) => _budget = budget ?? throw new ArgumentNullException(nameof(budget));

        /// <summary>每帧采样入口。按不同频率分别更新耗时、内存、分位数与预算状态。</summary>
        /// <param name="deltaTime">上一帧的真实时长（不受 timeScale 影响）。</param>
        public override void OnTimeUnscaled(float deltaTime)
        {
            using var marker = PerformanceMarkers.FrameSample.Auto();
            _frame++;

            // 暂停或首帧可能拿到 0，写入会污染分位数（算出无穷大帧率），直接跳过。
            if (deltaTime <= 0f)
                return;

            // 环形写入：覆盖最旧样本，O(1) 且不产生垃圾。
            _frameTimes[_frameIndex] = deltaTime;
            _frameIndex = (_frameIndex + 1) % WindowSize;

            // 指数平滑：0.05 的系数让显示值稳定，又能在半秒内跟上真实变化。
            _fps = Mathf.Lerp(_fps, 1f / deltaTime, 0.05f);

            // 线程耗时读取较贵，每 15 帧取一次即可，肉眼看不出延迟。
            if (_frame % 15 == 0)
            {
                _mainThreadMilliseconds = _mainThread.Valid ? _mainThread.LastValue / 1000000f : 0f;
                _renderThreadMilliseconds = _renderThread.Valid ? _renderThread.LastValue / 1000000f : 0f;
            }

            // 内存查询会触发相对昂贵的统计，降到每 30 帧一次（约 0.5 秒）。
            if (_frame % 30 == 0)
            {
                var allocatedBytes = GC.GetAllocatedBytesForCurrentThread();
                var allocationTime = Time.unscaledTimeAsDouble;
                var elapsed = allocationTime - _lastAllocationTime;
                if (elapsed > 0d)
                    _allocationBytesPerMinute = (long)(Math.Max(0d, allocatedBytes - _allocatedBytes) / elapsed * 60d);

                // 更新基线，下一次只统计这段时间内的新增分配。
                _allocatedBytes = allocatedBytes;
                _lastAllocationTime = allocationTime;
                _managedBytes = GC.GetTotalMemory(forceFullCollection: false);
                _monoBytes = Profiler.GetMonoUsedSizeLong();
            }

            // 分位数需要对 300 个样本排序，代价明显更高，降到每 60 帧（约 1 秒）一次。
            if (_frame % 60 == 0)
                CalculatePercentiles();

            // 预算判定按真实时间节流，避免低帧率时因「帧间隔变大」而实际上更频繁地检查。
            if (Time.unscaledTime >= _nextBudgetCheck)
            {
                _nextBudgetCheck = Time.unscaledTime + 5f;
                CheckBudget();
            }
        }

        /// <summary>抓取完整快照：先刷新分位数，再连同环境信息与越界项一起返回。</summary>
        /// <returns>性能快照。</returns>
        public PerformanceSnapshot Capture()
        {
            using var marker = PerformanceMarkers.ReportCapture.Auto();

            // 快照可能发生在两次周期计算之间，先补算一次，保证报告里的分位数是最新的。
            CalculatePercentiles();
            return new PerformanceSnapshot { Metrics = Current, Violations = _budget.Evaluate(Current) };
        }

        /// <summary>释放监控器：解绑 Tick 并关闭线程记录器。</summary>
        public void Dispose()
        {
            _ticks.Unregister(this);

            // ProfilerRecorder 持有原生资源，必须显式释放。
            _mainThread.Dispose();
            _renderThread.Dispose();
        }

        /// <summary>把环形缓冲里的有效样本拷到临时数组，排序后取 50/95 分位。</summary>
        private void CalculatePercentiles()
        {
            var sampleCount = Math.Min((int)_frame, WindowSize);
            if (sampleCount == 0)
                return;

            // 未填满时数据从下标 0 开始；已回绕时最旧样本位于当前写入位置。
            var start = _frame < WindowSize ? 0 : _frameIndex;

            // 只拷有效样本，排序范围也随之收窄，避免把未初始化的 0 当成快帧。
            for (var index = 0; index < sampleCount; index++)
                _samples[index] = _frameTimes[(start + index) % WindowSize];
            Array.Sort(_samples, 0, sampleCount);

            // 分位下标减一是为了对齐「第 N 个」的直觉：样本数为 100 时，P95 取第 95 个。
            _p50 = _samples[Math.Max(0, (int)(sampleCount * 0.50f) - 1)] * 1000f;
            _p95 = _samples[Mathf.Clamp(Mathf.CeilToInt(sampleCount * 0.95f) - 1, 0, sampleCount - 1)] * 1000f;
        }

        /// <summary>检查预算，并在越界集合发生变化时发布事件。</summary>
        private void CheckBudget()
        {
            var violations = _budget.Evaluate(Current);

            // 用拼接字符串做签名：内容不变就不重复发事件，避免每 5 秒刷一条相同告警。
            var signature = string.Join("|", violations);
            if (signature == _violationSignature)
                return;
            _violationSignature = signature;

            if (violations.Length > 0)
                CommonKernel.Instance.Services.Resolve<IEventBus>().Publish(new PerformanceBudgetExceeded(violations));
        }
    }
}
