#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Frame.Resources
{
    public readonly struct ResourceAssetLease<T> where T : Object
    {
        public T Asset { get; }
        public Action Release { get; }

        public ResourceAssetLease(T asset, Action release)
        {
            Asset = asset ?? throw new ArgumentNullException(nameof(asset));
            Release = release ?? throw new ArgumentNullException(nameof(release));
        }
    }

    public readonly struct ResourceSceneLease
    {
        public Scene Scene { get; }
        public Func<Task> Unload { get; }

        public ResourceSceneLease(Scene scene, Func<Task> unload)
        {
            Scene = scene;
            Unload = unload ?? throw new ArgumentNullException(nameof(unload));
        }
    }

    public interface IResourceProvider
    {
        ResourceBackend Backend { get; }
        Task InitializeAsync(CancellationToken cancellationToken);
        Task<ResourceAssetLease<T>> LoadAssetAsync<T>(string key, CancellationToken cancellationToken) where T : Object;
        Task<ResourceAssetLease<GameObject>> InstantiateAsync(string key, Transform? parent, CancellationToken cancellationToken);
        Task<ResourceSceneLease> LoadSceneAsync(string key, LoadSceneMode mode, CancellationToken cancellationToken);
        ValueTask DisposeAsync();
    }

    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public sealed class ResourceProviderFactoryAttribute : Attribute
    {
        public ResourceBackend Backend { get; }

        public ResourceProviderFactoryAttribute(ResourceBackend backend)
        {
            Backend = backend;
        }
    }

    public interface IResourceProviderFactory
    {
        IResourceProvider Create(string packageName);
    }
}
