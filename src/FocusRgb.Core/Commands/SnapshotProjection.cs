using FocusRgb.Core.Configuration;
using FocusRgb.Core.Selection;

namespace FocusRgb.Core.Commands
{
    internal static class SnapshotProjection
    {
        internal static SelectionRuntimeStatus ProjectRuntimeStatus(
            SelectionStateDocument state,
            SelectionReason reason,
            SelectionRuntimeStatus? current)
        {
            if (current is null) return SelectionCommandService.GetStatus(state, reason);
            return new SelectionRuntimeStatus
            {
                Sequence = current.Sequence,
                Mode = state.Mode!,
                Desired = new SelectionDecision
                {
                    ProfileId = state.Mode == "manual" ? state.ManualProfile! : state.LastSelectedProfile!,
                    Reason = reason
                },
                Effective = current.Effective,
                Applied = current.Applied,
                Pending = current.Pending,
                Notifications = current.Notifications,
                AppliedDetail = current.AppliedDetail
            };
        }

        internal static SettingsDocument Clone(SettingsDocument settings)
        {
            var result = SettingsJson.Load(SettingsJson.Serialize(settings));
            return result.Settings ?? throw new InvalidOperationException("Validated settings could not be copied.");
        }

        internal static bool OnlyBrightnessChanged(SettingsDocument current, SettingsDocument candidate)
        {
            string Without(SettingsDocument settings) => SettingsJson.Serialize(new()
            {
                SchemaVersion = settings.SchemaVersion,
                Application = settings.Application!.WithBrightness(null),
                Plugins = settings.Plugins,
                Selection = settings.Selection,
                Profiles = settings.Profiles,
                ApplicationGroups = settings.ApplicationGroups,
                Rules = settings.Rules,
                AdditionalProperties = settings.AdditionalProperties
            });
            return SettingsJson.Serialize(current) != SettingsJson.Serialize(candidate)
                && Without(current) == Without(candidate);
        }

        internal static SelectionStateDocument Clone(SelectionStateDocument state)
        {
            var result = StateJson.Load(StateJson.Serialize(state));
            return result.State ?? throw new InvalidOperationException("Validated selection state could not be copied.");
        }

        internal static GameCatalogDocument Clone(GameCatalogDocument catalog)
        {
            var result = GameCatalogJson.Load(GameCatalogJson.Serialize(catalog));
            return result.Catalog ?? throw new InvalidOperationException("Validated game catalog could not be copied.");
        }
    }
}
