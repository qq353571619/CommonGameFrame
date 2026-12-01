#nullable enable

using System;

namespace Frame.UI
{
    /// <summary>
    /// 标记某个类是实现 <see cref="IUIBackendFactory"/> 的 UI 后端工厂，并声明它服务于哪种后端。
    /// </summary>
    /// <remarks>
    /// 存在的理由是「后端可插拔」：核心包不能编译期引用 FairyGUI SDK，否则没装 SDK 的项目会直接编译不过。
    /// 因此改为运行时扫描程序集里的该特性来发现工厂，缺哪个后端就少一个候选，而不是整个包炸掉。
    ///
    /// 约束：一个后端只允许有一个工厂。多注册会被 <see cref="UIBackendRegistry"/> 判定为配置错误，
    /// 避免「两个工厂抢同一个后端」导致实际实现取决于扫描顺序这种不可复现的问题。
    /// </remarks>
    [AttributeUsage(AttributeTargets.Class)]
    public sealed class UIBackendFactoryAttribute : Attribute
    {
        /// <summary>声明该工厂负责的后端种类。</summary>
        /// <param name="backend">后端枚举值，作为注册表里的查找键。</param>
        public UIBackendFactoryAttribute(UIBackendKind backend) => Backend = backend;

        /// <summary>该工厂负责的后端种类。</summary>
        public UIBackendKind Backend { get; }
    }
}
