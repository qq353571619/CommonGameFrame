#nullable enable

using UnityEngine;

namespace Frame.Editor
{
    public enum CommonScriptingBackend
    {
        Mono,
        Il2Cpp
    }

    [CreateAssetMenu(menuName = "Common Frame/Build Config", fileName = "CommonBuildConfig")]
    public sealed class CommonBuildConfig : ScriptableObject
    {
        public string CompanyName = "CommonGameFrame";
        public string ProductName = "Common Game Frame";
        public string Version = "0.1.0";
        public int BuildNumber = 1;
        public int ResourceContentRevision = 1;
        public string ApplicationIdentifier = "com.common.gameframe";
        public string OutputRoot = "Builds";
        public bool BuildResourceContent = true;
        public bool AndroidAppBundle;
        public CommonScriptingBackend DesktopDevelopmentBackend = CommonScriptingBackend.Mono;
    }
}
