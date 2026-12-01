#nullable enable

using System;
using System.Collections.Generic;
using Frame.Core;

namespace Frame.Gameplay
{
    /// <summary>
    /// 货币余额发生变化时发布的事件。带上前后值，订阅方可直接做飘字、流水或存档标记。
    /// </summary>
    public readonly struct CurrencyChanged
    {
        /// <summary>构造事件。</summary>
        /// <param name="currency">货币标识。</param>
        /// <param name="previous">变更前余额。</param>
        /// <param name="current">变更后余额。</param>
        public CurrencyChanged(string currency, long previous, long current)
        {
            Currency = currency;
            Previous = previous;
            Current = current;
        }

        /// <summary>货币标识。</summary>
        public string Currency { get; }

        /// <summary>变更前余额。</summary>
        public long Previous { get; }

        /// <summary>变更后余额。</summary>
        public long Current { get; }
    }

    /// <summary>
    /// 经济服务。按货币标识维护整数余额，提供查询、直接设置、扣费与发放。
    /// </summary>
    /// <remarks>
    /// 余额用 <see cref="long"/> 而非 int：大数值游戏的累计产出很容易突破 21 亿的 int 上限。
    /// 扣费采用「先判后扣」的两步语义，因此不是原子的；服务按约定只在主线程使用，
    /// 若多线程并发写同一货币，需要在外部加锁，否则字典与余额都会出现竞态。
    /// </remarks>
    public interface IEconomyService
    {
        /// <summary>查询余额。未记录过的货币返回 0，而不是抛异常。</summary>
        /// <param name="currency">货币标识。</param>
        /// <returns>当前余额；未知货币为 0。</returns>
        long GetBalance(string currency);

        /// <summary>直接设置余额（可用于读档或调试）。允许设为负数。</summary>
        /// <param name="currency">货币标识。</param>
        /// <param name="amount">目标余额。</param>
        void SetBalance(string currency, long amount);

        /// <summary>尝试扣费。余额不足时不产生任何变更。</summary>
        /// <param name="currency">货币标识。</param>
        /// <param name="cost">扣费金额，不能为负。</param>
        /// <returns>扣费成功返回 true，余额不足返回 false。</returns>
        bool TryPurchase(string currency, long cost);

        /// <summary>发放货币。溢出时抛 <see cref="OverflowException"/>，绝不静默回绕。</summary>
        /// <param name="currency">货币标识。</param>
        /// <param name="amount">发放金额，不能为负。</param>
        void Grant(string currency, long amount);

        /// <summary>判断余额是否足够。</summary>
        /// <param name="currency">货币标识。</param>
        /// <param name="cost">待比较的金额，不能为负。</param>
        /// <returns>余额大于等于金额时返回 true。</returns>
        bool CanAfford(string currency, long cost);
    }

    /// <summary>
    /// <see cref="IEconomyService"/> 的默认实现。余额存于内存字典，变更时广播事件。
    /// </summary>
    /// <remarks>
    /// 不做持久化：存档由上层在收到 <see cref="CurrencyChanged"/> 后标脏并自行落盘，
    /// 这样经济服务可以保持纯粹、易测试，也不必关心存储格式。
    /// </remarks>
    public sealed class EconomyService : IEconomyService
    {
        /// <summary>事件总线。</summary>
        private readonly IEventBus _events;

        /// <summary>货币 → 余额。Ordinal 比较，货币 Id 区分大小写。</summary>
        private readonly Dictionary<string, long> _balances = new(StringComparer.Ordinal);

        /// <summary>创建经济服务。</summary>
        /// <param name="events">事件总线。</param>
        public EconomyService(IEventBus events) => _events = events;

        /// <summary>查询余额；未知货币返回 0。</summary>
        /// <param name="currency">货币标识。</param>
        /// <returns>当前余额。</returns>
        public long GetBalance(string currency) => _balances.TryGetValue(currency, out var balance) ? balance : 0;

        /// <summary>直接设置余额，允许负数（读档或调试场景可能用到）。</summary>
        /// <param name="currency">货币标识。</param>
        /// <param name="amount">目标余额。</param>
        public void SetBalance(string currency, long amount)
        {
            Validate(currency, amount, allowNegative: true);
            Change(currency, amount);
        }

        /// <summary>判断余额是否足够支付。</summary>
        /// <param name="currency">货币标识。</param>
        /// <param name="cost">待比较金额。</param>
        /// <returns>是否足够。</returns>
        public bool CanAfford(string currency, long cost)
        {
            Validate(currency, cost, allowNegative: false);
            return GetBalance(currency) >= cost;
        }

        /// <summary>尝试扣费；余额不足直接返回 false，不产生事件。</summary>
        /// <param name="currency">货币标识。</param>
        /// <param name="cost">扣费金额。</param>
        /// <returns>是否扣费成功。</returns>
        public bool TryPurchase(string currency, long cost)
        {
            // 先判后扣：两次读取之间若被其他线程改写，结果可能不一致，调用方需保证串行。
            if (!CanAfford(currency, cost))
                return false;
            Change(currency, GetBalance(currency) - cost);
            return true;
        }

        /// <summary>发放货币，使用 checked 加法防止溢出回绕。</summary>
        /// <param name="currency">货币标识。</param>
        /// <param name="amount">发放金额。</param>
        /// <exception cref="OverflowException">余额加发放额超过 <see cref="long.MaxValue"/>。</exception>
        public void Grant(string currency, long amount)
        {
            Validate(currency, amount, allowNegative: false);

            // checked 让溢出变成显式异常：宁可让业务报错，也不要让玩家余额突然变成负数。
            Change(currency, checked(GetBalance(currency) + amount));
        }

        /// <summary>写入余额并广播变更事件。</summary>
        /// <param name="currency">货币标识。</param>
        /// <param name="amount">新余额。</param>
        private void Change(string currency, long amount)
        {
            var previous = GetBalance(currency);
            _balances[currency] = amount;
            _events.Publish(new CurrencyChanged(currency, previous, amount));
        }

        /// <summary>校验货币标识与金额符号。</summary>
        /// <param name="currency">货币标识。</param>
        /// <param name="amount">金额。</param>
        /// <param name="allowNegative">是否允许负数金额。</param>
        /// <exception cref="ArgumentException">货币标识为空白。</exception>
        /// <exception cref="ArgumentOutOfRangeException">不允许负数却传入了负数。</exception>
        private static void Validate(string currency, long amount, bool allowNegative)
        {
            if (string.IsNullOrWhiteSpace(currency))
                throw new ArgumentException("Currency is required.", nameof(currency));
            if (amount < 0 && !allowNegative)
                throw new ArgumentOutOfRangeException(nameof(amount));
        }
    }
}
