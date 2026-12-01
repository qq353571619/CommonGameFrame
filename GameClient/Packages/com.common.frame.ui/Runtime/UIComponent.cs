#nullable enable

namespace Frame.UI
{
    public abstract class UIComponent : UIView
    {
        public virtual string ComponentId => GetType().Name;
    }
}
