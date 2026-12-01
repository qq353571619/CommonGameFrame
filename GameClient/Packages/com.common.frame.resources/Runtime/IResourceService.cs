#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Frame.Resources
{
    public interface IResourceHandle : IDisposable
    {
        string Key { get; }
        bool IsReleased { get; }
    }

    public interface IAssetHandle<out T> : IResourceHandle where T : Object
    {
        T Asset { get; }
    }

    public interface IObjectHandle<out T> : IResourceHandle where T : Object
    {
        T Instance { get; }
    }

    public interface ISceneHandle : IResourceHandle
    {
        Scene Scene { get; }
        Task UnloadAsync();
    }

    public interface IResourceService
    {
        ResourceServiceStats Stats { get; }
        Task<IAssetHandle<T>> LoadAssetAsync<T>(string key, CancellationToken cancellationToken = default) where T : Object;
        Task<IObjectHandle<GameObject>> InstantiateAsync(string key, Transform? parent = null, CancellationToken cancellationToken = default);
        Task<ISceneHandle> LoadSceneAsync(string key, LoadSceneMode mode, CancellationToken cancellationToken = default);
        Task PreloadAsync(IEnumerable<string> keys, CancellationToken cancellationToken = default);
    }

    public sealed class ResourceServiceStats
    {
        public bool IsInitialized { get; internal set; }
        public int ActiveAssetHandles { get; internal set; }
        public int ActiveObjectHandles { get; internal set; }
        public int ActiveSceneHandles { get; internal set; }
        public int PendingLoads { get; internal set; }
        public long CacheHits { get; internal set; }
        public long CacheMisses { get; internal set; }
        public long TotalLoads { get; internal set; }
        public long FailedLoads { get; internal set; }
        public long CanceledLoads { get; internal set; }
    }
}
