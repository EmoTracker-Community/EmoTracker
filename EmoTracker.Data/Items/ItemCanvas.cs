using EmoTracker.Core;
using EmoTracker.Core.DataModel;
using EmoTracker.Data.JSON;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace EmoTracker.Data.Items
{
    /// <summary>
    /// One trackable item placed at a point on an item canvas.
    /// <see cref="X"/> and <see cref="Y"/> are distances from the canvas top-left.
    /// </summary>
    public sealed class CanvasItem : ObservableObject
    {
        double mX;
        double mY;
        string mCode;
        ITrackableItem mItem;
        ItemCanvas mOwner;
        ItemCanvas.Slot mSlot;

        public CanvasItem(double x, double y, ITrackableItem item, string code)
        {
            mX = x;
            mY = y;
            mItem = item;
            mCode = code;
        }

        public double X
        {
            get { return mX; }
            set { SetProperty(ref mX, mOwner.Move(mSlot, true, value)); }
        }

        public double Y
        {
            get { return mY; }
            set { SetProperty(ref mY, mOwner.Move(mSlot, false, value)); }
        }

        /// <summary>
        /// Pack code of the item in this cell. Assigning a code looks that
        /// item up and shows it here, leaving <see cref="X"/> and <see cref="Y"/>.
        /// </summary>
        public string Code
        {
            get { return mCode; }
            set
            {
                var item = mOwner.ChangeCode(mSlot, value);
                SetProperty(ref mCode, value);
                mItem = item;
                NotifyPropertyChanged(nameof(Item));
            }
        }

        public ITrackableItem Item
        {
            get { return mItem; }
        }

        internal void Attach(ItemCanvas owner, ItemCanvas.Slot slot)
        {
            mOwner = owner;
            mSlot = slot;
        }

        internal void Detach()
        {
            mSlot = null;
        }
    }

    /// <summary>
    /// Item list for a layout item canvas. Each entry keeps its own
    /// <see cref="ModelReference{T}"/> so a fork resolves items through the
    /// fork's catalog, the same way <see cref="ItemGrid"/> does for cells.
    /// </summary>
    public class ItemCanvas : ObservableObject
    {
        internal sealed class Slot
        {
            public double X;
            public double Y;
            public string Code;
            public ModelReference<ITrackableItem> Reference;
        }

        readonly ObservableCollection<CanvasItem> mItems = new ObservableCollection<CanvasItem>();
        readonly List<Slot> mSlots = new List<Slot>();
        ModelTypeBase mHolder;

        public IEnumerable<CanvasItem> Items => mItems;

        public int ItemCount => mSlots.Count;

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
            mHolder = holder;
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

                var slot = new Slot { X = x, Y = y, Code = code, Reference = modelRef };
                mSlots.Add(slot);
                mItems.Add(Bind(slot));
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

            mHolder = holder;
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
                    Code = src.Code,
                    Reference = src.Reference.ForFork(holder),
                });
            }
        }

        public void ResolveTargets()
        {
            mItems.Clear();
            foreach (var slot in mSlots)
                mItems.Add(Bind(slot));
            NotifyPropertyChanged(nameof(Items));
        }

        /// <summary>
        /// Appends an item. <paramref name="itemOrCode"/> is a pack code or
        /// an <see cref="ITrackableItem"/>. Returns the 1-based index, or
        /// false when the code does not resolve or the item is null.
        /// </summary>
        public object AddItem(object itemOrCode, double x, double y)
        {
            var item = Resolve(itemOrCode);
            if (item == null || mHolder == null)
                return false;

            x = Finite(x);
            y = Finite(y);
            string code = itemOrCode as string;
            if (string.IsNullOrWhiteSpace(code))
                code = FirstCode(item);
            var slot = new Slot
            {
                X = x,
                Y = y,
                Code = code,
                Reference = new ModelReference<ITrackableItem>(mHolder, item),
            };
            mSlots.Add(slot);
            mItems.Add(Bind(slot));
            return mSlots.Count;
        }

        /// <summary>
        /// Removes one entry. <paramref name="indexOrItem"/> is a 1-based
        /// index, a pack code, or the item itself. A code removes the first
        /// icon that provides it.
        /// </summary>
        public bool RemoveItem(object indexOrItem)
        {
            int index = FindSlot(indexOrItem);
            if (index < 0)
                return false;

            mItems[index].Detach();
            mSlots.RemoveAt(index);
            mItems.RemoveAt(index);
            return true;
        }

        /// <summary>Returns the entry at a 1-based index, or null.</summary>
        public CanvasItem GetItemAt(int index)
        {
            if (index < 1 || index > mSlots.Count)
                return null;
            return mItems[index - 1];
        }

        CanvasItem Bind(Slot slot)
        {
            var entry = new CanvasItem(slot.X, slot.Y, slot.Reference?.Target, slot.Code);
            entry.Attach(this, slot);
            return entry;
        }

        internal double Move(Slot slot, bool horizontal, double value)
        {
            if (slot == null || mHolder == null)
                throw new InvalidOperationException("This canvas entry is not on a canvas.");

            value = Finite(value);
            if (horizontal)
                slot.X = value;
            else
                slot.Y = value;
            return value;
        }

        internal ITrackableItem ChangeCode(Slot slot, string code)
        {
            if (slot == null || mHolder == null)
                throw new InvalidOperationException("This canvas entry is not on a canvas.");
            if (string.IsNullOrWhiteSpace(code))
                throw new ArgumentException("Item canvas code is empty.");

            var item = Resolve(code);
            if (item == null)
                throw new ArgumentException($"Item canvas has no item for code '{code}'.");

            slot.Code = code;
            slot.Reference = new ModelReference<ITrackableItem>(mHolder, item);
            return item;
        }

        static string FirstCode(ITrackableItem item)
        {
            if (item == null)
                return null;
            foreach (string code in item.GetAllProvidedCodes())
            {
                if (!string.IsNullOrWhiteSpace(code))
                    return code;
            }
            return null;
        }

        ITrackableItem Resolve(object itemOrCode)
        {
            if (itemOrCode is ITrackableItem item)
                return item;

            if (itemOrCode is string code && !string.IsNullOrWhiteSpace(code))
            {
                var itemDb = (mHolder?.OwnerState as Sessions.TrackerState)?.Items;
                return itemDb?.FindProvidingItemForCode(code);
            }

            return null;
        }

        int FindSlot(object indexOrItem)
        {
            if (TryIndex(indexOrItem, mSlots.Count, out int index))
                return index;

            if (indexOrItem is string code && !string.IsNullOrWhiteSpace(code))
            {
                for (int i = 0; i < mSlots.Count; i++)
                {
                    if (mItems[i].Item != null && mItems[i].Item.CanProvideCode(code))
                        return i;
                }
                return -1;
            }

            if (indexOrItem is ITrackableItem wanted)
            {
                for (int i = 0; i < mItems.Count; i++)
                {
                    if (SameItem(mItems[i].Item, wanted))
                        return i;
                }
            }

            return -1;
        }

        static bool SameItem(ITrackableItem placed, ITrackableItem wanted)
        {
            if (placed == null || wanted == null)
                return false;
            if (ReferenceEquals(placed, wanted))
                return true;
            if (placed is ModelTypeBase placedModel && wanted is ModelTypeBase wantedModel)
                return placedModel.DefinitionId != Guid.Empty && placedModel.DefinitionId == wantedModel.DefinitionId;
            return false;
        }

        static bool TryIndex(object value, int count, out int zeroBased)
        {
            zeroBased = -1;
            double number;
            if (value is int i)
                number = i;
            else if (value is long l)
                number = l;
            else if (value is double d)
                number = d;
            else if (value is float f)
                number = f;
            else
                return false;

            if (double.IsNaN(number) || double.IsInfinity(number))
                return false;
            double rounded = Math.Round(number);
            if (Math.Abs(number - rounded) > 0.0001)
                return false;

            int oneBased = (int)rounded;
            if (oneBased < 1 || oneBased > count)
                return false;

            zeroBased = oneBased - 1;
            return true;
        }

        static double Finite(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
                return 0;
            return value;
        }
    }
}
