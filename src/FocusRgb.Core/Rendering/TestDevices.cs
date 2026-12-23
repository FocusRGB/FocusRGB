using System.Collections.Immutable;

namespace FocusRgb.Core.Rendering
{
    public static class TestDevices
    {
        public static ImmutableArray<Strip> All { get; } =
        [
            new("test-keyboard", "main", Enumerable.Range(0, 75)
                .Select(i => new Led($"led-{i}", new(i % 15 / 14d, i / 15 / 14d))).ToArray()),
            new("test-mouse", "main", [
                new("left", new(0, 0.25)), new("top", new(0.25, 0)), new("right", new(0.5, 0.25)),
                new("rear-right", new(0.5, 0.75)), new("bottom", new(0.25, 1)), new("rear-left", new(0, 0.75))
            ]),
            new("test-desk-strip", "main", Enumerable.Range(0, 30).Select(i => new Led($"led-{i}")).ToArray())
        ];

        public static string? Name(string deviceId) => deviceId switch
        {
            "test-keyboard" => "Keyboard",
            "test-mouse" => "Mouse",
            "test-desk-strip" => "Desk Strip",
            _ => null
        };
    }
}
