#nullable enable

using System;
using UnityEngine;

namespace Frame.UI.UGUI
{
    /// <summary>
    /// UGUI 面板基类：提供直接访问 GameObject / Transform 以及按路径取组件的便利方法。
    /// </summary>
    /// <remarks>
    /// 这些成员刻意放在 UGUI 专属的基类里，而不是提到 <see cref="UIPanel"/> 上：
    /// 一旦提到公共层，FairyGUI 面板就会继承到一堆「只有在 UGUI 下才有意义」的成员，
    /// 调用时只能抛异常 —— 那等于把后端差异从编译期推迟到运行期。
    ///
    /// 代价是业务面板要按后端分两套基类。这是有意的取舍：跨后端的抽象能共享的是生命周期，
    /// 而「怎么拿控件」本身就与实现强相关，强行统一只会得到一个谁都不好用的接口。
    /// </remarks>
    public abstract class UGUIPanel : UIPanel
    {
        /// <summary>面板对应的 GameObject。</summary>
        /// <exception cref="InvalidOperationException">当前后端不是 UGUI。</exception>
        /// <remarks>
        /// 用 <c>Host.Native as GameObject</c> 而不是直接强转：宿主来自后端抽象，
        /// 类型不匹配时给出一条能指明原因的异常，比一个裸 <c>InvalidCastException</c> 好定位得多。
        /// </remarks>
        protected GameObject GameObject => Host.Native as GameObject ?? throw new InvalidOperationException("The active backend is not UGUI.");

        /// <summary>面板对应的 Transform。</summary>
        protected Transform Transform => GameObject.transform;

        /// <summary>
        /// 按相对路径查找子节点上的组件。
        /// </summary>
        /// <typeparam name="T">组件类型。</typeparam>
        /// <param name="childPath">相对面板根节点的路径。</param>
        /// <returns>找到的组件。</returns>
        /// <exception cref="InvalidOperationException">路径不存在，或该节点上没有该组件。</exception>
        /// <remarks>
        /// 路径找不到与组件缺失合并成同一个异常，是因为对调用方而言二者没有区别：
        /// 都是「预制体与代码的契约被破坏」。分开报错反而要多写一个分支去区分。
        ///
        /// 用 <c>Transform.Find</c>（只支持相对路径）而不是 <c>GameObject.Find</c>（按名字全局搜索）：
        /// 全局搜索在界面层级变深后既有歧义（同名节点）又慢，相对路径则是稳定且可预测的。
        /// </remarks>
        protected T Bind<T>(string childPath) where T : Component
        {
            var component = Transform.Find(childPath)?.GetComponent<T>();
            if (component == null)
                throw new InvalidOperationException($"UGUI component '{typeof(T).Name}' was not found at '{childPath}'.");
            return component;
        }
    }

    /// <summary>
    /// UGUI 控件基类：与 <see cref="UGUIPanel"/> 提供完全相同的原生访问能力，只是语义上是「控件」而非「面板」。
    /// </summary>
    /// <remarks>
    /// 之所以不共用一份实现：两个类的基类不同（<see cref="UIPanel"/> 与 <see cref="UIComponent"/>），
    /// 而 C# 单继承，无法抽出一个共同的「UGUI 访问」基类。用扩展方法倒是可行，
    /// 但那会把「必须有宿主」这个前提藏进扩展方法的签名里，读代码时反而看不出依赖。
    /// </remarks>
    public abstract class UGUIComponent : UIComponent
    {
        /// <summary>控件对应的 GameObject。</summary>
        /// <exception cref="InvalidOperationException">当前后端不是 UGUI。</exception>
        protected GameObject GameObject => Host.Native as GameObject ?? throw new InvalidOperationException("The active backend is not UGUI.");

        /// <summary>控件对应的 Transform。</summary>
        protected Transform Transform => GameObject.transform;

        /// <summary>
        /// 按相对路径查找子节点上的组件。
        /// </summary>
        /// <typeparam name="T">组件类型。</typeparam>
        /// <param name="childPath">相对控件根节点的路径。</param>
        /// <returns>找到的组件。</returns>
        /// <exception cref="InvalidOperationException">路径不存在，或该节点上没有该组件。</exception>
        protected T Bind<T>(string childPath) where T : Component
        {
            var component = Transform.Find(childPath)?.GetComponent<T>();
            if (component == null)
                throw new InvalidOperationException($"UGUI component '{typeof(T).Name}' was not found at '{childPath}'.");
            return component;
        }
    }
}
