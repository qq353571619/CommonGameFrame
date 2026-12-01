#nullable enable

using System;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Frame.Performance
{
    /// <summary>
    /// 运行时的性能浮层。用 IMGUI 在右上角显示帧率、分位数、内存与线程耗时，并提供「导出 JSON」快捷键。
    /// </summary>
    /// <remarks>
    /// 只在编辑器或 Development Build 挂载（见 <see cref="PerformanceModule"/>），正式包不承担这层开销。
    /// 节点带 <see cref="HideFlags.HideAndDontSave"/> 且跨场景常驻，避免切场景时浮层消失或被误存进存档。
    /// <para>
    /// 用 IMGUI 而非 UGUI，是因为它不需要 Canvas、字体资源与预制体，调试期零依赖即可工作；
    /// 代价是每帧重建 GUI，因此文本用复用的 <see cref="StringBuilder"/> 拼接，减少 GC。
    /// </para>
    /// </remarks>
    public sealed class PerformanceOverlay : MonoBehaviour
    {
        /// <summary>性能监控器。</summary>
        private IPerformanceMonitor _monitor = null!;

        /// <summary>报告写入器。</summary>
        private IPerformanceReporter _reporter = null!;

        /// <summary>浮层是否展开。</summary>
        private bool _expanded;

        /// <summary>是否正在导出报告，用于禁用按钮、防止重复点击。</summary>
        private bool _capturing;

        /// <summary>「标记帧」写入 Profiler 元数据时使用的固定标识。</summary>
        private static readonly Guid UserMarkId = new("52ec6888-93f7-4db4-b6e3-7cc4d20c35d2");

        /// <summary>复用的文本缓冲，避免每帧 OnGUI 都分配新字符串。</summary>
        private readonly StringBuilder _text = new(1024);

        /// <summary>创建隐藏的常驻节点并挂载浮层。</summary>
        /// <param name="monitor">性能监控器。</param>
        /// <param name="reporter">报告写入器。</param>
        /// <returns>已挂载的浮层实例。</returns>
        internal static PerformanceOverlay Attach(IPerformanceMonitor monitor, IPerformanceReporter reporter)
        {
            var gameObject = new GameObject("[Frame.Performance]");

            // 不显示在层级、不参与保存：纯运行时调试对象，不应污染场景资产。
            gameObject.hideFlags = HideFlags.HideAndDontSave;
            Object.DontDestroyOnLoad(gameObject);
            var overlay = gameObject.AddComponent<PerformanceOverlay>();

            // 依赖通过字段注入而非构造：MonoBehaviour 只能由引擎实例化。
            overlay._monitor = monitor;
            overlay._reporter = reporter;
            return overlay;
        }

        /// <summary>展开或收起浮层。</summary>
        /// <param name="expanded">true 展开，false 收起。</param>
        public void SetExpanded(bool expanded) => _expanded = expanded;

        /// <summary>立即采集并保存一份报告。</summary>
        /// <param name="name">报告名前缀。</param>
        /// <returns>写入的文件路径。</returns>
        public Task<string> CaptureReportAsync(string name = "performance")
            => _reporter.SaveAsync(_monitor.Capture(), name);

        /// <summary>IMGUI 绘制入口。Unity 每帧会多次调用（布局与重绘），逻辑需保持轻量。</summary>
        private void OnGUI()
        {
            // 右上角常驻的开关按钮，锚定在屏幕右侧，分辨率变化时也贴边。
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

            // 先画背景框再画文字，避免文字被后绘制的控件遮挡。
            GUI.Box(new Rect(12f, 12f, 390f, 164f), GUIContent.none);
            GUI.Label(new Rect(24f, 20f, 370f, 132f), _text.ToString());

            // 导出期间按钮显示进度文案，并借助 _capturing 阻止重复触发。
            if (GUI.Button(new Rect(24f, 145f, 110f, 24f), _capturing ? "Capturing..." : "Capture JSON"))
                _ = CaptureAsync();
            if (GUI.Button(new Rect(144f, 145f, 110f, 24f), "Mark Frame"))
                UnityEngine.Profiling.Profiler.EmitFrameMetaData(UserMarkId, 0, new[] { Time.frameCount });
        }

        /// <summary>异步导出报告，并把状态复位放在 finally 里保证异常路径也能解锁按钮。</summary>
        /// <returns>表示导出过程的任务。</returns>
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

        /// <summary>销毁浮层节点。</summary>
        /// <remarks>用 Unity 的伪空判断：对象已被外部销毁时不再重复 Destroy。</remarks>
        public void Dispose()
        {
            if (this != null)
                Object.Destroy(gameObject);
        }
    }
}
