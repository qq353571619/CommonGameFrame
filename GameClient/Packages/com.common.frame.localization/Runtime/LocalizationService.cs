#nullable enable

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using Frame.Core;
using UnityEngine;

namespace Frame.Localization
{
    public sealed class LocalizationService : ILocalizationService
    {
        private const string DefaultLocale = "en";
        private const string PluralOneSuffix = ".one";
        private const string PluralOtherSuffix = ".other";

        private readonly IEventBus _events;
        private readonly Dictionary<string, Dictionary<string, string>> _catalogs = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _missingKeys = new(StringComparer.Ordinal);
        private ReadOnlyCollection<string> _fallbackLocales = Array.AsReadOnly(new[] { DefaultLocale });
        private string _currentLocale = DefaultLocale;
        private CultureInfo _currentCulture = CultureInfo.GetCultureInfo(DefaultLocale);

        public LocalizationService(IEventBus events)
            => _events = events ?? throw new ArgumentNullException(nameof(events));

        public string CurrentLocale => _currentLocale;
        public string FallbackLocale => _fallbackLocales[0];
        public IReadOnlyList<string> FallbackLocales => _fallbackLocales;
        public IReadOnlyCollection<string> AvailableLocales => _catalogs.Keys;

        public void SetFallbackLocale(string locale)
        {
            ValidateLocale(locale, nameof(locale));
            _fallbackLocales = Array.AsReadOnly(new[] { locale });
        }

        public void SetFallbackChain(params string[] fallbackLocales)
        {
            if (fallbackLocales == null)
                throw new ArgumentNullException(nameof(fallbackLocales));
            if (fallbackLocales.Length == 0)
                throw new ArgumentException("At least one fallback locale is required.", nameof(fallbackLocales));

            var chain = new List<string>(fallbackLocales.Length);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var locale in fallbackLocales)
            {
                if (string.IsNullOrWhiteSpace(locale))
                    throw new ArgumentException("Fallback locales cannot be null or blank.", nameof(fallbackLocales));
                if (seen.Add(locale))
                    chain.Add(locale);
            }
            _fallbackLocales = Array.AsReadOnly(chain.ToArray());
        }

        public void AddCatalog(LocalizationCatalog catalog)
        {
            if (catalog == null)
                throw new ArgumentNullException(nameof(catalog));
            if (string.IsNullOrWhiteSpace(catalog.Locale))
                throw new ArgumentException("Localization catalogs require a locale.", nameof(catalog));
            if (catalog.Entries == null)
                throw new ArgumentException("Localization catalogs require entries.", nameof(catalog));
            if (!_catalogs.TryGetValue(catalog.Locale, out var entries))
                _catalogs[catalog.Locale] = entries = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var entry in catalog.Entries)
            {
                if (entry == null || string.IsNullOrWhiteSpace(entry.Key))
                    continue;
                entries[entry.Key] = entry.Value ?? string.Empty;
            }
        }

        public void SetLocale(string locale)
        {
            ValidateLocale(locale, nameof(locale));
            if (!_catalogs.ContainsKey(locale))
            {
                var availableFallback = FindAvailableFallback();
                if (availableFallback == null)
                    throw new InvalidOperationException($"Locale '{locale}' is unavailable and none of the configured fallback locales are available.");
                locale = availableFallback;
            }
            if (string.Equals(_currentLocale, locale, StringComparison.OrdinalIgnoreCase))
                return;
            _currentLocale = locale;
            _currentCulture = ResolveCulture(locale);
            _missingKeys.Clear();
            _events.Publish(new LocaleChanged(locale));
        }

        public string Get(string key)
        {
            if (string.IsNullOrEmpty(key))
                return string.Empty;
            if (TryGetCurrentAndFallback(key, out var value))
                return value;
            if (_missingKeys.Add(key))
            {
                Debug.LogWarning($"Missing localization key '{key}' for locale '{_currentLocale}'.");
                _events.Publish(new LocalizationKeyMissing(_currentLocale, key));
            }
            return $"[missing:{key}]";
        }

        public string GetFormat(string key, params object[] arguments)
        {
            if (arguments == null)
                throw new ArgumentNullException(nameof(arguments));
            return string.Format(_currentCulture, Get(key), arguments);
        }

        public string GetPlural(string key, long count)
        {
            if (string.IsNullOrEmpty(key))
                return string.Empty;
            return Get(key + (count == 1L ? PluralOneSuffix : PluralOtherSuffix));
        }

        public string GetPluralFormat(string key, long count, params object[] arguments)
        {
            if (arguments == null)
                throw new ArgumentNullException(nameof(arguments));
            var value = GetPlural(key, count);
            if (arguments.Length == 0)
                return string.Format(_currentCulture, value, count);

            var formatArguments = new object[arguments.Length + 1];
            formatArguments[0] = count;
            Array.Copy(arguments, 0, formatArguments, 1, arguments.Length);
            return string.Format(_currentCulture, value, formatArguments);
        }

        private static void ValidateLocale(string locale, string parameterName)
        {
            if (string.IsNullOrWhiteSpace(locale))
                throw new ArgumentException("Locale is required.", parameterName);
        }

        private string? FindAvailableFallback()
        {
            for (var index = 0; index < _fallbackLocales.Count; index++)
            {
                var locale = _fallbackLocales[index];
                if (_catalogs.ContainsKey(locale))
                    return locale;
            }
            return null;
        }

        private bool TryGetCurrentAndFallback(string key, out string value)
        {
            if (TryGet(_currentLocale, key, out value))
                return true;
            for (var index = 0; index < _fallbackLocales.Count; index++)
            {
                var locale = _fallbackLocales[index];
                if (string.Equals(locale, _currentLocale, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (TryGet(locale, key, out value))
                    return true;
            }
            value = string.Empty;
            return false;
        }

        private bool TryGet(string locale, string key, out string value)
        {
            if (_catalogs.TryGetValue(locale, out var entries) && entries.TryGetValue(key, out var entry))
            {
                value = entry;
                return true;
            }
            value = string.Empty;
            return false;
        }

        private static CultureInfo ResolveCulture(string locale)
        {
            try
            {
                return CultureInfo.GetCultureInfo(locale);
            }
            catch (ArgumentException)
            {
                return CultureInfo.InvariantCulture;
            }
        }
    }
}
