#nullable enable

using System;
using System.IO;
using UnityEngine;
#if UNITY_EDITOR
using UnityEditor;
#endif

namespace Frame.Resources
{
    /// <summary>
    /// 运行平台查询的兼容层。统一「编辑器下」与「真机」两种取值方式。
    /// </summary>
    /// <remarks>
    /// 存在的理由：编辑器里 <c>Application.platform</c> 恒为当前宿主平台（WindowsEditor 等），
    /// 而资源清单是按<b>目标构建平台</b>产出的。若直接用 <c>Application.platform</c>，
    /// 在编辑器里跑 Android 配置就会因为平台不匹配而校验失败，导致「真机好好的，编辑器里起不来」。
    /// </remarks>
    public static class ResourceUpdatePlatform
    {
        /// <summary>
        /// 当前「视为」的运行平台。编辑器下取当前激活的构建目标，真机取实际平台。
        /// </summary>
        /// <returns>用于清单校验的平台值。</returns>
        public static RuntimePlatform Current
        {
            get
            {
#if UNITY_EDITOR
                return FromBuildTarget(EditorUserBuildSettings.activeBuildTarget);
#else
                return Application.platform;
#endif
            }
        }

#if UNITY_EDITOR
        /// <summary>
        /// 把构建目标映射成运行时平台。
        /// </summary>
        /// <param name="target">构建目标。</param>
        /// <returns>对应的运行时平台。</returns>
        /// <exception cref="InvalidDataException">该构建目标没有对应的运行时平台（例如专用服务器）时抛出。</exception>
        /// <remarks>
        /// 只有编辑器代码才会用到这个映射，因此整体包在 <c>UNITY_EDITOR</c> 里，不进包体。
        /// 未映射的目标选择抛异常而不是返回一个默认值：平台判断错了会下载到完全不兼容的资源，
        /// 让问题在更晚、更难定位的地方才爆发。
        /// </remarks>
        public static RuntimePlatform FromBuildTarget(BuildTarget target) => target switch
        {
            // Windows 的 32/64 位在运行时是同一个平台，清单不需要区分。
            BuildTarget.StandaloneWindows64 or BuildTarget.StandaloneWindows => RuntimePlatform.WindowsPlayer,
            BuildTarget.StandaloneOSX => RuntimePlatform.OSXPlayer,
            BuildTarget.StandaloneLinux64 => RuntimePlatform.LinuxPlayer,
            BuildTarget.Android => RuntimePlatform.Android,
            BuildTarget.iOS => RuntimePlatform.IPhonePlayer,
            BuildTarget.WebGL => RuntimePlatform.WebGLPlayer,
            // 其余目标（Dedicated Server、PS、Switch 等）需要按项目实际支持情况补充映射。
            _ => throw new InvalidDataException($"Build target '{target}' has no Unity runtime platform mapping.")
        };
#endif
    }
}
