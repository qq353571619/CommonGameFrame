#nullable enable

using System;
using System.Globalization;
using System.Linq;

namespace Frame.Resources
{
    public readonly struct ResourceVersion : IComparable<ResourceVersion>, IEquatable<ResourceVersion>
    {
        public ResourceVersion(int major, int minor, int patch)
        {
            if (major < 0 || minor < 0 || patch < 0)
                throw new ArgumentOutOfRangeException(nameof(major), "Resource version components cannot be negative.");
            Major = major;
            Minor = minor;
            Patch = patch;
        }

        public int Major { get; }
        public int Minor { get; }
        public int Patch { get; }

        public static bool TryParse(string? value, out ResourceVersion version)
        {
            version = default;
            if (string.IsNullOrEmpty(value))
                return false;
            var parts = value.Split('.');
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

        public int CompareTo(ResourceVersion other)
        {
            var major = Major.CompareTo(other.Major);
            if (major != 0)
                return major;
            var minor = Minor.CompareTo(other.Minor);
            return minor != 0 ? minor : Patch.CompareTo(other.Patch);
        }

        public bool Equals(ResourceVersion other) => Major == other.Major && Minor == other.Minor && Patch == other.Patch;

        public override bool Equals(object? obj) => obj is ResourceVersion other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(Major, Minor, Patch);

        public override string ToString() => $"{Major}.{Minor}.{Patch}";

        public static bool operator >(ResourceVersion left, ResourceVersion right) => left.CompareTo(right) > 0;
        public static bool operator <(ResourceVersion left, ResourceVersion right) => left.CompareTo(right) < 0;
        public static bool operator >=(ResourceVersion left, ResourceVersion right) => left.CompareTo(right) >= 0;
        public static bool operator <=(ResourceVersion left, ResourceVersion right) => left.CompareTo(right) <= 0;
    }
}
