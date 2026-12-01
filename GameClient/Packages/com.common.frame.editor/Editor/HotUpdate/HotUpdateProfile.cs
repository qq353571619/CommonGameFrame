#nullable enable

using System;
using System.Collections.Generic;
using Frame.Core;
using UnityEditor;
using UnityEngine;

namespace Frame.Editor.HotUpdate
{
    /// <summary>
    /// 单个热更程序集的声明：名字、是否参与、以及它对外暴露的模块描述。
    /// </summary>
    /// <remarks>
    /// 为什么模块列表放在这里而不是复用 <see cref="ModuleCatalog"/>：
    /// AOT 模块与热更模块的加载时机完全不同——前者随包体编译进 Player，
    /// 后者要等热更包下载校验后才能反射创建。混在一份资产里，
    /// 内核在启动早期就无法区分「这个模块现在能不能用」。
    /// 因此用物理隔离的两份数据源，让「归属」由所在容器直接决定，无需额外标记。
    /// <para>
    /// 注意 <see cref="Modules"/> 里每一项的 <c>AssemblyName</c> 必须与本条目的
    /// <see cref="AssemblyName"/> 保持一致，否则运行期会去错误的程序集里找类型。
    /// 该约束由 <c>HotUpdatePolicyValidator</c> 在构建期强制检查。
    /// </para>
    /// </remarks>
    [Serializable]
    public sealed class HotUpdateAssemblyDefinition
    {
        /// <summary>程序集名，不带 <c>.dll</c> 后缀。必须与 asmdef 中的 name 完全一致。</summary>
        public string AssemblyName = string.Empty;

        /// <summary>是否参与热更。关闭后该程序集及其模块描述都会被忽略，等效于从配置中移除。</summary>
        public bool Enabled = true;

        /// <summary>该程序集向内核注册的模块清单。</summary>
        public List<ModuleDescriptor> Modules = new();
    }

    /// <summary>
    /// 热更配置资产。定义「哪些程序集热更、在哪些平台热更、失败时怎么办、用哪套构建钩子」。
    /// </summary>
    /// <remarks>
    /// 这是热更链路的单一配置源：构建期由 <c>BuildRunner</c> 读取以生成清单，
    /// 编辑器由 <c>ModuleCatalogWindow</c> 读取以展示与编辑，生成启动场景时
    /// 还会把其中三项「快照」进场景资产。任何一处改动都会同时影响这三条路径，
    /// 因此修改后必须重新生成启动场景才能让运行期配置生效。
    /// <para>
    /// 默认 <see cref="Enabled"/> 为 <c>false</c>：热更会显著改变构建流程与包体结构，
    /// 新工程默认按普通包运行，需要时再显式打开。
    /// </para>
    /// <para>
    /// 纯 Editor 资产类型，不进包体；运行期读取的是构建时生成并写入 StreamingAssets 的清单。
    /// </para>
    /// </remarks>
    [CreateAssetMenu(menuName = "Common Frame/Hot Update Profile", fileName = "HotUpdateProfile")]
    public sealed class HotUpdateProfile : ScriptableObject
    {
        /// <summary>
        /// 总开关。关闭时构建流程会禁用所有钩子、清掉内置热更包，产出普通 Player。
        /// </summary>
        public bool Enabled;

        /// <summary>
        /// 允许热更的平台白名单。必须显式列出目标平台，不在列表内则拒绝构建。
        /// </summary>
        /// <remarks>
        /// 用白名单而非黑名单：新增平台时默认「不支持热更」比默认「支持」安全得多，
        /// 后者会让一个尚未验证的平台悄悄产出热更包。
        /// </remarks>
        public List<BuildTarget> SupportedTargets = new();

        /// <summary>参与热更的程序集清单。至少要有一项启用，否则构建期会报错。</summary>
        public List<HotUpdateAssemblyDefinition> Assemblies = new();

        /// <summary>
        /// 允许突破「框架程序集不可热更」限制的程序集名白名单。
        /// </summary>
        /// <remarks>
        /// 默认空列表意味着所有 <c>Frame.*</c> 程序集都被锁在 AOT 侧。
        /// 只有确实需要热更框架某个可选包、且已确认它不参与自举时，才逐条加入。
        /// </remarks>
        public List<string> FrameworkAssemblyOverrides = new();

        /// <summary>热更失败时的处理策略。决定客户端在校验失败或下载失败后的行为。</summary>
        public HotUpdateFailurePolicy FailurePolicy = HotUpdateFailurePolicy.FailFast;

        /// <summary>
        /// 构建钩子标识，必须与某个 <c>IHotUpdateBuildHook.Id</c> 精确匹配（区分大小写）。
        /// 默认值对应 HybridCLR 适配器。
        /// </summary>
        /// <remarks>
        /// 用字符串而不是类型引用，是为了让本包不需要在编译期依赖具体热更插件。
        /// 代价是拼写错误只能等到构建时才暴露，因此校验器会明确报出「匹配到 0 个实现」。
        /// </remarks>
        public string BuildHookId = "HybridCLR";

        /// <summary>
        /// 代码包名。决定磁盘上的包目录名与 StreamingAssets 内的子目录名。
        /// </summary>
        /// <remarks>
        /// 该值会被拼进文件路径，运行期会做「单层安全目录名」校验，
        /// 因此不要写成带斜杠的路径形式。
        /// </remarks>
        public string CodePackageName = "HotUpdate.Code";
    }
}
