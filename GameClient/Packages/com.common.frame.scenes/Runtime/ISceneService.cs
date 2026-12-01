#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine.SceneManagement;

namespace Frame.Scenes
{
    public interface ISceneService
    {
        Scene ActiveScene { get; set; }
        IReadOnlyList<Scene> LoadedScenes { get; }
        Exception? LastError { get; }
        Task<Scene> SwitchAsync(string sceneAddress, LoadSceneMode mode = LoadSceneMode.Single, CancellationToken cancellationToken = default);
        Task<Scene> LoadAsync(string sceneAddress, LoadSceneMode mode = LoadSceneMode.Additive, CancellationToken cancellationToken = default);
        Task UnloadAsync(Scene scene, CancellationToken cancellationToken = default);
        Task UnloadAllAsync(CancellationToken cancellationToken = default);
    }
}
