#nullable enable

using System.Threading;
using Frame.Resources;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Frame.UI.UGUI
{
    internal sealed class UGUIViewLease : IUIViewLease
    {
        private readonly GameObject _instance;
        private readonly IObjectHandle<GameObject>? _resourceHandle;
        private int _released;

        public UGUIViewLease(GameObject instance, IObjectHandle<GameObject>? resourceHandle)
        {
            _instance = instance;
            _resourceHandle = resourceHandle;
            Host = new UGUIViewHost(instance);
        }

        public IUIViewHost Host { get; }
        public bool IsReleased => Volatile.Read(ref _released) != 0;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
                return;

            if (_resourceHandle != null)
            {
                _resourceHandle.Dispose();
                return;
            }

            if (Application.isPlaying)
                Object.Destroy(_instance);
            else
                Object.DestroyImmediate(_instance);
        }
    }
}
