#nullable enable

using System;
using System.Globalization;
using System.Linq;

namespace Frame.Resources
{
    /// <summary>
    /// 语义化版本号（major.minor.patch）。值类型且不可变，可安全地跨线程传递与用作字典键。
    /// </summary>
    /// <remarks>
    /// 只支持三段式而不支持 <c>1.2.3-beta</c> 这类预发布标记：清单里的预发布语义由
    /// <see cref="ResourceVersionManifest.BuildNumber"/> 与 <see cref="ResourceVersionManifest.Revision"/> 承担，
    /// 版本号保持纯粹的可比较性，解析逻辑才不会随着各种后缀写法膨胀。
    /// </remarks>
    public readonly struct ResourceVersion : IComparable<ResourceVersion>, IEquatable<ResourceVersion>
    {
        /// <summary>构造版本号。</summary>
        /// <param name="major">主版本号，不能为负。</param>
        /// <param name="minor">次版本号，不能为负。</param>
        /// <param name="patch">修订号，不能为负。</param>
        /// <exception cref="ArgumentOutOfRangeException">任一字段为负数时抛出。</exception>
        public ResourceVersion(int major, int minor, int patch)
        {
            if (major < 0 || minor < 0 || patch < 0)
                throw new ArgumentOutOfRangeException(nameof(major), "Resource version components cannot be negative.");
            Major = major;
            Minor = minor;
            Patch = patch;
        }

        /// <summary>主版本号。不兼容变更时递增。</summary>
        public int Major { get; }
        /// <summary>次版本号。向后兼容的功能新增时递增。</summary>
        public int Minor { get; }
        /// <summary>修订号。向后兼容的问题修复时递增。</summary>
        public int Patch { get; }

        /// <summary>
        /// 尝试解析 <c>major.minor.patch</c> 格式的字符串。
        /// </summary>
        /// <param name="value">待解析的字符串，可为 null。</param>
        /// <param name="version">解析成功时输出结果，失败时为 default。</param>
        /// <returns>解析成功时为 true。</returns>
        /// <remarks>
        /// 刻意比 <c>int.Parse</c> 严格得多：
        /// 拒绝前导零（<c>01</c>）是为了避免「同一个版本有两种字符串写法」导致字典键与幂等判断失效；
        /// 限制单段 10 字符是为了在溢出 int 之前就判定失败，而不是依赖溢出检查；
        /// 用 <c>NumberStyles.None</c> 拒绝正负号、千分位与空白。
        /// 这些限制都只是解析规则，不影响既有数据的兼容性——清单里的版本号本来就由构建工具生成。
        /// </remarks>
        public static bool TryParse(string? value, out ResourceVersion version)
        {
            // 失败时把 out 参数显式置为 default：调用方即使在返回 false 的分支里误用，也不会拿到上次的残留值。
            version = default;
            if (string.IsNullOrEmpty(value))
                return false;
            var parts = value.Split('.');
            // 一次遍历同时完成格式检查与可解析性检查，避免后面再重复解析一遍。
            if (parts.Length != 3 || parts.Any(part =>
                    part.Length == 0 || part.Length > 10 || part[0] == '0' && part.Length > 1 ||
                    !int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out _)))
                return false;
            if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major) ||
                !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minor) ||
                !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var patch))
                return false;
            version = new ResourceVersion(major, minor, patch);
            return true;
        }

        /// <summary>按 major → minor → patch 的顺序比较。</summary>
        /// <param name="other">对比对象。</param>
        /// <returns>负数表示更小，0 表示相等，正数表示更大。</returns>
        public int CompareTo(ResourceVersion other)
        {
            var major = Major.CompareTo(other.Major);
            if (major != 0)
                return major;
            var minor = Minor.CompareTo(other.Minor);
            return minor != 0 ? minor : Patch.CompareTo(other.Patch);
        }

        /// <summary>值相等比较。</summary>
        /// <param name="other">对比对象。</param>
        /// <returns>三段全部相等时返回 true。</returns>
        public bool Equals(ResourceVersion other) => Major == other.Major && Minor == other.Minor && Patch == other.Patch;

        /// <summary>与任意对象比较。非 <see cref="ResourceVersion"/> 一律返回 false。</summary>
        /// <param name="obj">对比对象，可为 null。</param>
        /// <returns>类型一致且值相等时返回 true。</returns>
        public override bool Equals(object? obj) => obj is ResourceVersion other && Equals(other);

        /// <summary>基于三段计算的哈希码，与 <see cref="Equals(ResourceVersion)"/> 保持一致。</summary>
        /// <returns>哈希码。</returns>
        /// <remarks>
        /// 手写异或容易产生碰撞，这里用 <see cref="HashCode.Combine"/> 打散；
        /// 由于该类会被用作字典键，哈希质量直接影响热更状态查询的性能。
        /// </remarks>
        public override int GetHashCode() => HashCode.Combine(Major, Minor, Patch);

        /// <summary>输出 <c>major.minor.patch</c> 格式。该格式必须能被 <see cref="TryParse"/> 反向解析。</summary>
        /// <returns>版本字符串。</returns>
        public override string ToString() => $"{Major}.{Minor}.{Patch}";

        /// <summary>大于比较。</summary>
        /// <param name="left">左操作数。</param>
        /// <param name="right">右操作数。</param>
        /// <returns>左侧更大时为 true。</returns>
        public static bool operator >(ResourceVersion left, ResourceVersion right) => left.CompareTo(right) > 0;
        /// <summary>小于比较。</summary>
        /// <param name="left">左操作数。</param>
        /// <param name="right">右操作数。</param>
        /// <returns>左侧更小时为 true。</returns>
        public static bool operator <(ResourceVersion left, ResourceVersion right) => left.CompareTo(right) < 0;
        /// <summary>大于等于比较。</summary>
        /// <param name="left">左操作数。</param>
        /// <param name="right">右操作数。</param>
        /// <returns>左侧不小于右侧时为 true。</returns>
        public static bool operator >=(ResourceVersion left, ResourceVersion right) => left.CompareTo(right) >= 0;
        /// <summary>小于等于比较。</summary>
        /// <param name="left">左操作数。</param>
        /// <param name="right">右操作数。</param>
        /// <returns>左侧不大于右侧时为 true。</returns>
        public static bool operator <=(ResourceVersion left, ResourceVersion right) => left.CompareTo(right) <= 0;
    }
}
