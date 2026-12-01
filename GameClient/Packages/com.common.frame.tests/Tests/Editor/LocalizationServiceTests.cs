#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using Frame.Core;
using Frame.Localization;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Frame.Tests
{
    public sealed class LocalizationServiceTests
    {
        private EventBus _events = null!;
        private LocalizationService _service = null!;
        private readonly List<LocalizationCatalog> _catalogs = new();

        [SetUp]
        public void SetUp()
        {
            _events = new EventBus();
            _service = new LocalizationService(_events);
        }

        [TearDown]
        public void TearDown()
        {
            _events.Dispose();
            foreach (var catalog in _catalogs)
                Object.DestroyImmediate(catalog);
            _catalogs.Clear();
        }

        [Test]
        public void DefaultsToEnglishAndLookupPrefersCurrentLocale()
        {
            AddCatalog("en", ("greeting", "Hello"), ("fallback.only", "English fallback"));
            AddCatalog("fr", ("greeting", "Bonjour"));

            Assert.AreEqual("en", _service.CurrentLocale);
            Assert.AreEqual("en", _service.FallbackLocale);
            CollectionAssert.AreEqual(new[] { "en" }, _service.FallbackLocales);
            CollectionAssert.AreEquivalent(new[] { "en", "fr" }, _service.AvailableLocales);

            _service.SetLocale("fr");

            Assert.AreEqual("Bonjour", _service.Get("greeting"));
            Assert.AreEqual("English fallback", _service.Get("fallback.only"));
        }

        [Test]
        public void FallbackChainUsesOrderAndSkipsUnavailableLocales()
        {
            AddCatalog("ja");
            AddCatalog("fr-FR", ("ordered", "Français"));
            AddCatalog("de-DE", ("german.only", "Deutsch"));
            AddCatalog("en", ("last", "English"));
            _service.SetFallbackChain("missing", "fr-FR", "de-DE", "en");

            _service.SetLocale("ja");

            Assert.AreEqual("ja", _service.CurrentLocale);
            Assert.AreEqual("missing", _service.FallbackLocale);
            CollectionAssert.AreEqual(new[] { "missing", "fr-FR", "de-DE", "en" }, _service.FallbackLocales);
            Assert.AreEqual("Français", _service.Get("ordered"));
            Assert.AreEqual("Deutsch", _service.Get("german.only"));
            Assert.AreEqual("English", _service.Get("last"));
        }

        [Test]
        public void FallbackLocaleCanBeConfiguredBeforeItsCatalogExists()
        {
            _service.SetFallbackLocale("fr-FR");
            AddCatalog("en", ("greeting", "Hello"));
            AddCatalog("fr-FR", ("greeting", "Bonjour"));

            _service.SetLocale("de-DE");

            Assert.AreEqual("fr-FR", _service.CurrentLocale);
            Assert.AreEqual("fr-FR", _service.FallbackLocale);
            CollectionAssert.AreEqual(new[] { "fr-FR" }, _service.FallbackLocales);
            Assert.AreEqual("Bonjour", _service.Get("greeting"));
        }

        [Test]
        public void UnavailableLocaleThrowsWhenNoConfiguredFallbackIsAvailable()
        {
            AddCatalog("en", ("greeting", "Hello"));
            var changes = new List<LocaleChanged>();
            using var subscription = _events.Subscribe<LocaleChanged>(changes.Add);
            _service.SetFallbackChain("fr-FR", "de-DE");

            var exception = Assert.Throws<InvalidOperationException>(() => _service.SetLocale("ja"));

            StringAssert.Contains("ja", exception!.Message);
            Assert.AreEqual("en", _service.CurrentLocale);
            Assert.IsEmpty(changes);

            AddCatalog("ja", ("greeting", "こんにちは"));
            Assert.DoesNotThrow(() => _service.SetLocale("ja"));
            Assert.AreEqual("ja", _service.CurrentLocale);
        }

        [Test]
        public void LocaleSwitchingPublishesOnlyResolvedLocaleChanges()
        {
            AddCatalog("en", ("greeting", "Hello"));
            AddCatalog("fr", ("greeting", "Bonjour"));
            var changes = new List<LocaleChanged>();
            using var subscription = _events.Subscribe<LocaleChanged>(changes.Add);

            _service.SetLocale("fr");
            _service.SetLocale("fr");
            _service.SetLocale("FR");
            _service.SetLocale("unavailable");
            _service.SetLocale("unavailable");

            Assert.AreEqual("en", _service.CurrentLocale);
            Assert.AreEqual(2, changes.Count);
            Assert.AreEqual("fr", changes[0].Locale);
            Assert.AreEqual("en", changes[1].Locale);
        }

        [Test]
        public void MissingKeysWarnAndPublishOncePerLocale()
        {
            AddCatalog("en");
            AddCatalog("fr");
            var missing = new List<LocalizationKeyMissing>();
            using var subscription = _events.Subscribe<LocalizationKeyMissing>(missing.Add);

            _service.SetLocale("fr");
            LogAssert.Expect(LogType.Warning, "Missing localization key 'unknown' for locale 'fr'.");
            Assert.AreEqual("[missing:unknown]", _service.Get("unknown"));
            Assert.AreEqual("[missing:unknown]", _service.Get("unknown"));
            Assert.AreEqual(1, missing.Count);
            Assert.AreEqual("fr", missing[0].Locale);
            Assert.AreEqual("unknown", missing[0].Key);

            _service.SetLocale("en");
            LogAssert.Expect(LogType.Warning, "Missing localization key 'unknown' for locale 'en'.");
            Assert.AreEqual("[missing:unknown]", _service.Get("unknown"));
            Assert.AreEqual(2, missing.Count);
            Assert.AreEqual("en", missing[1].Locale);
            Assert.IsEmpty(_service.Get(string.Empty));
            Assert.IsEmpty(_service.Get(null!));
        }

        [Test]
        public void InvalidArgumentsAreRejectedWithoutChangingFallbackConfiguration()
        {
            Assert.Throws<ArgumentNullException>(() => new LocalizationService(null!));
            Assert.Throws<ArgumentNullException>(() => _service.AddCatalog(null!));
            Assert.Throws<ArgumentException>(() => _service.SetLocale(null!));
            Assert.Throws<ArgumentException>(() => _service.SetLocale(" \t"));

            _service.SetFallbackLocale("fr-FR");
            Assert.Throws<ArgumentException>(() => _service.SetFallbackLocale(null!));
            Assert.Throws<ArgumentException>(() => _service.SetFallbackLocale(string.Empty));
            Assert.Throws<ArgumentNullException>(() => _service.SetFallbackChain(null!));
            Assert.Throws<ArgumentException>(() => _service.SetFallbackChain());
            Assert.Throws<ArgumentException>(() => _service.SetFallbackChain(new[] { "de-DE", " " }));
            Assert.Throws<ArgumentException>(() => _service.SetFallbackChain(new[] { "de-DE", null! }));

            Assert.AreEqual("en", _service.CurrentLocale);
            Assert.AreEqual("fr-FR", _service.FallbackLocale);
            CollectionAssert.AreEqual(new[] { "fr-FR" }, _service.FallbackLocales);
            Assert.Throws<ArgumentNullException>(() => _service.GetFormat("key", null!));
            Assert.Throws<ArgumentNullException>(() => _service.GetPluralFormat("key", 1L, null!));
            Assert.IsEmpty(_service.GetPlural(null!, 1L));
            Assert.IsEmpty(_service.GetPlural(string.Empty, 1L));
        }

        [TestCase("")]
        [TestCase(" \t")]
        public void CatalogsRequireNonBlankLocaleNames(string locale)
        {
            var catalog = CreateCatalog(locale);

            var exception = Assert.Throws<ArgumentException>(() => _service.AddCatalog(catalog));

            Assert.AreEqual("catalog", exception!.ParamName);
        }

        [Test]
        public void CatalogsRequireAnEntryCollection()
        {
            var catalog = CreateCatalog("en");
            catalog.Entries = null!;

            var exception = Assert.Throws<ArgumentException>(() => _service.AddCatalog(catalog));

            Assert.AreEqual("catalog", exception!.ParamName);
        }

        [Test]
        public void FallbackChainDeduplicatesCaseInsensitivelyInFirstSeenOrder()
        {
            _service.SetFallbackChain("fr-FR", "fr-fr", "de-DE", "fr-FR");

            CollectionAssert.AreEqual(new[] { "fr-FR", "de-DE" }, _service.FallbackLocales);
        }

        [Test]
        public void GetFormatUsesTheActiveLocaleCulture()
        {
            AddCatalog("de-DE", ("amount", "Amount: {0:N2}"));
            AddCatalog("en-US", ("amount", "Amount: {0:N2}"));
            var originalCulture = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");

                _service.SetLocale("de-DE");
                Assert.AreEqual(
                    string.Format(CultureInfo.GetCultureInfo("de-DE"), "Amount: {0:N2}", 1234.5),
                    _service.GetFormat("amount", 1234.5));

                _service.SetLocale("en-US");
                Assert.AreEqual(
                    string.Format(CultureInfo.GetCultureInfo("en-US"), "Amount: {0:N2}", 1234.5),
                    _service.GetFormat("amount", 1234.5));
            }
            finally
            {
                CultureInfo.CurrentCulture = originalCulture;
            }
        }

        [TestCase("custom_locale")]
        [TestCase("custom/locale")]
        public void InvalidLocaleTagsUseInvariantFormatting(string locale)
        {
            AddCatalog(locale, ("amount", "Amount: {0:N2}"));
            var originalCulture = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");

                _service.SetLocale(locale);

                Assert.AreEqual("Amount: 1,234.50", _service.GetFormat("amount", 1234.5));
            }
            finally
            {
                CultureInfo.CurrentCulture = originalCulture;
            }
        }

        [TestCase(1L, "One item")]
        [TestCase(0L, "Other items")]
        [TestCase(2L, "Other items")]
        [TestCase(-1L, "Other items")]
        public void PluralSelectionUsesOnlyOneAndOther(long count, string expected)
        {
            AddCatalog("en", ("item.one", "One item"), ("item.other", "Other items"));
            ILocalizationService service = _service;
            service.SetLocale("en");

            Assert.AreEqual(expected, service.GetPlural("item", count));
        }

        [Test]
        public void PluralKeysUseTheSameLocaleFallbackChain()
        {
            AddCatalog("fr", ("item.other", "Autres éléments"));
            AddCatalog("en", ("item.one", "One item"), ("item.other", "Other items"));
            _service.SetFallbackLocale("en");

            _service.SetLocale("fr");

            Assert.AreEqual("One item", _service.GetPlural("item", 1L));
            Assert.AreEqual("Autres éléments", _service.GetPlural("item", 2L));
        }

        [Test]
        public void PluralFormatPrependsCountAndUsesLocaleCulture()
        {
            AddCatalog(
                "de-DE",
                ("coins.one", "{0} Münze für {1}"),
                ("coins.other", "{0:N0} Münzen für {1}"),
                ("total.other", "{0:N0}"));
            _service.SetLocale("de-DE");

            Assert.AreEqual("1 Münze für Spieler", _service.GetPluralFormat("coins", 1L, "Spieler"));
            Assert.AreEqual("1.234 Münzen für Spieler", _service.GetPluralFormat("coins", 1234L, "Spieler"));
            Assert.AreEqual("1.234", _service.GetPluralFormat("total", 1234L));
        }

        private void AddCatalog(string locale, params (string Key, string Value)[] entries)
            => _service.AddCatalog(CreateCatalog(locale, entries));

        private LocalizationCatalog CreateCatalog(string locale, params (string Key, string Value)[] entries)
        {
            var catalog = ScriptableObject.CreateInstance<LocalizationCatalog>();
            catalog.Locale = locale;
            catalog.Entries = new List<LocalizationCatalog.Entry>(entries.Length);
            foreach (var entry in entries)
                catalog.Entries.Add(new LocalizationCatalog.Entry { Key = entry.Key, Value = entry.Value });
            _catalogs.Add(catalog);
            return catalog;
        }
    }
}
