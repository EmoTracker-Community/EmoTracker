using EmoTracker.Data.Layout;
using EmoTracker.Data.Sessions;
using Newtonsoft.Json.Linq;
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
    }
}
