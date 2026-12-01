#nullable enable

using System;
using System.Collections.Generic;
using UnityEngine;

namespace Frame.Rendering
{
    /// <summary>
    /// 活动相机变更事件。订阅方可据此切换后处理、音频听者或 UI 渲染策略。
    /// </summary>
    /// <remarks>
    /// <see cref="Camera"/> 允许为 null —— 表示此刻没有任何活动相机（如全部注销或全部销毁）。
    /// 此时 <see cref="CameraId"/> 保留「刚刚失效的那个 Id」，方便订阅方按 Id 做清理与比对。
    /// </remarks>
    public readonly struct ActiveCameraChanged
    {
        /// <summary>构造事件实例。</summary>
        /// <param name="cameraId">相机标识：有新相机时为新 Id，退化为无相机时为旧 Id。</param>
        /// <param name="camera">新的活动相机；null 表示当前无活动相机。</param>
        public ActiveCameraChanged(string cameraId, Camera? camera)
        {
            CameraId = cameraId;
            Camera = camera;
        }

        /// <summary>相机标识。</summary>
        public string CameraId { get; }

        /// <summary>新的活动相机；可能为 null。</summary>
        public Camera? Camera { get; }
    }

    /// <summary>
    /// 相机注册表服务。用字符串 Id 管理一组 <see cref="Camera"/>，任意时刻至多一个处于启用状态。
    /// </summary>
    /// <remarks>
    /// 把「哪个相机在渲染」从场景里的手工勾选收敛为代码可控的单一入口，
    /// 避免过场、UI 层、小地图等模块各自启停相机造成重复绘制或黑屏。
    /// <para>
    /// 与「相机栈」不同：这里没有压入/弹出语义，而是注册表加单活动位。
    /// 活动相机被注销或销毁时按注册先后回退，因此主相机即使晚注册，也能在临时相机退出后复位。
    /// </para>
    /// <para>
    /// 所有成员都必须在 Unity 主线程调用：读写 <c>Camera.enabled</c> 与遍历场景对象均非线程安全。
    /// </para>
    /// </remarks>
    public interface ICameraService
    {
        /// <summary>当前活动相机；无活动相机或服务已释放时为 null。</summary>
        Camera? MainCamera { get; }

        /// <summary>当前活动相机的 Id；无活动相机时为空字符串。</summary>
        string ActiveCameraId { get; }

        /// <summary>注册相机。首个注册的相机会自动成为活动相机。</summary>
        /// <param name="id">唯一标识，不能为空白。</param>
        /// <param name="camera">要纳管的相机，不能为 null。</param>
        void Register(string id, Camera camera);

        /// <summary>注销相机，并将其 <c>enabled</c> 恢复为注册前的值。</summary>
        /// <remarks>若注销的是活动相机，会自动回退到最早注册的存活相机；没有可回退项时进入无活动相机状态。</remarks>
        /// <param name="id">要注销的标识；不存在时静默返回。</param>
        void Unregister(string id);

        /// <summary>按 Id 取相机；不存在或已被销毁时返回 null。</summary>
        /// <param name="id">相机标识。</param>
        Camera? Get(string id);

        /// <summary>切换活动相机：启用目标相机并禁用其余已注册相机。</summary>
        /// <param name="id">目标相机标识，必须已注册。</param>
        void SetActive(string id);
    }
}
