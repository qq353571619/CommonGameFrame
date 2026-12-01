#nullable enable

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using Frame.Core;
using UnityEngine;

namespace Frame.Localization
{
    /// <summary>
    /// 本地化服务默认实现。维护「语言 → 词条字典」的多级索引，按当前语言与回退链取词。
    /// </summary>
    /// <remarks>
    /// 语言标识用 <see cref="StringComparer.OrdinalIgnoreCase"/> 建索引，因此 <c>zh-Hans</c> 与 <c>ZH-hans</c>
    /// 指向同一份词条；词条键则用 Ordinal 区分大小写，避免不同命名风格的键被误合并。
    /// <para>
    /// 回退链的查找顺序是：当前语言 → 回退链中第一个可用的语言 → … → 全部落空时返回占位符。
    /// 回退链允许包含尚未加载的语言，这类项在查找时自动跳过，不会抛异常。
    /// </para>
    /// <para>
    /// 格式化统一使用「当前语言对应的 <see cref="CultureInfo"/>」，而不是系统区域设置；
    /// 这样切换语言后数字与日期的分隔符也会随之改变，符合玩家对语言的预期。
    /// </para>
    /// <para>
    /// 复数规则只实现 one/other 两分支，未覆盖完整 CLDR。原因是本项目目标语言 en 与 zh-Hans
    /// 都只需区分 1 与非 1；完整 CLDR 要为每种语言维护复数类别表，收益不足以抵消复杂度。
    /// </para>
    /// </remarks>
    public sealed class LocalizationService : ILocalizationService
    {
        /// <summary>默认语言，也是默认回退链的唯一成员。</summary>
        private const string DefaultLocale = "en";

        /// <summary>单数形式的键后缀。</summary>
        private const string PluralOneSuffix = ".one";

        /// <summary>复数形式的键后缀。</summary>
        private const string PluralOtherSuffix = ".other";

        /// <summary>事件总线。</summary>
        private readonly IEventBus _events;

        /// <summary>语言 →（键 → 文本）。外层忽略大小写，内层区分大小写。</summary>
        private readonly Dictionary<string, Dictionary<string, string>> _catalogs = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>已上报过缺失的键集合，用于去重，避免同一缺失每帧刷日志。</summary>
        private readonly HashSet<string> _missingKeys = new(StringComparer.Ordinal);

        /// <summary>回退链。用只读集合包装，防止外部绕过校验直接修改。</summary>
        private ReadOnlyCollection<string> _fallbackLocales = Array.AsReadOnly(new[] { DefaultLocale });

        /// <summary>当前语言标识。</summary>
        private string _currentLocale = DefaultLocale;

        /// <summary>当前语言对应的文化信息，用于格式化。</summary>
        private CultureInfo _currentCulture = CultureInfo.GetCultureInfo(DefaultLocale);

        /// <summary>创建本地化服务。</summary>
        /// <param name="events">事件总线，不能为 null。</param>
        /// <exception cref="ArgumentNullException"><paramref name="events"/> 为 null。</exception>
        public LocalizationService(IEventBus events)
            => _events = events ?? throw new ArgumentNullException(nameof(events));

        /// <summary>当前语言标识。</summary>
        public string CurrentLocale => _currentLocale;

        /// <summary>首选回退语言。回退链保证至少一项，因此可以直接取下标 0。</summary>
        public string FallbackLocale => _fallbackLocales[0];

        /// <summary>完整回退链。</summary>
        public IReadOnlyList<string> FallbackLocales => _fallbackLocales;

        /// <summary>已加载词条的语言集合。</summary>
        public IReadOnlyCollection<string> AvailableLocales => _catalogs.Keys;

        /// <summary>把回退链替换为单一语言。</summary>
        /// <param name="locale">唯一回退语言。</param>
        /// <exception cref="ArgumentException">语言标识为空白。</exception>
        public void SetFallbackLocale(string locale)
        {
            ValidateLocale(locale, nameof(locale));
            _fallbackLocales = Array.AsReadOnly(new[] { locale });
        }

        /// <summary>替换回退链，按传入顺序去重后生效。</summary>
        /// <param name="fallbackLocales">回退语言列表。</param>
        /// <exception cref="ArgumentNullException">列表为 null。</exception>
        /// <exception cref="ArgumentException">列表为空或含空白项。</exception>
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

                // 去重但保留首次出现的原始写法，避免把 "en-US" 改成 "EN-us" 影响展示。
                if (seen.Add(locale))
                    chain.Add(locale);
            }
            _fallbackLocales = Array.AsReadOnly(chain.ToArray());
        }

        /// <summary>合并一份词条资产；同语言下同键以本次为准。</summary>
        /// <param name="catalog">词条资产。</param>
        /// <exception cref="ArgumentNullException">资产为 null。</exception>
        /// <exception cref="ArgumentException">资产缺少语言标识或词条列表。</exception>
        public void AddCatalog(LocalizationCatalog catalog)
        {
            if (catalog == null)
                throw new ArgumentNullException(nameof(catalog));
            if (string.IsNullOrWhiteSpace(catalog.Locale))
                throw new ArgumentException("Localization catalogs require a locale.", nameof(catalog));
            if (catalog.Entries == null)
                throw new ArgumentException("Localization catalogs require entries.", nameof(catalog));

            // 同一语言可能有多个资产（如基础包 + 活动包），合并到同一个字典而不是覆盖整个语言。
            if (!_catalogs.TryGetValue(catalog.Locale, out var entries))
                _catalogs[catalog.Locale] = entries = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var entry in catalog.Entries)
            {
                // 跳过空条目与空键：这类数据通常是编辑器里误留的占位行。
                if (entry == null || string.IsNullOrWhiteSpace(entry.Key))
                    continue;

                // Value 为 null 时按空字符串处理，避免运行期 NullReferenceException。
                entries[entry.Key] = entry.Value ?? string.Empty;
            }
        }

        /// <summary>切换当前语言；目标语言不可用时退回回退链中第一个已加载的语言。</summary>
        /// <param name="locale">期望语言。</param>
        /// <exception cref="ArgumentException">语言标识为空白。</exception>
        /// <exception cref="InvalidOperationException">目标语言与所有回退语言都未加载。</exception>
        public void SetLocale(string locale)
        {
            ValidateLocale(locale, nameof(locale));

            // 目标语言没有词条：尝试回退链，仍找不到就明确失败，而不是让界面静默变空。
            if (!_catalogs.ContainsKey(locale))
            {
                var availableFallback = FindAvailableFallback();
                if (availableFallback == null)
                    throw new InvalidOperationException($"Locale '{locale}' is unavailable and none of the configured fallback locales are available.");
                locale = availableFallback;
            }

            // 相同语言不重复处理：避免无意义的事件与缺失表清空。
            if (string.Equals(_currentLocale, locale, StringComparison.OrdinalIgnoreCase))
                return;

            _currentLocale = locale;

            // 文化信息与语言同步切换，保证格式化用的分隔符、日期格式一起变化。
            _currentCulture = ResolveCulture(locale);

            // 新语言需要重新上报缺失键，否则上一轮的去重会压掉本轮告警。
            _missingKeys.Clear();
            _events.Publish(new LocaleChanged(locale));
        }

        /// <summary>取词：当前语言 → 回退链 → 缺失占位。</summary>
        /// <param name="key">词条键。</param>
        /// <returns>本地化文本；缺失时为 <c>[missing:key]</c>。</returns>
        public string Get(string key)
        {
            // 空键直接返回空串：调用方通常是在拼可选文案，不该因此触发缺失告警。
            if (string.IsNullOrEmpty(key))
                return string.Empty;

            if (TryGetCurrentAndFallback(key, out var value))
                return value;

            // 每个键在当前语言下只告警一次，避免 UI 每帧刷新把日志刷爆。
            if (_missingKeys.Add(key))
            {
                Debug.LogWarning($"Missing localization key '{key}' for locale '{_currentLocale}'.");
                _events.Publish(new LocalizationKeyMissing(_currentLocale, key));
            }
            return $"[missing:{key}]";
        }

        /// <summary>取词并按当前语言的文化规则格式化。</summary>
        /// <param name="key">词条键。</param>
        /// <param name="arguments">格式化参数。</param>
        /// <returns>格式化后的文本。</returns>
        /// <exception cref="ArgumentNullException">参数数组为 null。</exception>
        public string GetFormat(string key, params object[] arguments)
        {
            if (arguments == null)
                throw new ArgumentNullException(nameof(arguments));

            // 用当前语言的文化而非系统文化：切到英文后小数点和千分位也应变成英文习惯。
            return string.Format(_currentCulture, Get(key), arguments);
        }

        /// <summary>按数量选择 <c>.one</c> 或 <c>.other</c> 词条。</summary>
        /// <param name="key">词条键前缀。</param>
        /// <param name="count">数量。</param>
        /// <returns>对应形式的文本。</returns>
        public string GetPlural(string key, long count)
        {
            if (string.IsNullOrEmpty(key))
                return string.Empty;

            // 只区分 1 与其余：这是简化实现，不支持俄语等需要 few/many 的语言。
            return Get(key + (count == 1L ? PluralOneSuffix : PluralOtherSuffix));
        }

        /// <summary>按数量选择词条，并把数量作为 <c>{0}</c> 参与格式化。</summary>
        /// <param name="key">词条键前缀。</param>
        /// <param name="count">数量。</param>
        /// <param name="arguments">附加参数，会整体后移一位。</param>
        /// <returns>格式化后的文本。</returns>
        /// <exception cref="ArgumentNullException">参数数组为 null。</exception>
        public string GetPluralFormat(string key, long count, params object[] arguments)
        {
            if (arguments == null)
                throw new ArgumentNullException(nameof(arguments));
            var value = GetPlural(key, count);

            // 无附加参数时直接以 count 填充 {0}，省去一次数组分配。
            if (arguments.Length == 0)
                return string.Format(_currentCulture, value, count);

            // 有附加参数时构造新数组，把 count 放在首位，保证模板里的 {0} 始终是数量。
            var formatArguments = new object[arguments.Length + 1];
            formatArguments[0] = count;
            Array.Copy(arguments, 0, formatArguments, 1, arguments.Length);
            return string.Format(_currentCulture, value, formatArguments);
        }

        /// <summary>校验语言标识非空白。</summary>
        /// <param name="locale">待校验的语言标识。</param>
        /// <param name="parameterName">参数名，用于异常信息。</param>
        /// <exception cref="ArgumentException">语言标识为空白。</exception>
        private static void ValidateLocale(string locale, string parameterName)
        {
            if (string.IsNullOrWhiteSpace(locale))
                throw new ArgumentException("Locale is required.", parameterName);
        }

        /// <summary>在回退链中找第一个已加载的语言。</summary>
        /// <returns>可用的回退语言；没有则返回 null。</returns>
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

        /// <summary>先查当前语言，再按顺序查回退链。</summary>
        /// <param name="key">词条键。</param>
        /// <param name="value">命中的文本。</param>
        /// <returns>是否命中。</returns>
        private bool TryGetCurrentAndFallback(string key, out string value)
        {
            if (TryGet(_currentLocale, key, out value))
                return true;

            for (var index = 0; index < _fallbackLocales.Count; index++)
            {
                var locale = _fallbackLocales[index];

                // 回退链里可能重复包含当前语言，跳过避免重复查同一个字典。
                if (string.Equals(locale, _currentLocale, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (TryGet(locale, key, out value))
                    return true;
            }
            value = string.Empty;
            return false;
        }

        /// <summary>在指定语言的字典里查词条。</summary>
        /// <param name="locale">语言标识。</param>
        /// <param name="key">词条键。</param>
        /// <param name="value">命中的文本。</param>
        /// <returns>是否命中。</returns>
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

        /// <summary>把语言标识解析为文化信息；无法识别时退回不变文化。</summary>
        /// <param name="locale">语言标识。</param>
        /// <returns>对应的文化信息。</returns>
        private static CultureInfo ResolveCulture(string locale)
        {
            try
            {
                return CultureInfo.GetCultureInfo(locale);
            }
            catch (ArgumentException)
            {
                // 自定义语言标识（如 "xx-test"）不在 ICU 数据里，用不变文化保证格式化不崩。
                return CultureInfo.InvariantCulture;
            }
        }
    }
}
