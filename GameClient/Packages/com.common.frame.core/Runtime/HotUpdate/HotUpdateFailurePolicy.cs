#nullable enable

namespace Frame.Core
{
    public enum HotUpdateFailurePolicy
    {
        FailFast,
        BundledFallback,
        ContinueWithoutOptionalFeatures
    }
}
