namespace FocusRgb.Core.Protocol
{
    public sealed record DriverDevicesListResult(DriverDevice[] Devices);
    public sealed record DriverDevice(string DeviceId, string PhysicalId, string DisplayName, bool Online, DriverZone[] Zones);
    public sealed record DriverZone(string ZoneId, int LedCount);
    public sealed record DriverFrameParameters(long Sequence, DriverFrameDevice[] Devices);
    public sealed record DriverFrameDevice(string DeviceId, DriverFrameZone[] Zones);
    public sealed record DriverFrameZone(string ZoneId, byte[] Rgb);
    public sealed record DriverReleaseParameters(string[] DeviceIds);
    public sealed record DriverOutcome(string DeviceId, string Outcome);
    public sealed record DriverResult(DriverOutcome[] Outcomes);
}
