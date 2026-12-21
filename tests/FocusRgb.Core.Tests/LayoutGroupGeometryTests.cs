using FocusRgb.Core.Rendering;

namespace FocusRgb.Core.Tests
{
    public sealed class LayoutGroupGeometryTests
    {
        [Fact]
        public void Spacing_UsesLocalDimensions_WhenDeviceIsRotated()
        {
            var panel = new Strip("panel", "z", [new("a", new(0, 0)), new("b", new(3, 2))],
                new(0.5, 0.5, 90, 2d / 64, 3.5 / 64));
            var spacing = new LayoutGroupGeometry.Spacing([panel], 64);
            Assert.Equal(7, spacing.Width);
            Assert.Equal(8, spacing.Height);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public void Scale_KeepsOppositeSideFixed_WhenDraggingRightEdgeOrBottomRightCorner(double y)
        {
            var panel = new Strip("panel", "z", [new("a", new(0, 0)), new("b", new(1, 1))],
                new(0.5, 0.5, 0, 1d / 64, 1d / 64));
            var spacing = new LayoutGroupGeometry.Spacing([panel], 64);
            var b = spacing.Footprint;
            var scaled = spacing.Scale(2, y, false, pivot: new(b.Left, y == 1 ? b.Center.Y : b.Top));
            Assert.Equal(new LayoutGroupGeometry.Bounds(b.Left, b.Top, b.Left + 2 * b.Width, b.Top + y * b.Height),
                LayoutGroupGeometry.Measure(scaled));
        }

        [Theory]
        [InlineData(3, 2)]
        [InlineData(2, 3)]
        public void Scale_UsesSmallerNaturalRatio_WhenRelocking(double x, double y)
        {
            var panel = new Strip("panel", "z", [new("a", new(0, 0)), new("b", new(1, 1))],
                new(0.5, 0.5, 0, x / 64, y / 64));
            var result = new LayoutGroupGeometry.Spacing([panel], 64).Scale(1, 1, false, relock: true);
            Assert.Equal(2d / 64, result[0].Placement!.ScaleX);
            Assert.Equal(2d / 64, result[0].Placement!.ScaleY);
            Assert.Equal(LayoutGroupGeometry.Measure([panel]).Center, LayoutGroupGeometry.Measure(result).Center);
        }

        [Fact]
        public void Scale_UsesCanvasCentersAndLocalSpacing_WhenMembersAreRotated()
        {
            var pair = Pair();
            var scaled = new LayoutGroupGeometry.Spacing(pair, 4).Scale(1.25, 1, false);
            var first = LayoutGroupGeometry.Measure([scaled[0]]);
            var second = LayoutGroupGeometry.Measure([scaled[1]]);
            Assert.Equal(0.3125, second.Center.X - first.Center.X, 10);
            Assert.Equal(0.625, second.Center.Y, 10);
            Assert.Equal(0.3125, second.Height, 10);
            Assert.Equal(90, scaled[1].Placement!.Rotation);
        }

        [Theory]
        [InlineData(0.5, 0.1, 0.5)]
        [InlineData(0.5, 2, 1)]
        [InlineData(2, 0.1, 1)]
        [InlineData(2, 5, 4)]
        public void Scale_ClampsWithoutShrinkingLegacyLayouts_WhenOutsideRange(double scale, double factor, double expected)
        {
            var strip = Pair()[0] with { Placement = new(0.4, 0.5, ScaleX: scale / 64) };
            var result = new LayoutGroupGeometry.Spacing([strip], 64).Scale(factor, 1, true);
            Assert.Equal(expected, result[0].Placement!.ScaleX * 64);
            Assert.Equal(LayoutGroupGeometry.Measure([strip]).Center.X, LayoutGroupGeometry.Measure(result).Center.X, 10);
        }

        [Fact]
        public void Scale_AllowsOnlyContraction_WhenAlreadyOversized()
        {
            var strip = new Strip("long", "a", Enumerable.Range(0, 600).Select(i => new Led($"led-{i}")).ToArray(),
                new(-0.5, 0.5, ScaleX: 1198d / 512));
            var spacing = new LayoutGroupGeometry.Spacing([strip], 512);
            Assert.Equal(strip, spacing.Scale(2, 2, true)[0]);
            Assert.Equal(599d / 512, spacing.Scale(0.1, 0.1, true)[0].Placement!.ScaleX);
            var nearEdge = Pair()[0] with { Placement = new(0.01, 0.5, ScaleX: 1d / 64) };
            var limited = new LayoutGroupGeometry.Spacing([nearEdge], 64).Scale(4, 4, true);
            Assert.Equal(0, LayoutGroupGeometry.Measure(limited).Left, 10);
        }

        private static Strip[] Pair() =>
        [
            new("a", "z", [new("0"), new("1")], new(0.125, 0.25, ScaleX: 0.25)),
            new("b", "z", [new("0"), new("1")], new(0.5, 0.5, 90, 0.25), true, true)
        ];

        [Fact]
        public void Transform_PreservesSpacingAroundFootprintCenter_WhenRotatedAndTranslated()
        {
            var pair = Pair();
            var moved = LayoutGroupGeometry.Transform(pair, 0.125, -0.25, 90);
            Assert.Equal(0.6875, moved[0].Placement!.X, 10);
            Assert.Equal(0.0625, moved[0].Placement!.Y, 10);
            Assert.Equal(0.4375, moved[1].Placement!.X, 10);
            Assert.Equal(0.4375, moved[1].Placement!.Y, 10);
            var reset = LayoutGroupGeometry.Reset(moved, 90);
            Assert.Equal(0.3125, reset[0].Placement!.X, 10);
            Assert.Equal(0.25, reset[0].Placement!.Y, 10);
            Assert.Equal(90, reset[1].Placement!.Rotation);
            Assert.Equal(pair[1] with { Placement = reset[1].Placement }, reset[1]);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Align_LeavesNoEmptyCellAndCentersCrossAxis_WhenMembersHaveDifferentAngles(bool horizontal)
        {
            var pair = Pair();
            var aligned = LayoutGroupGeometry.Align(pair, horizontal, 64);
            var first = aligned[0].SamplePosition(1);
            var second = aligned[1].SamplePosition(1);
            Assert.Equal(1d / 64, horizontal ? second.X - first.X : second.Y - first.Y, 10);
            Assert.Equal(horizontal ? first.Y : first.X - 0.125, horizontal ? second.Y + 0.125 : second.X, 10);
            Assert.Equal(90, aligned[1].Placement!.Rotation);
        }

        [Fact]
        public void Stack_KeepsActiveOrigin_WhenAlreadyInsideFirstCell()
        {
            var pair = Pair();
            pair[0] = pair[0] with { Placement = new(0, 0, ScaleX: 0.25) };
            var stacked = LayoutGroupGeometry.Stack(pair, pair[0]);
            Assert.All(stacked, s => Assert.Equal(pair[0].Placement, s.Placement));
        }

        [Fact]
        public void Stack_PreservesMemberShapeAndScale_WhenCoordinatesAreCustom()
        {
            var pair = Pair();
            var active = pair[0] with { Leds = [new("0", new(0, 0)), new("1", new(1, 0.5))] };
            Point2D[] path = [new(0, 0), new(0.5, 0.25), new(1, 0)];
            var other = pair[1] with
            {
                Leds = [new("x"), new("y"), new("z")],
                Placement = new Placement(0.5, 0.5, 90, 0.5, 0.75) { SamplePath = path }
            };
            var stacked = LayoutGroupGeometry.Stack([active, other], active);
            Assert.Same(other.Leds, stacked[1].Leds);
            Assert.Equal(active.SamplePosition(0), stacked[1].SamplePosition(2));
            Assert.Equal(new Point2D(0.375, 0.4375), stacked[1].SamplePosition(1));
            Assert.Equal(new Point2D(0.625, 0.25), stacked[1].SamplePosition(0));
            Assert.Same(path, stacked[1].Placement!.SamplePath);
            Assert.Equal(0.5, stacked[1].Placement!.ScaleX);
            Assert.Equal(0.75, stacked[1].Placement!.ScaleY);
        }
    }
}
