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
    public sealed class GroupsPageViewModel : PageViewModel
    {
        private readonly MainWindowViewModel _shell;

        internal GroupsPageViewModel(MainWindowViewModel shell) => _shell = shell;

        internal ApplicationGroupViewModel? _editingApplicationGroup;
        private string _applicationGroupName = "";
        private string? _selectedDraftExecutable;
        private string _manualExecutable = "";
        private string _applicationGroupEditorStatus = "Select an application group to edit it.";
        public ObservableCollection<string> DraftExecutables { get; } = [];
        public ApplicationGroupViewModel? EditingApplicationGroup
        {
            get => _editingApplicationGroup;
            set
            {
                var discarded = _editingApplicationGroup is not null
                    && !ReferenceEquals(_editingApplicationGroup, value)
                    && (ApplicationGroupName != _editingApplicationGroup.DisplayName
                        || !DraftExecutables.SequenceEqual(_editingApplicationGroup.Executables));
                if (!Set(ref _editingApplicationGroup, value)) return;
                RaiseChanged(nameof(HasEditingApplicationGroup));
                RaiseChanged(nameof(HasNoEditingApplicationGroup));
                ApplicationGroupName = value?.DisplayName ?? "";
                DraftExecutables.Clear();
                if (value is not null)
                    foreach (var executable in value.Executables) DraftExecutables.Add(executable);
                SelectedDraftExecutable = null;
                if (discarded) ApplicationGroupEditorStatus = "Unsaved application-group changes were discarded when the selection changed.";
            }
        }

        public string ApplicationGroupName { get => _applicationGroupName; set => Set(ref _applicationGroupName, value); }
        public string? SelectedDraftExecutable { get => _selectedDraftExecutable; set => Set(ref _selectedDraftExecutable, value); }
        public string ManualExecutable { get => _manualExecutable; set => Set(ref _manualExecutable, value); }
        public string ApplicationGroupEditorStatus { get => _applicationGroupEditorStatus; internal set => Set(ref _applicationGroupEditorStatus, value); }
        public bool HasEditingApplicationGroup => EditingApplicationGroup is not null;
        public bool HasNoEditingApplicationGroup => EditingApplicationGroup is null;
        public bool AddDraftExecutable(string path)
        {
            var executable = Path.GetFileName(path);
            if (string.IsNullOrWhiteSpace(executable)
                || !executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                ApplicationGroupEditorStatus = "Enter a Windows executable name ending in .exe.";
                return false;
            }
            if (!DraftExecutables.Contains(executable, StringComparer.OrdinalIgnoreCase))
                DraftExecutables.Add(executable);
            return true;
        }

        public void AddDetectedExecutable()
        {
            if (_shell.SelectedDetectedExecutable is not null) AddDraftExecutable(_shell.SelectedDetectedExecutable);
        }

        public void AddManualExecutable()
        {
            if (AddDraftExecutable(ManualExecutable)) ManualExecutable = "";
        }

        public void RemoveDraftExecutable()
        {
            if (SelectedDraftExecutable is null) return;
            DraftExecutables.Remove(SelectedDraftExecutable);
            SelectedDraftExecutable = null;
        }

        public async Task SaveApplicationGroupAsync(CancellationToken cancellationToken = default)
        {
            if (EditingApplicationGroup is null) return;
            if (!_shell.BeginSettingsSave()) return;
            try
            {
                var name = MainWindowViewModel.RequiredName(ApplicationGroupName, "Application Group");
                var saved = _shell._settings.ApplicationGroups!.Single(group => group.Id == EditingApplicationGroup.Id);
                var replacement = MainWindowViewModel.CreateApplicationGroupSettings(
                    EditingApplicationGroup.Id, name, DraftExecutables, saved.AdditionalProperties);
                var candidate = _shell.WithMappings(
                    _shell._settings.ApplicationGroups!.Select(group =>
                        group.Id == EditingApplicationGroup.Id ? replacement : group).ToList(),
                    _shell._settings.Rules!);
                var error = await _shell.SaveCandidateAsync(candidate, cancellationToken);
                if (error is not null)
                {
                    ApplicationGroupEditorStatus = error;
                    return;
                }

                EditingApplicationGroup.DisplayName = name;
                ReplaceExecutables(EditingApplicationGroup);
                ApplicationGroupEditorStatus = _shell.SavedStatus($"Saved {name}.");
            }
            finally
            {
                _shell.EndSettingsSave();
            }
        }

        public async Task SaveApplicationGroupAsAsync(CancellationToken cancellationToken = default)
        {
            if (!_shell.BeginSettingsSave()) return;
            try
            {
                var name = MainWindowViewModel.RequiredName(ApplicationGroupName, "New Application Group");
                var id = MainWindowViewModel.UniqueId(name, _shell.ApplicationGroups.Select(item => item.Id));
                var created = MainWindowViewModel.CreateApplicationGroupSettings(id, name, DraftExecutables);
                var candidate = _shell.WithMappings([.. _shell._settings.ApplicationGroups!, created], _shell._settings.Rules!);
                var error = await _shell.SaveCandidateAsync(candidate, cancellationToken);
                if (error is not null)
                {
                    ApplicationGroupEditorStatus = error;
                    return;
                }

                var group = new ApplicationGroupViewModel(id, name, created.Executables!);
                _shell.ApplicationGroups.Add(group);
                _shell.MappingEditor.AddApplicationGroupTarget(group);
                EditingApplicationGroup = group;
                ApplicationGroupEditorStatus = _shell.SavedStatus($"Saved {name} as a new group.");
            }
            finally
            {
                _shell.EndSettingsSave();
            }
        }

        public async Task RemoveApplicationGroupAsync(CancellationToken cancellationToken = default)
        {
            if (EditingApplicationGroup is null) return;
            if (!_shell.BeginSettingsSave()) return;
            try
            {
                if (_shell.MappingEditor.AppliedMappings.Any(mapping => mapping.ApplicationGroupId == EditingApplicationGroup.Id)
                    || _shell.MappingEditor.Mappings.Any(mapping =>
                        mapping.SelectedTarget.ApplicationGroupId == EditingApplicationGroup.Id))
                {
                    ApplicationGroupEditorStatus = "Remove Focuses that use this application group first.";
                    return;
                }
                var removed = EditingApplicationGroup.DisplayName;
                var candidate = _shell.WithMappings(
                    _shell._settings.ApplicationGroups!.Where(group => group.Id != EditingApplicationGroup.Id).ToList(),
                    _shell._settings.Rules!);
                var error = await _shell.SaveCandidateAsync(candidate, cancellationToken);
                if (error is not null)
                {
                    ApplicationGroupEditorStatus = error;
                    return;
                }
                var removedId = EditingApplicationGroup.Id;
                _shell.ApplicationGroups.Remove(EditingApplicationGroup);
                _shell.MappingEditor.RemoveApplicationGroupTarget(removedId);
                EditingApplicationGroup = _shell.ApplicationGroups.Count > 0 ? _shell.ApplicationGroups[0] : null;
                ApplicationGroupEditorStatus = _shell.SavedStatus($"Removed {removed}.");
            }
            finally
            {
                _shell.EndSettingsSave();
            }
        }

        private void ReplaceExecutables(ApplicationGroupViewModel group)
        {
            group.Executables.Clear();
            foreach (var executable in DraftExecutables) group.Executables.Add(executable);
        }
    }
}
