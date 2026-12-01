#nullable enable

using System;
using System.Collections.Generic;
using Frame.Core;
using UnityEditor;
using UnityEngine;

namespace Frame.Editor.HotUpdate
{
    [Serializable]
    public sealed class HotUpdateAssemblyDefinition
    {
        public string AssemblyName = string.Empty;
        public bool Enabled = true;
        public List<ModuleDescriptor> Modules = new();
    }

    [CreateAssetMenu(menuName = "Common Frame/Hot Update Profile", fileName = "HotUpdateProfile")]
    public sealed class HotUpdateProfile : ScriptableObject
    {
        public bool Enabled;
        public List<BuildTarget> SupportedTargets = new();
        public List<HotUpdateAssemblyDefinition> Assemblies = new();
        public List<string> FrameworkAssemblyOverrides = new();
        public HotUpdateFailurePolicy FailurePolicy = HotUpdateFailurePolicy.FailFast;
        public string BuildHookId = "HybridCLR";
        public string CodePackageName = "HotUpdate.Code";
    }
}
