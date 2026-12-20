namespace FocusRgb.Core.Protocol
{
    public sealed record DriverDevicesListResult(DriverDevice[] Devices);
    public sealed record DriverDevice(string DeviceId, string PhysicalId, string DisplayName, bool Online, DriverZone[] Zones);
    public sealed record DriverZone(string ZoneId, int LedCount,
        [System.Diagnostics.CodeAnalysis.DisallowNull] DriverLed[]? Leds = null!);
    public sealed record DriverLed(string Id, double X, double Y,
        [System.Diagnostics.CodeAnalysis.DisallowNull] string? Label = null!);
    public sealed record DriverFrameParameters(long Sequence, DriverFrameDevice[] Devices);
    public sealed record DriverFrameDevice(string DeviceId, DriverFrameZone[] Zones);
    public sealed record DriverFrameZone(string ZoneId, byte[] Rgb);
    public sealed record PreviewInventoryPart(int Index, bool Last, byte[] Data);
    public sealed record PreviewDriver(string DriverId, string DisplayName, string Status, PreviewDevice[] Devices);
    public sealed record PreviewDevice(string DeviceId, string DisplayName, bool Online, DriverZone[] Zones);
    public sealed record PreviewFrame(string DeviceId, DriverFrameZone[] Zones);
    public sealed record DriverReleaseParameters(string[] DeviceIds);
    public sealed record DriverOutcome(string DeviceId, string Outcome);
    public sealed record DriverResult(DriverOutcome[] Outcomes);
}
