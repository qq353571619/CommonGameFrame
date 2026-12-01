#nullable enable

using System;
using Frame.Core;
using UnityEngine;
using Unity.Profiling;
using Profiler = UnityEngine.Profiling.Profiler;

namespace Frame.Performance
{
    public sealed class PerformanceMonitor : Tickable, IPerformanceMonitor, IDisposable
    {
        private const int WindowSize = 300;
        private readonly TickDispatcher _ticks;
        private readonly float[] _frameTimes = new float[WindowSize];
        private readonly float[] _samples = new float[WindowSize];
        private readonly ProfilerRecorder _mainThread;
        private readonly ProfilerRecorder _renderThread;
        private PerformanceBudget _budget = new();
        private int _frameIndex;
        private long _frame;
        private long _allocatedBytes;
        private double _lastAllocationTime;
        private float _fps = 60f;
        private float _p50;
        private float _p95;
        private long _managedBytes;
        private long _monoBytes;
        private long _allocationBytesPerMinute;
        private float _mainThreadMilliseconds;
        private float _renderThreadMilliseconds;
        private string _violationSignature = string.Empty;
        private float _nextBudgetCheck;

        public PerformanceMonitor(TickDispatcher ticks)
        {
            _ticks = ticks;
            _managedBytes = GC.GetTotalMemory(forceFullCollection: false);
            _monoBytes = Profiler.GetMonoUsedSizeLong();
            _allocatedBytes = GC.GetAllocatedBytesForCurrentThread();
            _lastAllocationTime = Time.unscaledTimeAsDouble;
            _mainThread = ProfilerRecorder.StartNew(ProfilerCategory.Internal, "Main Thread", 15);
            _renderThread = ProfilerRecorder.StartNew(ProfilerCategory.Internal, "Gfx.Thread", 15);
            ticks.Register(this);
        }

        public FrameMetrics Current => new(_frame, _fps, _frameTimes[(_frameIndex - 1 + WindowSize) % WindowSize] * 1000f, _p50, _p95, _managedBytes, _monoBytes, _allocationBytesPerMinute, _mainThreadMilliseconds, _renderThreadMilliseconds);
        public override int TickOrder => int.MaxValue;

        public void SetBudget(PerformanceBudget budget) => _budget = budget ?? throw new ArgumentNullException(nameof(budget));

        public override void OnTimeUnscaled(float deltaTime)
        {
            using var marker = PerformanceMarkers.FrameSample.Auto();
            _frame++;
            if (deltaTime <= 0f)
                return;
            _frameTimes[_frameIndex] = deltaTime;
            _frameIndex = (_frameIndex + 1) % WindowSize;
            _fps = Mathf.Lerp(_fps, 1f / deltaTime, 0.05f);

            if (_frame % 15 == 0)
            {
                _mainThreadMilliseconds = _mainThread.Valid ? _mainThread.LastValue / 1000000f : 0f;
                _renderThreadMilliseconds = _renderThread.Valid ? _renderThread.LastValue / 1000000f : 0f;
            }
            if (_frame % 30 == 0)
            {
                var allocatedBytes = GC.GetAllocatedBytesForCurrentThread();
                var allocationTime = Time.unscaledTimeAsDouble;
                var elapsed = allocationTime - _lastAllocationTime;
                if (elapsed > 0d)
                    _allocationBytesPerMinute = (long)(Math.Max(0d, allocatedBytes - _allocatedBytes) / elapsed * 60d);
                _allocatedBytes = allocatedBytes;
                _lastAllocationTime = allocationTime;
                _managedBytes = GC.GetTotalMemory(forceFullCollection: false);
                _monoBytes = Profiler.GetMonoUsedSizeLong();
            }
            if (_frame % 60 == 0)
                CalculatePercentiles();
            if (Time.unscaledTime >= _nextBudgetCheck)
            {
                _nextBudgetCheck = Time.unscaledTime + 5f;
                CheckBudget();
            }
        }

        public PerformanceSnapshot Capture()
        {
            using var marker = PerformanceMarkers.ReportCapture.Auto();
            CalculatePercentiles();
            return new PerformanceSnapshot { Metrics = Current, Violations = _budget.Evaluate(Current) };
        }

        public void Dispose()
        {
            _ticks.Unregister(this);
            _mainThread.Dispose();
            _renderThread.Dispose();
        }

        private void CalculatePercentiles()
        {
            var sampleCount = Math.Min((int)_frame, WindowSize);
            if (sampleCount == 0)
                return;
            var start = _frame < WindowSize ? 0 : _frameIndex;
            for (var index = 0; index < sampleCount; index++)
                _samples[index] = _frameTimes[(start + index) % WindowSize];
            Array.Sort(_samples, 0, sampleCount);
            _p50 = _samples[Math.Max(0, (int)(sampleCount * 0.50f) - 1)] * 1000f;
            _p95 = _samples[Mathf.Clamp(Mathf.CeilToInt(sampleCount * 0.95f) - 1, 0, sampleCount - 1)] * 1000f;
        }

        private void CheckBudget()
        {
            var violations = _budget.Evaluate(Current);
            var signature = string.Join("|", violations);
            if (signature == _violationSignature)
                return;
            _violationSignature = signature;
            if (violations.Length > 0)
                CommonKernel.Instance.Services.Resolve<IEventBus>().Publish(new PerformanceBudgetExceeded(violations));
        }
    }
}
