#nullable enable

using System.Threading;
using Frame.Resources;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Frame.UI.UGUI
{
    /// <summary>
    /// UGUI 的实例租约：持有实例的所有权，并决定释放时是「归还资源句柄」还是「直接销毁对象」。
    /// </summary>
    /// <remarks>
    /// 两种来源必须区别对待，这是本类存在的全部理由：
    /// <list type="bullet">
    /// <item>由资源系统实例化的对象（<see cref="_resourceHandle"/> 非空）—— 必须通过句柄释放，
    /// 这样引用计数才能正确递减，下次加载还能命中缓存。若直接 <c>Destroy</c>，资源系统会认为它仍被使用。</item>
    /// <item>由 <c>CreateHost</c> 现场创建的裸 GameObject（句柄为 null）—— 没有资源系统参与，只能自己销毁。</item>
    /// </list>
    ///
    /// 释放必须幂等：缓存淘汰、面板关闭、异常回滚、整体释放这几条路径都可能碰到同一个租约，
    /// 各自都以为自己有责任释放。
    /// </remarks>
    internal sealed class UGUIViewLease : IUIViewLease
    {
        /// <summary>实例对象。仅在没有资源句柄时作为销毁目标。</summary>
        private readonly GameObject _instance;

        /// <summary>资源句柄。为 null 表示这个实例不是由资源系统创建的。</summary>
        private readonly IObjectHandle<GameObject>? _resourceHandle;

        /// <summary>是否已释放。0 未释放，1 已释放。</summary>
        private int _released;

        /// <summary>
        /// 创建租约。
        /// </summary>
        /// <param name="instance">实例对象。</param>
        /// <param name="resourceHandle">资源句柄；由 <c>CreateHost</c> 创建时传 null。</param>
        /// <remarks>
        /// 宿主在构造时就建好并常驻：<see cref="Host"/> 是租约的唯一对外出口，
        /// 若每次访问都新建包装，外部缓存的宿主引用就会与租约脱钩（比如 SetLayer 之后拿到的又是旧状态）。
        /// </remarks>
        public UGUIViewLease(GameObject instance, IObjectHandle<GameObject>? resourceHandle)
        {
            _instance = instance;
            _resourceHandle = resourceHandle;
            Host = new UGUIViewHost(instance);
        }

        /// <summary>实例宿主。</summary>
        public IUIViewHost Host { get; }

        /// <summary>是否已释放。</summary>
        public bool IsReleased => Volatile.Read(ref _released) != 0;

        /// <summary>
        /// 释放实例。重复调用只有第一次生效。
        /// </summary>
        /// <remarks>
        /// 用 <see cref="Interlocked.Exchange(ref int, int)"/> 抢占「释放权」：
        /// 谁把 0 换成 1 成功，谁负责真正释放；其余调用者直接返回。
        /// 这种「原子抢占 + 单一执行者」的写法比加锁更轻，也避免了在锁内调用 Destroy 可能引发的重入问题。
        ///
        /// 有资源句柄时直接返回，不再走 Destroy：句柄的释放语义已经包含「不再需要这个实例」，
        /// 资源系统会按引用计数决定是回池还是真销毁。两边都动手会导致对象被销毁两次。
        /// </remarks>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
                return;

            if (_resourceHandle != null)
            {
                _resourceHandle.Dispose();
                return;
            }

            // 播放模式必须用延迟销毁，编辑模式只能用立即销毁。
            if (Application.isPlaying)
                Object.Destroy(_instance);
            else
                Object.DestroyImmediate(_instance);
        }
    }
}
