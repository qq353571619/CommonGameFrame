#nullable enable

using System;

namespace Frame.UI
{
    [AttributeUsage(AttributeTargets.Class)]
    public sealed class UIBackendFactoryAttribute : Attribute
    {
        public UIBackendFactoryAttribute(UIBackendKind backend) => Backend = backend;

        public UIBackendKind Backend { get; }
    }
}
