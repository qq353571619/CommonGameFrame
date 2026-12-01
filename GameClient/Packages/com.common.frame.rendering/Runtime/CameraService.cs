#nullable enable

using System;
using System.Collections.Generic;
using Frame.Core;
using UnityEngine;

namespace Frame.Rendering
{
    public sealed class CameraService : Tickable, ICameraService, IDisposable
    {
        private readonly IEventBus _events;
        private readonly TickDispatcher? _ticks;
        private readonly Dictionary<string, CameraRegistration> _cameras = new(StringComparer.Ordinal);
        private string _activeId = string.Empty;
        private int _nextRegistrationOrder;
        private bool _disposed;

        public CameraService(IEventBus events)
            : this(events, null)
        {
        }

        public CameraService(IEventBus events, TickDispatcher? ticks)
        {
            EnsureMainThread();
            _events = events ?? throw new ArgumentNullException(nameof(events));
            _ticks = ticks;
            _ticks?.Register(this);
        }

        public Camera? MainCamera
        {
            get
            {
                if (_disposed)
                    return null;
                return _activeId.Length == 0 ? null : Get(_activeId);
            }
        }

        public string ActiveCameraId => _activeId;

        public int RegisteredCameraCount
        {
            get
            {
                if (_disposed)
                    return 0;
                PruneDestroyedCameras();
                return _cameras.Count;
            }
        }

        public override int TickOrder => 1000;

        public override void OnLateUpdate(float deltaTime)
        {
            if (!_disposed)
                PruneDestroyedCameras();
        }

        public void Register(string id, Camera camera)
        {
            EnsureMainThread();
            ThrowIfDisposed();
            ValidateId(id);
            if (camera == null)
                throw new ArgumentNullException(nameof(camera));

            PruneDestroyedCameras();
            if (_cameras.TryGetValue(id, out var existing))
            {
                if (ReferenceEquals(existing.Camera, camera))
                {
                    camera.enabled = _activeId == id;
                    return;
                }

                EnsureCameraIsNotRegistered(camera, id);
                var wasActive = _activeId == id;
                var order = existing.Order;
                _cameras.Remove(id);
                if (wasActive)
                {
                    existing.Camera.enabled = false;
                    _activeId = string.Empty;
                }
                else
                {
                    existing.Camera.enabled = existing.OriginalEnabled;
                }

                var replacement = new CameraRegistration(camera, camera.enabled, order);
                _cameras.Add(id, replacement);
                if (wasActive)
                    SetActive(id);
                else
                    camera.enabled = false;
                return;
            }

            EnsureCameraIsNotRegistered(camera, id);
            var registration = new CameraRegistration(camera, camera.enabled, _nextRegistrationOrder++);
            _cameras.Add(id, registration);
            if (_activeId.Length == 0)
                SetActive(id);
            else
                camera.enabled = false;
        }

        public void Unregister(string id)
        {
            EnsureMainThread();
            ThrowIfDisposed();
            ValidateId(id);
            PruneDestroyedCameras();
            if (!_cameras.TryGetValue(id, out var registration))
                return;

            _cameras.Remove(id);
            if (_activeId != id)
            {
                registration.Camera.enabled = registration.OriginalEnabled;
                return;
            }

            if (TryGetFallback(out var fallbackId, out var fallback))
            {
                registration.Camera.enabled = false;
                ActivateCore(fallbackId);
                _events.Publish(new ActiveCameraChanged(fallbackId, fallback.Camera));
                return;
            }

            registration.Camera.enabled = registration.OriginalEnabled;
            _activeId = string.Empty;
            _events.Publish(new ActiveCameraChanged(id, null));
        }

        public Camera? Get(string id)
        {
            EnsureMainThread();
            ThrowIfDisposed();
            ValidateId(id);
            if (!_cameras.TryGetValue(id, out var registration))
                return null;
            if (registration.Camera != null)
                return registration.Camera;

            RemoveDestroyedRegistration(id);
            return _activeId.Length == 0 ? null : _cameras[_activeId].Camera;
        }

        public void SetActive(string id)
        {
            EnsureMainThread();
            ThrowIfDisposed();
            ValidateId(id);
            PruneDestroyedCameras();
            if (!_cameras.TryGetValue(id, out var registration) || registration.Camera == null)
                throw new InvalidOperationException($"Camera '{id}' is not registered.");

            var changed = _activeId != id;
            ActivateCore(id);
            if (changed)
                _events.Publish(new ActiveCameraChanged(id, registration.Camera));
        }

        public void PruneDestroyedCameras()
        {
            EnsureMainThread();
            ThrowIfDisposed();
            List<string>? destroyed = null;
            foreach (var pair in _cameras)
            {
                if (pair.Value.Camera != null)
                    continue;
                (destroyed ??= new List<string>()).Add(pair.Key);
            }

            if (destroyed == null)
                return;
            foreach (var id in destroyed)
                _cameras.Remove(id);

            if (_activeId.Length == 0 || !destroyed.Contains(_activeId))
                return;

            var previousId = _activeId;
            if (TryGetFallback(out var fallbackId, out var fallback))
            {
                ActivateCore(fallbackId);
                _events.Publish(new ActiveCameraChanged(fallbackId, fallback.Camera));
            }
            else
            {
                _activeId = string.Empty;
                _events.Publish(new ActiveCameraChanged(previousId, null));
            }
        }

        public void Dispose()
        {
            EnsureMainThread();
            if (_disposed)
                return;
            _disposed = true;

            var errors = new List<Exception>();
            foreach (var registration in _cameras.Values)
            {
                try
                {
                    if (registration.Camera != null)
                        registration.Camera.enabled = registration.OriginalEnabled;
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
            }

            var previousId = _activeId;
            _cameras.Clear();
            _activeId = string.Empty;
            try
            {
                _ticks?.Unregister(this);
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }

            if (previousId.Length > 0)
                _events.Publish(new ActiveCameraChanged(previousId, null));
            ThrowErrors(errors);
        }

        private void RemoveDestroyedRegistration(string id)
        {
            if (!_cameras.Remove(id, out _) || _activeId != id)
                return;

            var previousId = _activeId;
            if (TryGetFallback(out var fallbackId, out var fallback))
            {
                ActivateCore(fallbackId);
                _events.Publish(new ActiveCameraChanged(fallbackId, fallback.Camera));
            }
            else
            {
                _activeId = string.Empty;
                _events.Publish(new ActiveCameraChanged(previousId, null));
            }
        }

        private bool TryGetFallback(out string id, out CameraRegistration registration)
        {
            id = string.Empty;
            registration = null!;
            var order = int.MaxValue;
            foreach (var pair in _cameras)
            {
                if (pair.Value.Camera == null || pair.Value.Order >= order)
                    continue;
                order = pair.Value.Order;
                id = pair.Key;
                registration = pair.Value;
            }
            return id.Length > 0;
        }

        private void ActivateCore(string id)
        {
            foreach (var pair in _cameras)
            {
                if (pair.Value.Camera != null)
                    pair.Value.Camera.enabled = pair.Key == id;
            }
            _activeId = id;
        }

        private void EnsureCameraIsNotRegistered(Camera camera, string id)
        {
            foreach (var pair in _cameras)
            {
                if (pair.Key != id && ReferenceEquals(pair.Value.Camera, camera))
                    throw new InvalidOperationException($"Camera is already registered as '{pair.Key}'.");
            }
        }

        private static void ValidateId(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
                throw new ArgumentException("Camera identifier cannot be empty.", nameof(id));
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(CameraService));
        }

        private static void EnsureMainThread()
        {
            if (!MainThread.IsMainThread)
                throw new InvalidOperationException("CameraService must be used on the Unity main thread.");
        }

        private static void ThrowErrors(List<Exception> errors)
        {
            if (errors.Count == 1)
                throw errors[0];
            if (errors.Count > 1)
                throw new AggregateException("One or more cameras failed to restore during disposal.", errors);
        }

        private sealed class CameraRegistration
        {
            public CameraRegistration(Camera camera, bool originalEnabled, int order)
            {
                Camera = camera;
                OriginalEnabled = originalEnabled;
                Order = order;
            }

            public Camera Camera { get; }
            public bool OriginalEnabled { get; }
            public int Order { get; }
        }
    }
}
