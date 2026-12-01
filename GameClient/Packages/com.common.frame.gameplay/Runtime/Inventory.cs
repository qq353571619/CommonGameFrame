#nullable enable

using System;
using System.Collections.Generic;

namespace Frame.Gameplay
{
    public readonly struct InventoryEntry<TKey> where TKey : notnull
    {
        public InventoryEntry(TKey key, int amount)
        {
            Key = key;
            Amount = amount;
        }
        public TKey Key { get; }
        public int Amount { get; }
    }

    public sealed class Inventory<TKey> where TKey : notnull
    {
        private readonly Dictionary<TKey, int> _items = new();
        private readonly int _capacity;
        private readonly int _stackLimit;

        public Inventory(int capacity = 100, int stackLimit = int.MaxValue)
        {
            if (capacity <= 0 || stackLimit <= 0)
                throw new ArgumentOutOfRangeException(capacity <= 0 ? nameof(capacity) : nameof(stackLimit));
            _capacity = capacity;
            _stackLimit = stackLimit;
        }

        public int UsedSlots => _items.Count;
        public int Capacity => _capacity;
        public IReadOnlyCollection<InventoryEntry<TKey>> Entries
        {
            get
            {
                var entries = new List<InventoryEntry<TKey>>(_items.Count);
                foreach (var pair in _items)
                    entries.Add(new InventoryEntry<TKey>(pair.Key, pair.Value));
                return entries;
            }
        }

        public int GetAmount(TKey key) => _items.TryGetValue(key, out var amount) ? amount : 0;
        public bool Has(TKey key, int amount = 1) => amount > 0 && GetAmount(key) >= amount;

        public int Add(TKey key, int amount)
        {
            if (amount <= 0)
                return 0;
            var current = GetAmount(key);
            var accepted = Math.Min(amount, _stackLimit - current);
            if (!_items.ContainsKey(key) && UsedSlots >= _capacity)
                return 0;
            if (accepted <= 0)
                return 0;
            _items[key] = current + accepted;
            return accepted;
        }

        public bool Remove(TKey key, int amount)
        {
            if (!Has(key, amount))
                return false;
            var remaining = GetAmount(key) - amount;
            if (remaining == 0)
                _items.Remove(key);
            else
                _items[key] = remaining;
            return true;
        }

        public void Clear() => _items.Clear();
    }
}
