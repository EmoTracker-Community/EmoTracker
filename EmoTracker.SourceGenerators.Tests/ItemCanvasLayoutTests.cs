using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Themes.Fluent;
using EmoTracker.UI.Controls;
using System.Threading;
using Xunit;

namespace EmoTracker.SourceGenerators.Tests
{
    /// <summary>
    /// Headless layout checks for <see cref="ItemCanvasPanel"/>. The session
    /// stays inside this class so the rest of the suite does not run under
    /// the Avalonia test framework.
    /// </summary>
    public class ItemCanvasLayoutTests
    {
        static readonly HeadlessUnitTestSession sSession = HeadlessUnitTestSession.StartNew(
            typeof(ItemCanvasHeadlessApp));

        [Fact]
        public void PositionChange_RemeasuresTheBox()
        {
            Run(() =>
            {
                var panel = new ItemCanvasPanel();
                var box = Box(0, 0, 32, 32);
                panel.Children.Add(box);
                panel.Measure(Size.Infinity);
                panel.Arrange(new Rect(panel.DesiredSize));

                Assert.True(panel.IsMeasureValid);
                Assert.Equal(32, panel.DesiredSize.Width);

                Canvas.SetLeft(box, 40);

                Assert.False(panel.IsMeasureValid);
                panel.Measure(Size.Infinity);
                Assert.Equal(72, panel.DesiredSize.Width);
            });
        }

        [Fact]
        public void DesiredSize_RunsFromOriginToTheFarEdge()
        {
            Run(() =>
            {
                var panel = new ItemCanvasPanel();
                panel.Children.Add(Box(0, 0, 32, 32));
                panel.Children.Add(Box(40, 8, 16, 16));

                panel.Measure(Size.Infinity);

                Assert.Equal(56, panel.DesiredSize.Width);
                Assert.Equal(32, panel.DesiredSize.Height);
            });
        }

        [Fact]
        public void NegativeCoordinates_StayOutsideTheOrigin()
        {
            Run(() =>
            {
                var panel = new ItemCanvasPanel();
                var hanging = Box(-10, -4, 32, 20);
                panel.Children.Add(hanging);
                panel.Children.Add(Box(10, 0, 8, 8));

                panel.Measure(Size.Infinity);
                panel.Arrange(new Rect(panel.DesiredSize));

                // The box still starts at (0, 0). The part of an icon that
                // sits above or left of the origin is outside that box.
                Assert.Equal(22, panel.DesiredSize.Width);
                Assert.Equal(16, panel.DesiredSize.Height);
                Assert.Equal(-10, hanging.Bounds.X);
                Assert.Equal(-4, hanging.Bounds.Y);
            });
        }

        [Fact]
        public void ExplicitSize_IsTheBoxAViewboxScales()
        {
            Run(() =>
            {
                // Same shape as the item_canvas template: a grid with an
                // explicit width and height around the icon panel. The icon
                // is smaller than that box, so a wrong host would scale 16x16.
                var panel = new ItemCanvasPanel();
                panel.Children.Add(Box(0, 0, 16, 16));
                var host = new Grid { Width = 200, Height = 80 };
                host.Children.Add(panel);

                host.Measure(Size.Infinity);
                Assert.Equal(200, host.DesiredSize.Width);
                Assert.Equal(80, host.DesiredSize.Height);

                var viewbox = new Viewbox
                {
                    Stretch = Stretch.Uniform,
                    Child = host,
                };
                viewbox.Measure(new Size(400, 100));

                // min(400/200, 100/80) = 1.25, so the slot is 250 x 100.
                Assert.Equal(250, viewbox.DesiredSize.Width, 3);
                Assert.Equal(100, viewbox.DesiredSize.Height, 3);
            });
        }

        [Fact]
        public void Viewbox_ScalesTheIconBoundsUniformly()
        {
            Run(() =>
            {
                var panel = new ItemCanvasPanel();
                panel.Children.Add(Box(0, 0, 32, 32));
                panel.Children.Add(Box(40, 8, 16, 16));

                var viewbox = new Viewbox
                {
                    Stretch = Stretch.Uniform,
                    Child = panel,
                };
                viewbox.Measure(new Size(400, 100));

                // Content is 56 x 32. min(400/56, 100/32) = 100/32.
                double scale = 100.0 / 32.0;
                Assert.Equal(56 * scale, viewbox.DesiredSize.Width, 3);
                Assert.Equal(100, viewbox.DesiredSize.Height, 3);
            });
        }

        [Fact]
        public void Viewbox_ScalesTheOriginAnchoredBoxWhenAnIconHangsOutside()
        {
            Run(() =>
            {
                var panel = new ItemCanvasPanel();
                panel.Children.Add(Box(-10, -4, 32, 20));

                var viewbox = new Viewbox
                {
                    Stretch = Stretch.Uniform,
                    Child = panel,
                };
                // Panel reports 22 x 16, so both axes scale by 2 into 44 x 32.
                viewbox.Measure(new Size(44, 32));

                Assert.Equal(44, viewbox.DesiredSize.Width, 3);
                Assert.Equal(32, viewbox.DesiredSize.Height, 3);
            });
        }

        static Control Box(double x, double y, double width, double height)
        {
            var box = new Border { Width = width, Height = height };
            Canvas.SetLeft(box, x);
            Canvas.SetTop(box, y);
            return box;
        }

        static void Run(System.Action action)
        {
            sSession.Dispatch(action, CancellationToken.None).GetAwaiter().GetResult();
        }
    }

    public class ItemCanvasHeadlessApp : Application
    {
        public override void Initialize()
        {
            Styles.Add(new FluentTheme());
        }

        public static AppBuilder BuildAvaloniaApp()
            => AppBuilder.Configure<ItemCanvasHeadlessApp>()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions());
    }
}
