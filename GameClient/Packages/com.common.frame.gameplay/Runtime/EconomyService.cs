#nullable enable

using System;
using System.Collections.Generic;
using Frame.Core;

namespace Frame.Gameplay
{
    public readonly struct CurrencyChanged
    {
        public CurrencyChanged(string currency, long previous, long current)
        {
            Currency = currency;
            Previous = previous;
            Current = current;
        }
        public string Currency { get; }
        public long Previous { get; }
        public long Current { get; }
    }

    public interface IEconomyService
    {
        long GetBalance(string currency);
        void SetBalance(string currency, long amount);
        bool TryPurchase(string currency, long cost);
        void Grant(string currency, long amount);
        bool CanAfford(string currency, long cost);
    }

    public sealed class EconomyService : IEconomyService
    {
        private readonly IEventBus _events;
        private readonly Dictionary<string, long> _balances = new(StringComparer.Ordinal);

        public EconomyService(IEventBus events) => _events = events;

        public long GetBalance(string currency) => _balances.TryGetValue(currency, out var balance) ? balance : 0;

        public void SetBalance(string currency, long amount)
        {
            Validate(currency, amount, allowNegative: true);
            Change(currency, amount);
        }

        public bool CanAfford(string currency, long cost)
        {
            Validate(currency, cost, allowNegative: false);
            return GetBalance(currency) >= cost;
        }

        public bool TryPurchase(string currency, long cost)
        {
            if (!CanAfford(currency, cost))
                return false;
            Change(currency, GetBalance(currency) - cost);
            return true;
        }

        public void Grant(string currency, long amount)
        {
            Validate(currency, amount, allowNegative: false);
            Change(currency, checked(GetBalance(currency) + amount));
        }

        private void Change(string currency, long amount)
        {
            var previous = GetBalance(currency);
            _balances[currency] = amount;
            _events.Publish(new CurrencyChanged(currency, previous, amount));
        }

        private static void Validate(string currency, long amount, bool allowNegative)
        {
            if (string.IsNullOrWhiteSpace(currency))
                throw new ArgumentException("Currency is required.", nameof(currency));
            if (amount < 0 && !allowNegative)
                throw new ArgumentOutOfRangeException(nameof(amount));
        }
    }
}
