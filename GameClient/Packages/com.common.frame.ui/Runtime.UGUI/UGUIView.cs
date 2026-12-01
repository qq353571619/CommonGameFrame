#nullable enable

using System;
using UnityEngine;

namespace Frame.UI.UGUI
{
    public abstract class UGUIPanel : UIPanel
    {
        protected GameObject GameObject => Host.Native as GameObject ?? throw new InvalidOperationException("The active backend is not UGUI.");
        protected Transform Transform => GameObject.transform;

        protected T Bind<T>(string childPath) where T : Component
        {
            var component = Transform.Find(childPath)?.GetComponent<T>();
            if (component == null)
                throw new InvalidOperationException($"UGUI component '{typeof(T).Name}' was not found at '{childPath}'.");
            return component;
        }
    }

    public abstract class UGUIComponent : UIComponent
    {
        protected GameObject GameObject => Host.Native as GameObject ?? throw new InvalidOperationException("The active backend is not UGUI.");
        protected Transform Transform => GameObject.transform;

        protected T Bind<T>(string childPath) where T : Component
        {
            var component = Transform.Find(childPath)?.GetComponent<T>();
            if (component == null)
                throw new InvalidOperationException($"UGUI component '{typeof(T).Name}' was not found at '{childPath}'.");
            return component;
        }
    }
}
