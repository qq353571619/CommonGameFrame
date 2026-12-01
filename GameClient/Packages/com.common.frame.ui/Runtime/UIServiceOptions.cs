#nullable enable

using System;

namespace Frame.UI
{
    public sealed class UIServiceOptions
    {
        public int CapacityPerKey = 8;
        public int MaxIdleInstances = 128;
        public TimeSpan? IdleExpiration = TimeSpan.FromMinutes(5);

        internal void Validate()
        {
            if (CapacityPerKey < 1)
                throw new ArgumentOutOfRangeException(nameof(CapacityPerKey), CapacityPerKey, "CapacityPerKey must be at least 1.");
            if (MaxIdleInstances < 1)
                throw new ArgumentOutOfRangeException(nameof(MaxIdleInstances), MaxIdleInstances, "MaxIdleInstances must be at least 1.");
            if (IdleExpiration < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(IdleExpiration), IdleExpiration, "IdleExpiration cannot be negative.");
        }

        internal UIServiceOptions Clone()
            => new()
            {
                CapacityPerKey = CapacityPerKey,
                MaxIdleInstances = MaxIdleInstances,
                IdleExpiration = IdleExpiration
            };
    }
}
