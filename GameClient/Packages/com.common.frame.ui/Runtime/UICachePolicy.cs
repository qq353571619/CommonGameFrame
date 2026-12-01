#nullable enable

using System;
using System.Reflection;

namespace Frame.UI
{
    /// <summary>
    /// 视图关闭后的实例回收策略。
    /// </summary>
    /// <remarks>
    /// 三档策略本质是在「重新加载的开销」与「常驻内存」之间做取舍，
    /// 由视图类型通过 <see cref="UICachePolicyAttribute"/> 声明，也可以在 <see cref="UIPanelOptions"/> 里按次覆盖。
    /// </remarks>
    public enum UICachePolicy
    {
        /// <summary>关闭即销毁，不做任何复用。适用于低频、内容差异极大、或持有大量临时数据的界面。</summary>
        DestroyOnClose,

        /// <summary>缓存实例但保留其内部状态，下次打开直接复用。适用于状态需要延续的界面。</summary>
        CacheInstance,

        /// <summary>回收后清空视图状态（触发 Recycle 生命周期），下次打开当作全新实例使用。适用于高频弹出的小界面。</summary>
        PoolInstance
    }

    /// <summary>
    /// 在视图类型上声明默认缓存策略，免去每次 <c>PushAsync</c> 都显式传策略。
    /// </summary>
    /// <remarks>
    /// Inherited 设为 true 是为了让「基类统一声明、子类自动继承」可用，
    /// 例如所有 <c>PopupPanel</c> 的父类标 PoolInstance 即可覆盖一整族界面。
    /// </remarks>
    [AttributeUsage(AttributeTargets.Class, Inherited = true)]
    public sealed class UICachePolicyAttribute : Attribute
    {
        /// <summary>声明该视图类型默认使用的缓存策略。</summary>
        /// <param name="policy">缓存策略。</param>
        public UICachePolicyAttribute(UICachePolicy policy) => Policy = policy;

        /// <summary>该类型默认使用的缓存策略。</summary>
        public UICachePolicy Policy { get; }
    }

    /// <summary>
    /// 缓存策略解析器：把「类型上的声明」翻译成实际生效的策略。
    /// </summary>
    public static class UICachePolicies
    {
        /// <summary>
        /// 解析指定视图类型的缓存策略。
        /// </summary>
        /// <param name="viewType">视图类型。</param>
        /// <returns>类型上声明的策略；未声明时返回 <see cref="UICachePolicy.DestroyOnClose"/>。</returns>
        /// <remarks>
        /// 默认值刻意选 DestroyOnClose 而非复用策略：没有显式声明的视图最可能是临时性的，
        /// 默认缓存会让内存占用随界面数量无界增长，而默认销毁最多只是多一次加载。
        /// 这里用非泛型的 <see cref="Type.GetCustomAttribute(Type, bool)"/> 重载，
        /// 是因为 UIService 只在运行时持有 <c>typeof(T)</c>，拿不到泛型实参。
        /// </remarks>
        public static UICachePolicy Resolve(Type viewType)
            => viewType.GetCustomAttribute(typeof(UICachePolicyAttribute), inherit: true) is UICachePolicyAttribute attribute
                ? attribute.Policy
                : UICachePolicy.DestroyOnClose;
    }
}
