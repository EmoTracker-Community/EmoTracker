using EmoTracker.Core;
using EmoTracker.Core.DataModel;
using EmoTracker.Data.JSON;
using Newtonsoft.Json.Linq;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace EmoTracker.Data.Items
{
    /// <summary>
    /// One trackable item placed at a fixed point on an item canvas.
    /// <see cref="X"/> and <see cref="Y"/> are distances from the canvas top-left.
    /// </summary>
    public sealed class CanvasItem
    {
        public CanvasItem(double x, double y, ITrackableItem item)
        {
            X = x;
            Y = y;
            Item = item;
        }

        public double X { get; }
        public double Y { get; }
        public ITrackableItem Item { get; }
    }

    /// <summary>
    /// Item list for a layout item canvas. Each entry keeps its own
    /// <see cref="ModelReference{T}"/> so a fork resolves items through the
    /// fork's catalog, the same way <see cref="ItemGrid"/> does for cells.
    /// </summary>
    public class ItemCanvas : ObservableObject
    {
        sealed class Slot
        {
            public double X;
            public double Y;
            public ModelReference<ITrackableItem> Reference;
        }

        readonly ObservableCollection<CanvasItem> mItems = new ObservableCollection<CanvasItem>();
        readonly List<Slot> mSlots = new List<Slot>();

        public IEnumerable<CanvasItem> Items => mItems;

        // Default margin is 0 so a stated x,y is the icon's top-left.
        // item_grid defaults to 5 because that value is the gap between cells.
        string mItemMargin = "0";
        public string ItemMargin
        {
            get { return mItemMargin; }
            set { SetProperty(ref mItemMargin, value); }
        }

        double mItemWidth = 32;
        public double ItemWidth
        {
            get { return mItemWidth; }
            set { SetProperty(ref mItemWidth, value); }
        }

        double mItemHeight = 32;
        public double ItemHeight
        {
            get { return mItemHeight; }
            set { SetProperty(ref mItemHeight, value); }
        }

        double mBadgeFontSize = 12;
        public double BadgeFontSize
        {
            get { return mBadgeFontSize; }
            set { SetProperty(ref mBadgeFontSize, value); }
        }

        public void Clear()
        {
            mItems.Clear();
            mSlots.Clear();
        }

        public void Load(JObject data, ModelTypeBase holder)
        {
            ItemMargin = data.GetValue<string>("item_margin", "0");
            ItemWidth = ItemHeight = data.GetValue<double>("item_size", 32.0);
            ItemWidth = data.GetValue<double>("item_width", ItemWidth);
            ItemHeight = data.GetValue<double>("item_height", ItemHeight);
            BadgeFontSize = data.GetValue<double>("badge_font_size", 12.0);
            LoadItems(data.GetValue<JArray>("items"), holder);
        }

        void LoadItems(JArray data, ModelTypeBase holder)
        {
            mSlots.Clear();
            mItems.Clear();
            if (data == null)
            {
                NotifyPropertyChanged(nameof(Items));
                return;
            }

            var itemDb = (holder?.OwnerState as Sessions.TrackerState)?.Items;

            foreach (var token in data)
            {
                var obj = token as JObject;
                if (obj == null)
                    continue;

                string code = obj.GetValue<string>("item");
                double x = Finite(obj.GetValue<double>("x", 0));
                double y = Finite(obj.GetValue<double>("y", 0));

                var resolved = string.IsNullOrEmpty(code) ? null : itemDb?.FindProvidingItemForCode(code);
                var modelRef = resolved != null
                    ? new ModelReference<ITrackableItem>(holder, resolved)
                    : new ModelReference<ITrackableItem>(holder);

                mSlots.Add(new Slot { X = x, Y = y, Reference = modelRef });
                mItems.Add(new CanvasItem(x, y, modelRef.Target));
            }

            NotifyPropertyChanged(nameof(Items));
        }

        /// <summary>
        /// Rebuild under <paramref name="holder"/> without resolving targets.
        /// The fork's owner state is stamped after this returns;
        /// <see cref="ResolveTargets"/> fills <see cref="Items"/> once that
        /// resolver is the one the references should read.
        /// </summary>
        public void RebuildForFork(ItemCanvas source, ModelTypeBase holder)
        {
            if (source == null)
                return;

            ItemMargin = source.ItemMargin;
            ItemWidth = source.ItemWidth;
            ItemHeight = source.ItemHeight;
            BadgeFontSize = source.BadgeFontSize;

            mSlots.Clear();
            mItems.Clear();
            foreach (var src in source.mSlots)
            {
                mSlots.Add(new Slot
                {
                    X = src.X,
                    Y = src.Y,
                    Reference = src.Reference.ForFork(holder),
                });
            }
        }

        public void ResolveTargets()
        {
            mItems.Clear();
            foreach (var slot in mSlots)
                mItems.Add(new CanvasItem(slot.X, slot.Y, slot.Reference.Target));
            NotifyPropertyChanged(nameof(Items));
        }

        static double Finite(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
                return 0;
            return value;
        }
    }
}
