#nullable enable

using System;
using System.IO;

namespace Game.Client
{
    [Serializable]
    public sealed class SampleProfile
    {
        public long Coins;
        public long TotalEarned;

        public void Validate()
        {
            if (Coins < 0)
                throw new InvalidDataException("The sample profile cannot contain a negative coin balance.");
            if (TotalEarned < 0)
                throw new InvalidDataException("The sample profile cannot contain a negative lifetime earnings value.");
        }
    }
}
