#nullable enable

using System;
using UnityEngine;

namespace Frame.Resources
{
    public enum ResourceBackend
    {
        Addressables,
        YooAsset
    }

    [CreateAssetMenu(menuName = "Common Frame/Resource Provider Config", fileName = "ResourceProviderConfig")]
    public sealed class ResourceProviderConfig : ScriptableObject
    {
        public const string ResourcePath = "ResourceProviderConfig";
        public const string DefaultPackageName = "DefaultPackage";

        public ResourceBackend Backend = ResourceBackend.Addressables;
        public string PackageName = DefaultPackageName;
        [SerializeField] private ResourceUpdateConfig _update = new();
        public ResourceUpdateConfig Update
        {
            get => _update;
            set => _update = value ?? throw new ArgumentNullException(nameof(value));
        }

        public static ResourceProviderConfig? Load()
            => UnityEngine.Resources.Load<ResourceProviderConfig>(ResourcePath);
    }
}
