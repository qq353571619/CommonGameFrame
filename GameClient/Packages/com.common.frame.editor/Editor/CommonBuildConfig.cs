#nullable enable

using UnityEngine;

namespace Frame.Editor
{
    /// <summary>脚本后端选项。仅在桌面平台的开发构建中可切换，其余场景强制 IL2CPP。</summary>
    public enum CommonScriptingBackend
    {
        /// <summary>Mono 后端。编译快、支持热重载调试，仅用于桌面开发构建。</summary>
        Mono,

        /// <summary>IL2CPP 后端。发布必备，也是热更（HybridCLR）的前置条件。</summary>
        Il2Cpp
    }

    /// <summary>
    /// 构建配置资产。集中存放一次构建所需的全部产品信息与开关。
    /// </summary>
    /// <remarks>
    /// 为什么做成 <see cref="ScriptableObject"/> 而不是 JSON/常量：构建参数需要
    /// 在 Inspector 里可视化编辑、需要被版本管理追踪、也需要被 <see cref="BuildRunner"/>
    /// 在构建时以资产引用方式读取（而不是靠字符串键猜配置）。
    /// <para>
    /// 所有字段都是 public 且无 <c>[SerializeField]</c>，这是 Unity 序列化的常规做法：
    /// 省去额外特性，同时让字段在 Inspector 中直接可见可改。
    /// </para>
    /// <para>
    /// 注意这是 Editor 程序集里的类型，运行时不可引用；它只影响构建产物，不进入包体。
    /// 其中 <see cref="Version"/>/<see cref="BuildNumber"/> 会被
    /// <see cref="BuildRunner"/> 写入 PlayerSettings 与热更清单，是版本追踪的唯一真相来源。
    /// </para>
    /// </remarks>
    [CreateAssetMenu(menuName = "Common Frame/Build Config", fileName = "CommonBuildConfig")]
    public sealed class CommonBuildConfig : ScriptableObject
    {
        /// <summary>公司名，写入 PlayerSettings.companyName。会出现在安装包与系统设置里，不能留默认值。</summary>
        public string CompanyName = "CommonGameFrame";

        /// <summary>产品名，写入 PlayerSettings.productName。同时参与可执行文件名与报告文件名，因此不能含非法文件名字符。</summary>
        public string ProductName = "Common Game Frame";

        /// <summary>语义化版本号，写入 PlayerSettings.bundleVersion。必须是纯数字三段式（如 1.2.0），资源版本解析依赖此约束。</summary>
        public string Version = "0.1.0";

        /// <summary>构建号。Android 上直接作为 versionCode，必须递增且大于 0，否则应用商店会拒收。</summary>
        public int BuildNumber = 1;

        /// <summary>资源内容修订号。内容不变但需要强制刷新资源时递增，用于让资源更新系统感知到「同版本重发」。</summary>
        public int ResourceContentRevision = 1;

        /// <summary>应用标识（Bundle Identifier / Package Name）。Android 与 iOS 共用同一值，发布后不可更改。</summary>
        public string ApplicationIdentifier = "com.common.gameframe";

        /// <summary>构建输出根目录。必须是工程内的相对路径，防止误写到工程外或系统目录。</summary>
        public string OutputRoot = "Builds";

        /// <summary>是否在构建流程中一并产出资源内容包。关闭后不触发资源构建钩子，产物只有可执行文件。</summary>
        public bool BuildResourceContent = true;

        /// <summary>Android 是否输出 AAB 而非 APK。上传 Google Play 必须为 <c>true</c>，国内渠道通常用 APK。</summary>
        public bool AndroidAppBundle;

        /// <summary>桌面平台「开发构建」默认使用的脚本后端。发布构建永远走 IL2CPP，不受此字段影响。</summary>
        public CommonScriptingBackend DesktopDevelopmentBackend = CommonScriptingBackend.Mono;
    }
}
