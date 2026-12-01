#nullable enable

using System;
using UnityEngine;
using UnityEngine.UI;

namespace Frame.UI.UGUI
{
    /// <summary>
    /// UGUI 的宿主视图实现：把一个 GameObject 包装成 <see cref="IUIViewHost"/>。
    /// </summary>
    /// <remarks>
    /// 显隐与可交互性通过 <see cref="CanvasGroup"/> 实现，而不是靠 <c>SetActive</c>：
    /// <c>SetActive(false)</c> 会让节点脱离运行时，动画、协程、数据刷新全部停止，
    /// 而「暂时看不见但仍需更新」的界面（比如淡出中的弹窗、被盖住但要继续跑逻辑的界面）必须保持运行。
    /// 因此这里拆成两条路径：<see cref="SetActive"/> 管「是否参与运行」，<see cref="SetVisible"/> 只管「是否渲染」。
    ///
    /// <see cref="_visible"/> 与 <see cref="_interactable"/> 必须各自缓存：
    /// 二者最终合成到同一个 CanvasGroup 上，每次设置都需要知道另一维的当前值，
    /// 否则「设为不可交互」会把「刚才设置的隐藏」覆盖掉。
    ///
    /// 这个类没有独立的释放逻辑 —— 它只是 GameObject 的一层薄包装，对象存亡由 <see cref="UGUIViewLease"/> 决定。
    /// </remarks>
    internal sealed class UGUIViewHost : IUIViewHost
    {
        /// <summary>被包装的 GameObject。</summary>
        private readonly GameObject _gameObject;

        /// <summary>当前可交互状态。与可见性一起合成 CanvasGroup 参数。</summary>
        private bool _interactable = true;

        /// <summary>当前可见状态。</summary>
        private bool _visible = true;

        /// <summary>包装一个已存在的 GameObject。</summary>
        /// <param name="gameObject">目标对象。</param>
        public UGUIViewHost(GameObject gameObject) => _gameObject = gameObject;

        /// <summary>原生对象。</summary>
        public object Native => _gameObject;

        /// <summary>节点名称，直接读写 GameObject 的名字。</summary>
        public string Name
        {
            get => _gameObject.name;
            set => _gameObject.name = value;
        }

        /// <summary>
        /// 按相对路径查找子节点。
        /// </summary>
        /// <param name="path">相对路径。</param>
        /// <returns>找到时返回新的宿主包装；路径为空或不存在返回 null。</returns>
        /// <remarks>
        /// 新建的包装必须带上 <see cref="Backend"/>：否则子节点宿主调用 <see cref="SetLayer"/> 时会因为后端为 null 而崩溃。
        /// 这是个很容易漏掉的细节 —— 包装对象不继承状态，靠手动复制。
        /// </remarks>
        public IUIViewHost? FindChild(string path)
        {
            var child = string.IsNullOrEmpty(path) ? null : _gameObject.transform.Find(path);
            return child == null ? null : new UGUIViewHost(child.gameObject) { Backend = Backend };
        }

        /// <summary>
        /// 改挂父节点。
        /// </summary>
        /// <param name="parent">父宿主；为 null 表示从当前父节点摘下。</param>
        /// <exception cref="InvalidOperationException">父宿主来自其他 UI 后端。</exception>
        /// <remarks>
        /// <c>worldPositionStays: false</c> 保证只改父子关系而不改写本地坐标；
        /// 默认的 true 会为了「保持世界位置」反向补偿本地坐标，界面会因此移位。
        /// </remarks>
        public void SetParent(IUIViewHost? parent)
        {
            if (parent != null && parent.Native is not GameObject parentObject)
                throw new InvalidOperationException("UGUI hosts cannot be parented to a different UI backend.");
            _gameObject.transform.SetParent((parent?.Native as GameObject)?.transform, worldPositionStays: false);
        }

        /// <summary>直接开关 GameObject。会影响动画与逐帧更新，比 <see cref="SetVisible"/> 重。</summary>
        /// <param name="active">是否激活。</param>
        public void SetActive(bool active) => _gameObject.SetActive(active);

        /// <summary>
        /// 设置是否可见。用 CanvasGroup 的 alpha 实现，不打断运行时。
        /// </summary>
        /// <param name="visible">是否可见。</param>
        public void SetVisible(bool visible)
        {
            _visible = visible;
            ApplyCanvasGroup();
        }

        /// <summary>
        /// 设置是否可交互。
        /// </summary>
        /// <param name="interactable">是否可交互。</param>
        /// <remarks>
        /// 不可交互时会同时关闭 <c>blocksRaycasts</c>，这一点很关键：
        /// 被上层界面盖住的界面若只是把按钮变成非交互但仍在拦截射线，玩家就会点到「看不见的东西」上，
        /// 表现为点击无反应而目标按钮明明就在那儿。
        /// </remarks>
        public void SetInteractable(bool interactable)
        {
            _interactable = interactable;
            ApplyCanvasGroup();
        }

        /// <summary>把宿主挂到指定层并设置排序位，实际工作委托给后端。</summary>
        /// <param name="layerId">层级 Id。</param>
        /// <param name="siblingOrder">层内排序位。</param>
        public void SetLayer(string layerId, int siblingOrder) => ((UGUIBackend)Backend).SetHostLayer(this, layerId, siblingOrder);

        /// <summary>所属后端。由创建方注入，未注入时为 null（调用依赖后端的方法会抛空引用）。</summary>
        internal IUIBackend Backend { get; set; } = null!;

        /// <summary>
        /// 设置本地坐标。
        /// </summary>
        /// <param name="position">本地坐标。</param>
        /// <remarks>
        /// 用 <c>TryGetComponent</c> 而不是 <c>GetComponent</c>：宿主可能是一个没有 RectTransform 的普通节点
        /// （例如纯容器），这种情况下静默忽略比抛异常更合适 —— 位置设置失败通常不至于让整个界面崩掉。
        /// </remarks>
        public void SetLocalPosition(Vector2 position)
        {
            if (_gameObject.TryGetComponent<RectTransform>(out var rectTransform))
                rectTransform.anchoredPosition = position;
        }

        /// <summary>设置世界坐标。</summary>
        /// <param name="position">世界坐标。</param>
        public void SetWorldPosition(Vector3 position) => _gameObject.transform.position = position;

        /// <summary>
        /// 按屏幕坐标定位。
        /// </summary>
        /// <param name="screenPosition">屏幕坐标。</param>
        /// <param name="camera">投影相机，可为 null。</param>
        /// <param name="offset">像素偏移。</param>
        /// <remarks>
        /// 两种路径必须分开处理：
        /// 父节点是 RectTransform（正常的 UI 层级）时，要用
        /// <c>RectTransformUtility.ScreenPointToLocalPointInRectangle</c> 做带相机参数的投影换算 ——
        /// 只有它才能正确处理 Canvas 的缩放因子（ScaleWithScreenSize）与相机透视，
        /// 手算除法在非 1 倍缩放时会整体偏移。
        /// 父节点不是 RectTransform 时（极少见）退回「相对屏幕中心」的近似算法，至少保证位置跟手。
        /// </remarks>
        public void SetScreenPosition(Vector3 screenPosition, Camera? camera, Vector2 offset)
        {
            if (!_gameObject.TryGetComponent<RectTransform>(out var rectTransform))
                return;

            if (_gameObject.transform.parent is RectTransform parentRect)
            {
                if (RectTransformUtility.ScreenPointToLocalPointInRectangle(parentRect, screenPosition, camera, out var local))
                    rectTransform.anchoredPosition = local + offset;
                return;
            }

            rectTransform.anchoredPosition = new Vector2(screenPosition.x - Screen.width * 0.5f, screenPosition.y - Screen.height * 0.5f) + offset;
        }

        /// <summary>内部使用的 GameObject 引用，供后端做层级与 Canvas 操作。</summary>
        internal GameObject GameObject => _gameObject;

        /// <summary>
        /// 如果宿主自带 Canvas，打开它的排序覆盖。
        /// </summary>
        /// <remarks>
        /// 只在已有 Canvas 时设置，不会主动添加：给每个界面加 Canvas 会显著增加批次，
        /// 而绝大多数预制体并不需要独立的排序控制。是否需要由预制体作者决定。
        ///
        /// 必须打开 overrideSorting，否则子 Canvas 的 sortingOrder 会被父级 Canvas 忽略，
        /// 后面 <see cref="UGUIBackend.SetHostLayer"/> 里算出的排序号就完全不生效。
        /// </remarks>
        internal void ConfigureCanvas()
        {
            var canvas = _gameObject.GetComponent<Canvas>();
            if (canvas == null)
                return;
            canvas.overrideSorting = true;
        }

        /// <summary>
        /// 取得或补上 CanvasGroup。
        /// </summary>
        /// <remarks>
        /// 按需添加而不是在创建宿主时就加：CanvasGroup 会给节点引入一次额外的分组处理，
        /// 对于从不需要淡入淡出或屏蔽点击的界面是纯浪费。
        /// 这里的 getter 有副作用（可能 AddComponent），是刻意的 —— 让调用方不必关心「有没有加过」。
        /// </remarks>
        private CanvasGroup CanvasGroup
        {
            get
            {
                var canvasGroup = _gameObject.GetComponent<CanvasGroup>();
                if (canvasGroup == null)
                    canvasGroup = _gameObject.AddComponent<CanvasGroup>();
                return canvasGroup;
            }
        }

        /// <summary>
        /// 把两个维度的状态合成到 CanvasGroup 上。
        /// </summary>
        /// <remarks>
        /// <c>_gameObject == null</c> 的判断不是多余的：Unity 的「伪 null」——
        /// 底层对象已被销毁但托管引用还在时，<c>== null</c> 会返回 true。
        /// 这里若不做判断，AddComponent 会抛 MissingReferenceException。
        ///
        /// 用 alpha 而不是 <c>SetActive</c> 实现隐藏，是为了让元素仍然参与布局与动画；
        /// 同时用 <c>blocksRaycasts</c> 把隐藏元素的射线一并去掉 —— 否则一个 alpha 为 0 的全屏面板
        /// 会像一块透明玻璃一样挡住下面所有界面。
        /// </remarks>
        private void ApplyCanvasGroup()
        {
            if (_gameObject == null)
                return;

            var canvasGroup = CanvasGroup;
            canvasGroup.alpha = _visible ? 1f : 0f;

            // 不可交互或不可见都不应该接收点击。
            canvasGroup.interactable = _interactable && _visible;
            canvasGroup.blocksRaycasts = _interactable && _visible;
        }
    }
}
