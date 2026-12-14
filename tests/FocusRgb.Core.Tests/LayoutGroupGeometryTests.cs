using FocusRgb.Core.Rendering;

namespace FocusRgb.Core.Tests
{
    public sealed class LayoutGroupGeometryTests
    {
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
