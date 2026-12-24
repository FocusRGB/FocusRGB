using FocusRgb.App.ViewModels;
using FocusRgb.App.ViewModels.Items;
using FocusRgb.App.ViewModels.Pages;
using FocusRgb.Core.Configuration;
using FocusRgb.Core.Persistence;
using FocusRgb.Core.Protocol;
using FocusRgb.Core.Rendering;
using FocusRgb.TestSupport;

namespace FocusRgb.App.Tests
{
    public sealed class LayoutEditorTests
    {
        private static InstalledPluginItemViewModel Desk(bool online, params DriverZone[] zones) =>
            new(new() { Id = "driver", DisplayName = "Driver" })
            {
                Devices = [new("desk", "fake:desk", "Desk", online, zones)]
            };

        private static readonly Strip Section = new("driver/desk", "left", [new("led-0")], new(0.25, 0.5));

        [Fact]
        public void SetDrivers_PreservesPlacementWithoutDuplicates_WhenDeviceReconnects()
        {
            var editor = new LayoutEditorViewModel(new(1, [new("id", "Desk", [Section])]), BuiltInSelection.Default, null, _ => { });
            editor.SetTestDevicesEnabled(false);
            editor.SetDrivers([Desk(true, new DriverZone("left", 1))]);
            editor.SetDrivers([Desk(false, new DriverZone("right", 2))]);
            Assert.Contains("(offline)", Assert.Single(editor.PlacedDevices).Label);
            editor.SetDrivers([]);
            Assert.Contains("(offline)", Assert.Single(editor.PlacedDevices).Label);
            editor.SetDrivers([Desk(true, new DriverZone("left", 1))]);
            Assert.Equal("Desk / left", Assert.Single(editor.Devices).Label);
            Assert.Equal(Section, editor.Current);
            Assert.False(editor.IsDirty);
        }

        [Fact]
        public void RemoveFromCanvas_DeletesStrip_WhenDriverIsAbsent()
        {
            var editor = new LayoutEditorViewModel(new(1, [new("id", "Desk", [Section])]), BuiltInSelection.Default, null, _ => { });
            editor.SetTestDevicesEnabled(false);
            editor.RemoveFromCanvas();
            Assert.Empty(editor.Draft.Strips);
            Assert.Empty(editor.UnplacedDevices);
            editor.Cancel();
            Assert.Single(editor.PlacedDevices);
        }

        [Fact]
        public async Task SetDrivers_CleansSavedLayoutsAndGroups_WhenOnlineZonesChange()
        {
            using var temp = new TempDirectory(nameof(LayoutEditorTests));
            var token = TestContext.Current.CancellationToken;
            var store = new LocalStateStore(temp.Path);
            var keep = Section with { ZoneId = "right" };
            var old = Section with { ZoneId = "old", Placement = null, Excluded = true };
            var layout = new NativeLayout("starter", "Desk", [Section, keep, old])
            {
                Groups = [new("pair", [LayoutMember.From(Section), LayoutMember.From(keep)])]
            };
            var other = new NativeLayout("other", "Other", [Section with { DeviceId = "fake:desk" }]);
            Assert.True((await store.SaveLayoutsAsync(new(1, [layout, other]), token)).IsSuccess);
            var startup = (await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!;
            var editor = MainWindowViewModel.CreatePersistent(startup, store).LayoutEditor;
            editor.SetTestDevicesEnabled(false);
            editor.Index = 1;
            editor.ToggleHidden();
            editor.SetDrivers([Desk(true, new("right", 1), new("top", 2))]);
            for (var i = 0; editor.IsBusy && i < 500; i++)
            {
                await Task.Delay(10, token);
            }
            Assert.False(editor.IsDirty);
            Assert.True(editor.CanSwitch);
            Assert.Equal("Desk / right", Assert.Single(editor.PlacedDevices).Label);
            Assert.Equal("Desk / top", Assert.Single(editor.UnplacedDevices).Label);
            Assert.True(editor.Hidden);
            Assert.Equal(0, editor.Index);
            Assert.Empty(editor.Draft.Groups);
            var json = await File.ReadAllTextAsync(Path.Combine(temp.Path, LocalStateStore.LayoutsFileName), token);
            var saved = NativeLayoutsJson.Load(json, out var errors);
            Assert.Empty(errors);
            Assert.Equal("right", Assert.Single(saved!.Layouts.SelectMany(l => l.Strips)).ZoneId);
            Assert.Empty(saved.Layouts[0].Groups);
        }

        [Fact]
        public void SetDrivers_PreservesUnsavedEditsUntilCancel_WhenZonesChange()
        {
            var keep = Section with { ZoneId = "right" };
            var layout = new NativeLayout("id", "Desk", [Section, keep]);
            var editor = new LayoutEditorViewModel(new(1, [layout]), BuiltInSelection.Default, null, _ => { });
            editor.Name = "Edited";
            editor.SetDrivers([Desk(true, new DriverZone("right", 1))]);
            Assert.True(editor.IsDirty);
            Assert.Equal("Edited", editor.Name);
            Assert.Equal(keep, Assert.Single(editor.Draft.Strips));
            editor.Cancel();
            Assert.Equal("Desk", editor.Name);
            Assert.Equal(keep, Assert.Single(editor.Draft.Strips));
            Assert.True(editor.CanSwitch);
        }

        [Fact]
        public void SetDrivers_ResizesOnlyLinearStrips_WhenLedCountsChange()
        {
            var panel = Section with { ZoneId = "panel", Leds = [new("a", new(0, 0))] };
            var editor = new LayoutEditorViewModel(new(1, [new("id", "Desk", [Section, panel])]), BuiltInSelection.Default, null, _ => { });
            editor.SetDrivers([Desk(true, new("left", 3), new("panel", 2))]);
            Assert.Equal(2, editor.PlacedDevices.Length);
            Assert.Equal(Section.Placement, editor.Current!.Placement);
            Assert.Equal(3, editor.Current.Leds.Length);
            Assert.Equal(panel, editor.Draft.Strips[1]);
        }

        [Fact]
        public void Scale_TracksAxesAndLock_WhenResizingAndFitting()
        {
            var leds = Enumerable.Range(0, 25 * 9).Select(i => new Led($"{i}", new(i % 25, i / 25))).ToArray();
            var panel = new Strip("panel", "z", leds, new(0.25, 0.25, 0, 1d / 64, 1d / 64));
            var editor = new LayoutEditorViewModel(new(1, [new("id", "layout", [panel])]), BuiltInSelection.Default, null, _ => { });
            Assert.True(editor.AspectLocked);
            Assert.Equal(("25", "9"), (editor.ScaleX, editor.ScaleY));
            editor.IncreaseX();
            Assert.Equal(("26", $"{9 + 1d / 3:0.##}"), (editor.ScaleX, editor.ScaleY));
            editor.DecreaseY();
            Assert.Equal(("25", "9"), (editor.ScaleX, editor.ScaleY));
            editor.IncreaseX();
            editor.IncreaseY();
            Assert.Equal(("28", "10"), (editor.ScaleX, editor.ScaleY));
            editor.ToggleAspect();
            editor.IncreaseX();
            Assert.Equal(("29", "10"), (editor.ScaleX, editor.ScaleY));
            editor.ToggleAspect();
            Assert.Equal(("28", "10"), (editor.ScaleX, editor.ScaleY));
            editor.ToggleAspect();
            editor.IncreaseY();
            editor.ToggleAspect();
            Assert.Equal(("28", "10"), (editor.ScaleX, editor.ScaleY));
            editor.GrowCanvas();
            Assert.Equal(("28", "10"), (editor.ScaleX, editor.ScaleY));
            editor.ShrinkCanvas();
            Assert.Equal(("28", "10"), (editor.ScaleX, editor.ScaleY));
            editor.FitCanvas();
            Assert.Equal(("28", "10"), (editor.ScaleX, editor.ScaleY));
            editor.ResetSelected();
            Assert.Equal(("25", "9"), (editor.ScaleX, editor.ScaleY));
        }

        [Fact]
        public void Scale_SnapsToAdjacentCells_WhenStripHasFractionalSpacing()
        {
            var strip = new Strip("a", "z", Enumerable.Range(0, 30).Select(i => new Led($"{i}")).ToArray(),
                new(0.25, 0.5, ScaleX: 29.25 / 64));
            var editor = new LayoutEditorViewModel(new(1, [new("id", "layout", [strip])]), BuiltInSelection.Default, null, _ => { });
            Assert.Equal(($"{30.25:0.##}", "1"), (editor.ScaleX, editor.ScaleY));
            editor.IncreaseX();
            Assert.Equal("31", editor.ScaleX);
            editor.DecreaseX();
            editor.DecreaseX();
            Assert.Equal("30", editor.ScaleX);
            editor.IncreaseX();
            Assert.Equal("31", editor.ScaleX);
            var saved = NativeLayoutsJson.Load(NativeLayoutsJson.Serialize(new(1, [editor.Draft])), out var errors);
            Assert.Empty(errors);
            var restored = new LayoutEditorViewModel(saved!, BuiltInSelection.Default, null, _ => { });
            Assert.Equal(("31", "1"), (restored.ScaleX, restored.ScaleY));
        }

        [Fact]
        public void Scale_StepsGroupFootprint_WhenRotatedMembersHaveFixedHorizontalExtent()
        {
            var a = new Strip("a", "z", [new("0", new(0, 0)), new("1", new(1, 0)), new("2", new(1, 4))],
                new(0.25, 0.5, 90, 1d / 64, 1d / 64));
            var b = a with { DeviceId = "b", Placement = a.Placement! with { X = 0.5 } };
            var editor = new LayoutEditorViewModel(new(1, [new("id", "layout", [a, b])]), BuiltInSelection.Default, null, _ => { });
            editor.Select(1, toggle: true);
            editor.GroupSelected();
            editor.ToggleAspect();
            Assert.Equal("21", editor.ScaleX);
            editor.IncreaseX();
            Assert.Equal("22", editor.ScaleX);
            editor.DecreaseX();
            Assert.Equal("21", editor.ScaleX);
        }

        [Fact]
        public void Scale_AdjustsProportionallyAndResets_WhenGroupHasMixedSpacing()
        {
            var a = new Strip("a", "z", [new("0"), new("1")], new(0.25, 0.5, ScaleX: 1d / 64));
            var b = a with { DeviceId = "b", Placement = new(0.5, 0.625, ScaleX: 2d / 64) };
            var point = a with { DeviceId = "point", Leds = [new("0")] };
            var editor = new LayoutEditorViewModel(new(1, [new("id", "layout", [a, b, point])]), BuiltInSelection.Default, null, _ => { });
            editor.Index = 2;
            Assert.False(editor.CanScaleX);
            Assert.False(editor.CanScaleY);
            editor.Select(0);
            Assert.True(editor.CanScaleX);
            Assert.False(editor.CanScaleY);
            editor.Select(1, toggle: true);
            Assert.Equal(("-", "-"), (editor.ScaleX, editor.ScaleY));
            editor.GroupSelected();
            Assert.Equal(("19", "9"), (editor.ScaleX, editor.ScaleY));
            editor.IncreaseX();
            Assert.Equal(("20", $"{9 + 8d / 18:0.##}"), (editor.ScaleX, editor.ScaleY));
            editor.GrowCanvas();
            Assert.Equal("20", editor.ScaleX);
            editor.ShrinkCanvas();
            Assert.Equal(2d * 19 / 18, editor.Draft.Strips[1].Placement!.ScaleX * 64, 10);
            editor.ResetSelected();
            Assert.Equal(1d / 64, editor.Draft.Strips[1].Placement!.ScaleX);
        }

        [Fact]
        public void Reverse_OnlyTogglesLinearStrips_WhenSwitchingBetweenDevices()
        {
            var starter = LegacyLayouts.Create().Layouts[0];
            var panel = starter.Strips[0] with { Leds = [new("a", new(0, 0)), new("b", new(1, 1))] };
            var layout = starter with { Strips = [panel, starter.Strips[1]] };
            var editor = new LayoutEditorViewModel(new(1, [layout]), BuiltInSelection.Default, null, _ => { });

            Assert.True(editor.IsPlaced);
            Assert.False(editor.CanReverse);
            editor.Reverse();
            Assert.Same(panel, editor.Current);

            editor.Index = 1;
            Assert.True(editor.CanReverse);
            editor.Reverse();
            Assert.True(editor.Reversed);
            editor.Reverse();
            Assert.False(editor.Reversed);
        }

        [Theory]
        [InlineData(64)]
        [InlineData(256)]
        [InlineData(16)]
        public void AddToCanvas_UsesOneCellPerStepEvenOnSmallGrids_WhenPlacingKeyboard(int size)
        {
            var starter = NativeLayoutsDocument.CreateDefault().Layouts[0];
            var leds = Enumerable.Range(0, 25 * 9)
                .Select(i => new Led($"led-{i}", new(i % 25 / 24d, i / 25 / 24d))).ToArray();
            var layout = starter with { GridSize = size, Strips = [new("keyboard", "keys", leds)] };
            var editor = new LayoutEditorViewModel(new(1, [layout]), BuiltInSelection.Default, null, _ => { });

            editor.AddToCanvas();

            var keyboard = editor.Current!;
            for (var i = 0; i < leds.Length; i++)
            {
                var point = keyboard.SamplePosition(i);
                Assert.Equal(size / 2d + (i % 25 - 12), point.X * size, 8);
                Assert.Equal(size / 2d + (i / 25 - 4), point.Y * size, 8);
                Assert.Equal(size / 2 - 12 + i % 25, CanvasGrid.Pixel(point.X, size));
                Assert.Equal(size / 2 - 4 + i / 25, CanvasGrid.Pixel(point.Y, size));
            }
            editor.FitCanvas();
            Assert.Equal(29, editor.GridSize);
            Assert.Equal(24, LayoutGroupGeometry.Measure([editor.Current!]).Width * editor.GridSize, 8);
        }

        [Fact]
        public void AddToCanvas_PreservesGeometryAndIndependentZones_WhenRotatedResizedAndReloaded()
        {
            var editor = MainWindowViewModel.CreatePreview().LayoutEditor;
            editor.SetDrivers([new(new() { Id = "driver", DisplayName = "Driver" })
            {
                Devices = [new("desk", "fake:desk", "Desk", true,
                    [new("panel", 3, [new("a", 0.2, 0.3, "\u202EA\r\n\0\u2028\u2029"), new("b", 0.8, 0.3),
                        new("c", 0.8, 0.6, new string('C', 200))]), new("aux", 1)])]
            }]);
            editor.AddOrEnable(editor.UnplacedDevices.Single(d => d.Label == "Desk / panel"));
            var index = editor.Index;
            Assert.Equal("Desk / panel \u00B7 A", editor.LedTooltip(index, 0));
            Assert.Equal("Desk / panel \u00B7 LED 1", editor.LedTooltip(index, 1));
            Assert.EndsWith(new string('C', 128), editor.LedTooltip(index, 2), StringComparison.Ordinal);
            var panel = editor.Current!;
            Assert.Equal(2, LayoutGroupGeometry.Measure([panel]).Width * editor.GridSize, 8);
            Assert.Equal(0.5, (panel.SamplePosition(0).Y + panel.SamplePosition(2).Y) / 2, 8);
            editor.Transform(angle: 90);
            editor.GrowCanvas();
            editor.ShrinkCanvas();
            editor.ShrinkCanvas();
            var rotated = editor.Current!;
            Assert.InRange(rotated.SamplePosition(0).Y, 0, 1);
            Assert.InRange(rotated.SamplePosition(1).Y, 0, 1);
            Assert.Equal(rotated.SamplePosition(0).X, rotated.SamplePosition(1).X, 8);
            Assert.True(rotated.SamplePosition(1).Y > rotated.SamplePosition(0).Y);
            editor.AddOrEnable(editor.UnplacedDevices.Single(d => d.Label == "Desk / aux"));
            editor.ToggleEnabled();
            var json = NativeLayoutsJson.Serialize(new(1, [editor.Draft]));
            var saved = NativeLayoutsJson.Load(json, out var errors);
            Assert.Empty(errors);
            Assert.True(saved!.Layouts[0].Strips[editor.Index].Excluded);
            var restored = saved.Layouts[0].Strips[index];
            Assert.False(restored.Excluded);
            Assert.Equal(panel.Leds, restored.Leds);
            Assert.Equal(rotated.Placement, restored.Placement);
        }

        [Fact]
        public async Task GroupSelected_PreservesMemberStateAndPlacement_WhenSavedResizedAndUngrouped()
        {
            using var temp = new TempDirectory(nameof(LayoutEditorTests));
            var token = TestContext.Current.CancellationToken;
            var store = new LocalStateStore(temp.Path);
            Assert.True((await store.SaveLayoutsAsync(LegacyLayouts.Create(), token)).IsSuccess);
            var startup = (await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!;
            var editor = MainWindowViewModel.CreatePersistent(startup, store).LayoutEditor;
            var initial = editor.Draft.Strips;
            editor.Select(1, toggle: true);
            editor.GroupSelected();
            Assert.True(editor.IsDirty);
            Assert.Same(initial, editor.Draft.Strips);
            editor.Select(2, toggle: true);
            Assert.True(editor.Multiple);
            Assert.False(editor.CanGroup);
            editor.GroupSelected();
            Assert.Single(editor.Draft.Groups);
            editor.Select(2, toggle: true);
            Assert.False(editor.Multiple);
            editor.Cancel();
            Assert.Empty(editor.Draft.Groups);
            editor.Select(1, toggle: true);
            editor.Select(2, toggle: true);
            editor.GroupSelected();
            editor.ToggleHidden();
            editor.Reverse();
            editor.Index = 1;
            editor.ToggleEnabled();
            editor.Index = 0;
            editor.Transform(0.1, 0.1, 30);
            Assert.True(editor.IsHidden(2));
            Assert.True(editor.Draft.Strips[2].Reversed);
            Assert.True(editor.Draft.Strips[1].Excluded);
            Assert.All(editor.Draft.Strips, s => Assert.Equal(30, s.Placement!.Rotation));
            var before = editor.Draft.Strips;
            editor.ShrinkCanvas();
            var after = editor.Draft.Strips;
            for (var i = 1; i < after.Length; i++)
            {
                Assert.Equal((before[i].Placement!.X - before[0].Placement!.X) * 64,
                    (after[i].Placement!.X - after[0].Placement!.X) * 56, 10);
                Assert.Equal((before[i].Placement!.Y - before[0].Placement!.Y) * 64,
                    (after[i].Placement!.Y - after[0].Placement!.Y) * 56, 10);
            }
            editor.Name = "Group copy";
            await editor.SaveAsAsync();
            Assert.False(editor.IsDirty);
            Assert.True(editor.HasGroup);
            Assert.Equal("Group 1", editor.GroupName);
            editor.GroupName = "   ";
            Assert.False(editor.IsDirty);
            editor.GroupName = "Monitor lights";
            Assert.True(editor.IsDirty);
            Assert.Equal("Monitor lights", Assert.Single(editor.Draft.Groups).Name);
            Assert.Equal("Monitor lights", editor.PlacedDevices[0].GroupHeading);
            await editor.SaveAsync();
            Assert.False(editor.IsDirty);
            var restart = (await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!;
            var restored = MainWindowViewModel.CreatePersistent(restart, store).LayoutEditor;
            Assert.Empty(restored.Draft.Groups);
            Assert.False(restored.HasGroup);
            restored.Selected = restored.Layouts.Single(l => l.Name == "Group copy");
            Assert.Equal(30, restored.ActiveGroup!.Rotation);
            Assert.Equal("Monitor lights", restored.GroupName);
            Assert.Equal("Monitor lights", restored.PlacedDevices[0].GroupHeading);
            Assert.False(restored.IsHidden(2));
            restored.ResetSelected();
            Assert.All(restored.Draft.Strips, s => Assert.Equal(0, s.Placement!.Rotation));
            restored.Cancel();
            var placed = restored.Draft.Strips;
            restored.Ungroup(true);
            Assert.Equal(2, Assert.Single(restored.Draft.Groups).Members.Length);
            restored.Index = 1;
            restored.Ungroup(true);
            Assert.Empty(restored.Draft.Groups);
            Assert.Same(placed, restored.Draft.Strips);
            Assert.True(restored.IsDirty);
            restored.Cancel();
            restored.RemoveFromCanvas();
            Assert.Equal(2, Assert.Single(restored.Draft.Groups).Members.Length);
        }

        [Fact]
        public void Stack_KeepsBothWidthsInsideGrid_WhenUngroupedAfterStackingOnShorterStrip()
        {
            var editor = MainWindowViewModel.CreatePreview(LegacyLayouts.Create()).LayoutEditor;
            editor.Select(1, toggle: true);
            editor.GroupSelected();
            editor.Index = 0;
            var original = editor.Draft.Strips;
            editor.Stack();
            var stacked = editor.Draft.Strips;
            Assert.Equal(stacked[0].Placement!.X, stacked[1].Placement!.X);
            Assert.Equal(stacked[0].Placement!.Y, stacked[1].Placement!.Y);
            for (var i = 0; i < 2; i++)
            {
                var strip = stacked[i];
                Assert.Equal(original[i].Placement!.ScaleX, strip.Placement!.ScaleX);
                var first = strip.SamplePosition(0).X;
                var last = strip.SamplePosition(strip.Leds.Length - 1).X;
                Assert.InRange(first, 0, 1);
                Assert.InRange(last, 0, 1);
                Assert.Equal(i == 0 ? 30 : 60, (last - first) * 64 + 1, 10);
            }
            editor.Ungroup(false);
            Assert.Same(stacked, editor.Draft.Strips);
        }

        [Fact]
        public void EditSelection_UpdatesOnlySelectedStrips_WhenBulkActionsRun()
        {
            var editor = MainWindowViewModel.CreatePreview(LegacyLayouts.Create()).LayoutEditor;
            editor.Select(2, toggle: true);
            editor.EditSelection(hidden: true);
            Assert.True(editor.IsHidden(0) && editor.IsHidden(2));
            Assert.False(editor.IsDirty);
            editor.EditSelection(hidden: false);
            Assert.False(editor.IsHidden(0) || editor.IsHidden(2));
            editor.EditSelection(enabled: false);
            Assert.Equal(60, editor.Frame!.Samples.Length);
            editor.EditSelection(enabled: true);
            Assert.Equal(106, editor.Frame!.Samples.Length);
            editor.EditSelection(remove: true);
            Assert.Equal("Wall strip", Assert.Single(editor.PlacedDevices).Label);
            Assert.Equal(5, editor.UnplacedDevices.Length);
        }

        [Fact]
        public void Position_UsesTopLeftPixelCoordinates_WhenMovingAcrossCells()
        {
            var editor = MainWindowViewModel.CreatePreview(LegacyLayouts.Create()).LayoutEditor;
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
            var document = LegacyLayouts.Create();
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
            var editor = MainWindowViewModel.CreatePreview(LegacyLayouts.Create()).LayoutEditor;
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
            var editor = MainWindowViewModel.CreatePreview(LegacyLayouts.Create()).LayoutEditor;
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
            Assert.True((await store.SaveLayoutsAsync(LegacyLayouts.Create(), token)).IsSuccess);
            var startup = (await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!;
            var model = MainWindowViewModel.CreatePersistent(startup, store);
            model.Preferences.LightingSource = "FocusRGB Built-in";
            Assert.True(await model.Preferences.SaveApplicationSettingsAsync(token));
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
            Assert.Equal(2, model.Profile.ProfileLayoutOptions.Count);
            Assert.Equal("starter", model.Profile.SelectedProfileLayout!.ResourceId);
            model.Profile.SelectedProfileLayout = model.Profile.ProfileLayoutOptions[1];
            model.Profile.SelectedProfileEffect = model.Profile.ProfileEffectOptions[3];
            await model.Profile.SaveProfileAsync(token);
            await editor.RemoveAsync();
            Assert.Contains(model.Profile.ProfileName, editor.Status);
            var restart = (await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!;
            var restored = MainWindowViewModel.CreatePersistent(restart, store).LayoutEditor;
            Assert.Equal("Monitor", restored.Name);
            Assert.Equal(30, restored.Frame!.Samples.Length);
            Assert.Equal(35, restored.Current!.Placement!.Rotation);
            Assert.Equal("sunset", restored.Effect.Id);
            Assert.False(restored.Grid);
            Assert.Equal(1, restored.Zoom);
            model.Profile.SelectedProfileLayout = model.Profile.ProfileLayoutOptions[0];
            await model.Profile.SaveProfileAsync(token);
            await editor.RemoveAsync();
            Assert.Single(model.Profile.ProfileLayoutOptions);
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
            model.Profile.EditingProfile = model.Profiles[1];
            model.Profile.ProfileName = "Pending profile";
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
            model.Preferences.LightingSource = "FocusRGB Built-in";
            Assert.True(await model.Preferences.SaveApplicationSettingsAsync(token));
            var editor = model.LayoutEditor;
            editor.Name = "Unsaved";
            var file = Path.Combine(temp.Path, LocalStateStore.LayoutsFileName);
            const string newer = """{"schemaVersion":2}""";
            await File.WriteAllTextAsync(file, newer, token);
            await editor.SaveAsAsync();
            Assert.True(editor.IsDirty);
            Assert.NotEmpty(editor.Status);
            Assert.Single(model.Profile.ProfileLayoutOptions);
            Assert.Equal(newer, await File.ReadAllTextAsync(file, token));
        }

        [Fact]
        public void RemoveFromCanvas_RestoresPlacementAndSamples_WhenAddedBack()
        {
            var editor = MainWindowViewModel.CreatePreview(LegacyLayouts.Create()).LayoutEditor;
            editor.Transform(dx: 0.1, angle: 45);
            var moved = editor.Current!.Placement;
            editor.RemoveFromCanvas();
            Assert.True(editor.IsDirty);
            Assert.Equal(2, editor.PlacedDevices.Length);
            Assert.Equal(4, editor.UnplacedDevices.Length);
            Assert.Same(Assert.Single(editor.UnplacedDevices, d => d.Label == "Monitor strip"), editor.SelectedUnplaced);
            Assert.Null(editor.SelectedPlaced);
            Assert.Equal(76, editor.Frame!.Samples.Length);
            Assert.Equal("Not on canvas", editor.SelectedUnplaced!.Mode);
            editor.AddToCanvas();
            Assert.Equal(moved, editor.Current!.Placement);
            Assert.Equal(106, editor.Frame!.Samples.Length);
            Assert.Equal(["Keyboard", "Mouse", "Desk Strip"], editor.UnplacedDevices.Select(d => d.Label));
            Assert.Equal("Monitor strip", editor.SelectedPlaced!.Label);
            editor.ResetSelected();
            Assert.Equal("17, 32", editor.Position);
            Assert.Equal(0, editor.Current.Placement!.Rotation);
            Assert.True(editor.IsDirty);
        }

        [Fact]
        public void ResetSelected_CentersCustomDeviceAndRestoresCellSpacing_WhenKnownFromAnotherLayout()
        {
            var starter = LegacyLayouts.Create().Layouts[0];
            var custom = starter.Strips[0] with { DeviceId = "custom", Placement = new(0, 0, 90, 0.25, 2) };
            var other = starter with { Id = "other", Strips = [custom] };
            var editor = new LayoutEditorViewModel(new(1, [starter, other]), BuiltInSelection.Default, null, _ => { });
            Assert.Equal(4, editor.UnplacedDevices.Length);
            editor.SelectedUnplaced = Assert.Single(editor.UnplacedDevices, d => d.Label == "custom / main");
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
        public void ResizeCanvas_PreservesSpacingAndIgnoresUnplacedDevices_WhenChangingGridSize()
        {
            var editor = MainWindowViewModel.CreatePreview(LegacyLayouts.Create()).LayoutEditor;
            editor.GrowCanvas();
            Assert.Equal(72, editor.GridSize);
            Assert.True(editor.IsDirty);
            editor.ShrinkCanvas();
            Assert.Equal(64, editor.GridSize);
            editor.Index = 1;
            editor.RemoveFromCanvas();
            editor.FitCanvas();
            Assert.Equal(34, editor.GridSize);
            Assert.Null(editor.Current!.Placement);
            var strip = editor.Draft.Strips[0];
            for (var i = 0; i < strip.Leds.Length; i++)
            {
                Assert.Equal(i + 2.5, strip.SamplePosition(i).X * editor.GridSize, 8);
            }
            editor.AddToCanvas();
            Assert.Equal(59d / 34, editor.Current!.Placement!.ScaleX, 8);
            Assert.InRange(editor.Current.Placement.X, 0, 1);
            editor.Cancel();
            Assert.Equal(64, editor.GridSize);
        }

        [Theory]
        [InlineData(1, 16)]
        [InlineData(5, 16)]
        [InlineData(14, 18)] // A fitted span of 13 cells rounds slightly above 13.
        [InlineData(117, 121)]
        [InlineData(300, 304)]
        [InlineData(600, 512)]
        public void FitCanvas_CentersWithoutCompressing_WhenStripSizeIsClampedOrPadded(int count, int size)
        {
            var starter = LegacyLayouts.Create().Layouts[0];
            var strip = starter.Strips[0] with
            {
                Placement = null,
                Leds = Enumerable.Range(0, count).Select(i => new FocusRgb.Core.Rendering.Led($"led-{i}")).ToArray()
            };
            var editor = new LayoutEditorViewModel(new(1, [starter with { Strips = [strip] }]),
                BuiltInSelection.Default, null, _ => { });
            editor.AddToCanvas();
            editor.FitCanvas();
            Assert.Equal(size, editor.GridSize);
            var bounds = LayoutGroupGeometry.Measure(editor.Draft.Strips);
            Assert.Equal(0.5, bounds.Center.X, 10);
            Assert.Equal(0.5, bounds.Center.Y, 10);
            Assert.Equal(count - 1d, bounds.Width * size, 10);
            var fitted = editor.Draft.Strips;
            editor.FitCanvas();
            Assert.Equal(size, editor.GridSize);
            Assert.Equal(fitted, editor.Draft.Strips);
            Assert.Equal(count, editor.Frame!.Samples.Length);
            Assert.Empty(NativeLayoutsJson.Validate(new(1, [editor.Draft])));
            editor.ResetSelected();
            Assert.Equal(Math.Max(0, (size - count) / 2),
                (int)Math.Floor(editor.Current!.SamplePosition(0).X * size));
            Assert.Empty(NativeLayoutsJson.Validate(new(1, [editor.Draft])));
        }

        [Theory]
        [InlineData(32, 45)]
        [InlineData(544, 512)]
        public void FitCanvas_CentersAllEnabledLedsTogether_WhenGroupIncludesExcludedDevice(int hiddenX, int size)
        {
            var starter = LegacyLayouts.Create().Layouts[0];
            var rotated = starter.Strips[0] with { Placement = new(0.25, 0.125, 90, 29d / 64) };
            var panel = new Strip("panel", "keys", [new("a", new(0, 0)), new("b", new(1, 1))],
                new(0.125, 0.25, ScaleX: 0.25, ScaleY: 0.125));
            var hidden = starter.Strips[2] with { Placement = new(hiddenX / 64d, 0.5, ScaleX: 15.25 / 64) };
            var excluded = starter.Strips[1] with { Excluded = true };
            var layout = starter with
            {
                Strips = [rotated, panel, hidden, excluded],
                Groups = [new("group", [LayoutMember.From(rotated), LayoutMember.From(panel), LayoutMember.From(excluded)])]
            };
            var editor = new LayoutEditorViewModel(new(1, [layout]), BuiltInSelection.Default, null, _ => { });
            editor.Index = 2;
            editor.ToggleHidden();
            Assert.True(editor.Hidden);

            editor.FitCanvas();

            Assert.Equal(size, editor.GridSize);
            var centerX = (8 + hiddenX + 15.25) / 2;
            var centerY = (8 + 37) / 2d;
            var fitted = editor.Draft.Strips;
            for (var i = 0; i < 3; i++)
            {
                for (var j = 0; j < fitted[i].Leds.Length; j++)
                {
                    var before = layout.Strips[i].SamplePosition(j);
                    var after = fitted[i].SamplePosition(j);
                    Assert.Equal(before.X * 64 - centerX, (after.X - 0.5) * size, 8);
                    Assert.Equal(before.Y * 64 - centerY, (after.Y - 0.5) * size, 8);
                }
            }
            Assert.InRange(fitted[3].Placement!.X, 0, 1);
            Assert.InRange(fitted[3].Placement!.Y, 0, 1);
            Assert.Empty(NativeLayoutsJson.Validate(new(1, [editor.Draft])));
        }

        [Fact]
        public void FitCanvas_RecentersWithoutResizing_WhenLegacyLayoutIsOffCenter()
        {
            var editor = MainWindowViewModel.CreatePreview(LegacyLayouts.Create()).LayoutEditor;
            editor.FitCanvas();
            Assert.Equal(64, editor.GridSize);
            Assert.Equal(new Point2D(0.5, 0.5), LayoutGroupGeometry.Measure(editor.Draft.Strips).Center);
        }

        [Fact]
        public void FitCanvas_RestoresDefaultSize_WhenOnlyExcludedAndUnplacedDevicesRemain()
        {
            var starter = LegacyLayouts.Create().Layouts[0];
            var layout = starter with
            {
                GridSize = 96,
                Strips = [starter.Strips[0] with { Excluded = true }, starter.Strips[1] with { Placement = null }]
            };
            var editor = new LayoutEditorViewModel(new(1, [layout]), BuiltInSelection.Default, null, _ => { });
            editor.FitCanvas();
            Assert.Equal(CanvasGrid.Size, editor.GridSize);
            Assert.Empty(NativeLayoutsJson.Validate(new(1, [editor.Draft])));
        }

        [Fact]
        public async Task AddToCanvas_PreservesExistingLedCounts_WhenLoadingLegacyLayout()
        {
            using var temp = new TempDirectory(nameof(LayoutEditorTests));
            var token = TestContext.Current.CancellationToken;
            var store = new LocalStateStore(temp.Path);
            var layout = LegacyLayouts.Create().Layouts[0];
            var strip = layout.Strips[0];
            var old = layout with { Strips = [strip with { Leds = strip.Leds[..7] }] };
            Assert.True((await store.SaveLayoutsAsync(new(1, [old, layout with { Id = "other", Name = "Other" }]), token)).IsSuccess);
            var file = Path.Combine(temp.Path, LocalStateStore.LayoutsFileName);
            var bytes = await File.ReadAllBytesAsync(file, token);
            var startup = (await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!;
            var editor = MainWindowViewModel.CreatePersistent(startup, store).LayoutEditor;
            Assert.Single(editor.PlacedDevices);
            Assert.Equal(5, editor.UnplacedDevices.Length);
            foreach (var device in editor.UnplacedDevices.Take(2))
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
