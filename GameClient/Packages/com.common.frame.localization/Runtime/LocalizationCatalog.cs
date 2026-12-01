#nullable enable

using System;
using System.Collections.Generic;
using UnityEngine;

namespace Frame.Localization
{
    /// <summary>
    /// 本地化词条资产。一个资产对应一种语言，内部保存「键 → 文本」的扁平列表，方便在 Inspector 里直接编辑。
    /// </summary>
    /// <remarks>
    /// 用 List 而非 Dictionary 存条目，是因为 ScriptableObject 需要 Unity 可序列化的容器；
    /// 运行时由 <see cref="LocalizationService.AddCatalog"/> 转成字典并做键冲突覆盖。
    /// </remarks>
    [CreateAssetMenu(menuName = "Common Frame/Localization Catalog", fileName = "LocalizationCatalog")]
    public sealed class LocalizationCatalog : ScriptableObject
    {
        /// <summary>该资产对应的语言标识，如 <c>en</c>、<c>zh-Hans</c>。</summary>
        public string Locale = "en";

        /// <summary>词条列表。允许重复键，加载时后出现的会覆盖先出现的。</summary>
        public List<Entry> Entries = new();

        /// <summary>单条词条：键与文本。</summary>
        [Serializable]
        public sealed class Entry
        {
            /// <summary>词条键，运行时查找依据。</summary>
            public string Key = string.Empty;

            /// <summary>词条文本；允许为空字符串（表示有意留空）。</summary>
            public string Value = string.Empty;
        }
    }

    /// <summary>
    /// 本地化服务。管理多语言词条、当前语言、回退链，并提供普通/格式化/复数三类取词接口。
    /// </summary>
    /// <remarks>
    /// 查找顺序固定：当前语言 → 回退链（按配置顺序）→ 缺失占位。
    /// 回退链让「只翻译了部分键」的语言仍能显示完整界面，而不是满屏 <c>[missing:key]</c>。
    /// <para>
    /// 语言标识比较忽略大小写（<c>en-US</c> 与 <c>EN-us</c> 视为同一语言），
    /// 但词条键区分大小写，避免 <c>ui.Title</c> 与 <c>ui.title</c> 被悄悄合并。
    /// </para>
    /// </remarks>
    public interface ILocalizationService
    {
        /// <summary>当前语言标识。</summary>
        string CurrentLocale { get; }

        /// <summary>回退链的第一项，即首选回退语言。</summary>
        string FallbackLocale { get; }

        /// <summary>完整回退链，按查找优先级排列。</summary>
        IReadOnlyList<string> FallbackLocales { get; }

        /// <summary>已加载词条资产的全部语言标识。</summary>
        IReadOnlyCollection<string> AvailableLocales { get; }

        /// <summary>Replaces the fallback chain with a single locale.</summary>
        /// <remarks>等价于把回退链收缩为单一语言；传空或空白会抛 <see cref="ArgumentException"/>。</remarks>
        /// <param name="locale">新的唯一回退语言。</param>
        void SetFallbackLocale(string locale);

        /// <summary>Replaces the ordered fallback chain; unavailable locales are skipped during lookup.</summary>
        /// <remarks>
        /// 传入的顺序即查找优先级。重复项会按忽略大小写去重并保留首次出现的写法；
        /// 某个语言尚未加载词条时不会报错，只是查找阶段自动跳过。
        /// </remarks>
        /// <param name="fallbackLocales">回退语言列表，至少一项。</param>
        void SetFallbackChain(params string[] fallbackLocales);

        /// <summary>Selects an available locale or fallback, and throws when neither is available.</summary>
        /// <remarks>切换成功后会清空缺失键去重表，使新语言下的缺失告警可以重新上报。</remarks>
        /// <param name="locale">期望切换到的语言。</param>
        void SetLocale(string locale);

        /// <summary>追加词条资产；同语言同键以新资产为准。</summary>
        /// <param name="catalog">要加载的资产。</param>
        void AddCatalog(LocalizationCatalog catalog);

        /// <summary>取词。缺失时返回 <c>[missing:key]</c> 并上报一次告警。</summary>
        /// <param name="key">词条键。</param>
        /// <returns>本地化文本。</returns>
        string Get(string key);

        /// <summary>取词并按当前语言的文化规则格式化。</summary>
        /// <param name="key">词条键。</param>
        /// <param name="arguments">格式化参数。</param>
        /// <returns>格式化后的文本。</returns>
        string GetFormat(string key, params object[] arguments);

        /// <summary>Uses key.one for count 1 and key.other otherwise; this is not full CLDR plural support.</summary>
        /// <remarks>
        /// 只区分「1」与「非 1」两种形式，不处理俄语、阿拉伯语等多复数类别的语言。
        /// 这是有意的取舍：目标语言为 en 与 zh-Hans 时该规则已足够，完整 CLDR 需要每种语言一张规则表。
        /// </remarks>
        /// <param name="key">词条键前缀，不含 <c>.one</c>/<c>.other</c> 后缀。</param>
        /// <param name="count">数量。</param>
        /// <returns>对应形式的文本。</returns>
        string GetPlural(string key, long count);

        /// <summary>Formats a plural value with count as {0} and the active locale's culture.</summary>
        /// <remarks>无论调用方传不传参数，数量都会占据 <c>{0}</c>，其余参数依次后移。</remarks>
        /// <param name="key">词条键前缀。</param>
        /// <param name="count">数量。</param>
        /// <param name="arguments">附加格式化参数。</param>
        /// <returns>格式化后的文本。</returns>
        string GetPluralFormat(string key, long count, params object[] arguments);
    }

    /// <summary>当前语言变更事件。订阅方据此刷新界面文本。</summary>
    public readonly struct LocaleChanged
    {
        /// <summary>构造事件。</summary>
        /// <param name="locale">新的语言标识。</param>
        public LocaleChanged(string locale) => Locale = locale;

        /// <summary>新的语言标识。</summary>
        public string Locale { get; }
    }

    /// <summary>词条缺失事件。用于收集未翻译的键，而不是让玩家直接看到占位符。</summary>
    public readonly struct LocalizationKeyMissing
    {
        /// <summary>构造事件。</summary>
        /// <param name="locale">发生缺失的语言。</param>
        /// <param name="key">缺失的键。</param>
        public LocalizationKeyMissing(string locale, string key)
        {
            Locale = locale;
            Key = key;
        }

        /// <summary>发生缺失的语言。</summary>
        public string Locale { get; }

        /// <summary>缺失的键。</summary>
        public string Key { get; }
    }
}
