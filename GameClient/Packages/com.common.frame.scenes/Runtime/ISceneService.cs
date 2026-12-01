#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine.SceneManagement;

namespace Frame.Scenes
{
    /// <summary>
    /// 场景服务。在资源层之上封装「加载 / 切换 / 卸载」三类操作，并对外暴露当前场景集合与最后错误。
    /// </summary>
    /// <remarks>
    /// 所有加载都走 Addressables 风格的地址而不是 SceneManager 的构建索引，便于热更与按需分包。
    /// <para>
    /// 并发语义：内部用单一闸门串行化所有改动，因此外部可以放心地并发调用，不会出现
    /// 「正在卸载的场景又被切换逻辑加载一次」这类竞态；代价是吞吐为 1，场景操作本就低频，可以接受。
    /// </para>
    /// </remarks>
    public interface ISceneService
    {
        /// <summary>当前活动场景。读取直接转发 <c>SceneManager.GetActiveScene</c>；写入仅在场景有效时生效。</summary>
        Scene ActiveScene { get; set; }

        /// <summary>当前已加载的场景列表，顺序与 <c>SceneManager</c> 内部顺序一致。</summary>
        IReadOnlyList<Scene> LoadedScenes { get; }

        /// <summary>最近一次失败的原因；成功后不会自动清空。</summary>
        Exception? LastError { get; }

        /// <summary>切换到目标场景：先加载新场景，再卸载旧场景，最后把新场景设为活动场景。</summary>
        /// <param name="sceneAddress">场景地址。</param>
        /// <param name="mode">加载模式，默认单场景。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>新的活动场景。</returns>
        Task<Scene> SwitchAsync(string sceneAddress, LoadSceneMode mode = LoadSceneMode.Single, CancellationToken cancellationToken = default);

        /// <summary>追加加载场景，默认叠加模式，不影响现有场景。</summary>
        /// <param name="sceneAddress">场景地址。</param>
        /// <param name="mode">加载模式，默认叠加。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>加载完成的场景。</returns>
        Task<Scene> LoadAsync(string sceneAddress, LoadSceneMode mode = LoadSceneMode.Additive, CancellationToken cancellationToken = default);

        /// <summary>卸载指定场景并释放其资源句柄。</summary>
        /// <param name="scene">要卸载的场景。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        Task UnloadAsync(Scene scene, CancellationToken cancellationToken = default);

        /// <summary>按加载的逆序卸载所有由本服务管理的场景。</summary>
        /// <param name="cancellationToken">取消令牌。</param>
        Task UnloadAllAsync(CancellationToken cancellationToken = default);
    }
}
