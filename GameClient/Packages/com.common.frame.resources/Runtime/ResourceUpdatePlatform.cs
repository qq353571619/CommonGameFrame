#nullable enable

using System;
using System.IO;
using UnityEngine;
#if UNITY_EDITOR
using UnityEditor;
#endif

namespace Frame.Resources
{
    public static class ResourceUpdatePlatform
    {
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
        public static RuntimePlatform FromBuildTarget(BuildTarget target) => target switch
        {
            BuildTarget.StandaloneWindows64 or BuildTarget.StandaloneWindows => RuntimePlatform.WindowsPlayer,
            BuildTarget.StandaloneOSX => RuntimePlatform.OSXPlayer,
            BuildTarget.StandaloneLinux64 => RuntimePlatform.LinuxPlayer,
            BuildTarget.Android => RuntimePlatform.Android,
            BuildTarget.iOS => RuntimePlatform.IPhonePlayer,
            BuildTarget.WebGL => RuntimePlatform.WebGLPlayer,
            _ => throw new InvalidDataException($"Build target '{target}' has no Unity runtime platform mapping.")
        };
#endif
    }
}
