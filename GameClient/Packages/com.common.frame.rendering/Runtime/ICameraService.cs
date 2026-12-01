#nullable enable

using System;
using System.Collections.Generic;
using UnityEngine;

namespace Frame.Rendering
{
    public readonly struct ActiveCameraChanged
    {
        public ActiveCameraChanged(string cameraId, Camera? camera)
        {
            CameraId = cameraId;
            Camera = camera;
        }
        public string CameraId { get; }
        public Camera? Camera { get; }
    }

    public interface ICameraService
    {
        Camera? MainCamera { get; }
        string ActiveCameraId { get; }
        void Register(string id, Camera camera);
        void Unregister(string id);
        Camera? Get(string id);
        void SetActive(string id);
    }
}
