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
        }

        [Fact]
        public void Load_ResetsVisibilityAndPreservesLegacyDirectStrips_WhenSwitchingLayouts()
        {
            var document = NativeLayoutsDocument.CreateDefault();
            var starter = document.Layouts[0];
            var direct = starter.Strips[0] with { Placement = null };
            var legacy = starter with { Id = "legacy", Strips = [direct] };
            var editor = new LayoutEditorViewModel(new(1, [starter, legacy]), BuiltInSelection.Default, null, _ => { });
            editor.ToggleHidden();
            Assert.True(editor.Hidden);
            Assert.False(editor.IsDirty);
            editor.Selected = legacy;
            editor.ToggleHidden();
            Assert.False(editor.CanHide);
            Assert.False(editor.Hidden);
            Assert.Empty(editor.Position);
            Assert.Equal("Not on canvas", editor.Devices[0].Mode);
            Assert.Single(editor.UnplacedDevices, d => d.Label == "Monitor strip");
            Assert.Equal(30, editor.Frame!.Samples.Length);
            editor.Selected = starter;
            Assert.False(editor.Hidden);
            Assert.Equal("Canvas", editor.Devices[0].Mode);
        }

        [Fact]
        public void Preview_SamplesDisplayedCellCenters_WhenGridSnapsTransformedLeds()
        {
            var editor = MainWindowViewModel.CreatePreview().LayoutEditor;
            editor.Effect = editor.Effects[4];
            editor.Transform(dx: 0.006, angle: 17);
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
        public void Preview_PreservesTargetsAndPlacement_WhenHidingMonitorOnly()
        {
            var editor = MainWindowViewModel.CreatePreview().LayoutEditor;
            editor.Index = 1;
            editor.ToggleEnabled();
            editor.Index = 2;
            editor.ToggleEnabled();
            editor.Index = 0;
            var samples = editor.Frame!.Samples;
            Assert.Equal(30, samples.Length);
            Assert.All(samples, s => Assert.Equal("virtual-strip", s.Target.DeviceId));
            editor.Effect = editor.Effects[3];
            var color = editor.Frame.Samples[0].Color;
            Assert.NotEqual(samples[0].Color, color);
            editor.Transform(dx: 0.1, angle: 45);
            Assert.NotEqual(color, editor.Frame.Samples[0].Color);
            var placement = editor.Current!.Placement;
            editor.Reverse();
            editor.ToggleHidden();
            Assert.False(editor.CanTransform);
            editor.Transform(dx: 1, angle: 90);
            Assert.Equal(placement, editor.Current.Placement);
            Assert.Equal(samples.Select(s => s.Target), editor.Frame.Samples.Select(s => s.Target));
            editor.ToggleHidden();
            Assert.True(editor.CanTransform);
            Assert.Equal(placement, editor.Current.Placement);
            editor.ToggleEnabled();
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
            editor.ToggleEnabled();
            editor.Index = 2;
            editor.ToggleEnabled();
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
        public void RemoveFromCanvas_RestoresPlacementAndSamples_WhenAddedBack()
        {
            var editor = MainWindowViewModel.CreatePreview().LayoutEditor;
            editor.Transform(dx: 0.1, angle: 45);
            var moved = editor.Current!.Placement;
            editor.RemoveFromCanvas();
            Assert.True(editor.IsDirty);
            Assert.Equal(2, editor.PlacedDevices.Length);
            Assert.Same(Assert.Single(editor.UnplacedDevices), editor.SelectedUnplaced);
            Assert.Null(editor.SelectedPlaced);
            Assert.Equal(76, editor.Frame!.Samples.Length);
            Assert.Equal("Not on canvas", editor.SelectedUnplaced!.Mode);
            editor.AddToCanvas();
            Assert.Equal(moved, editor.Current!.Placement);
            Assert.Equal(106, editor.Frame!.Samples.Length);
            Assert.Empty(editor.UnplacedDevices);
            Assert.Equal("Monitor strip", editor.SelectedPlaced!.Label);
            editor.ResetSelected();
            Assert.Equal("17, 32", editor.Position);
            Assert.Equal(0, editor.Current.Placement!.Rotation);
            Assert.True(editor.IsDirty);
        }

        [Fact]
        public void ResetSelected_CentersCustomDeviceAndRestoresCellSpacing_WhenKnownFromAnotherLayout()
        {
            var starter = NativeLayoutsDocument.CreateDefault().Layouts[0];
            var custom = starter.Strips[0] with { DeviceId = "custom", Placement = new(0, 0, 90, 0.25, 2) };
            var other = starter with { Id = "other", Strips = [custom] };
            var editor = new LayoutEditorViewModel(new(1, [starter, other]), BuiltInSelection.Default, null, _ => { });
            editor.SelectedUnplaced = Assert.Single(editor.UnplacedDevices);
            Assert.Equal("custom / main", editor.SelectedUnplaced!.Label);
            editor.AddToCanvas();
            Assert.True(editor.IsDirty);
            Assert.Same(custom.Leds, editor.Current!.Leds);
            editor.Cancel();
            editor.Selected = other;
            editor.ResetSelected();
            var reset = editor.Current!.Placement!;
            Assert.Equal(0, reset.Rotation);
            Assert.Equal(29d / 64, reset.ScaleX);
            Assert.Equal(1, reset.ScaleY);
            Assert.Equal("17, 32", editor.Position);
            Assert.True(editor.IsDirty);
        }

        [Fact]
        public void ResizeCanvas_PreservesSpacingAndFitsUnplacedDevices_WhenChangingGridSize()
        {
            var editor = MainWindowViewModel.CreatePreview().LayoutEditor;
            editor.GrowCanvas();
            Assert.Equal(72, editor.GridSize);
            Assert.True(editor.IsDirty);
            editor.ShrinkCanvas();
            Assert.Equal(64, editor.GridSize);
            editor.Index = 1;
            editor.RemoveFromCanvas();
            editor.FitCanvas();
            Assert.Equal(60, editor.GridSize);
            editor.AddToCanvas();
            foreach (var strip in editor.Draft.Strips)
            {
                var cells = Enumerable.Range(0, strip.Leds.Length)
                    .Select(i => (int)Math.Floor(strip.SamplePosition(i).X * editor.GridSize)).ToArray();
                Assert.Equal(Enumerable.Range(cells[0], strip.Leds.Length), cells);
                Assert.InRange(cells[0], 0, editor.GridSize - strip.Leds.Length);
                Assert.Equal(64d / 60, strip.Placement!.ScaleY, 8);
            }
            editor.ResetSelected();
            Assert.Equal("0, 30", editor.Position);
            Assert.Equal(59d / 60, editor.Current!.Placement!.ScaleX);
            Assert.Equal(1, editor.Current.Placement.ScaleY);
            editor.Cancel();
            Assert.Equal(64, editor.GridSize);
        }

        [Theory]
        [InlineData(1, 16)]
        [InlineData(5, 16)]
        [InlineData(117, 117)]
        [InlineData(300, 256)]
        public void FitCanvas_ClampsSize_WhenLongestStripHasCustomCount(int count, int size)
        {
            var starter = NativeLayoutsDocument.CreateDefault().Layouts[0];
            var strip = starter.Strips[0] with
            {
                Placement = null,
                Leds = Enumerable.Range(0, count).Select(i => new FocusRgb.Core.Rendering.Led($"led-{i}")).ToArray()
            };
            var editor = new LayoutEditorViewModel(new(1, [starter with { Strips = [strip] }]),
                BuiltInSelection.Default, null, _ => { });
            editor.FitCanvas();
            Assert.Equal(size, editor.GridSize);
            Assert.True(editor.IsDirty);
            editor.AddToCanvas();
            Assert.Equal(count, editor.Frame!.Samples.Length);
            editor.ResetSelected();
            Assert.Equal(Math.Max(0, (size - count) / 2),
                (int)Math.Floor(editor.Current!.SamplePosition(0).X * size));
            Assert.Empty(NativeLayoutsJson.Validate(new(1, [editor.Draft])));
        }

        [Fact]
        public async Task AddToCanvas_PreservesExistingLedCounts_WhenLoadingLegacyLayout()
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
            Assert.Single(editor.PlacedDevices);
            Assert.Equal(2, editor.UnplacedDevices.Length);
            foreach (var device in editor.UnplacedDevices.ToArray())
            {
                editor.SelectedUnplaced = editor.UnplacedDevices.Single(item => item.Label == device.Label);
                editor.AddToCanvas();
            }
            Assert.Equal([7, 60, 16], editor.Draft.Strips.Select(s => s.Leds.Length));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(file, token));
            await editor.SaveAsync();
            Assert.False(editor.CanAdd);
            Assert.Equal(7, editor.Current!.Leds.Length);
        }
    }
}
