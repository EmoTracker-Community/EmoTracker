using EmoTracker.Core;
using EmoTracker.Core.DataModel;
using EmoTracker.Data.JSON;
using Newtonsoft.Json.Linq;

namespace EmoTracker.Data.Layout
{
    /// <summary>
    /// Trackable items placed at author-chosen <c>x</c> and <c>y</c> coordinates.
    /// The origin is the top-left. <c>width</c> and <c>height</c> are optional:
    /// when they are omitted, the control's desired size runs from (0, 0) to
    /// the far edge of the icons. A parent <c>viewbox</c> measures that size
    /// with no constraint and scales it uniformly into the space the viewbox
    /// was given. This element stays at 1:1 when it is not inside a viewbox,
    /// the same way <see cref="ItemGrid"/> does.
    /// <para>
    /// JSON fields match <c>itemgrid</c> for icon metrics (<c>item_size</c>,
    /// <c>item_width</c>, <c>item_height</c>, <c>item_margin</c>,
    /// <c>badge_font_size</c>). <c>item_margin</c> defaults to <c>0</c> so
    /// <c>x</c> and <c>y</c> land on the icon. Entries live in <c>items</c>
    /// as <c>{ "item", "x", "y" }</c>.
    /// </para>
    /// <para>
    /// Lua reaches a canvas with <c>Layout:FindElement(uid)</c>. Indexes are
    /// 1-based. A string selects the first icon that provides that code.
    /// <c>AddItem</c> returns the new index, or false when the code or item
    /// does not resolve. <c>RemoveItem</c> returns false when nothing matches.
    /// An entry's <c>Code</c>, <c>X</c>, and <c>Y</c> are assigned directly.
    /// Assigning <c>Code</c> looks up that pack item and leaves the coordinates.
    /// </para>
    /// </summary>
    [JsonTypeTags("item_canvas", "itemcanvas")]
    public partial class ItemCanvas : LayoutItem
    {
        Data.Items.ItemCanvas mItemCanvas = new Data.Items.ItemCanvas();

        public Data.Items.ItemCanvas Data
        {
            get { return mItemCanvas; }
            set { SetProperty(ref mItemCanvas, value); }
        }

        protected override bool TryParseInternal(JObject data, IGamePackage package)
        {
            mItemCanvas.Clear();
            mItemCanvas.Load(data, this);
            return true;
        }

        protected override void OnForked(ModelTypeBase source)
        {
            base.OnForked(source);
            var src = (ItemCanvas)source;
            mItemCanvas = new Data.Items.ItemCanvas();
            mItemCanvas.RebuildForFork(src.mItemCanvas, this);
        }

        /// <summary>
        /// Re-resolve every entry once <see cref="ModelTypeBase.OwnerState"/>
        /// is the fork's state. Called from the fork pipeline.
        /// </summary>
        public void ResolveItemsAgainstOwnerState()
        {
            mItemCanvas?.ResolveTargets();
            NotifyPropertyChanged(nameof(Data));
        }

        public int ItemCount => mItemCanvas?.ItemCount ?? 0;

        public object AddItem(object itemOrCode, double x, double y)
        {
            return mItemCanvas?.AddItem(itemOrCode, x, y) ?? false;
        }

        public bool RemoveItem(object indexOrItem)
        {
            return mItemCanvas != null && mItemCanvas.RemoveItem(indexOrItem);
        }

        public Data.Items.CanvasItem GetItemAt(int index)
        {
            return mItemCanvas?.GetItemAt(index);
        }
    }
}
