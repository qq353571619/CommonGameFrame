#nullable enable

using System;
using System.Reflection;

namespace Frame.UI
{
    public enum UICachePolicy
    {
        DestroyOnClose,
        CacheInstance,
        PoolInstance
    }

    [AttributeUsage(AttributeTargets.Class, Inherited = true)]
    public sealed class UICachePolicyAttribute : Attribute
    {
        public UICachePolicyAttribute(UICachePolicy policy) => Policy = policy;

        public UICachePolicy Policy { get; }
    }

    public static class UICachePolicies
    {
        public static UICachePolicy Resolve(Type viewType)
            => viewType.GetCustomAttribute(typeof(UICachePolicyAttribute), inherit: true) is UICachePolicyAttribute attribute
                ? attribute.Policy
                : UICachePolicy.DestroyOnClose;
    }
}
