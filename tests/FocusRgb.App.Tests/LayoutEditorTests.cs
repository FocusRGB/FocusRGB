using FocusRgb.App.ViewModels;
using FocusRgb.Core.Configuration;
using FocusRgb.Core.Persistence;
using FocusRgb.TestSupport;

namespace FocusRgb.App.Tests
{
    public sealed class LayoutEditorTests
    {
        [Fact]
        public void Position_UsesTopLeftPixelCoordinates_WhenMovingAcrossCells()
        {
            var editor = MainWindowViewModel.CreatePreview().LayoutEditor;
            Assert.Equal("17, 24", editor.Position);
            editor.Transform(dx: 1d / 64, dy: -1d / 64);
            Assert.Equal("18, 23", editor.Position);
            var p = editor.Current!.Placement!;
            editor.Transform(dx: -p.X, dy: -p.Y);
            Assert.Equal("0, 0", editor.Position);
            editor.ToggleDirect();
            Assert.Empty(editor.Position);
        }

        [Fact]
        public void Preview_SamplesDisplayedCellCenters_WhenGridSnapsTransformedLeds()
        {
            var editor = MainWindowViewModel.CreatePreview().LayoutEditor;
            editor.Effect = editor.Effects[4];
            editor.Transform(dx: 0.006, angle: 17, x: 0.36);
            editor.Reverse();
            var continuous = editor.Frame!.Samples;
            editor.ToggleGrid();
            var strip = editor.Current!;
            for (var i = 0; i < strip.Leds.Length; i++)
            {
                var point = strip.SamplePosition(i);
                var center = (Math.Floor(point.X * 64) + 0.5) / 64;
                Assert.Equal(editor.Effect.Sample(new(center, 0)), editor.Frame.Samples[i].Color);
            }
            editor.ToggleGrid();
            Assert.Equal(continuous.ToArray(), editor.Frame.Samples.ToArray());
        }

        [Fact]
        public void Preview_PreservesTargetsAndRestoresPlacement_WhenEditingMonitorOnly()
        {
            var editor = MainWindowViewModel.CreatePreview().LayoutEditor;
            editor.Index = 1;
            editor.ToggleIncluded();
            editor.Index = 2;
            editor.ToggleIncluded();
            editor.Index = 0;
            var samples = editor.Frame!.Samples;
            Assert.Equal(30, samples.Length);
            Assert.All(samples, s => Assert.Equal("virtual-strip", s.Target.DeviceId));
            editor.Effect = editor.Effects[3];
            var color = editor.Frame.Samples[0].Color;
            Assert.NotEqual(samples[0].Color, color);
            editor.Transform(dx: 0.1, angle: 45, x: 2, y: 0.3);
            Assert.NotEqual(color, editor.Frame.Samples[0].Color);
            var placement = editor.Current!.Placement;
            editor.Reverse();
            editor.ToggleDirect();
            Assert.Null(editor.Current.Placement);
            Assert.Equal(editor.Effect.Stops[^1], editor.Frame.Samples[0].Color);
            Assert.Equal(samples.Select(s => s.Target), editor.Frame.Samples.Select(s => s.Target));
            editor.ToggleDirect();
            Assert.Equal(placement, editor.Current.Placement);
            editor.ToggleIncluded();
            Assert.Null(editor.Frame);
            editor.Cancel();
            Assert.False(editor.IsDirty);
            Assert.Equal(106, editor.Frame!.Samples.Length);
        }

        [Fact]
        public async Task SaveAs_ProtectsReferencesAndRestoresEdits_WhenRestarted()
        {
            using var temp = new TempDirectory(nameof(LayoutEditorTests));
            var token = TestContext.Current.CancellationToken;
            var store = new LocalStateStore(temp.Path);
            var startup = (await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!;
            var model = MainWindowViewModel.CreatePersistent(startup, store);
            model.LightingSource = "FocusRGB Built-in";
            Assert.True(await model.SaveApplicationSettingsAsync(token));
            var editor = model.LayoutEditor;
            await editor.RemoveAsync();
            Assert.Contains("protected", editor.Status);
            editor.Name = "Monitor";
            editor.Index = 1;
            editor.ToggleIncluded();
            editor.Index = 2;
            editor.ToggleIncluded();
            editor.Index = 0;
            editor.Transform(angle: 35);
            editor.ToggleGrid();
            editor.ZoomIn();
            await editor.SaveAsAsync();
            Assert.False(editor.IsDirty);
            Assert.Equal(2, model.ProfileLayoutOptions.Count);
            Assert.Equal("starter", model.SelectedProfileLayout!.ResourceId);
            model.SelectedProfileLayout = model.ProfileLayoutOptions[1];
            model.SelectedProfileEffect = model.ProfileEffectOptions[3];
            await model.SaveProfileAsync(token);
            await editor.RemoveAsync();
            Assert.Contains(model.ProfileName, editor.Status);
            var restart = (await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!;
            var restored = MainWindowViewModel.CreatePersistent(restart, store).LayoutEditor;
            Assert.Equal("Monitor", restored.Name);
            Assert.Equal(30, restored.Frame!.Samples.Length);
            Assert.Equal(35, restored.Current!.Placement!.Rotation);
            Assert.Equal("sunset", restored.Effect.Id);
            Assert.False(restored.Grid);
            Assert.Equal(1, restored.Zoom);
            model.SelectedProfileLayout = model.ProfileLayoutOptions[0];
            await model.SaveProfileAsync(token);
            await editor.RemoveAsync();
            Assert.Single(model.ProfileLayoutOptions);
            Assert.Equal("starter", editor.Selected!.Id);
        }

        [Fact]
        public async Task SaveUnsavedChangesAsync_BlocksExitBeforeSavingOtherDrafts_WhenLayoutSaveFails()
        {
            using var temp = new TempDirectory(nameof(LayoutEditorTests));
            var token = TestContext.Current.CancellationToken;
            var store = new LocalStateStore(temp.Path);
            var startup = (await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!;
            var model = MainWindowViewModel.CreatePersistent(startup, store);
            model.EditingProfile = model.Profiles[1];
            model.ProfileName = "Pending profile";
            model.LayoutEditor.Name = "";

            Assert.False(await model.SaveUnsavedChangesAsync(EditorDrafts.Layouts));
            Assert.False(await model.SaveUnsavedChangesAsync(EditorDrafts.All));
            Assert.True(model.LayoutEditor.IsDirty);
            Assert.Equal("", model.LayoutEditor.Name);
            Assert.True(model.IsProfileDirty);
        }

        [Fact]
        public async Task Save_PreservesDraftAndProfileChoices_WhenNewerLayoutFileAppears()
        {
            using var temp = new TempDirectory(nameof(LayoutEditorTests));
            var token = TestContext.Current.CancellationToken;
            var store = new LocalStateStore(temp.Path);
            var startup = (await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!;
            var model = MainWindowViewModel.CreatePersistent(startup, store);
            model.LightingSource = "FocusRGB Built-in";
            Assert.True(await model.SaveApplicationSettingsAsync(token));
            var editor = model.LayoutEditor;
            editor.Name = "Unsaved";
            var file = Path.Combine(temp.Path, LocalStateStore.LayoutsFileName);
            const string newer = """{"schemaVersion":2}""";
            await File.WriteAllTextAsync(file, newer, token);
            await editor.SaveAsAsync();
            Assert.True(editor.IsDirty);
            Assert.NotEmpty(editor.Status);
            Assert.Single(model.ProfileLayoutOptions);
            Assert.Equal(newer, await File.ReadAllTextAsync(file, token));
        }

        [Fact]
        public async Task AddDevices_PreservesExistingLedCounts_WhenLoadingLegacyLayout()
        {
            using var temp = new TempDirectory(nameof(LayoutEditorTests));
            var token = TestContext.Current.CancellationToken;
            var store = new LocalStateStore(temp.Path);
            var layout = NativeLayoutsDocument.CreateDefault().Layouts[0];
            var strip = layout.Strips[0];
            var old = layout with { Strips = [strip with { Leds = strip.Leds[..7] }] };
            Assert.True((await store.SaveLayoutsAsync(new(1, [old]), token)).IsSuccess);
            var file = Path.Combine(temp.Path, LocalStateStore.LayoutsFileName);
            var bytes = await File.ReadAllBytesAsync(file, token);
            var startup = (await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!;
            var editor = MainWindowViewModel.CreatePersistent(startup, store).LayoutEditor;
            Assert.Single(editor.Devices);
            editor.AddDevices();
            Assert.Equal([7, 60, 16], editor.Draft.Strips.Select(s => s.Leds.Length));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(file, token));
            await editor.SaveAsync();
            Assert.False(editor.CanAdd);
            Assert.Equal(7, editor.Current!.Leds.Length);
        }
    }
}
