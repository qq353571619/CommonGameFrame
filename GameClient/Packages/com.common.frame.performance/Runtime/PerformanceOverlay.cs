#nullable enable

using System;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Frame.Performance
{
    public sealed class PerformanceOverlay : MonoBehaviour
    {
        private IPerformanceMonitor _monitor = null!;
        private IPerformanceReporter _reporter = null!;
        private bool _expanded;
        private bool _capturing;
        private static readonly Guid UserMarkId = new("52ec6888-93f7-4db4-b6e3-7cc4d20c35d2");
        private readonly StringBuilder _text = new(1024);

        internal static PerformanceOverlay Attach(IPerformanceMonitor monitor, IPerformanceReporter reporter)
        {
            var gameObject = new GameObject("[Frame.Performance]");
            gameObject.hideFlags = HideFlags.HideAndDontSave;
            Object.DontDestroyOnLoad(gameObject);
            var overlay = gameObject.AddComponent<PerformanceOverlay>();
            overlay._monitor = monitor;
            overlay._reporter = reporter;
            return overlay;
        }

        public void SetExpanded(bool expanded) => _expanded = expanded;

        public Task<string> CaptureReportAsync(string name = "performance")
            => _reporter.SaveAsync(_monitor.Capture(), name);

        private void OnGUI()
        {
            if (GUI.Button(new Rect(Screen.width - 122f, 12f, 110f, 30f), _expanded ? "Hide Performance" : "Performance"))
                _expanded = !_expanded;
            if (!_expanded)
                return;

            var metrics = _monitor.Current;
            _text.Clear();
            _text.AppendLine($"FPS {metrics.Fps:F1} | Frame {metrics.FrameMilliseconds:F2} ms");
            _text.AppendLine($"P50 {metrics.P50Milliseconds:F2} ms | P95 {metrics.P95Milliseconds:F2} ms");
            _text.AppendLine($"Managed {metrics.ManagedBytes / 1048576f:F1} MB | Mono {metrics.MonoBytes / 1048576f:F1} MB");
            _text.AppendLine($"Alloc {metrics.AllocationBytesPerMinute / 1048576f:F2} MB/min");
            _text.AppendLine($"Main {metrics.MainThreadMilliseconds:F2} ms | Render {metrics.RenderThreadMilliseconds:F2} ms");
            _text.AppendLine($"{SystemInfo.graphicsDeviceName}");
            GUI.Box(new Rect(12f, 12f, 390f, 164f), GUIContent.none);
            GUI.Label(new Rect(24f, 20f, 370f, 132f), _text.ToString());

            if (GUI.Button(new Rect(24f, 145f, 110f, 24f), _capturing ? "Capturing..." : "Capture JSON"))
                _ = CaptureAsync();
            if (GUI.Button(new Rect(144f, 145f, 110f, 24f), "Mark Frame"))
                UnityEngine.Profiling.Profiler.EmitFrameMetaData(UserMarkId, 0, new[] { Time.frameCount });
        }

        private async Task CaptureAsync()
        {
            _capturing = true;
            try
            {
                var path = await CaptureReportAsync();
                Debug.Log($"Performance report: {path}");
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }
            finally
            {
                _capturing = false;
            }
        }

        public void Dispose()
        {
            if (this != null)
                Object.Destroy(gameObject);
        }
    }
}
