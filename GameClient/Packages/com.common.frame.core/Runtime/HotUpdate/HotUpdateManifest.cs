#nullable enable

using System;

namespace Frame.Core
{
    [Serializable]
    public sealed class HotUpdateManifest
    {
        public int SchemaVersion = 1;
        public string Version = string.Empty;
        public int BuildNumber;
        public string Target = string.Empty;
        public string CodePackageName = string.Empty;
        public string FailurePolicy = string.Empty;
        public HotUpdateAssemblyManifest[] Assemblies = Array.Empty<HotUpdateAssemblyManifest>();
        public HotUpdateMetadataManifest[] Metadata = Array.Empty<HotUpdateMetadataManifest>();
    }

    [Serializable]
    public sealed class HotUpdateAssemblyManifest
    {
        public string AssemblyName = string.Empty;
        public string FileName = string.Empty;
        public string Sha256 = string.Empty;
        public string[] Dependencies = Array.Empty<string>();
        public ModuleDescriptor[] Modules = Array.Empty<ModuleDescriptor>();
    }

    [Serializable]
    public sealed class HotUpdateMetadataManifest
    {
        public string AssemblyName = string.Empty;
        public string FileName = string.Empty;
        public string Sha256 = string.Empty;
    }
}
