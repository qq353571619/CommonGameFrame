#nullable enable

using System;
using System.Collections.Generic;

namespace Frame.Gameplay
{
    /// <summary>
    /// 背包条目快照：物品键与数量。只读值类型，供 UI 或存档读取。
    /// </summary>
    /// <typeparam name="TKey">物品标识类型，如 string、int 或枚举。</typeparam>
    public readonly struct InventoryEntry<TKey> where TKey : notnull
    {
        /// <summary>构造条目。</summary>
        /// <param name="key">物品标识。</param>
        /// <param name="amount">数量。</param>
        public InventoryEntry(TKey key, int amount)
        {
            Key = key;
            Amount = amount;
        }

        /// <summary>物品标识。</summary>
        public TKey Key { get; }

        /// <summary>数量。</summary>
        public int Amount { get; }
    }

    /// <summary>
    /// 泛型背包。用「物品键 → 堆叠数量」的字典实现，容量约束的是「不同物品的槽位数」，而非总数量。
    /// </summary>
    /// <remarks>
    /// 与「格子数组」实现相比，字典省去了遍历空位的开销，也天然完成同类物品堆叠；
    /// 代价是无法表达「两个不完整的同种堆叠」，即每个物品至多一堆，堆满后继续添加会被拒绝。
    /// <para>
    /// 槽位释放：当某物品数量减到 0 时直接删除键，等同于把格子清空，
    /// 这样 <see cref="UsedSlots"/> 能立即回落，新物品可以占用该槽位。
    /// </para>
    /// <para>
    /// 线程约定：非线程安全。背包通常由主线程的玩法逻辑独占，跨线程访问需外部加锁。
    /// </para>
    /// </remarks>
    /// <typeparam name="TKey">物品标识类型。</typeparam>
    public sealed class Inventory<TKey> where TKey : notnull
    {
        /// <summary>物品键 → 当前堆叠数量。</summary>
        private readonly Dictionary<TKey, int> _items = new();

        /// <summary>最大槽位数（不同物品的种类上限）。</summary>
        private readonly int _capacity;

        /// <summary>单个物品的最大堆叠数量。</summary>
        private readonly int _stackLimit;

        /// <summary>创建背包。</summary>
        /// <param name="capacity">槽位上限，必须大于 0。</param>
        /// <param name="stackLimit">单物品堆叠上限，必须大于 0。</param>
        /// <exception cref="ArgumentOutOfRangeException">任一参数不为正。</exception>
        public Inventory(int capacity = 100, int stackLimit = int.MaxValue)
        {
            // 用条件表达式挑出真正非法的参数名，方便调用方一眼定位是哪个值传错了。
            if (capacity <= 0 || stackLimit <= 0)
                throw new ArgumentOutOfRangeException(capacity <= 0 ? nameof(capacity) : nameof(stackLimit));
            _capacity = capacity;
            _stackLimit = stackLimit;
        }

        /// <summary>已占用槽位数（即不同物品的种类数）。</summary>
        public int UsedSlots => _items.Count;

        /// <summary>槽位上限。</summary>
        public int Capacity => _capacity;

        /// <summary>当前所有条目的快照。</summary>
        /// <remarks>
        /// 每次访问都新建列表：调用方拿到的是副本，无法在遍历时意外修改背包内部字典，
        /// 也避免把内部集合直接暴露出去。条目不保证顺序。
        /// </remarks>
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

        /// <summary>查询某物品的数量；不存在时返回 0。</summary>
        /// <param name="key">物品标识。</param>
        /// <returns>数量。</returns>
        public int GetAmount(TKey key) => _items.TryGetValue(key, out var amount) ? amount : 0;

        /// <summary>判断是否至少持有指定数量。</summary>
        /// <param name="key">物品标识。</param>
        /// <param name="amount">要求的数量，必须为正数才可能为 true。</param>
        /// <returns>是否满足。</returns>
        public bool Has(TKey key, int amount = 1) => amount > 0 && GetAmount(key) >= amount;

        /// <summary>添加物品，返回实际接纳的数量。可能是部分接纳，调用方必须检查返回值。</summary>
        /// <remarks>
        /// 容量只在新物品且槽位已满时构成阻断；已有物品继续添加只受堆叠上限约束。
        /// </remarks>
        /// <param name="key">物品标识。</param>
        /// <param name="amount">期望添加的数量。</param>
        /// <returns>实际加入的数量；0 表示完全未接纳。</returns>
        public int Add(TKey key, int amount)
        {
            // 非正数没有意义，直接拒绝，避免负数把堆叠「减」掉。
            if (amount <= 0)
                return 0;

            var current = GetAmount(key);

            // 只接纳到堆叠上限为止；差额即本次可放入的最大量。
            var accepted = Math.Min(amount, _stackLimit - current);

            // 新物品需要占用槽位，槽位已满时一个都放不下。
            if (!_items.ContainsKey(key) && UsedSlots >= _capacity)
                return 0;

            // 已有物品且已堆满（差额为 0），同样拒绝。
            if (accepted <= 0)
                return 0;

            _items[key] = current + accepted;
            return accepted;
        }

        /// <summary>移除指定数量。数量不足时不做任何变更并返回 false。</summary>
        /// <param name="key">物品标识。</param>
        /// <param name="amount">要移除的数量，必须为正数。</param>
        /// <returns>是否移除成功。</returns>
        public bool Remove(TKey key, int amount)
        {
            // 复用 Has：同时处理「数量非正」与「余额不足」两种情况，保证不会减成负数。
            if (!Has(key, amount))
                return false;

            var remaining = GetAmount(key) - amount;
            if (remaining == 0)
                _items.Remove(key);
            else
                _items[key] = remaining;
            return true;
        }

        /// <summary>清空背包，释放全部槽位。</summary>
        public void Clear() => _items.Clear();
    }
}
