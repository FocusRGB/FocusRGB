using System.Text.Json;
using System.Text.Json.Serialization;

namespace FocusRgb.Core.Configuration
{
    /// <summary>Preserves fields introduced by other readers when a document is edited.</summary>
    public abstract class ExtensibleConfiguration
    {
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? AdditionalProperties { get; init; }
    }

    /// <summary>User-owned profiles and rules, separate from runtime intent and native fallback.</summary>
    public sealed class SettingsDocument : ExtensibleConfiguration
    {
        public int? SchemaVersion { get; init; }
        public ApplicationSettings? Application { get; init; }
        public PluginSettings? Plugins { get; init; }
        public SelectionSettings? Selection { get; init; }
        public List<ProfileSettings>? Profiles { get; init; }
        public List<ApplicationGroupSettings>? ApplicationGroups { get; init; }
        public List<RuleSettings>? Rules { get; init; }
    }

    /// <summary>Records the local plugin packages the user explicitly allowed the app to launch.</summary>
    public sealed class PluginSettings : ExtensibleConfiguration
    {
        public List<string>? Enabled { get; init; }
    }

    /// <summary>Stores desktop lifecycle, appearance, and diagnostic preferences.</summary>
    public sealed class ApplicationSettings : ExtensibleConfiguration
    {
        public int LightingFrameRate { get; init; } = 30;
        [JsonIgnore]
        public TimeSpan LightingFramePeriod => TimeSpan.FromSeconds(1d / LightingFrameRate);
        public string LightingSource { get; init; } = "external";
        public string? CloseButtonBehavior { get; init; }
        public bool? StartMinimized { get; init; }
        public string? Theme { get; init; }
        public bool? VerboseLogging { get; init; }
        private bool _testDevicesEnabled = true;
        public bool TestDevicesEnabled { get => _testDevicesEnabled; init => _testDevicesEnabled = value; }

        public ApplicationSettings WithTestDevices(bool enabled)
        {
            var copy = (ApplicationSettings)MemberwiseClone();
            copy._testDevicesEnabled = enabled;
            return copy;
        }

        private BrightnessSettings? _brightness = new();
        public BrightnessSettings? Brightness { get => _brightness; init => _brightness = value; }

        public ApplicationSettings WithBrightness(BrightnessSettings? brightness)
        {
            var copy = (ApplicationSettings)MemberwiseClone();
            copy._brightness = brightness;
            return copy;
        }

        public bool? DebuggingMode { get; init; } = false;
        public bool? ShowProfileChangePopup { get; init; } = true;
        public NotificationSettings? Notification { get; init; } = new();
        public bool? IncludeBetaPlugins { get; init; }
        public string? SwitchingSpeed { get; init; } = "normal";
    }

    /// <summary>Output levels in percent. A device's level is a share of the global level.</summary>
    public sealed class BrightnessSettings : ExtensibleConfiguration
    {
        public const int Maximum = 100;
        private const int FullLevel = Maximum * Maximum;

        public int Global { get; init; } = Maximum;

        /// <summary>Levels by physical device ID. A device that is not listed uses the full global level.</summary>
        public Dictionary<string, int>? Devices { get; init; } = [];

        public int ForDevice(string physicalId) => Devices?.TryGetValue(physicalId, out var level) == true ? level : Maximum;

        public BrightnessSettings WithGlobal(int level) =>
            new() { Global = level, Devices = Devices, AdditionalProperties = AdditionalProperties };

        public BrightnessSettings WithDevice(string physicalId, int level)
        {
            var devices = new Dictionary<string, int>(Devices ?? [], StringComparer.Ordinal) { [physicalId] = level };
            if (level == Maximum) { devices.Remove(physicalId); }
            return new() { Global = Global, Devices = devices, AdditionalProperties = AdditionalProperties };
        }

        /// <summary>Scales color bytes in place by global x device, rounding once.</summary>
        public void Scale(string physicalId, Span<byte> rgb)
        {
            var level = Global * ForDevice(physicalId);
            if (level == FullLevel) { return; }
            foreach (ref var value in rgb)
            {
                value = (byte)((value * level + FullLevel / 2) / FullLevel);
            }
        }
    }

    public sealed class NotificationSettings : ExtensibleConfiguration
    {
        public string? Size { get; init; } = "medium";
        public string? Background { get; init; } = "dark";
        public int? DurationSeconds { get; init; } = 3;
    }

    /// <summary>Controls unmatched applications, focus stability, and first-run profile selection.</summary>
    public sealed class SelectionSettings : ExtensibleConfiguration
    {
        public string? DefaultProfile { get; init; }
        public string? Unmatched { get; init; }
        public int? DebounceMs { get; init; }
        public List<string>? IgnoredExecutables { get; init; }
    }

    /// <summary>A reusable output choice whose fallback does not replace user intent.</summary>
    public sealed class ProfileSettings : ExtensibleConfiguration
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public BuiltInSelection? BuiltIn { get; init; }
        public string? Id { get; init; }
        public string? DisplayName { get; init; }
        public List<BindingSettings>? Bindings { get; init; }
        public List<FallbackSettings>? Fallback { get; init; }
    }

    public sealed record ScreenAmbienceSettings(string MonitorId);

    public sealed record BuiltInSelection(string EffectId, string LayoutId)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ScreenAmbienceSettings? ScreenAmbience { get; init; }

        public static BuiltInSelection Default { get; } = new("warm-white", "starter");
    }

    /// <summary>Delegates an effect and optional placement layout to a provider-neutral plugin.</summary>
    public sealed class BindingSettings : ExtensibleConfiguration
    {
        public string? Id { get; init; }
        public string? Plugin { get; init; }
        public string? RenderingAuthority { get; init; }
        public DeviceScopeSettings? DeviceScope { get; init; }
        public ResourceReference? Effect { get; init; }
        public ResourceReference? Layout { get; init; }
    }

    /// <summary>Stores opaque provider identity without deriving it from the display label.</summary>
    public sealed class ResourceReference : ExtensibleConfiguration
    {
        public string? ResourceId { get; init; }
        public string? DisplayName { get; init; }
    }

    /// <summary>Describes the provider-managed scope or reserved explicit device selection.</summary>
    public sealed class DeviceScopeSettings : ExtensibleConfiguration
    {
        public string? Kind { get; init; }
        public List<string>? DeviceIds { get; init; }
    }

    /// <summary>References saved native output or another profile when an integration fails.</summary>
    public sealed class FallbackSettings : ExtensibleConfiguration
    {
        public string? Kind { get; init; }
        public string? Profile { get; init; }
    }

    /// <summary>Stores a reusable named set of executable identities for application mappings.</summary>
    public sealed class ApplicationGroupSettings : ExtensibleConfiguration
    {
        public string? Id { get; init; }
        public string? DisplayName { get; init; }
        public List<string>? Executables { get; init; }
    }

    /// <summary>Maps an application group to a profile; array order is the sole priority.</summary>
    public sealed class RuleSettings : ExtensibleConfiguration
    {
        public string? Id { get; init; }
        public string? ApplicationGroup { get; init; }
        public string? Profile { get; init; }
        public ApplicationMatch? Match { get; init; }
        public string? Eligibility { get; init; }
        /// <summary>Legacy schema field. Readers ignore it; list order defines priority.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? Priority { get; init; }
        public bool? Enabled { get; init; }
    }

    /// <summary>Holds executable matches and the reserved launcher-scoped game matcher.</summary>
    public sealed class ApplicationMatch : ExtensibleConfiguration
    {
        public List<string>? Executables { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public GameMatch? Game { get; init; }
    }

    /// <summary>Retains a game identity for future discovery without assuming foreground state.</summary>
    public sealed class GameMatch : ExtensibleConfiguration
    {
        public string? Launcher { get; init; }
        public string? Id { get; init; }
    }

    /// <summary>Independent native fallback snapshot; provider edits never write this document.</summary>
    public sealed class NativeSetupDocument : ExtensibleConfiguration
    {
        public int? SchemaVersion { get; init; }
        public string? Origin { get; init; }
        public DateTimeOffset? AppliedAt { get; init; }
        public List<BindingSettings>? Bindings { get; init; }
    }

    /// <summary>Persists desired selection intent without claiming that any output was applied.</summary>
    public sealed class SelectionStateDocument : ExtensibleConfiguration
    {
        public int? SchemaVersion { get; init; }
        public string? Mode { get; init; }
        public string? ManualProfile { get; init; }
        public string? LastSelectedProfile { get; init; }
        public DateTimeOffset? UpdatedAt { get; init; }
    }
}
