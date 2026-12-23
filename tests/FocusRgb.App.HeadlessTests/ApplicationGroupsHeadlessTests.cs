using FocusRgb.App.Views;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using FocusRgb.App.ViewModels;
using FocusRgb.Core.Persistence;
using FocusRgb.TestSupport;

namespace FocusRgb.App.HeadlessTests
{
    public sealed class ApplicationGroupsHeadlessTests
    {
        [AvaloniaFact]
        public async Task ApplicationGroups_PreservesOriginal_WhenEditingAndRemovingCopy()
        {
            using var temp = new TempDirectory(nameof(ApplicationGroupsHeadlessTests));
            var store = new LocalStateStore(temp.Path);
            var startup = await store.InitializeAsync(DateTimeOffset.UtcNow, TestContext.Current.CancellationToken);
            var model = MainWindowViewModel.CreatePersistent(startup.Snapshot!, store);
            var window = new MainWindow(model, temp.Path);
            window.GetLogicalDescendants().OfType<TabItem>().Single(tab => Equals(tab.Header, "Application Groups")).IsSelected = true;
            window.Show();
            try
            {
                var original = model.Groups.EditingApplicationGroup!.Id;
                var boxes = window.GetVisualDescendants().OfType<TextBox>();
                var manual = boxes.Single(box => AutomationProperties.GetName(box) == "Manual executable name" && box.IsEffectivelyVisible);
                var name = boxes.Single(box => AutomationProperties.GetName(box) == "Application group name");
                var list = window.GetVisualDescendants().OfType<ListBox>().Single(box => ReferenceEquals(box.ItemsSource, model.Groups.DraftExecutables));
                var initial = model.Groups.DraftExecutables.ToArray();
                var expected = initial.Append("editor.exe");
                manual.Text = "editor.exe";
                window.ClickButton("Add name");
                var saved = await window.ClickAndReadSettingsAsync("Save", temp.Path);
                Assert.Equal(expected, saved.ApplicationGroups!.Single(group => group.Id == original).Executables);

                name.Text = "Tools";
                var copied = await window.ClickAndReadSettingsAsync("Save As", temp.Path);
                var copy = copied.ApplicationGroups!.Single(group => group.DisplayName == "Tools");
                Assert.NotEqual(original, copy.Id);
                Assert.Equal(expected, copy.Executables);
                Assert.Equal(copy.Id, model.Groups.EditingApplicationGroup!.Id);

                list.SelectedItem = "editor.exe";
                window.ClickButton("Remove application");
                manual.Text = "tools.exe";
                window.ClickButton("Add name");
                var edited = await window.ClickAndReadSettingsAsync("Save", temp.Path);
                Assert.Equal(expected, edited.ApplicationGroups!.Single(group => group.Id == original).Executables);
                Assert.Equal(initial.Append("tools.exe"), edited.ApplicationGroups!.Single(group => group.Id == copy.Id).Executables);

                var removed = await window.ClickAndReadSettingsAsync("Remove", temp.Path);
                Assert.DoesNotContain(removed.ApplicationGroups!, group => group.Id == copy.Id);
                Assert.Equal(expected, removed.ApplicationGroups!.Single(group => group.Id == original).Executables);
            }
            finally
            {
                window.AllowClose();
                window.Close();
            }
        }
    }
}
