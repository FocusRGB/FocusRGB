using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using FocusRgb.App.ViewModels;
using FocusRgb.App.ViewModels.Items;
using FocusRgb.App.Views;
using FocusRgb.Core.Configuration;
using FocusRgb.Core.Persistence;
using FocusRgb.Core.Rendering;
using FocusRgb.TestSupport;

namespace FocusRgb.App.HeadlessTests
{
    public sealed class ProfilesHeadlessTests
    {
        [AvaloniaFact]
        public async Task Profiles_ProtectsDefaultAndPersistsMonitor_WhenEditingAndRemovingCopy()
        {
            using var temp = new TempDirectory(nameof(ProfilesHeadlessTests));
            var token = TestContext.Current.CancellationToken;
            var store = new LocalStateStore(temp.Path);
            var layouts = NativeLayoutsDocument.CreateDefault();
            await store.SaveLayoutsAsync(new(1, [.. layouts.Layouts, new("desk", "Desk", [])]), token);
            var startup = await store.InitializeAsync(DateTimeOffset.UtcNow, token);
            var model = MainWindowViewModel.CreatePersistent(startup.Snapshot!, store, capture: new MonitorList());
            var window = new MainWindow(model, temp.Path);
            window.GetLogicalDescendants().OfType<TabItem>().Single(tab => Equals(tab.Header, "Profiles")).IsSelected = true;
            window.Show();
            try
            {
                Assert.Equal("default", model.Profile.EditingProfile!.Id);
                Assert.False(window.VisibleButton("Remove").IsEffectivelyEnabled);
                Assert.True(window.VisibleButton("Preview saved output (10s)").IsEffectivelyEnabled);
                Assert.True(window.VisibleButton("Stop output preview").IsEffectivelyEnabled);

                var name = window.GetVisualDescendants().OfType<TextBox>().Single(box => box.IsEffectivelyVisible);
                var effect = window.ProfilesView.FindControl<ComboBox>("ProfileEffectPicker")!;
                var layout = window.ProfilesView.FindControl<ComboBox>("ProfileLayoutPicker")!;
                var monitor = window.ProfilesView.FindControl<Grid>("MonitorRow")!.GetLogicalDescendants().OfType<ComboBox>().Single();
                Assert.False(monitor.IsEffectivelyVisible);
                name.Text = "Cinema";
                effect.SelectedItem = model.Profile.ProfileEffectOptions.Single(item => item.ResourceId == "screen-ambience");
                layout.SelectedItem = model.Profile.ProfileLayoutOptions.Single(item => item.ResourceId == "desk");
                Assert.True(monitor.IsEffectivelyVisible);
                monitor.SelectedItem = model.Profile.MonitorOptions.Single(item => item.ResourceId == "second");
                var copied = await window.ClickAndReadSettingsAsync("Save As", temp.Path);
                var copy = copied.Profiles!.Single(profile => profile.DisplayName == "Cinema");
                Assert.NotEqual("default", copy.Id);
                Assert.Equal(copy.Id, model.Profile.EditingProfile!.Id);
                Assert.Equal("screen-ambience", copy.BuiltIn!.EffectId);
                Assert.Equal("desk", copy.BuiltIn.LayoutId);
                Assert.Equal("second", copy.BuiltIn.ScreenAmbience!.MonitorId);

                name.Text = "Evening";
                var saved = await window.ClickAndReadSettingsAsync("Save", temp.Path);
                Assert.Equal("Evening", saved.Profiles!.Single(profile => profile.Id == copy.Id).DisplayName);
                name.Text = "Discard";
                monitor.SelectedIndex = 0;
                Assert.Equal("", model.Profile.SelectedMonitor!.ResourceId);
                Assert.True(model.IsProfileDirty);
                window.ClickButton("Cancel");
                Assert.False(model.IsProfileDirty);
                Assert.Equal("Evening", name.Text);
                Assert.Equal("second", Assert.IsType<ProviderResourceOptionViewModel>(monitor.SelectedItem).ResourceId);

                var removed = await window.ClickAndReadSettingsAsync("Remove", temp.Path);
                Assert.DoesNotContain(removed.Profiles!, profile => profile.Id == copy.Id);
                var original = removed.Profiles!.Single(profile => profile.Id == "default");
                Assert.Equal("Default", original.DisplayName);
                Assert.Equal("aurora", original.BuiltIn!.EffectId);
                Assert.Equal("starter", original.BuiltIn.LayoutId);
                Assert.Null(original.BuiltIn.ScreenAmbience);
            }
            finally
            {
                window.AllowClose();
                window.Close();
            }
        }

        private sealed class MonitorList : IScreenCapture
        {
            public IReadOnlyList<ScreenMonitor> GetMonitors() => [new("second", "Second monitor")];
            public IScreenSession Open(string? monitorId) => throw new InvalidOperationException();
        }
    }
}
