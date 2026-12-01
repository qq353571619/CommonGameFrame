#nullable enable

using System;
using System.Collections.Generic;

namespace Frame.Rendering
{
    public readonly struct QualityPreset
    {
        public QualityPreset(int qualityLevel, int targetFrameRate, int vSyncCount)
        {
            QualityLevel = qualityLevel;
            TargetFrameRate = targetFrameRate;
            VSyncCount = vSyncCount;
        }

        public int QualityLevel { get; }
        public int TargetFrameRate { get; }
        public int VSyncCount { get; }
    }

    public interface IQualityPresetResolver
    {
        QualityPreset Resolve(RenderPreset preset, IReadOnlyList<string> qualityLevelNames);
    }

    public sealed class DefaultQualityPresetResolver : IQualityPresetResolver
    {
        public static DefaultQualityPresetResolver Instance { get; } = new();

        private DefaultQualityPresetResolver()
        {
        }

        public QualityPreset Resolve(RenderPreset preset, IReadOnlyList<string> qualityLevelNames)
        {
            if (qualityLevelNames == null)
                throw new ArgumentNullException(nameof(qualityLevelNames));
            if (qualityLevelNames.Count == 0)
                throw new InvalidOperationException("At least one quality level is required.");
            if (!Enum.IsDefined(typeof(RenderPreset), preset))
                throw new ArgumentOutOfRangeException(nameof(preset));

            var lastLevel = qualityLevelNames.Count - 1;
            var qualityLevel = preset switch
            {
                RenderPreset.DesktopHigh => FindQualityLevel(
                    qualityLevelNames, new[] { "desktop", "pc" }, new[] { "ultra", "high" }, lastLevel),
                RenderPreset.DesktopBalanced => FindQualityLevel(
                    qualityLevelNames, new[] { "desktop", "pc" }, new[] { "balanced", "medium" }, lastLevel),
                RenderPreset.MobileBalanced => FindQualityLevel(
                    qualityLevelNames, new[] { "mobile" }, new[] { "balanced", "medium", "mobile" }, Math.Min(2, lastLevel)),
                RenderPreset.MobilePerformance => FindQualityLevel(
                    qualityLevelNames, new[] { "mobile" }, new[] { "performance", "low" }, 0),
                _ => throw new ArgumentOutOfRangeException(nameof(preset))
            };

            return preset switch
            {
                RenderPreset.DesktopHigh => new QualityPreset(qualityLevel, targetFrameRate: -1, vSyncCount: 1),
                RenderPreset.DesktopBalanced => new QualityPreset(qualityLevel, targetFrameRate: 60, vSyncCount: 0),
                RenderPreset.MobileBalanced => new QualityPreset(qualityLevel, targetFrameRate: 60, vSyncCount: 0),
                RenderPreset.MobilePerformance => new QualityPreset(qualityLevel, targetFrameRate: 30, vSyncCount: 0),
                _ => throw new ArgumentOutOfRangeException(nameof(preset))
            };
        }

        private static int FindQualityLevel(
            IReadOnlyList<string> names, string[] platformTokens, string[] qualityTokens, int fallback)
        {
            for (var qualityIndex = 0; qualityIndex < qualityTokens.Length; qualityIndex++)
            {
                for (var platformIndex = 0; platformIndex < platformTokens.Length; platformIndex++)
                {
                    var match = FindIndex(names, qualityTokens[qualityIndex], platformTokens[platformIndex]);
                    if (match >= 0)
                        return match;
                }

                var platformMatch = FindIndex(names, platformTokens);
                if (platformMatch >= 0)
                    return platformMatch;

                var qualityMatch = FindIndex(names, qualityTokens[qualityIndex]);
                if (qualityMatch >= 0)
                    return qualityMatch;
            }

            return Math.Clamp(fallback, 0, names.Count - 1);
        }

        private static int FindIndex(IReadOnlyList<string> names, params string[] tokens)
        {
            for (var index = 0; index < names.Count; index++)
            {
                var name = names[index];
                if (string.IsNullOrEmpty(name))
                    continue;
                var matches = true;
                foreach (var token in tokens)
                {
                    if (name.Contains(token, StringComparison.OrdinalIgnoreCase))
                        continue;
                    matches = false;
                    break;
                }
                if (matches)
                    return index;
            }
            return -1;
        }
    }
}
