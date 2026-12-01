#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Frame.Resources;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem.UI;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace Frame.UI.UGUI
{
    /// <summary>
    /// 基于 Unity 原生 UGUI 的后端实现：负责创建根节点、分层 Canvas、EventSystem，以及实例化视图预制体。
    /// </summary>
    /// <remarks>
    /// 层级结构固定为三层：<c>[Frame.UI]</c>（根）→ <c>[UI:层名]</c>（每层一个 Canvas）→ 具体界面。
    /// 之所以「一层一个 Canvas」而不是「一个 Canvas 管所有界面」：
    /// <list type="bullet">
    /// <item>Canvas 的任何变化都会触发它下面所有元素的网格重建。分层的界面变化频率差异极大
    /// （HUD 每帧都在动，弹窗几乎不变），放在同一个 Canvas 里会让 HUD 的每帧改动把弹窗也一起重建。</item>
    /// <item>不同层可能需要不同的渲染模式（世界空间层必须独立 Canvas 才能指定相机）。</item>
    /// <item>整层显隐（比如关掉所有 HUD）只需要一个 <c>SetActive</c>，不用遍历。</item>
    /// </list>
    ///
    /// 生命周期：构造即创建根节点，因此后端一旦创建就会在场景里留下痕迹；
    /// 释放时必须销毁根节点，否则它带着 <c>DontDestroyOnLoad</c> 跨场景存活，重启后会出现第二份 UI 根。
    ///
    /// 线程约束：全部在主线程。异步方法里唯一的 await 是资源加载，之后立刻复查是否已被释放。
    /// </remarks>
    public sealed class UGUIBackend : IUIBackend
    {
        /// <summary>资源服务，界面预制体全部从这里加载。</summary>
        private readonly IResourceService _resources;

        /// <summary>后端配置（层级表、参考分辨率、基准排序号等）。</summary>
        private readonly UIBackendSettings _settings;

        /// <summary>层名 → 层定义。构造时一次性建好，运行期只读。</summary>
        private readonly Dictionary<string, UILayerDefinition> _layerDefinitions;

        /// <summary>层名 → 已创建的层根对象。按需创建并缓存，因为没被用到的层不该占用 Canvas。</summary>
        private readonly Dictionary<string, GameObject> _layers = new();

        /// <summary>UI 根节点。</summary>
        private GameObject? _root;

        /// <summary>对象池根节点的 GameObject。仅在使用缓存时创建。</summary>
        private GameObject? _poolRoot;

        /// <summary>对象池根节点的宿主包装。</summary>
        private IUIViewHost? _poolHost;

        /// <summary>本后端自己创建的 EventSystem。只销毁自己创建的那个，避免误删游戏原有的。</summary>
        private EventSystem? _ownedEventSystem;

        /// <summary>是否已释放。</summary>
        private bool _disposed;

        /// <summary>
        /// 创建后端并立即搭建根节点。
        /// </summary>
        /// <param name="resources">资源服务。</param>
        /// <param name="settings">后端配置；为 null 时使用默认配置。</param>
        /// <exception cref="ArgumentNullException"><paramref name="resources"/> 为 null。</exception>
        /// <exception cref="ArgumentException">配置不合法（层级重复、默认层缺失等）。</exception>
        /// <remarks>
        /// 在构造函数里就 <see cref="EnsureRoot"/>，是为了让「后端已创建」与「场景里有 UI 根」成为同一个事实：
        /// 若延迟到第一次打开界面才建根，早期日志与调试视图里就看不到 UI 根的踪影，排查层级问题时容易误判。
        /// 层定义在这里转成字典，同时完成了「层 Id 唯一」的隐式校验（重复会在 ToDictionary 抛异常）。
        /// </remarks>
        public UGUIBackend(IResourceService resources, UIBackendSettings? settings = null)
        {
            _resources = resources ?? throw new ArgumentNullException(nameof(resources));
            _settings = settings ?? new UIBackendSettings();
            _settings.Validate();

            _layerDefinitions = _settings.Layers.ToDictionary(layer => layer.Id);
            EnsureRoot();
        }

        /// <summary>后端标识，参与缓存键计算。</summary>
        public string Id => "UGUI";

        /// <summary>默认面板层。</summary>
        public string DefaultPanelLayer => _settings.DefaultPanelLayer;

        /// <summary>默认控件层。</summary>
        public string DefaultWidgetLayer => _settings.DefaultWidgetLayer;

        /// <summary>对象池根节点。惰性创建，只有在真的用到实例缓存时才会出现在层级里。</summary>
        public IUIViewHost PoolRoot => GetPoolRoot();

        /// <summary>
        /// 实例化一个界面预制体并包装成租约。
        /// </summary>
        /// <param name="address">资源地址。</param>
        /// <param name="layerId">目标层级。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>已关闭的租约；调用方负责激活与释放。</returns>
        /// <exception cref="ObjectDisposedException">后端已释放（包括加载期间被释放）。</exception>
        /// <exception cref="ArgumentException">层级未配置。</exception>
        /// <exception cref="InvalidOperationException">资源没有产出 GameObject。</exception>
        /// <remarks>
        /// 实例化时直接以目标层为父节点（<c>GetLayer(layerId).transform</c>），而不是先挂到根再搬运：
        /// 预制体在 Awake 阶段执行的自适应逻辑会读取父节点的尺寸与 Canvas 参数，
        /// 若父节点不对，界面会先按错误的尺寸布局一次，之后再搬过去就会看到明显的跳变。
        ///
        /// 返回前把实例 <c>SetActive(false)</c>：从加载完成到真正入栈激活之间存在时间差
        /// （比如还要构造面板对象、执行 OnCreate），此时若实例是活动的，就会在最终位置上先闪一帧。
        /// </remarks>
        public async Task<IUIViewLease> InstantiateAsync(string address, string layerId, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            var handle = await _resources.InstantiateAsync(address, GetLayer(layerId).transform, cancellationToken);

            // 加载是异步的，期间后端可能已被释放（比如切场景时 UI 模块先关）。此时必须立刻把手里的句柄还掉，
            // 否则这个实例既不在任何层级里（根已销毁）也没人持有它的引用，直接泄漏。
            if (_disposed)
            {
                handle.Dispose();
                throw new ObjectDisposedException(nameof(UGUIBackend));
            }

            // 资源地址配错、加载器返回空壳等情况统一在入口拦住，
            // 否则空引用会一路传到面板的 OnCreate，堆栈已经看不出是资源问题。
            if (handle.Instance == null)
            {
                handle.Dispose();
                throw new InvalidOperationException($"UI resource '{address}' did not produce a GameObject.");
            }

            var lease = new UGUIViewLease(handle.Instance, handle);
            try
            {
                // 宿主必须知道自己的后端，否则 SetLayer 这类操作无法定位到层的 Canvas。
                ((UGUIViewHost)lease.Host).Backend = this;

                // 预制体自带 Canvas（常见的「整体缩放」做法）时需要打开 overrideSorting，
                // 否则它的排序会被外层 Canvas 覆盖，设置 sortingOrder 也不生效。
                ((UGUIViewHost)lease.Host).ConfigureCanvas();
                SetHostLayer((UGUIViewHost)lease.Host, layerId, 0);
                lease.Host.SetActive(false);
                return lease;
            }
            catch
            {
                // 构造过程中任何一步失败都要归还资源，避免「只管抛异常、忘了回收」。
                lease.Dispose();
                throw;
            }
        }

        /// <summary>
        /// 创建一个空的 RectTransform 宿主，不加载任何资源。
        /// </summary>
        /// <param name="name">宿主名称。</param>
        /// <param name="layerId">目标层级。</param>
        /// <returns>已关闭的租约，其资源句柄为空（由租约直接持有 GameObject 的所有权）。</returns>
        /// <exception cref="ObjectDisposedException">后端已释放。</exception>
        /// <remarks>
        /// 带 <see cref="RectTransform"/> 而不是普通 Transform：空的 Transform 无法参与 UGUI 布局与锚点计算，
        /// 之后往里挂界面时会因为父节点缺少 RectTransform 而报布局错误。
        /// </remarks>
        public IUIViewLease CreateHost(string name, string layerId)
        {
            ThrowIfDisposed();
            var instance = new GameObject(name, typeof(RectTransform));

            // 传 null 表示「没有资源句柄」，租约释放时直接销毁这个 GameObject。
            var lease = new UGUIViewLease(instance, null);
            try
            {
                // 空宿主同样需要后端引用，否则它无法参与层级管理。
                ((UGUIViewHost)lease.Host).Backend = this;
                SetHostLayer((UGUIViewHost)lease.Host, layerId, 0);
                lease.Host.SetActive(false);
                return lease;
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }

        /// <summary>
        /// 把宿主挂到指定层，并计算它的最终排序号。
        /// </summary>
        /// <param name="host">目标宿主。</param>
        /// <param name="layerId">层级 Id。</param>
        /// <param name="siblingOrder">层内排序位。</param>
        /// <exception cref="ObjectDisposedException">后端已释放。</exception>
        /// <exception cref="ArgumentException">层级未配置。</exception>
        /// <remarks>
        /// 排序号 = 基准 + 层偏移 + 层内序位。层内序位之所以要加进 sortingOrder 而不是只靠 <c>SetSiblingIndex</c>：
        /// 同一层里的多个界面若各自带 Canvas（overrideSorting 为 true），它们的绘制顺序由 sortingOrder 决定，
        /// 兄弟顺序对它们不起作用。两种机制都要设，才能同时覆盖「带 Canvas 的预制体」与「不带 Canvas 的预制体」。
        ///
        /// <c>worldPositionStays: false</c> 是必须的：默认的 true 会尝试保持世界坐标，
        /// 于是换了父节点之后本地坐标被改写，界面会跑到屏幕外。UI 关心的是本地坐标，这里必须关掉。
        /// </remarks>
        internal void SetHostLayer(UGUIViewHost host, string layerId, int siblingOrder)
        {
            ThrowIfDisposed();
            var layer = GetLayer(layerId);
            host.GameObject.transform.SetParent(layer.transform, worldPositionStays: false);
            host.GameObject.transform.SetSiblingIndex(Math.Max(0, siblingOrder));

            var canvas = host.GameObject.GetComponent<Canvas>();
            if (canvas != null)
            {
                // 从层 Canvas 上复制渲染参数，保证嵌套 Canvas 的渲染方式与所属层一致。
                var layerCanvas = layer.GetComponent<Canvas>();
                canvas.renderMode = layerCanvas.renderMode;
                canvas.worldCamera = layerCanvas.worldCamera;

                // overrideSorting 必须为 true，否则子 Canvas 的 sortingOrder 会被父级忽略。
                canvas.overrideSorting = true;
                canvas.sortingOrder = _settings.BaseSortingOrder + _layerDefinitions[layerId].SortingOrder + Math.Max(0, siblingOrder);
            }
        }

        /// <summary>
        /// 释放后端：销毁根节点、自己创建的 EventSystem，以及全部层引用。
        /// </summary>
        /// <remarks>
        /// 不逐层销毁 <c>_layers</c> 里的对象：它们都是根节点的子级，销毁根即可级联销毁，
        /// 逐个销毁反而容易漏掉某个层或者在顺序上踩到「先删父再删子」的问题。
        ///
        /// <c>_ownedEventSystem</c> 单独判断后销毁：它和根节点是平级的独立对象，
        /// 且必须确认是「自己创建的」—— 游戏原有的 EventSystem 归游戏所有，多删一个会让之后所有输入失效。
        /// </remarks>
        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;

            if (_root != null)
                Destroy(_root);
            if (_ownedEventSystem != null)
                Destroy(_ownedEventSystem.gameObject);
            _root = null;
            _poolRoot = null;
            _poolHost = null;
            _layers.Clear();
        }

        /// <summary>
        /// 取得（必要时创建）指定层的 Canvas 对象。
        /// </summary>
        /// <param name="layerId">层级 Id。</param>
        /// <returns>层的根 GameObject。</returns>
        /// <exception cref="ArgumentException">层级未配置。</exception>
        /// <exception cref="InvalidOperationException">世界空间层缺少可用相机。</exception>
        /// <remarks>
        /// 惰性创建的理由：一个项目往往定义了六七个层，但实际常用的可能只有两三个。
        /// 每层一个 Canvas 意味着一次额外的批次与一次网格收集，不用就不建，是最直接的优化。
        ///
        /// 层对象在完全配置好之后才写进 <c>_layers</c>：万一配置过程中抛异常（比如世界空间层缺相机），
        /// 缓存里不会留下一个半成品，下次调用会重新尝试并再次给出正确的错误。
        /// </remarks>
        private GameObject GetLayer(string layerId)
        {
            if (!_layerDefinitions.ContainsKey(layerId))
                throw new ArgumentException($"UI layer '{layerId}' is not configured.", nameof(layerId));
            if (_layers.TryGetValue(layerId, out var layer))
                return layer;

            var definition = _layerDefinitions[layerId];
            Camera? worldCamera = null;
            if (definition.RenderMode == UILayerRenderMode.WorldSpace)
            {
                // 世界空间 Canvas 必须有相机，否则完全不渲染。优先用配置，其次退回主相机。
                worldCamera = _settings.WorldCamera != null ? _settings.WorldCamera : Camera.main;
                if (worldCamera == null)
                    throw new InvalidOperationException($"World-space UI layer '{layerId}' requires a camera in UIBackendSettings.WorldCamera or Camera.main.");
            }

            // 先确保输入系统就绪：GraphicRaycaster 只有在存在 EventSystem 时才能收到点击，
            // 若先建层再补 EventSystem，中间这段时间内建好的界面是点不动的。
            EnsureEventSystem();
            layer = new GameObject($"[UI:{layerId}]", typeof(Canvas), typeof(CanvasScaler), typeof(GraphicRaycaster));
            layer.transform.SetParent(_root!.transform, worldPositionStays: false);
            var canvas = layer.GetComponent<Canvas>();
            canvas.renderMode = definition.RenderMode == UILayerRenderMode.WorldSpace ? RenderMode.WorldSpace : RenderMode.ScreenSpaceOverlay;
            canvas.worldCamera = worldCamera;
            canvas.sortingOrder = _settings.BaseSortingOrder + definition.SortingOrder;

            // 所有层共用同一套缩放参数：不同层用不同的参考分辨率会让跨层对齐（比如 HUD 对准弹窗边缘）无法成立。
            var scaler = layer.GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = _settings.ReferenceResolution;

            // Clamp01 兜底：配置里写了越界值（比如 1.5）时，CanvasScaler 的行为是未定义的，这里直接夹紧更安全。
            scaler.matchWidthOrHeight = Mathf.Clamp01(_settings.MatchWidthOrHeight);
            _layers.Add(layerId, layer);
            return layer;
        }

        /// <summary>
        /// 取得（必要时创建）对象池根节点。
        /// </summary>
        /// <returns>对象池根节点的宿主。</returns>
        /// <exception cref="ObjectDisposedException">后端已释放。</exception>
        /// <remarks>
        /// 池根节点只建一次并缓存：缓存实例归还时会反复 <c>SetParent</c> 到它身上，
        /// 每次都新建对象会造成大量无意义的 GameObject 创建与销毁。
        /// </remarks>
        private IUIViewHost GetPoolRoot()
        {
            ThrowIfDisposed();
            if (_poolHost != null)
                return _poolHost;

            _poolRoot = new GameObject("[UI.Pool]", typeof(RectTransform));
            _poolRoot.transform.SetParent(_root!.transform, worldPositionStays: false);
            _poolHost = new UGUIViewHost(_poolRoot) { Backend = this };
            return _poolHost;
        }

        /// <summary>确保 UI 根节点存在。</summary>
        /// <remarks>
        /// <c>HideFlags.HideAndDontSave</c> 让根节点不出现在层级面板里、也不会被写进场景文件 ——
        /// 它是纯运行时对象，若被序列化进场景，下次打开工程就会看到一堆重复的 UI 根。
        ///
        /// <c>DontDestroyOnLoad</c> 只在播放模式调用：编辑模式下该 API 会抛异常，
        /// 而工具脚本/测试里也可能直接 new 一个后端。
        /// </remarks>
        private void EnsureRoot()
        {
            if (_root != null)
                return;
            _root = new GameObject("[Frame.UI]");
            _root.hideFlags = HideFlags.HideAndDontSave;
            if (Application.isPlaying)
                Object.DontDestroyOnLoad(_root);
        }

        /// <summary>确保场景里存在 EventSystem，且只在必要时创建一个由本后端拥有的实例。</summary>
        /// <remarks>
        /// 先做全局查找再决定是否创建，是因为项目里常常已有自己的 EventSystem（可能挂着自定义输入模块）。
        /// 出现两个 EventSystem 会导致输入事件被重复分发或互相抢占，症状是「点击时好时坏」。
        ///
        /// 这里挂的是 <see cref="InputSystemUIInputModule"/>（新输入系统）。也就是说本后端假定工程已启用
        /// Input System 包；若工程仍在用旧版 Input Manager，需要自行提供 EventSystem 而不要依赖这里的兜底。
        /// </remarks>
        private void EnsureEventSystem()
        {
            if (Object.FindAnyObjectByType<EventSystem>() != null)
                return;

            var eventSystemObject = new GameObject("[Frame.UI.EventSystem]", typeof(EventSystem), typeof(InputSystemUIInputModule));
            eventSystemObject.hideFlags = HideFlags.HideAndDontSave;
            if (Application.isPlaying)
                Object.DontDestroyOnLoad(eventSystemObject);

            // 记录所有权：只有自己建的这个才会在 Dispose 时销毁。
            _ownedEventSystem = eventSystemObject.GetComponent<EventSystem>();
        }

        /// <summary>释放后拒绝操作。</summary>
        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(UGUIBackend));
        }

        /// <summary>
        /// 按运行环境选择销毁方式。
        /// </summary>
        /// <param name="instance">要销毁的对象。</param>
        /// <remarks>
        /// 播放模式必须用 <c>Destroy</c>（延迟到帧末），编辑模式下 <c>Destroy</c> 不生效，只能用 <c>DestroyImmediate</c>。
        /// 混用会表现为「编辑器里跑测试时对象删不掉」或「运行时调用立即销毁导致正在使用的对象提前失效」。
        /// </remarks>
        private static void Destroy(Object instance)
        {
            if (Application.isPlaying)
                Object.Destroy(instance);
            else
                Object.DestroyImmediate(instance);
        }
    }
}
