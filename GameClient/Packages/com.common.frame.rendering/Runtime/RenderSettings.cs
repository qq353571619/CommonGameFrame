#nullable enable

using System;
using System.Collections.Generic;
using UnityEngine;

namespace Frame.Rendering
{
    public readonly struct RenderSettingsSnapshot : IEquatable<RenderSettingsSnapshot>
    {
        public RenderSettingsSnapshot(
            int qualityLevel,
            int targetFrameRate,
            int vSyncCount,
            int width,
            int height,
            FullScreenMode fullScreenMode)
        {
            QualityLevel = qualityLevel;
            TargetFrameRate = targetFrameRate;
            VSyncCount = vSyncCount;
            Width = width;
            Height = height;
            FullScreenMode = fullScreenMode;
        }

        public int QualityLevel { get; }
        public int TargetFrameRate { get; }
        public int VSyncCount { get; }
        public int Width { get; }
        public int Height { get; }
        public FullScreenMode FullScreenMode { get; }

        public bool Equals(RenderSettingsSnapshot other)
            => QualityLevel == other.QualityLevel &&
               TargetFrameRate == other.TargetFrameRate &&
               VSyncCount == other.VSyncCount &&
               Width == other.Width &&
               Height == other.Height &&
               FullScreenMode == other.FullScreenMode;

        public override bool Equals(object? obj) => obj is RenderSettingsSnapshot other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(QualityLevel, TargetFrameRate, VSyncCount, Width, Height, FullScreenMode);
    }

    public interface IRenderSettings
    {
        IReadOnlyList<string> QualityLevelNames { get; }
        int QualityLevel { get; set; }
        int TargetFrameRate { get; set; }
        int VSyncCount { get; set; }
        int ScreenWidth { get; }
        int ScreenHeight { get; }
        FullScreenMode FullScreenMode { get; }
        RenderSettingsSnapshot Capture();
        void SetResolution(int width, int height, FullScreenMode fullScreenMode);
        void Restore(RenderSettingsSnapshot snapshot);
    }

    public sealed class UnityRenderSettings : IRenderSettings
    {
        public static UnityRenderSettings Instance { get; } = new();

        private UnityRenderSettings()
        {
        }

        public IReadOnlyList<string> QualityLevelNames => QualitySettings.names;
        public int QualityLevel
        {
            get => QualitySettings.GetQualityLevel();
            set => QualitySettings.SetQualityLevel(value, applyExpensiveChanges: true);
        }
        public int TargetFrameRate
        {
            get => Application.targetFrameRate;
            set => Application.targetFrameRate = value;
        }
        public int VSyncCount
        {
            get => QualitySettings.vSyncCount;
            set => QualitySettings.vSyncCount = value;
        }
        public int ScreenWidth => Screen.width;
        public int ScreenHeight => Screen.height;
        public FullScreenMode FullScreenMode => Screen.fullScreenMode;

        public RenderSettingsSnapshot Capture() => new(
            QualityLevel,
            TargetFrameRate,
            VSyncCount,
            ScreenWidth,
            ScreenHeight,
            FullScreenMode);

        public void SetResolution(int width, int height, FullScreenMode fullScreenMode)
            => Screen.SetResolution(width, height, fullScreenMode);

        public void Restore(RenderSettingsSnapshot snapshot)
        {
            QualityLevel = snapshot.QualityLevel;
            VSyncCount = snapshot.VSyncCount;
            TargetFrameRate = snapshot.TargetFrameRate;
            SetResolution(snapshot.Width, snapshot.Height, snapshot.FullScreenMode);
        }
    }
}
