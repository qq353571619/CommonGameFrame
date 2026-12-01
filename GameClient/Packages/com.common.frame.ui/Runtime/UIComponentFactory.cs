#nullable enable

using System;

namespace Frame.UI
{
    /// <summary>
    /// 控件绑定工厂：把「按路径找到子宿主 → 构造控件实例 → 建立父子关系」这三步收敛成一个原子操作。
    /// </summary>
    /// <remarks>
    /// 单独抽一个工厂类而不是写成视图上的静态方法，是为了让绑定过程中的失败回滚有统一实现：
    /// 控件构造成功但挂载失败时，必须把已创建了一半的实例销毁，否则它的宿主资源无人释放。
    /// 这类回滚代码重复写十几遍必然出错，所以只写一遍。
    ///
    /// 无状态，可被多个视图/服务共享（<see cref="UIService"/> 与 <see cref="UIWidgetService"/> 各持有一个实例）。
    /// </remarks>
    public sealed class UIComponentFactory
    {
        /// <summary>
        /// 把控件绑定到指定宿主，并挂到父视图下。
        /// </summary>
        /// <typeparam name="T">控件类型。</typeparam>
        /// <param name="parent">父视图，控件将成为它的子节点。</param>
        /// <param name="host">控件对应的宿主。</param>
        /// <param name="create">自定义构造器；为 null 时用无参反射构造。</param>
        /// <returns>已绑定的控件实例。</returns>
        /// <exception cref="ArgumentNullException"><paramref name="parent"/> 或 <paramref name="host"/> 为 null。</exception>
        /// <remarks>
        /// 顺序是「先注入工厂 → 再 Attach → 最后 AddChild」：
        /// 必须先生成工厂，因为 <see cref="UIView.OnCreate"/> 里的 <c>BindComponent</c> 会立刻用到它；
        /// 而 AddChild 放在最后，是为了让挂载失败时只需要回滚「销毁自身」，不用再从父节点摘除。
        /// </remarks>
        public T Bind<T>(UIView parent, IUIViewHost host, Func<T>? create = null) where T : UIComponent
        {
            if (parent == null)
                throw new ArgumentNullException(nameof(parent));
            if (host == null)
                throw new ArgumentNullException(nameof(host));

            var component = create?.Invoke() ?? Activator.CreateInstance<T>();
            component.ComponentFactory = this;
            try
            {
                component.Attach(host);
                parent.AddChild(component);
                return component;
            }
            catch (Exception exception)
            {
                // 失败路径必须销毁半成品：Attach 很可能已经执行了 OnCreate 并占用了宿主上的资源，
                // 不销毁就会既不在父节点的子树里（无法被级联释放），也没有任何引用能释放它。
                try
                {
                    component.DestroyView();
                }
                catch (Exception cleanupException)
                {
                    // 清理异常与原始异常同等重要，一起抛，避免「销毁失败」被当成「绑定失败」而忽略。
                    throw new AggregateException("The UI component failed to initialize and release.", exception, cleanupException);
                }

                throw;
            }
        }

        /// <summary>
        /// 按子节点路径找到宿主后再绑定。
        /// </summary>
        /// <typeparam name="T">控件类型。</typeparam>
        /// <param name="parent">父视图。</param>
        /// <param name="childPath">相对父宿主的子节点路径。</param>
        /// <param name="create">自定义构造器；为 null 时用无参反射构造。</param>
        /// <returns>已绑定的控件实例。</returns>
        /// <exception cref="InvalidOperationException">路径不存在。</exception>
        /// <remarks>
        /// 路径找不到时直接抛异常而不是返回 null：路径是代码与预制体之间的契约，
        /// 预制体改名导致的失配必须在开发期立刻炸出来，否则线上就表现为「某个按钮永远没反应」。
        /// </remarks>
        public T Bind<T>(UIView parent, string childPath, Func<T>? create = null) where T : UIComponent
        {
            var host = parent.Host.FindChild(childPath)
                ?? throw new InvalidOperationException($"Child UI host '{childPath}' was not found on '{parent.Host.Name}'.");
            return Bind(parent, host, create);
        }
    }
}
