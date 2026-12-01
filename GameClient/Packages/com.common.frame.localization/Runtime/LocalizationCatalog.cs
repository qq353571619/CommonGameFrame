#nullable enable

using System;
using System.Collections.Generic;
using UnityEngine;

namespace Frame.Localization
{
    [CreateAssetMenu(menuName = "Common Frame/Localization Catalog", fileName = "LocalizationCatalog")]
    public sealed class LocalizationCatalog : ScriptableObject
    {
        public string Locale = "en";
        public List<Entry> Entries = new();

        [Serializable]
        public sealed class Entry
        {
            public string Key = string.Empty;
            public string Value = string.Empty;
        }
    }

    public interface ILocalizationService
    {
        string CurrentLocale { get; }
        string FallbackLocale { get; }
        IReadOnlyList<string> FallbackLocales { get; }
        IReadOnlyCollection<string> AvailableLocales { get; }

        /// <summary>Replaces the fallback chain with a single locale.</summary>
        void SetFallbackLocale(string locale);

        /// <summary>Replaces the ordered fallback chain; unavailable locales are skipped during lookup.</summary>
        void SetFallbackChain(params string[] fallbackLocales);

        /// <summary>Selects an available locale or fallback, and throws when neither is available.</summary>
        void SetLocale(string locale);
        void AddCatalog(LocalizationCatalog catalog);
        string Get(string key);
        string GetFormat(string key, params object[] arguments);

        /// <summary>Uses key.one for count 1 and key.other otherwise; this is not full CLDR plural support.</summary>
        string GetPlural(string key, long count);

        /// <summary>Formats a plural value with count as {0} and the active locale's culture.</summary>
        string GetPluralFormat(string key, long count, params object[] arguments);
    }

    public readonly struct LocaleChanged
    {
        public LocaleChanged(string locale) => Locale = locale;
        public string Locale { get; }
    }

    public readonly struct LocalizationKeyMissing
    {
        public LocalizationKeyMissing(string locale, string key)
        {
            Locale = locale;
            Key = key;
        }
        public string Locale { get; }
        public string Key { get; }
    }
}
