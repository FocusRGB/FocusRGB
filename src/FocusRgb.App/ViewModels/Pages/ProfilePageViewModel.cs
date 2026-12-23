using FocusRgb.App.ViewModels.Items;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using FocusRgb.App.Diagnostics;
using FocusRgb.App.Plugins;
using FocusRgb.Core.Commands;
using FocusRgb.Core.Configuration;
using FocusRgb.Core.Coordination;
using FocusRgb.Core.Persistence;
using FocusRgb.Core.Protocol;
using FocusRgb.Core.Rendering;
using FocusRgb.Core.Selection;

namespace FocusRgb.App.ViewModels.Pages
{
    public sealed class ProfilePageViewModel : PageViewModel
    {
        private readonly MainWindowViewModel _shell;

        internal ProfilePageViewModel(MainWindowViewModel shell) => _shell = shell;

        internal ProfileOptionViewModel? _editingProfile;
        private string _profileName = "";
        private string? _draftProvider;
        private string _profileEffect = "";
        private string _profileLayout = "";
        private ProviderResourceOptionViewModel? _selectedProfileEffect;
        private ProviderResourceOptionViewModel? _selectedProfileLayout;
        private string _profileResourceStatus = "Provider resources have not been loaded.";
        private int _profileResourceRevision;
        private string _profileFallbackKind = "native-setup";
        private ProfileOptionViewModel? _profileFallbackProfile;
        private bool _profileLivePreview;
        private bool _isProfileDirty;
        private bool _loadingProfileDraft;
        private string _profileEditorStatus = "Edit the selected profile below.";
        public ProfileOptionViewModel? EditingProfile
        {
            get => _editingProfile;
            set
            {
                var discarded = _editingProfile is not null && !ReferenceEquals(_editingProfile, value) && IsProfileDirty;
                if (!Set(ref _editingProfile, value)) return;
                RaiseChanged(nameof(HasEditingProfile));
                RaiseChanged(nameof(CanRemoveEditingProfile));
                _loadingProfileDraft = true;
                ProfileName = value?.DisplayName ?? "";
                ProfileEffect = value?.EffectName ?? "";
                ProfileLayout = value?.LayoutName ?? "";
                LoadProfileFallback(value);
                LoadSavedProviderResources(value);
                _loadingProfileDraft = false;
                IsProfileDirty = false;
                if (discarded) ProfileEditorStatus = "Unsaved profile changes were discarded when the selection changed.";
                if (_shell._pluginGateway is not null) _ = RefreshProfileResourcesAsync();
            }
        }

        public string ProfileName { get => _profileName; set => SetProfileDraft(ref _profileName, value); }
        public string ProfileEffect { get => _profileEffect; set => SetProfileDraft(ref _profileEffect, value); }
        public string ProfileLayout { get => _profileLayout; set => SetProfileDraft(ref _profileLayout, value); }
        public ObservableCollection<ProviderResourceOptionViewModel> ProfileEffectOptions { get; } = [];
        public ObservableCollection<ProviderResourceOptionViewModel> ProfileLayoutOptions { get; } = [];
        private ProviderResourceOptionViewModel? _selectedMonitor;
        public bool IsScreenAmbience => _shell.IsBuiltIn && SelectedProfileEffect?.ResourceId == OfflineRenderer.ScreenAmbienceId;
        public ObservableCollection<ProviderResourceOptionViewModel> MonitorOptions { get; } = [];
        public ProviderResourceOptionViewModel? SelectedMonitor
        {
            get => _selectedMonitor;
            set
            {
                if (value is not null)
                {
                    SetProfileDraft(ref _selectedMonitor, value);
                }
            }
        }

        public ProviderResourceOptionViewModel? SelectedProfileEffect
        {
            get => _selectedProfileEffect;
            set
            {
                if (!Set(ref _selectedProfileEffect, value)) return;
                RaiseChanged(nameof(IsScreenAmbience));
                var textChanged = value is not null && ProfileEffect != value.DisplayName;
                if (value is not null) ProfileEffect = value.DisplayName;
                if (!_loadingProfileDraft && !textChanged) UpdateProfileDraftState();
            }
        }
        public ProviderResourceOptionViewModel? SelectedProfileLayout
        {
            get => _selectedProfileLayout;
            set
            {
                if (!Set(ref _selectedProfileLayout, value)) return;
                var textChanged = value is not null && ProfileLayout != value.DisplayName;
                if (value is not null) ProfileLayout = value.DisplayName;
                if (!_loadingProfileDraft && !textChanged) UpdateProfileDraftState();
            }
        }
        public string ProfileResourceStatus
        {
            get => _profileResourceStatus;
            internal set => Set(ref _profileResourceStatus, value);
        }
        public string ProfileFallbackKind
        {
            get => _profileFallbackKind;
            set
            {
                if (!SetProfileDraft(ref _profileFallbackKind, value)) return;
                RaiseChanged(nameof(IsProfileFallback));
            }
        }
        public ProfileOptionViewModel? ProfileFallbackProfile
        {
            get => _profileFallbackProfile;
            set => SetProfileDraft(ref _profileFallbackProfile, value);
        }
        public IReadOnlyList<string> ProfileFallbackKinds { get; } = ["native-setup", "profile"];
        public bool IsProfileFallback => ProfileFallbackKind == "profile";
        public bool ProfileLivePreview
        {
            get => _profileLivePreview;
            set
            {
                if (!Set(ref _profileLivePreview, value) || !value || !IsProfileDirty) return;
                ProfilePreviewRevision++;
                RaiseChanged(nameof(ProfilePreviewRevision));
                ProfileEditorStatus = "Draft preview updated in the editor; output is sent after Save.";
            }
        }
        public bool IsProfileDirty { get => _isProfileDirty; internal set => Set(ref _isProfileDirty, value); }
        public int ProfilePreviewRevision { get; private set; }
        public string ProfileEditorStatus { get => _profileEditorStatus; internal set => Set(ref _profileEditorStatus, value); }
        public bool HasEditingProfile => EditingProfile is not null;
        public bool CanRemoveEditingProfile => EditingProfile is not null && EditingProfile.Id != "default";
        public async Task RefreshProfileResourcesAsync(CancellationToken cancellationToken = default)
        {
            var revision = Interlocked.Increment(ref _profileResourceRevision);
            var profile = EditingProfile;
            if (_shell.IsBuiltIn || _shell._pluginGateway is null || profile is null) return;
            var binding = _shell.TemplateFor(profile.Id).Bindings!.FirstOrDefault();
            var effectDraft = DraftResource(SelectedProfileEffect, ProfileEffect);
            var layoutDraft = string.Equals(ProfileLayout, "Current provider layout", StringComparison.Ordinal)
                ? null
                : DraftResource(SelectedProfileLayout, ProfileLayout);
            try
            {
                var pluginId = binding?.Plugin ?? (effectDraft is null ? null : _draftProvider)
                    ?? _shell.EnabledPluginIds.FirstOrDefault(id => _shell._pluginGateway.GetCapabilities(id)?.Any(capability =>
                        capability.Id == "provider.effect.select" && capability.Support is "supported" or "unverified") == true);
                if (pluginId is null)
                {
                    LoadSavedProviderResources(profile);
                    return;
                }
                var capabilities = _shell._pluginGateway.GetCapabilities(pluginId);
                if (capabilities is null)
                {
                    if (revision == _profileResourceRevision && ReferenceEquals(profile, EditingProfile))
                    {
                        ReplaceResourceOptions(ProfileEffectOptions, [], effectDraft, retainCurrent: false);
                        ReplaceResourceOptions(ProfileLayoutOptions, [], layoutDraft, retainCurrent: true);
                        SelectProviderResources(effectDraft, layoutDraft);
                        ProfileResourceStatus = $"Plugin '{pluginId}' is unavailable; current choices are shown as unavailable.";
                    }
                    return;
                }

                var effect = await LoadCatalogAsync(pluginId, "effect", capabilities, cancellationToken);
                var layout = await LoadCatalogAsync(pluginId, "layout", capabilities, cancellationToken);
                if (revision != _profileResourceRevision || !ReferenceEquals(profile, EditingProfile)) return;
                effectDraft = DraftResource(SelectedProfileEffect, ProfileEffect);
                layoutDraft = string.Equals(ProfileLayout, "Current provider layout", StringComparison.Ordinal)
                    ? null
                    : DraftResource(SelectedProfileLayout, ProfileLayout);

                _draftProvider = binding is null ? pluginId : null;
                ReplaceResourceOptions(ProfileEffectOptions, effect.Items, effectDraft, retainCurrent: false);
                ReplaceResourceOptions(ProfileLayoutOptions, layout.Items, layoutDraft, retainCurrent: true);
                SelectProviderResources(effectDraft, layoutDraft);
                var resolvedByName = binding?.Effect?.ResourceId is null
                    && SelectedProfileEffect?.ResourceId is not null
                    && SelectedProfileEffect.DisplayName == binding?.Effect?.DisplayName;
                var provider = binding is null ? $"Choose an effect and save to configure {_shell.PluginLabel(pluginId)}. " : "";
                ProfileResourceStatus = $"{provider}Effects: {effect.Status} Layouts: {layout.Status}"
                    + (resolvedByName ? " Resolved by name; save to pin the provider ID." : "");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                AppLog.Write($"Provider catalog refresh failed: {exception.Message}");
                if (revision == _profileResourceRevision && ReferenceEquals(profile, EditingProfile))
                    ProfileResourceStatus = $"Provider catalogs could not be refreshed: {exception.Message}";
            }
        }

        public async Task SaveProfileAsync(CancellationToken cancellationToken = default)
        {
            if (EditingProfile is null) return;
            if (!_shell.BeginSettingsSave()) return;
            try
            {
                var name = EditingProfile.Id == "default"
                    ? EditingProfile.DisplayName
                    : MainWindowViewModel.RequiredName(ProfileName, "Profile");
                var replacement = CreateProfileSettings(EditingProfile.Id, name, _shell.TemplateFor(EditingProfile.Id));
                var candidate = WithProfiles(_shell._settings.Profiles!
                    .Select(profile => profile.Id == EditingProfile.Id ? replacement : profile)
                    .ToList());
                var error = await _shell.SaveCandidateAsync(candidate, cancellationToken);
                if (error is not null)
                {
                    ProfileEditorStatus = error;
                    return;
                }

                var binding = replacement.Bindings!.FirstOrDefault();
                EditingProfile.DisplayName = name;
                EditingProfile.EffectName = binding?.Effect?.DisplayName ?? "";
                EditingProfile.LayoutName = binding?.Layout?.DisplayName ?? "Current provider layout";
                ReloadProfileDraft();
                if (!_shell.IsBuiltIn && binding is not null && _draftProvider is not null)
                {
                    await RefreshProfileResourcesAsync(cancellationToken);
                }
                _shell.NotifyStateChanged(nameof(_shell.SelectedProfile));
                ProfileEditorStatus = _shell.SavedStatus($"Saved {EditingProfile.DisplayName}.");
            }
            finally
            {
                _shell.EndSettingsSave();
            }
        }

        public async Task SaveProfileAsAsync(CancellationToken cancellationToken = default)
        {
            if (!_shell.BeginSettingsSave()) return;
            try
            {
                var name = MainWindowViewModel.RequiredName(ProfileName, "New Profile");
                var id = MainWindowViewModel.UniqueId(name, _shell.Profiles.Select(item => item.Id));
                var created = CreateProfileSettings(id, name, _shell.TemplateFor(EditingProfile?.Id ?? "default"));
                var candidate = WithProfiles([.. _shell._settings.Profiles!, created]);
                var error = await _shell.SaveCandidateAsync(candidate, cancellationToken);
                if (error is not null)
                {
                    ProfileEditorStatus = error;
                    return;
                }

                var profile = MainWindowViewModel.CreateProfileOption(created);
                _shell.Profiles.Add(profile);
                EditingProfile = profile;
                _shell.MappingEditor.NewProfile = profile;
                ProfileEditorStatus = _shell.SavedStatus($"Saved {name} as a new profile.");
            }
            finally
            {
                _shell.EndSettingsSave();
            }
        }

        public async Task RemoveProfileAsync(CancellationToken cancellationToken = default)
        {
            if (EditingProfile is null) return;
            if (!_shell.BeginSettingsSave()) return;
            try
            {
                if (EditingProfile.Id == "default")
                {
                    ProfileEditorStatus = "Default is protected and cannot be removed.";
                    return;
                }
                if (_shell._settings.Rules!.Any(rule => rule.Profile == EditingProfile.Id)
                    || _shell.MappingEditor.AppliedMappings.Any(mapping => mapping.ProfileId == EditingProfile.Id)
                    || _shell.MappingEditor.Mappings.Any(mapping => mapping.SelectedProfile.Id == EditingProfile.Id))
                {
                    ProfileEditorStatus = "rules: reassign or remove Focuses that use this profile first.";
                    return;
                }
                var fallbackOwner = _shell._settings.Profiles!
                    .Select((profile, index) => new { Profile = profile, Index = index })
                    .FirstOrDefault(item => item.Profile.Fallback!.Any(fallback =>
                        fallback.Kind == "profile" && fallback.Profile == EditingProfile.Id));
                if (fallbackOwner is not null)
                {
                    ProfileEditorStatus = $"profiles[{fallbackOwner.Index}].fallback: reassign this profile first.";
                    return;
                }

                var removed = EditingProfile.DisplayName;
                var candidate = WithProfiles(_shell._settings.Profiles!
                    .Where(profile => profile.Id != EditingProfile.Id)
                    .ToList());
                var error = await _shell.SaveCandidateAsync(candidate, cancellationToken);
                if (error is not null)
                {
                    ProfileEditorStatus = error;
                    return;
                }

                if (ReferenceEquals(_shell.SelectedProfile, EditingProfile))
                    _shell.SelectedProfile = _shell.Profiles.First(profile => !ReferenceEquals(profile, EditingProfile));
                _shell.Profiles.Remove(EditingProfile);
                EditingProfile = _shell.Profiles.Count > 0 ? _shell.Profiles[0] : null;
                _shell.MappingEditor.NewProfile = EditingProfile;
                ProfileEditorStatus = _shell.SavedStatus($"Removed {removed}.");
            }
            finally
            {
                _shell.EndSettingsSave();
            }
        }

        public void CancelProfile()
        {
            ReloadProfileDraft();
            if (!_shell.IsBuiltIn && EditingProfile is not null)
            {
                var binding = _shell.TemplateFor(EditingProfile.Id).Bindings!.FirstOrDefault();
                SelectProviderResources(binding?.Effect, binding?.Layout);
                IsProfileDirty = false;
            }
            ProfilePreviewRevision++;
            RaiseChanged(nameof(ProfilePreviewRevision));
            ProfileEditorStatus = "Profile draft restored to the last saved values.";
        }

        internal void ReloadProfileDraft(bool sourceChanged = false)
        {
            if (EditingProfile is null) return;
            _loadingProfileDraft = true;
            ProfileName = EditingProfile.DisplayName;
            ProfileEffect = EditingProfile.EffectName;
            ProfileLayout = EditingProfile.LayoutName;
            LoadProfileFallback(EditingProfile);
            if (_shell.IsBuiltIn || sourceChanged)
            {
                LoadSavedProviderResources(EditingProfile);
            }
            _loadingProfileDraft = false;
            IsProfileDirty = false;
        }

        private void LoadProfileFallback(ProfileOptionViewModel? profile)
        {
            var saved = profile is null ? null : _shell._settings.Profiles!.Single(item => item.Id == profile.Id);
            var fallback = saved?.Fallback?.FirstOrDefault();
            ProfileFallbackKind = fallback?.Kind ?? "native-setup";
            ProfileFallbackProfile = fallback?.Kind == "profile"
                ? _shell.Profiles.FirstOrDefault(item => item.Id == fallback.Profile)
                : null;
        }

        internal static ProviderResourceOptionViewModel LoadNativeOptions(
            ObservableCollection<ProviderResourceOptionViewModel> options,
            IEnumerable<(string Id, string Name)> catalog, string id,
            StringComparison comparison = StringComparison.Ordinal)
        {
            foreach (var item in catalog)
            {
                options.Add(new() { ResourceId = item.Id, DisplayName = item.Name, IsAvailable = true });
            }
            var selected = options.FirstOrDefault(item => string.Equals(item.ResourceId, id, comparison));
            if (selected is null)
            {
                selected = new() { ResourceId = id, DisplayName = id, IsAvailable = false, UnavailableReason = "choose a replacement" };
                options.Add(selected);
            }
            return selected;
        }

        internal void RefreshMonitors()
        {
            if (_shell.IsBuiltIn)
            {
                LoadMonitors(SelectedMonitor?.ResourceId);
            }
        }

        private void LoadMonitors(string? monitorId)
        {
            MonitorOptions.Clear();
            MonitorOptions.Add(new() { ResourceId = "", DisplayName = "Primary", IsAvailable = true });
            SelectedMonitor = LoadNativeOptions(MonitorOptions,
                (_shell._capture?.GetMonitors() ?? []).Select(item => (item.Id, item.Name)), monitorId ?? "", StringComparison.OrdinalIgnoreCase);
        }

        private void LoadSavedProviderResources(ProfileOptionViewModel? profile)
        {
            Interlocked.Increment(ref _profileResourceRevision);
            _draftProvider = null;
            ProfileEffectOptions.Clear();
            ProfileLayoutOptions.Clear();
            SelectedProfileEffect = null;
            SelectedProfileLayout = null;
            if (profile is null) return;
            var saved = _shell.TemplateFor(profile.Id);
            if (_shell.IsBuiltIn)
            {
                var choice = saved.BuiltIn ?? BuiltInSelection.Default;
                SelectedProfileEffect = LoadNativeOptions(ProfileEffectOptions,
                    OfflineRenderer.Effects.Select(item => (item.Id, item.Name)), choice.EffectId);
                SelectedProfileLayout = LoadNativeOptions(ProfileLayoutOptions,
                    _shell._layouts.Layouts.Select(item => (item.Id, item.Name)), choice.LayoutId);
                LoadMonitors(choice.ScreenAmbience?.MonitorId);
                ProfileResourceStatus = "Built-in effects use the LEDs assigned to the selected layout.";
                return;
            }
            var binding = saved.Bindings!.FirstOrDefault();
            if (binding is null)
            {
                ProfileResourceStatus = "External provider unconfigured. Enable a provider, choose an effect and save.";
                return;
            }
            ReplaceResourceOptions(ProfileEffectOptions, [], binding.Effect, retainCurrent: false);
            ReplaceResourceOptions(ProfileLayoutOptions, [], binding.Layout, retainCurrent: true);
            SelectProviderResources(binding.Effect, binding.Layout);
            ProfileResourceStatus = $"Plugin '{binding.Plugin}' has not reported its catalogs yet.";
        }

        private async Task<ResourceCatalogLoad> LoadCatalogAsync(
            string pluginId,
            string kind,
            IReadOnlyList<PluginCapability> capabilities,
            CancellationToken cancellationToken)
        {
            var capability = capabilities.SingleOrDefault(item => item.Id == $"provider.{kind}.catalog");
            if (capability is null || capability.Support == "unsupported")
                return new ResourceCatalogLoad([], capability?.Reason?.Message ?? $"{kind} catalog unsupported.");
            var selection = capabilities.SingleOrDefault(item => item.Id == $"provider.{kind}.select");
            if (selection is null || selection.Support == "unsupported")
                return new ResourceCatalogLoad([], selection?.Reason?.Message ?? $"{kind} selection unsupported.");
            var result = await _shell._pluginGateway!.ListCatalogAsync(pluginId, kind, cancellationToken);
            if (!result.IsSuccess)
                return new ResourceCatalogLoad([], result.ErrorMessage!);
            if (result.Value!.Support != "supported")
                return new ResourceCatalogLoad([], result.Value.Reason?.Message ?? $"{kind} catalog unsupported.");
            return new ResourceCatalogLoad(result.Value.Items, $"{result.Value.Items.Count} reported.");
        }

        private static void ReplaceResourceOptions(
            ObservableCollection<ProviderResourceOptionViewModel> target,
            IReadOnlyList<PluginCatalogItem> items,
            ResourceReference? saved,
            bool retainCurrent)
        {
            target.Clear();
            if (retainCurrent)
            {
                target.Add(new ProviderResourceOptionViewModel
                {
                    ResourceId = null,
                    DisplayName = "Current provider layout",
                    IsAvailable = true
                });
            }
            foreach (var item in items)
            {
                target.Add(new ProviderResourceOptionViewModel
                {
                    ResourceId = item.ResourceId,
                    DisplayName = item.DisplayName,
                    IsAvailable = item.Available,
                    UnavailableReason = item.Reason?.Message
                });
            }
            var savedMatches = saved is null
                ? []
                : target.Where(item => item.DisplayName == saved.DisplayName).ToList();
            if (saved is not null
                && !target.Any(item => item.ResourceId == saved.ResourceId
                    && item.DisplayName == saved.DisplayName)
                && (saved.ResourceId is not null || savedMatches.Count != 1))
            {
                target.Add(new ProviderResourceOptionViewModel
                {
                    ResourceId = saved.ResourceId,
                    DisplayName = saved.DisplayName!,
                    IsAvailable = false,
                    UnavailableReason = "not reported by the provider"
                });
            }
        }

        private void SelectProviderResources(ResourceReference? effect, ResourceReference? layout)
        {
            SelectedProfileEffect = MatchSaved(ProfileEffectOptions, effect);
            SelectedProfileLayout = layout is null
                ? ProfileLayoutOptions.FirstOrDefault(item => item.ResourceId is null)
                : MatchSaved(ProfileLayoutOptions, layout);
        }

        private static ResourceReference? DraftResource(
            ProviderResourceOptionViewModel? selected,
            string displayName) => string.IsNullOrEmpty(displayName) ? null : new()
            {
                ResourceId = selected?.DisplayName == displayName ? selected.ResourceId : null,
                DisplayName = displayName
            };

        private static ProviderResourceOptionViewModel? MatchSaved(
            IEnumerable<ProviderResourceOptionViewModel> options,
            ResourceReference? saved)
        {
            if (saved is null) return null;
            var values = options.ToList();
            if (saved.ResourceId is not null)
                return values.FirstOrDefault(item => item.ResourceId == saved.ResourceId
                    && item.DisplayName == saved.DisplayName);
            var matches = values.Where(item => item.DisplayName == saved.DisplayName).ToList();
            return matches.Count == 1
                ? matches[0]
                : matches.SingleOrDefault(item => item.ResourceId is null);
        }

        private ProfileSettings CreateProfileSettings(string id, string name, ProfileSettings template)
        {
            if (_shell.IsBuiltIn)
            {
                var choice = template.BuiltIn ?? BuiltInSelection.Default;
                return new ProfileSettings
                {
                    Id = id,
                    DisplayName = name,
                    Bindings = template.Bindings,
                    Fallback = template.Fallback,
                    AdditionalProperties = template.AdditionalProperties,
                    BuiltIn = new(SelectedProfileEffect?.ResourceId ?? choice.EffectId,
                        SelectedProfileLayout?.ResourceId ?? choice.LayoutId)
                    {
                        ScreenAmbience = SelectedMonitor?.ResourceId is { Length: > 0 } monitorId ? new(monitorId) : null
                    }
                };
            }
            var binding = template.Bindings!.FirstOrDefault() ?? new BindingSettings
            {
                Id = "main",
                Plugin = _draftProvider,
                RenderingAuthority = "provider",
                DeviceScope = new() { Kind = "provider-managed" }
            };
            var savedFallback = template.Fallback!.FirstOrDefault();
            var effectName = ProfileEffect.Trim();
            var layoutName = ProfileLayout.Trim();
            var effect = new ResourceReference
            {
                ResourceId = SelectedProfileEffect?.DisplayName == effectName
                    ? SelectedProfileEffect.ResourceId
                    : binding.Effect?.DisplayName == effectName ? binding.Effect.ResourceId : null,
                DisplayName = effectName,
                AdditionalProperties = binding.Effect?.AdditionalProperties
            };
            ResourceReference? layout = null;
            if (!string.IsNullOrWhiteSpace(layoutName)
                && !string.Equals(layoutName, "Current provider layout", StringComparison.Ordinal))
            {
                layout = new ResourceReference
                {
                    ResourceId = SelectedProfileLayout?.DisplayName == layoutName
                        ? SelectedProfileLayout.ResourceId
                        : binding.Layout?.DisplayName == layoutName ? binding.Layout.ResourceId : null,
                    DisplayName = layoutName,
                    AdditionalProperties = binding.Layout?.AdditionalProperties
                };
            }

            return new ProfileSettings
            {
                Id = id,
                DisplayName = name,
                BuiltIn = template.BuiltIn,
                Bindings = template.Bindings!.Count == 0 && effectName.Length == 0 ? [] :
                [
                    new BindingSettings
                    {
                        Id = binding.Id,
                        Plugin = binding.Plugin,
                        RenderingAuthority = binding.RenderingAuthority,
                        DeviceScope = binding.DeviceScope,
                        Effect = effect,
                        Layout = layout,
                        AdditionalProperties = binding.AdditionalProperties
                    }
                ],
                Fallback =
                [
                    ProfileFallbackKind == "profile"
                        ? new FallbackSettings
                        {
                            Kind = "profile",
                            Profile = ProfileFallbackProfile?.Id,
                            AdditionalProperties = savedFallback?.Kind == "profile"
                                ? savedFallback.AdditionalProperties
                                : null
                        }
                        : new FallbackSettings
                        {
                            Kind = "native-setup",
                            AdditionalProperties = savedFallback?.Kind == "native-setup"
                                ? savedFallback.AdditionalProperties
                                : null
                        }
                ],
                AdditionalProperties = template.AdditionalProperties
            };
        }

        private SettingsDocument WithProfiles(List<ProfileSettings> profiles) => new()
        {
            SchemaVersion = _shell._settings.SchemaVersion,
            Application = _shell._settings.Application,
            Plugins = _shell._settings.Plugins,
            Selection = _shell._settings.Selection,
            Profiles = profiles,
            ApplicationGroups = _shell._settings.ApplicationGroups,
            Rules = _shell._settings.Rules,
            AdditionalProperties = _shell._settings.AdditionalProperties
        };

        private bool SetProfileDraft<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
        {
            if (!Set(ref field, value, propertyName)) return false;
            if (_loadingProfileDraft) return true;
            UpdateProfileDraftState();
            return true;
        }

        private void UpdateProfileDraftState()
        {
            IsProfileDirty = !ProfileDraftMatchesSaved();
            if (ProfileLivePreview)
            {
                ProfilePreviewRevision++;
                RaiseChanged(nameof(ProfilePreviewRevision));
                ProfileEditorStatus = "Draft preview updated in the editor; output is sent after Save.";
            }
            else
            {
                ProfileEditorStatus = IsProfileDirty
                    ? "Profile changes are waiting for Save."
                    : "Profile draft matches the saved values.";
            }
        }

        private bool ProfileDraftMatchesSaved()
        {
            if (EditingProfile is null) return true;
            var saved = _shell.TemplateFor(EditingProfile.Id);
            var fallback = saved.Fallback!.FirstOrDefault();
            if (_shell.IsBuiltIn)
            {
                var choice = saved.BuiltIn ?? BuiltInSelection.Default;
                return ProfileName == EditingProfile.DisplayName
                    && SelectedProfileEffect?.ResourceId == choice.EffectId
                    && SelectedProfileLayout?.ResourceId == choice.LayoutId
                    && string.Equals(SelectedMonitor?.ResourceId, choice.ScreenAmbience?.MonitorId ?? "", StringComparison.OrdinalIgnoreCase);
            }
            var binding = saved.Bindings!.FirstOrDefault();
            var savedEffect = binding?.Effect;
            var savedLayoutResource = binding?.Layout;
            var savedLayout = binding?.Layout?.DisplayName ?? "Current provider layout";
            return ProfileName == EditingProfile.DisplayName
                && ProfileEffect == (savedEffect?.DisplayName ?? "")
                && ResourceMatchesSaved(SelectedProfileEffect, savedEffect)
                && ProfileLayout == savedLayout
                && ResourceMatchesSaved(SelectedProfileLayout, savedLayoutResource)
                && ProfileFallbackKind == (fallback?.Kind ?? "native-setup")
                && (ProfileFallbackKind != "profile" || ProfileFallbackProfile?.Id == fallback?.Profile);
        }

        private static bool ResourceMatchesSaved(
            ProviderResourceOptionViewModel? selected,
            ResourceReference? saved) => saved is null
                ? selected?.ResourceId is null
                : selected?.DisplayName == saved.DisplayName
                    && (saved.ResourceId is null || selected?.ResourceId == saved.ResourceId);

        private sealed record ResourceCatalogLoad(
            IReadOnlyList<PluginCatalogItem> Items,
            string Status);
    }
}
