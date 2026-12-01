#nullable enable

using System;
using Frame.Core;
using UnityEngine;

namespace Frame.Rendering
{
    public interface IQualityService
    {
        int CurrentQualityLevel { get; }
        void SetQualityLevel(int level);
        void SetResolution(int width, int height, bool fullscreen);
        void SetTargetFrameRate(int frameRate);
        void ApplyPreset(RenderPreset preset);
    }

    public enum RenderPreset
    {
        DesktopHigh,
        DesktopBalanced,
        MobileBalanced,
        MobilePerformance
    }

    public static class QualityPresets
    {
        public static void Apply(RenderPreset preset)
        {
            EnsureMainThread();
            ApplyCore(UnityRenderSettings.Instance, preset, DefaultQualityPresetResolver.Instance);
        }

        internal static void ApplyCore(IRenderSettings settings, RenderPreset preset, IQualityPresetResolver resolver)
        {
            var definition = resolver.Resolve(preset, settings.QualityLevelNames);
            if (definition.QualityLevel < 0 || definition.QualityLevel >= settings.QualityLevelNames.Count)
                throw new InvalidOperationException("The quality preset selected an invalid quality level.");
            ValidateFrameRate(definition.TargetFrameRate);
            if (definition.VSyncCount is < 0 or > 2)
                throw new InvalidOperationException("The quality preset selected an invalid VSync count.");

            var snapshot = settings.Capture();
            try
            {
                ApplyDefinition(settings, definition);
            }
            catch (Exception applyException)
            {
                try
                {
                    settings.Restore(snapshot);
                }
                catch (Exception restoreException)
                {
                    throw new AggregateException("The quality preset failed and its settings could not be restored.", applyException, restoreException);
                }
                throw;
            }
        }

        private static void ApplyDefinition(IRenderSettings settings, QualityPreset definition)
        {
            settings.QualityLevel = definition.QualityLevel;
            settings.VSyncCount = definition.VSyncCount;
            settings.TargetFrameRate = definition.TargetFrameRate;
        }

        private static void ValidateFrameRate(int frameRate)
        {
            if (frameRate != -1 && frameRate <= 0)
                throw new ArgumentOutOfRangeException(nameof(frameRate), "Target frame rate must be -1 or greater than zero.");
        }

        private static void EnsureMainThread()
        {
            if (!MainThread.IsMainThread)
                throw new InvalidOperationException("Quality settings must be used on the Unity main thread.");
        }
    }

    public sealed class QualityService : IQualityService, IDisposable
    {
        private readonly IRenderSettings _settings;
        private readonly IQualityPresetResolver _presetResolver;
        private readonly RenderSettingsSnapshot _initialSettings;
        private bool _disposed;

        public QualityService()
            : this(UnityRenderSettings.Instance, DefaultQualityPresetResolver.Instance)
        {
        }

        public QualityService(IRenderSettings settings, IQualityPresetResolver? presetResolver = null)
        {
            EnsureMainThread();
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _presetResolver = presetResolver ?? DefaultQualityPresetResolver.Instance;
            _initialSettings = _settings.Capture();
        }

        public int CurrentQualityLevel => _settings.QualityLevel;
        public RenderPreset? CurrentPreset { get; private set; }

        public void SetQualityLevel(int level)
        {
            EnsureMainThread();
            ThrowIfDisposed();
            if (level < 0 || level >= _settings.QualityLevelNames.Count)
                throw new ArgumentOutOfRangeException(nameof(level));
            Mutate(() => _settings.QualityLevel = level);
            CurrentPreset = null;
        }

        public void SetResolution(int width, int height, bool fullscreen)
        {
            EnsureMainThread();
            ThrowIfDisposed();
            if (width <= 0)
                throw new ArgumentOutOfRangeException(nameof(width));
            if (height <= 0)
                throw new ArgumentOutOfRangeException(nameof(height));
            var mode = fullscreen ? FullScreenMode.FullScreenWindow : FullScreenMode.Windowed;
            Mutate(() => _settings.SetResolution(width, height, mode));
        }

        public void SetTargetFrameRate(int frameRate)
        {
            EnsureMainThread();
            ThrowIfDisposed();
            ValidateFrameRate(frameRate);
            Mutate(() =>
            {
                // Unity ignores targetFrameRate while VSync is enabled.
                _settings.VSyncCount = frameRate == -1 ? 1 : 0;
                _settings.TargetFrameRate = frameRate;
            });
            CurrentPreset = null;
        }

        public void ApplyPreset(RenderPreset preset)
        {
            EnsureMainThread();
            ThrowIfDisposed();
            QualityPresets.ApplyCore(_settings, preset, _presetResolver);
            CurrentPreset = preset;
        }

        public void Reset()
        {
            EnsureMainThread();
            ThrowIfDisposed();
            Mutate(() => _settings.Restore(_initialSettings));
            CurrentPreset = null;
        }

        public void Dispose()
        {
            EnsureMainThread();
            if (_disposed)
                return;
            _disposed = true;
            _settings.Restore(_initialSettings);
            CurrentPreset = null;
        }

        private void Mutate(Action action)
        {
            var snapshot = _settings.Capture();
            try
            {
                action();
            }
            catch (Exception applyException)
            {
                try
                {
                    _settings.Restore(snapshot);
                }
                catch (Exception restoreException)
                {
                    throw new AggregateException("Render settings changed and could not be restored.", applyException, restoreException);
                }
                throw;
            }
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(QualityService));
        }

        private static void ValidateFrameRate(int frameRate)
        {
            if (frameRate != -1 && frameRate <= 0)
                throw new ArgumentOutOfRangeException(nameof(frameRate), "Target frame rate must be -1 or greater than zero.");
        }

        private static void EnsureMainThread()
        {
            if (!MainThread.IsMainThread)
                throw new InvalidOperationException("Quality settings must be used on the Unity main thread.");
        }
    }
}
