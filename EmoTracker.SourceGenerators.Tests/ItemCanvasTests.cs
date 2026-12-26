using EmoTracker.Data.Layout;
using EmoTracker.Data.Sessions;
using Newtonsoft.Json.Linq;
using NLua;
using System.Linq;
using Xunit;

namespace EmoTracker.SourceGenerators.Tests
{
    public class ItemCanvasTests
    {
        [Fact]
        public void ItemCanvas_ParsesPositions_AndLeavesSizeUnset()
        {
            var json = JObject.Parse(@"
            {
              ""type"": ""item_canvas"",
              ""items"": [
                { ""item"": ""bow"", ""x"": 10, ""y"": 4 },
                { ""item"": ""hammer"" },
                { ""item"": ""sword"", ""x"": 40, ""y"": 8 }
              ]
            }");

            var canvas = Assert.IsType<ItemCanvas>(LayoutItem.CreateLayoutItem(json, null, null));
            Assert.False(canvas.OverrideWidth);
            Assert.False(canvas.OverrideHeight);
            Assert.Equal(-1, canvas.Width);
            Assert.Equal(-1, canvas.Height);
            Assert.Equal(32, canvas.Data.ItemWidth);
            Assert.Equal(32, canvas.Data.ItemHeight);
            Assert.Equal("0", canvas.Data.ItemMargin);
            Assert.Equal(12, canvas.Data.BadgeFontSize);

            var items = canvas.Data.Items.ToList();
            Assert.Equal(3, items.Count);
            Assert.Equal(10, items[0].X);
            Assert.Equal(4, items[0].Y);
            Assert.Equal(0, items[1].X);
            Assert.Equal(0, items[1].Y);
            Assert.Equal(40, items[2].X);
            Assert.Equal(8, items[2].Y);
            Assert.Null(items[0].Item);
        }

        [Fact]
        public void ItemCanvas_Alias_HonorsExplicitSizeAndItemWidth()
        {
            var json = JObject.Parse(@"
            {
              ""type"": ""itemcanvas"",
              ""width"": 200,
              ""height"": 80,
              ""item_size"": 16,
              ""item_width"": 20,
              ""item_margin"": ""2,3"",
              ""items"": [ { ""item"": ""bow"", ""x"": 1, ""y"": 2 } ]
            }");

            var canvas = Assert.IsType<ItemCanvas>(LayoutItem.CreateLayoutItem(json, null, null));
            Assert.True(canvas.OverrideWidth);
            Assert.True(canvas.OverrideHeight);
            Assert.Equal(200, canvas.Width);
            Assert.Equal(80, canvas.Height);
            Assert.Equal(20, canvas.Data.ItemWidth);
            Assert.Equal(16, canvas.Data.ItemHeight);
            Assert.Equal("2,3", canvas.Data.ItemMargin);
            Assert.Equal(1, canvas.Data.Items.Single().X);
            Assert.Equal(2, canvas.Data.Items.Single().Y);
        }

        [Fact]
        public void ItemCanvas_Fork_ResolvesTheForkCatalog()
        {
            // Goes through TrackerState.Fork, which forks the layout
            // (ItemCanvas.OnForked) and then runs the resolver walk that
            // calls ResolveItemsAgainstOwnerState. A direct RebuildForFork
            // would still pass if that walk forgot the canvas.
            var src = new TrackerState("item-canvas-src");
            try
            {
                var bow = new EmoTracker.Data.Items.ToggleItem { Name = "Bow" };
                bow.OwnerState = src;
                bow.AddProvidedCodes("bow");
                src.Items.RegisterItem(bow);
                src.Items.BuildCodeIndex();
                src.RegisterModel(bow);

                var layout = new Layout();
                layout.OwnerState = src;
                bool loaded = layout.Load(JObject.Parse(@"
                {
                  ""type"": ""item_canvas"",
                  ""item_size"": 24,
                  ""items"": [
                    { ""item"": ""bow"", ""x"": 5, ""y"": 6 },
                    { ""item"": ""bow"", ""x"": 30, ""y"": 0 }
                  ]
                }"), null);
                Assert.True(loaded);
                src.Layouts.AddLayoutFromFork("items", layout);

                var sourceCanvas = Assert.IsType<ItemCanvas>(layout.Root);
                Assert.Same(bow, sourceCanvas.Data.Items.First().Item);
                Assert.Equal(5, sourceCanvas.Data.Items.First().X);

                var fork = src.Fork("item-canvas-fork");
                try
                {
                    var forkedLayout = fork.Layouts.FindLayout("items");
                    var forkedCanvas = Assert.IsType<ItemCanvas>(forkedLayout.Root);
                    Assert.NotSame(sourceCanvas, forkedCanvas);
                    Assert.Equal(24, forkedCanvas.Data.ItemWidth);
                    Assert.Equal("0", forkedCanvas.Data.ItemMargin);

                    var items = forkedCanvas.Data.Items.ToList();
                    Assert.Equal(2, items.Count);
                    Assert.Equal(5, items[0].X);
                    Assert.Equal(6, items[0].Y);
                    Assert.Equal(30, items[1].X);
                    Assert.Equal(0, items[1].Y);

                    var forkedBow = Assert.IsType<EmoTracker.Data.Items.ToggleItem>(items[0].Item);
                    Assert.NotSame(bow, forkedBow);
                    Assert.Equal(bow.DefinitionId, forkedBow.DefinitionId);
                    Assert.Same(fork, forkedBow.OwnerState);
                    Assert.Same(forkedBow, items[1].Item);
                    Assert.Same(bow, sourceCanvas.Data.Items.First().Item);
                }
                finally
                {
                    fork.Dispose();
                }
            }
            finally
            {
                src.Dispose();
            }
        }

        [Fact]
        public void ItemCanvas_Lua_AddsRemovesReplacesAndMoves()
        {
            var src = new TrackerState("item-canvas-lua");
            try
            {
                var bow = Register("bow", "Bow", src);
                Register("hammer", "Hammer", src);

                var layout = new Layout();
                layout.OwnerState = src;
                bool loaded = layout.Load(JObject.Parse(@"
                {
                  ""type"": ""item_canvas"",
                  ""uid"": ""gear"",
                  ""items"": [ { ""item"": ""bow"", ""x"": 1, ""y"": 2 } ]
                }"), null);
                Assert.True(loaded);
                src.Layouts.AddLayoutFromFork("items", layout);
                var canvas = Assert.IsType<ItemCanvas>(layout.Root);

                using (var lua = new Lua())
                {
                    lua["canvas"] = canvas;
                    // Indexes are 1-based. Assign Code, X, and Y on the
                    // entry. A bad code leaves the entry unchanged.
                    lua.DoString(@"
                        local added = canvas:AddItem('hammer', 12, 4)
                        if added ~= 2 then error('add ' .. tostring(added)) end
                        local placed = canvas:GetItemAt(added)
                        placed.X = 40
                        placed.Y = 7
                        if placed.X ~= 40 or placed.Y ~= 7 then error('coords') end
                        if placed.Code ~= 'hammer' then error('added code') end
                        if canvas:RemoveItem(1) ~= true then error('remove index') end
                        if canvas:AddItem('missing', 0, 0) ~= false then error('missing add') end
                        if canvas:RemoveItem(1.5) ~= false then error('fractional index') end
                        local only = canvas:GetItemAt(1)
                        only.X = 3
                        only.Y = 9
                        only.Code = 'bow'
                        if only.Code ~= 'bow' then error('code') end
                        local ok = pcall(function() only.Code = 'missing' end)
                        if ok then error('missing code should fail') end
                        if only.Code ~= 'bow' then error('code rolled back') end
                    ");
                }

                Assert.Equal(1, canvas.ItemCount);
                var placed = canvas.GetItemAt(1);
                Assert.Same(bow, placed.Item);
                Assert.Equal("bow", placed.Code);
                Assert.Equal(3, placed.X);
                Assert.Equal(9, placed.Y);
                Assert.Null(canvas.GetItemAt(0));
                Assert.Null(canvas.GetItemAt(2));

                var fork = src.Fork("item-canvas-lua-fork");
                try
                {
                    var forked = Assert.IsType<ItemCanvas>(fork.Layouts.FindLayout("items").Root);
                    Assert.Equal(1, forked.ItemCount);
                    var forkedItem = forked.GetItemAt(1);
                    Assert.Equal(3, forkedItem.X);
                    Assert.Equal(9, forkedItem.Y);
                    Assert.NotSame(bow, forkedItem.Item);
                    Assert.Equal("bow", forkedItem.Code);
                    var forkedBow = Assert.IsType<EmoTracker.Data.Items.ToggleItem>(forkedItem.Item);
                    Assert.Equal(bow.DefinitionId, forkedBow.DefinitionId);
                    Assert.Same(fork, forkedBow.OwnerState);
                    Assert.Same(bow, canvas.GetItemAt(1).Item);
                }
                finally
                {
                    fork.Dispose();
                }
            }
            finally
            {
                src.Dispose();
            }
        }

        static EmoTracker.Data.Items.ToggleItem Register(string code, string name, TrackerState state)
        {
            var item = new EmoTracker.Data.Items.ToggleItem { Name = name };
            item.OwnerState = state;
            item.AddProvidedCodes(code);
            state.Items.RegisterItem(item);
            state.Items.BuildCodeIndex();
            state.RegisterModel(item);
            return item;
        }
    }
}
