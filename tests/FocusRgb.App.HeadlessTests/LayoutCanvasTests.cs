using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FocusRgb.App.ViewModels;
using FocusRgb.App.ViewModels.Items;
using FocusRgb.App.Views;
using FocusRgb.App.Views.Controls;
using FocusRgb.Core.Persistence;
using FocusRgb.Core.Rendering;
using FocusRgb.TestSupport;

namespace FocusRgb.App.HeadlessTests
{
    public sealed class LayoutCanvasTests
    {
        [AvaloniaFact]
        public void Canvas_PreservesLedOffsets_WhenDraggingFractionallyScaledMatrix()
        {
            const int size = 72;
            var layouts = LegacyLayouts.Create();
            var leds = Enumerable.Range(0, 15).Select(i =>
                new Led($"led-{i}", new Point2D(i % 5, i / 5))).ToArray();
            var matrix = layouts.Layouts[0].Strips[0] with
            {
                Leds = leds,
                Placement = new Placement(30d / size, 30d / size, ScaleX: 1.7738 / size, ScaleY: 1.7218 / size)
            };
            layouts.Layouts[0] = layouts.Layouts[0] with { GridSize = size, Strips = [matrix] };
            var editor = MainWindowViewModel.CreatePreview(layouts).LayoutEditor;
            var canvas = new LayoutCanvas { DataContext = editor };
            var window = new Window { Content = canvas, Width = 600, Height = 600 };
            window.Show();
            try
            {
                window.UpdateLayout();
                Point Cell(int i)
                {
                    var p = editor.Current!.SamplePosition(i);
                    return new(CanvasGrid.Pixel(p.X, size), CanvasGrid.Pixel(p.Y, size));
                }

                var initial = Enumerable.Range(0, leds.Length).Select(Cell).ToArray();
                var start = canvas.TranslatePoint(canvas.LedBounds(matrix, 7).Center, window)!.Value;
                window.MouseDown(start, MouseButton.Left);
                foreach (var (x, y) in new[] { (0.25, 0.375), (0.625, 0.75), (3.25, -2.75), (-4.125, 5.25) })
                {
                    var delta = new Vector(x, y) * canvas.Cell;
                    window.MouseMove(start + delta, RawInputModifiers.LeftMouseButton);
                    Assert.Equal(matrix.Placement, editor.Current!.Placement);
                    var drawing = new DrawingGroup();
                    using (var context = drawing.Open())
                    {
                        canvas.Render(context);
                    }
                    var device = Assert.Single(drawing.Children.OfType<DrawingGroup>(), g => g.Transform is not null);
                    Assert.Equal(Matrix.CreateTranslation(delta), device.Transform!.Value);
                    var rendered = device.Children.OfType<GeometryDrawing>()
                        .Where(d => d.Pen?.Thickness == 1.35).Select(d => d.Geometry!.Bounds);
                    Assert.Equal(Enumerable.Range(0, leds.Length)
                        .Select(i => canvas.LedBounds(matrix, i)), rendered);
                }
                window.MouseUp(start + new Vector(3.75, -2.25) * canvas.Cell, MouseButton.Left);
                Assert.Equal(new Vector(4, -2), Cell(0) - initial[0]);
                for (var i = 1; i < leds.Length; i++)
                {
                    Assert.Equal(initial[i] - initial[0], Cell(i) - Cell(0));
                }
            }
            finally
            {
                window.Close();
            }
        }

        [AvaloniaFact]
        public void AspectLock_UpdatesBothStates_WhenCheckBoxIsClicked()
        {
            var model = MainWindowViewModel.CreatePreview(LegacyLayouts.Create());
            var window = new MainWindow(model) { Height = 1300 };
            window.Show();
            try
            {
                var tabs = window.FindControl<TabControl>("MainTabs")!;
                tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(t => Equals(t.Header, "Layouts"));
                window.UpdateLayout();
                var labels = window.GetVisualDescendants().OfType<TextBlock>().Select(block => block.Text).ToArray();
                Assert.Contains("Width", labels);
                Assert.Contains("Height", labels);
                var aspect = window.GetVisualDescendants().OfType<CheckBox>()
                    .Single(box => Equals(box.Content, "Lock aspect ratio"));
                Assert.True(aspect.IsChecked);
                foreach (var expected in new[] { false, true })
                {
                    var point = aspect.TranslatePoint(new Point(10, 12), window)!.Value;
                    window.MouseDown(point, MouseButton.Left);
                    window.MouseUp(point, MouseButton.Left);
                    Assert.Equal(expected, model.LayoutEditor.AspectLocked);
                    Assert.Equal(expected, aspect.IsChecked);
                }
            }
            finally
            {
                window.AllowClose();
                window.Close();
            }
        }

        [AvaloniaFact]
        public void Handles_ChangeSpacingAndKeepCellSize_WhenDraggedFromSelectionEdge()
        {
            var editor = MainWindowViewModel.CreatePreview(LegacyLayouts.Create()).LayoutEditor;
            var canvas = new LayoutCanvas { DataContext = editor };
            var window = new Window { Content = canvas, Width = 600, Height = 600 };
            window.Show();
            try
            {
                window.UpdateLayout();
                Assert.Equal(8, canvas.Handles().Count());
                var handle = canvas.Handles().Single(h => h.Span.X > 0 && h.Span.Y == 0);
                var start = canvas.TranslatePoint(handle.Box.Center, window)!.Value;
                var left = editor.Spacing!.Footprint.Left;
                var before = canvas.LedBounds(editor.Current!, 29);
                Assert.Equal(before.Right + 6, handle.Box.Center.X, 8);
                window.MouseDown(start, MouseButton.Left);
                window.MouseMove(start + new Vector(50, 0), RawInputModifiers.LeftMouseButton);
                window.MouseMove(start + new Vector(25, 0), RawInputModifiers.LeftMouseButton);
                window.MouseUp(start + new Vector(25, 0), MouseButton.Left);
                Assert.Equal(left, editor.Spacing!.Footprint.Left, 10);
                var after = canvas.LedBounds(editor.Current!, 29);
                Assert.InRange(after.X - before.X, 25 - canvas.Cell, 25 + canvas.Cell);
                Assert.Equal(new Size(canvas.Cell, canvas.Cell), after.Size);

                editor.Select(2, toggle: true);
                editor.GroupSelected();
                editor.ToggleAspect();
                var corner = canvas.Handles().Single(h => h.Span.X > 0 && h.Span.Y > 0);
                start = canvas.TranslatePoint(corner.Box.Center, window)!.Value;
                var end = start + new Vector(15, 20);
                var group = LayoutGroupGeometry.Measure(editor.Draft.Strips.Where((_, i) => i != 1));
                window.MouseDown(start, MouseButton.Left);
                window.MouseMove(end, RawInputModifiers.LeftMouseButton);
                window.MouseUp(end, MouseButton.Left);
                var moved = LayoutGroupGeometry.Measure(editor.Draft.Strips.Where((_, i) => i != 1));
                Assert.True(moved.Width > group.Width);
                Assert.True(moved.Height > group.Height);
                Assert.Equal(group.Left, moved.Left, 10);
                Assert.Equal(group.Top, moved.Top, 10);
                Assert.Equal(15, (moved.Right - group.Right) * canvas.Cell * editor.GridSize, 8);
                Assert.Equal(20, (moved.Bottom - group.Bottom) * canvas.Cell * editor.GridSize, 8);
            }
            finally
            {
                window.Close();
            }
        }

        [AvaloniaFact]
        public async Task TestDevices_PreserveGroupsAndDrafts_WhenDisabledAndRestored()
        {
            using var temp = new TempDirectory(nameof(LayoutCanvasTests));
            var token = TestContext.Current.CancellationToken;
            var store = new LocalStateStore(temp.Path);
            var layouts = LegacyLayouts.Create();
            var keyboard = TestDevices.All[0] with { Placement = new(0.1, 0.1, ScaleX: 0.2, ScaleY: 0.2) };
            var desk = layouts.Layouts[0].Strips[2];
            layouts.Layouts[0] = layouts.Layouts[0] with
            {
                Strips = [keyboard, desk],
                Groups = [new("mixed", [LayoutMember.From(keyboard), LayoutMember.From(desk)])]
            };
            Assert.True((await store.SaveLayoutsAsync(layouts, token)).IsSuccess);
            var startup = (await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!;
            var model = MainWindowViewModel.CreatePersistent(startup, store, dispatch: action => Dispatcher.UIThread.Post(action));
            var editor = model.LayoutEditor;
            var canvas = new LayoutCanvas { DataContext = editor };
            var window = new Window { Content = canvas, Width = 600, Height = 600 };
            window.Show();
            try
            {
                window.UpdateLayout();
                var point = canvas.LedBounds(keyboard, 0).Center;
                Assert.Equal((0, 0), canvas.HitLed(point));
                Assert.Equal(["Mouse", "Desk Strip"], editor.UnplacedDevices.Select(d => d.Label));
                editor.AddOrEnable(editor.UnplacedDevices[0]);
                Assert.Equal(97, editor.Frame!.Samples.Length);
                var draft = editor.Draft;
                await model.Device.ToggleTestDevicesAsync(token);
                Assert.Same(draft, editor.Draft);
                Assert.True(editor.IsDirty);
                Assert.Null(canvas.HitLed(point));
                Assert.Empty(editor.UnplacedDevices);
                Assert.Equal("Desk strip", Assert.Single(editor.PlacedDevices).Label);
                Assert.Equal(1, editor.Index);
                Assert.Equal(16, editor.Frame!.Samples.Length);
                Assert.All(editor.Frame.Samples, s => Assert.Equal("virtual-desk", s.Target.DeviceId));
                await editor.SaveAsync();
                Assert.False(editor.IsDirty);
                var reload = (await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!;
                var restored = MainWindowViewModel.CreatePersistent(reload, store);
                Assert.Single(restored.LayoutEditor.PlacedDevices);
                Assert.Equal(2, Assert.Single(restored.LayoutEditor.Draft.Groups).Members.Length);
                Assert.Equal(keyboard.Placement, restored.LayoutEditor.Draft.Strips[0].Placement);
                await restored.Device.ToggleTestDevicesAsync(token);
                Assert.Equal(3, restored.LayoutEditor.PlacedDevices.Length);
                Assert.Equal(97, restored.LayoutEditor.Frame!.Samples.Length);
            }
            finally
            {
                window.Close();
            }
        }

        [AvaloniaFact]
        public void FitCanvas_KeepsDefaultSize_WhenStartingWithNoDevices()
        {
            var model = MainWindowViewModel.CreatePreview();
            var editor = model.LayoutEditor;
            var window = new MainWindow(model);
            window.Show();
            try
            {
                var tabs = window.FindControl<TabControl>("MainTabs")!;
                tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(t => Equals(t.Header, "Layouts"));
                window.UpdateLayout();
                Assert.Empty(editor.Draft.Strips);
                Assert.Equal(3, editor.Devices.Length);
                Assert.Null(editor.Current?.Placement);
                Assert.Empty(editor.PlacedDevices);
                Assert.Equal(["Keyboard", "Mouse", "Desk Strip"], editor.UnplacedDevices.Select(d => d.Label));
                Assert.Null(editor.Frame);
                Assert.Equal(64, editor.GridSize);
                var fit = window.LayoutsView.FindControl<Button>("FitCanvasButton")!;
                ClickFit();
                Assert.Equal(64, editor.GridSize);
                Assert.False(editor.IsDirty);
                editor.GrowCanvas();
                Assert.Equal(72, editor.GridSize);
                ClickFit();
                Assert.Equal(64, editor.GridSize);

                void ClickFit()
                {
                    window.UpdateLayout();
                    var point = fit.TranslatePoint(new Point(10, 10), window)!.Value;
                    window.MouseDown(point, MouseButton.Left);
                    window.MouseUp(point, MouseButton.Left);
                }
            }
            finally
            {
                window.AllowClose();
                window.Close();
            }
        }

        [AvaloniaFact]
        public void Canvas_RendersScanAndStopsTimer_WhenDetached()
        {
            var editor = MainWindowViewModel.CreatePreview(LegacyLayouts.Create()).LayoutEditor;
            Assert.Equal(["Monitor strip", "Wall strip", "Desk strip"], editor.PlacedDevices.Select(d => d.Label));
            editor.Effect = editor.Effects[5];
            editor.ToggleGrid();
            var canvas = new LayoutCanvas { DataContext = editor };
            Assert.False(canvas.IsAnimationTimerRunning);
            var window = new Window { Content = canvas, Width = 600, Height = 600 };
            window.Show();
            try
            {
                window.UpdateLayout();
                Assert.True(canvas.IsAnimationTimerRunning);
                foreach (var column in new[] { 0, 17, 18, 63 })
                {
                    editor.SetPhase(column / 64d);
                    var green = new Rgb(0, 255, 0);
                    var onMonitor = column is 17 or 18;
                    Assert.Equal(column == 17 ? green : default, editor.Frame!.Samples[0].Color);
                    Assert.Equal(column == 18 ? green : default, editor.Frame.Samples[1].Color);
                    Assert.Equal(onMonitor ? Colors.Lime : Colors.Black, editor.Devices[0].Swatch);
                    var drawing = new DrawingGroup();
                    using (var context = drawing.Open())
                    {
                        canvas.Render(context);
                    }
                    var fills = drawing.Children.SelectMany(item => item is DrawingGroup group
                            ? group.Children.AsEnumerable() : [item]).OfType<GeometryDrawing>()
                        .Where(item => item.Brush is not null).ToArray();
                    // Backdrop, 64 effect columns and three label pills. LEDs remain outlines.
                    Assert.Equal(68, fills.Length);
                    Assert.Equal(Colors.Lime, Assert.IsAssignableFrom<ISolidColorBrush>(fills[column + 1].Brush).Color);
                }
                Assert.False(editor.IsDirty);
                editor.Effect = editor.Effects[0];
                Assert.False(canvas.IsAnimationTimerRunning);
                editor.Effect = editor.Effects[2];
                Assert.True(canvas.IsAnimationTimerRunning);
                window.Content = null;
                window.UpdateLayout();
                Assert.False(canvas.IsAnimationTimerRunning);
            }
            finally
            {
                window.Close();
            }
        }

        [AvaloniaFact]
        public async Task LayoutPicker_DisplaysSelectedName_WhenOpenedAndRestarted()
        {
            using var temp = new TempDirectory(nameof(LayoutCanvasTests));
            var token = TestContext.Current.CancellationToken;
            for (var launch = 0; launch < 2; launch++)
            {
                var store = new LocalStateStore(temp.Path);
                var startup = (await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!;
                var model = MainWindowViewModel.CreatePersistent(startup, store);
                var window = new MainWindow(model);
                window.Show();
                try
                {
                    var tabs = window.FindControl<TabControl>("MainTabs")!;
                    tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(t => Equals(t.Header, "Layouts"));
                    var picker = window.LayoutsView.FindControl<ComboBox>("LayoutPicker")!;
                    CheckSelection(0, "Default");
                    if (launch == 0)
                    {
                        model.LayoutEditor.Name = "Monitor only";
                        await model.LayoutEditor.SaveAsAsync();
                    }
                    else
                    {
                        picker.SelectedIndex = 1;
                    }
                    CheckSelection(1, "Monitor only");

                    void CheckSelection(int index, string name)
                    {
                        window.UpdateLayout();
                        Assert.Same(model.LayoutEditor.Layouts[index], model.LayoutEditor.Selected);
                        Assert.Same(model.LayoutEditor.Selected, picker.SelectedItem);
                        Assert.Contains(picker.GetVisualDescendants().OfType<TextBlock>(),
                            text => text.IsEffectivelyVisible && text.Bounds.Width > 0 && text.Text == name);
                    }
                }
                finally
                {
                    window.AllowClose();
                    window.Close();
                }
            }
        }

        [AvaloniaFact]
        public async Task SaveAs_CreatesIndependentLayout_WhenUsingEditorControls()
        {
            using var temp = new TempDirectory(nameof(LayoutCanvasTests));
            var token = TestContext.Current.CancellationToken;
            var store = new LocalStateStore(temp.Path);
            Assert.True((await store.SaveLayoutsAsync(LegacyLayouts.Create(), token)).IsSuccess);
            var startup = (await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!;
            var model = MainWindowViewModel.CreatePersistent(startup, store);
            var window = new MainWindow(model);
            window.Show();
            try
            {
                var tabs = window.FindControl<TabControl>("MainTabs")!;
                tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(t => Equals(t.Header, "Layouts"));
                window.UpdateLayout();
                window.LayoutsView.FindControl<TextBox>("LayoutName")!.Text = "Desk only";
                var devices = window.LayoutsView.FindControl<ListBox>("PlacedDevices")!;
                var enable = window.LayoutsView.FindControl<CheckBox>("EnableStrip")!;
                for (var i = 0; i < 2; i++)
                {
                    devices.SelectedIndex = i;
                    Assert.True(enable.IsChecked);
                    Click(enable);
                    Assert.False(enable.IsChecked);
                    Assert.Equal("Disabled", model.LayoutEditor.Devices[i].Mode);
                    Assert.Equal(Colors.Transparent, model.LayoutEditor.Devices[i].Swatch);
                    Assert.False(window.LayoutsView.FindControl<CheckBox>("HideStrip")!.IsEnabled);
                }
                Assert.Equal(16, model.LayoutEditor.Frame!.Samples.Length);
                Assert.False(window.LayoutsView.FindControl<ComboBox>("LayoutPicker")!.IsEnabled);
                Click(window.LayoutsView.FindControl<Button>("CopyLayout")!);
                for (var i = 0; i < 100 && !model.LayoutEditor.CanEdit; i++)
                {
                    await Task.Delay(20, token);
                }
                Assert.Equal("Saved.", model.LayoutEditor.Status);
                Assert.Equal("Desk only", model.LayoutEditor.Selected!.Name);
                var restart = (await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!;
                Assert.Equal(2, restart.NativeLayouts.Layouts.Length);
                Assert.All(restart.NativeLayouts.Layouts[0].Strips, s => Assert.False(s.Excluded));
                Assert.Equal("virtual-desk", Assert.Single(restart.NativeLayouts.Layouts[1].Strips, s => !s.Excluded).DeviceId);

                void Click(Control control)
                {
                    window.UpdateLayout();
                    var point = control.TranslatePoint(new Point(12, 12), window)!.Value;
                    window.MouseDown(point, MouseButton.Left);
                    window.MouseUp(point, MouseButton.Left);
                }
            }
            finally
            {
                window.AllowClose();
                window.Close();
            }
        }

        [AvaloniaFact]
        public void Canvas_EditsSelectedStrip_WhenDraggingAndUsingKeyboard()
        {
            var model = MainWindowViewModel.CreatePreview(LegacyLayouts.Create());
            var editor = model.LayoutEditor;
            var window = new MainWindow(model);
            window.Show();
            try
            {
                var tabs = window.FindControl<TabControl>("MainTabs")!;
                tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(t => Equals(t.Header, "Layouts"));
                window.UpdateLayout();
                var canvas = window.LayoutsView.FindControl<LayoutCanvas>("LedCanvas")!;
                var initial = editor.Current!;
                var start = canvas.TranslatePoint(canvas.LedBounds(initial, 0).Center, window)!.Value;
                var end = start + new Vector(22, 18);
                window.MouseDown(start, MouseButton.Left);
                window.MouseMove(end, RawInputModifiers.LeftMouseButton);
                window.MouseUp(end, MouseButton.Left);
                Assert.True(editor.Current!.Placement!.X > initial.Placement!.X);
                var moved = editor.Current.Placement;
                window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
                Assert.True(editor.Current.Placement.X > moved.X);
                window.KeyPress(Key.E, RawInputModifiers.None, PhysicalKey.E, null);
                var rotated = editor.Current.Placement;
                Assert.Equal(5, rotated.Rotation);
                Assert.Equal(initial.Placement.ScaleX, rotated.ScaleX);
                Assert.Equal(initial.Placement.ScaleY, rotated.ScaleY);
                foreach (var modifiers in new[] { RawInputModifiers.None, RawInputModifiers.Shift })
                {
                    window.KeyPress(Key.X, modifiers, PhysicalKey.X, null);
                    Assert.Equal(rotated, editor.Current.Placement);
                    window.KeyPress(Key.Y, modifiers, PhysicalKey.Y, null);
                    Assert.Equal(rotated, editor.Current.Placement);
                }
                window.KeyPress(Key.R, RawInputModifiers.None, PhysicalKey.R, null);
                Assert.True(editor.Reversed);
                Assert.Same(initial.Leds, editor.Current.Leds);
                window.UnsavedChangesPrompt = () => Task.FromResult(UnsavedChangesChoice.Cancel);
                tabs.SelectedIndex = 0;
                Assert.Equal("Layouts", ((TabItem)tabs.SelectedItem!).Header);
                window.UnsavedChangesPrompt = () => Task.FromResult(UnsavedChangesChoice.Discard);
                tabs.SelectedIndex = 0;
                Assert.Equal(initial, editor.Current);
                Assert.False(editor.IsDirty);
            }
            finally
            {
                window.AllowClose();
                window.Close();
            }
        }

        [AvaloniaFact]
        public void Canvas_KeepsEveryLedInItsSampledCell_WhenTogglingGridLines()
        {
            var editor = MainWindowViewModel.CreatePreview(LegacyLayouts.Create()).LayoutEditor;
            editor.Effect = editor.Effects[4];
            editor.Transform(dx: 0.006, angle: 17);
            var canvas = new LayoutCanvas { DataContext = editor };
            var window = new Window { Content = canvas, Width = 600, Height = 600 };
            window.Show();
            try
            {
                window.UpdateLayout();
                Rect[] Bounds() => editor.Draft.Strips.SelectMany(strip =>
                    Enumerable.Range(0, strip.Leds.Length).Select(i => canvas.LedBounds(strip, i))).ToArray();

                var hidden = Bounds();
                var frame = editor.Frame!;
                Assert.Equal(106, hidden.Length);
                Assert.Equal(hidden.Length, frame.Samples.Length);
                var width = canvas.Cell * CanvasGrid.Size;
                var left = (canvas.Bounds.Width - width) / 2;
                for (var i = 0; i < hidden.Length; i++)
                {
                    Assert.Equal(canvas.Cell, hidden[i].Width);
                    Assert.Equal(canvas.Cell, hidden[i].Height);
                    var x = (hidden[i].Center.X - left) / width;
                    Assert.Equal(editor.Effect.Sample(new(x, 0), editor.Phase), frame.Samples[i].Color);
                }
                foreach (var visible in new[] { true, false })
                {
                    editor.ToggleGrid();
                    Assert.Equal(visible, editor.Grid);
                    Assert.Equal(hidden, Bounds());
                    Assert.Equal(frame.Samples, editor.Frame!.Samples);
                    Assert.Same(frame, editor.Frame);
                }
            }
            finally
            {
                window.Close();
            }
        }

        [AvaloniaFact]
        public void Canvas_ChangesZoomByFivePercentagePoints_WhenUsingAnyInput()
        {
            var model = MainWindowViewModel.CreatePreview();
            var editor = model.LayoutEditor;
            var window = new MainWindow(model);
            window.Show();
            try
            {
                var tabs = window.FindControl<TabControl>("MainTabs")!;
                tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(t => Equals(t.Header, "Layouts"));
                window.UpdateLayout();
                var canvas = window.LayoutsView.FindControl<LayoutCanvas>("LedCanvas")!;
                var center = canvas.TranslatePoint(new Rect(canvas.Bounds.Size).Center, window)!.Value;
                editor.ZoomIn();
                Check(1.05, "105%");
                editor.ZoomIn();
                Check(1.10, "110%");
                editor.ZoomOut();
                Check(1.05, "105%");
                editor.ResetZoom();
                editor.ZoomOut();
                Check(0.95, "95%");
                window.MouseWheel(center, new Vector(0, -1), RawInputModifiers.None);
                Check(0.90, "90%");
                window.MouseWheel(center, new Vector(0, 1), RawInputModifiers.None);
                Check(0.95, "95%");
                canvas.Focus();
                window.KeyPress(Key.OemPlus, RawInputModifiers.None, PhysicalKey.Equal, null);
                Check(1, "100%");
                window.KeyPress(Key.OemMinus, RawInputModifiers.None, PhysicalKey.Minus, null);
                Check(0.95, "95%");
                Click("Zoom in");
                Check(1, "100%");
                Click("Zoom out");
                Check(0.95, "95%");
                Assert.False(editor.IsDirty);

                void Check(double zoom, string label)
                {
                    Assert.Equal(zoom, editor.Zoom);
                    Assert.Equal(label, editor.ZoomLabel);
                }

                void Click(string tip)
                {
                    window.UpdateLayout();
                    var button = window.GetVisualDescendants().OfType<Button>()
                        .Single(b => Equals(ToolTip.GetTip(b), tip));
                    var point = button.TranslatePoint(new Rect(button.Bounds.Size).Center, window)!.Value;
                    window.MouseDown(point, MouseButton.Left);
                    window.MouseUp(point, MouseButton.Left);
                }
            }
            finally
            {
                window.AllowClose();
                window.Close();
            }
        }

        [AvaloniaFact]
        public void Canvas_SelectsVisibleStrips_WhenDraggingMarqueeAtDifferentZoomLevels()
        {
            var editor = MainWindowViewModel.CreatePreview(LegacyLayouts.Create()).LayoutEditor;
            var canvas = new LayoutCanvas { DataContext = editor };
            var window = new Window { Width = 600, Height = 600, Content = canvas };
            window.Show();
            try
            {
                foreach (var zoom in new Action[] { editor.ZoomOut, editor.ResetZoom, editor.ZoomIn })
                {
                    zoom();
                    editor.Pan(9, -5);
                    editor.Select(2);
                    var start = canvas.TranslatePoint(canvas.LedBounds(editor.Draft.Strips[1], 24).Center, window)!.Value
                        - new Vector(0, 15);
                    var end = canvas.TranslatePoint(canvas.LedBounds(editor.Draft.Strips[0], 15).Center, window)!.Value
                        + new Vector(0, 15);
                    window.MouseDown(end, MouseButton.Left);
                    window.MouseMove(start, RawInputModifiers.LeftMouseButton);
                    window.MouseUp(start, MouseButton.Left);
                    Assert.True(editor.CanGroup);
                    Assert.True(editor.IsSelected(0) && editor.IsSelected(1));
                    Assert.False(editor.IsSelected(2));
                    Assert.False(editor.IsDirty);
                }
            }
            finally
            {
                window.Close();
            }
        }

        [AvaloniaFact]
        public void Canvas_EditsGroupAcrossBothSurfaces_WhenUsingCtrlClickAndContextMenus()
        {
            var model = MainWindowViewModel.CreatePreview(LegacyLayouts.Create());
            var editor = model.LayoutEditor;
            var window = new MainWindow(model);
            window.Show();
            try
            {
                var tabs = window.FindControl<TabControl>("MainTabs")!;
                tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(t => Equals(t.Header, "Layouts"));
                window.UpdateLayout();
                var canvas = window.LayoutsView.FindControl<LayoutCanvas>("LedCanvas")!;
                var list = window.LayoutsView.FindControl<ListBox>("PlacedDevices")!;
                Point Led(int index) => canvas.TranslatePoint(canvas.LedBounds(editor.Draft.Strips[index], 5).Center, window)!.Value;
                Point Row(int index) => ((ListBoxItem)list.ContainerFromIndex(index)!).TranslatePoint(new Point(18, 12), window)!.Value;
                void Toggle(Point point)
                {
                    window.MouseDown(point, MouseButton.Left, RawInputModifiers.Control);
                    window.MouseUp(point, MouseButton.Left, RawInputModifiers.Control);
                    window.UpdateLayout();
                }
                void Command(Control target, Point point, string label)
                {
                    window.MouseDown(point, MouseButton.Right);
                    window.MouseUp(point, MouseButton.Right);
                    window.UpdateLayout();
                    var menu = target.ContextMenu!;
                    Assert.True(menu.IsOpen);
                    if (label == "Group selected")
                    {
                        Assert.IsType<Separator>(menu.Items[1]);
                    }
                    else
                    {
                        Assert.Equal("Ungroup", Assert.IsType<MenuItem>(menu.Items[0]).Header);
                        Assert.Equal("Remove from group", Assert.IsType<MenuItem>(menu.Items[1]).Header);
                        Assert.IsType<Separator>(menu.Items[5]);
                        Assert.Equal("Reset Device in Layout", Assert.IsType<MenuItem>(menu.Items[6]).Header);
                    }
                    var item = menu.Items.OfType<MenuItem>().Single(i => Equals(i.Header, label));
                    item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    menu.Close();
                    window.UpdateLayout();
                }

                Toggle(Led(1));
                Assert.True(editor.CanGroup);
                Toggle(Row(1));
                Assert.False(editor.Multiple);
                Toggle(Row(1));
                Assert.True(editor.CanGroup);
                var original = editor.Draft.Strips;
                Command(list, Row(0), "Group selected");
                Assert.Same(original, editor.Draft.Strips);
                Assert.Equal("Group 1", editor.PlacedDevices[0].GroupHeading);
                var name = window.LayoutsView.FindControl<TextBox>("GroupNameBox")!;
                Assert.True(name.IsEffectivelyVisible);
                name.Text = "Desk";
                window.UpdateLayout();
                Assert.Equal("Desk", editor.PlacedDevices[0].GroupHeading);
                Border Edge(int i, Thickness thickness) => ((ListBoxItem)list.ContainerFromIndex(i)!)
                    .GetVisualDescendants().OfType<Border>().Single(b => b.BorderThickness == thickness);
                var upper = Edge(0, new(1, 1, 1, 0));
                var lower = Edge(1, new(1, 0, 1, 1));
                Assert.Equal(upper.Bounds.Width, lower.Bounds.Width);
                Assert.Equal(upper.TranslatePoint(new Point(0, upper.Bounds.Height), list),
                    lower.TranslatePoint(new Point(0, 0), list));
                var drawing = new DrawingGroup();
                using (var context = drawing.Open())
                {
                    canvas.Render(context);
                }
                var expected = canvas.LedBounds(original[1], 0).Union(canvas.LedBounds(original[1], 59))
                    .Union(canvas.LedBounds(original[0], 0)).Inflate(11);
                Assert.Contains(canvas.Handles(), h => h.Box.Center == expected.TopLeft);
                var device = canvas.LedBounds(original[1], 0).Union(canvas.LedBounds(original[1], 59)).Inflate(6);
                Assert.Contains(drawing.Children.OfType<GeometryDrawing>(), d => d.Geometry?.Bounds == device);
                Assert.Contains(drawing.Children.OfType<GeometryDrawing>(), d =>
                    d.Geometry?.Bounds == expected && d.Pen?.Thickness == 2);
                var start = Led(1);
                var end = start + new Vector(12, 8);
                window.MouseDown(start, MouseButton.Left);
                window.MouseMove(end, RawInputModifiers.LeftMouseButton);
                window.MouseUp(end, MouseButton.Left);
                for (var i = 0; i < 2; i++)
                {
                    Assert.True(editor.Draft.Strips[i].Placement!.X > original[i].Placement!.X);
                    Assert.True(editor.Draft.Strips[i].Placement!.Y > original[i].Placement!.Y);
                }
                window.KeyPress(Key.E, RawInputModifiers.None, PhysicalKey.E, null);
                Assert.Equal(5, editor.ActiveGroup!.Rotation);
                Assert.All(editor.Draft.Strips.Take(2), s => Assert.Equal(5, s.Placement!.Rotation));
                Assert.Same(original[2], editor.Draft.Strips[2]);
                Command(canvas, Led(0), "Stack on top");
                var reference = editor.Draft.Strips[0].Placement!;
                var stacked = editor.Draft.Strips[1].Placement!;
                Assert.Equal(reference.X, stacked.X);
                Assert.Equal(reference.Y, stacked.Y);
                Assert.Equal(reference.Rotation, stacked.Rotation);
                Assert.Equal(original[1].Placement!.ScaleX, stacked.ScaleX);
                Command(list, Row(1), "Reverse");
                Assert.True(editor.Draft.Strips[1].Reversed);
                Assert.False(editor.Draft.Strips[0].Reversed);
                Command(list, Row(1), "Align vertically");
                Assert.True(editor.Draft.Strips[1].Placement!.Y > editor.Draft.Strips[0].Placement!.Y);
                Command(list, Row(0), "Align horizontally");
                Assert.True(editor.Draft.Strips[1].Placement!.X > editor.Draft.Strips[0].Placement!.X);
                var final = editor.Draft.Strips;
                Command(list, Row(0), "Ungroup");
                Assert.Empty(editor.Draft.Groups);
                Assert.Same(final, editor.Draft.Strips);
            }
            finally
            {
                window.AllowClose();
                window.Close();
            }
        }

        [AvaloniaFact]
        public void Canvas_PansWithoutEditingAndResets_WhenZoomedIn()
        {
            var model = MainWindowViewModel.CreatePreview(LegacyLayouts.Create());
            var editor = model.LayoutEditor;
            var window = new MainWindow(model);
            window.Show();
            try
            {
                var tabs = window.FindControl<TabControl>("MainTabs")!;
                tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(t => Equals(t.Header, "Layouts"));
                window.UpdateLayout();
                var canvas = window.LayoutsView.FindControl<LayoutCanvas>("LedCanvas")!;
                var strip = editor.Current!;
                var initial = canvas.LedBounds(strip, 0);
                editor.ZoomIn();
                var zoomed = canvas.LedBounds(strip, 0);
                var delta = new Vector(13, -9);
                Drag(new Rect(canvas.Bounds.Size).Center, MouseButton.Middle, RawInputModifiers.MiddleMouseButton);
                Assert.Equal(zoomed.Center + delta, canvas.LedBounds(strip, 0).Center);
                Drag(canvas.LedBounds(strip, 0).Center, MouseButton.Middle, RawInputModifiers.MiddleMouseButton);
                Assert.Equal(zoomed.Center + delta + delta, canvas.LedBounds(strip, 0).Center);
                Assert.Same(strip.Placement, editor.Current!.Placement);
                Assert.False(editor.IsDirty);
                editor.ResetZoom();
                Assert.Equal(0, editor.PanX);
                Assert.Equal(0, editor.PanY);
                Assert.Equal(initial, canvas.LedBounds(strip, 0));
                Assert.Equal(1, editor.Zoom);
                Assert.False(editor.IsDirty);

                void Drag(Point local, MouseButton button, RawInputModifiers modifiers)
                {
                    var start = canvas.TranslatePoint(local, window)!.Value;
                    window.MouseDown(start, button);
                    window.MouseMove(start + delta, modifiers);
                    window.MouseUp(start + delta, button);
                }
            }
            finally
            {
                window.AllowClose();
                window.Close();
            }
        }

        [AvaloniaFact]
        public void Canvas_MovesLabelAndReportsPhysicalLedNumber_WhenReversed()
        {
            var editor = MainWindowViewModel.CreatePreview(LegacyLayouts.Create()).LayoutEditor;
            var canvas = new LayoutCanvas { DataContext = editor };
            var window = new Window { Content = canvas, Width = 600, Height = 600 };
            window.Show();
            try
            {
                window.UpdateLayout();
                var start = canvas.LedBounds(editor.Current!, 0).Center;
                var label = SelectedLabel();
                Assert.InRange(Math.Abs(start.X - label.Center.X), 0, 0.5);
                editor.Reverse();
                var end = canvas.LedBounds(editor.Current!, 0).Center;
                Assert.InRange(Math.Abs(end.X - SelectedLabel().Center.X), 0, 0.5);
                Assert.Equal((0, 0), canvas.HitLed(end));
                Assert.Equal((0, 29), canvas.HitLed(start));
                window.MouseMove(canvas.TranslatePoint(end, window)!.Value);
                Assert.Equal("Monitor strip \u00B7 LED 0", ToolTip.GetTip(canvas));
                window.MouseMove(canvas.TranslatePoint(start, window)!.Value);
                Assert.Equal("Monitor strip \u00B7 LED 29", ToolTip.GetTip(canvas));
                window.MouseMove(new Point(2, 2));
                Assert.Null(ToolTip.GetTip(canvas));

                Rect SelectedLabel()
                {
                    var drawing = new DrawingGroup();
                    using (var context = drawing.Open())
                    {
                        canvas.Render(context);
                    }
                    return drawing.Children.OfType<GeometryDrawing>()
                        .Single(g => g.Brush is not null && g.Pen is not null).Geometry!.Bounds;
                }
            }
            finally
            {
                window.Close();
            }
        }

        [AvaloniaFact]
        public void Canvas_PlacesAndEnablesDevicesAtDropCell_WhenZoomed()
        {
            var editor = MainWindowViewModel.CreatePreview(LegacyLayouts.Create()).LayoutEditor;
            var canvas = new LayoutCanvas { DataContext = editor };
            var window = new Window { Content = canvas, Width = 600, Height = 600 };
            window.Show();
            try
            {
                window.UpdateLayout();
                editor.FitCanvas();
                editor.ZoomIn();
                editor.ToggleEnabled();
                Drop(editor.SelectedPlaced!, 4, 17);
                editor.RemoveFromCanvas();
                Drop(editor.SelectedUnplaced!, 9, 21);

                void Drop(LayoutDeviceViewModel device, int col, int row)
                {
                    var data = new DataTransfer();
                    data.Add(DataTransferItem.Create(LayoutCanvas.DeviceFormat, device));
                    var origin = (canvas.Bounds.Width - canvas.Cell * editor.GridSize) / 2;
                    var point = new Point(origin + (col + 0.5) * canvas.Cell, origin + (row + 0.5) * canvas.Cell);
                    var args = new DragEventArgs(DragDrop.DropEvent, data, canvas, point, KeyModifiers.None);
                    canvas.RaiseEvent(args);
                    Assert.Equal(DragDropEffects.Move, args.DragEffects);
                    Assert.True(editor.Enabled);
                    Assert.Equal($"{col}, {row}", editor.Position);
                    Assert.Equal((0, 0), canvas.HitLed(point));
                }
            }
            finally
            {
                window.Close();
            }
        }

        [AvaloniaFact]
        public void DeviceLists_KeepVisibleBoxesAndShowPlaceholders_WhenEmpty()
        {
            var model = MainWindowViewModel.CreatePreview(LegacyLayouts.Create());
            var editor = model.LayoutEditor;
            var window = new MainWindow(model);
            window.Show();
            try
            {
                var tabs = window.FindControl<TabControl>("MainTabs")!;
                tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(t => Equals(t.Header, "Layouts"));
                window.UpdateLayout();
                var unplaced = window.LayoutsView.FindControl<ListBox>("UnplacedDevices")!;
                var placed = window.LayoutsView.FindControl<ListBox>("PlacedDevices")!;
                editor.SetTestDevicesEnabled(false);
                window.UpdateLayout();
                var emptyMessage = AssertEmptyBox(unplaced, "No unplaced devices");
                editor.SelectArea(editor.PlacedDevices.Select(d => d.Index));
                editor.EditSelection(remove: true);
                window.UpdateLayout();
                AssertEmptyBox(placed, "No placed devices");
                Assert.False(emptyMessage.IsEffectivelyVisible);

                static TextBlock AssertEmptyBox(ListBox list, string message)
                {
                    Assert.Empty(list.Items);
                    Assert.True(list.Bounds.Height >= 40);
                    var box = Assert.IsType<Grid>(list.GetVisualParent());
                    Assert.True(box.Bounds.Height >= 40);
                    var placeholder = Assert.Single(box.Children.OfType<TextBlock>());
                    Assert.Equal(message, placeholder.Text);
                    Assert.True(placeholder.IsEffectivelyVisible);
                    Assert.False(placeholder.IsHitTestVisible);
                    return placeholder;
                }
            }
            finally
            {
                window.AllowClose();
                window.Close();
            }
        }

        [AvaloniaFact]
        public void DeviceMenus_SelectAndEditTheTarget_WhenRightClickedOnCanvasOrInLists()
        {
            var model = MainWindowViewModel.CreatePreview(LegacyLayouts.Create());
            var editor = model.LayoutEditor;
            var window = new MainWindow(model);
            window.Show();
            try
            {
                var tabs = window.FindControl<TabControl>("MainTabs")!;
                tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(t => Equals(t.Header, "Layouts"));
                window.UpdateLayout();
                var canvas = window.LayoutsView.FindControl<LayoutCanvas>("LedCanvas")!;
                var placed = window.LayoutsView.FindControl<ListBox>("PlacedDevices")!;
                var unplaced = window.LayoutsView.FindControl<ListBox>("UnplacedDevices")!;
                var fit = window.LayoutsView.FindControl<Button>("FitCanvasButton")!;
                Assert.Equal("Fit canvas to placed devices", ToolTip.GetTip(fit));
                editor.GrowCanvas();
                window.UpdateLayout();
                var fitPoint = fit.TranslatePoint(new Point(10, 10), window)!.Value;
                window.MouseDown(fitPoint, MouseButton.Left);
                window.MouseUp(fitPoint, MouseButton.Left);
                Assert.Equal(64, editor.GridSize);
                window.UpdateLayout();
                var first = canvas.LedBounds(editor.Draft.Strips[1], 0).Center;
                Assert.Equal(new Rect(canvas.Bounds.Size).Center.X - 29.5 * canvas.Cell, first.X, 6);
                Assert.Equal((1, 0), canvas.HitLed(first));
                editor.Cancel();
                window.UpdateLayout();
                var wall = editor.Draft.Strips[1];
                RightClick(canvas, new Rect(canvas.Bounds.Size).Center);
                Assert.Null(canvas.ContextMenu);
                RightClick(canvas, canvas.LedBounds(wall, 1).Center);
                Assert.Equal(1, editor.Index);
                Assert.Equal(["Reset Device in Layout", "Reverse", "Hide on canvas", "Disable", "Remove from canvas"],
                    Headers(canvas));
                Invoke(canvas, 1);
                Assert.True(editor.Reversed);
                editor.Transform(dx: 0.1, angle: 45);
                editor.Index = 0;
                OpenRow(placed, 1);
                Assert.Equal(1, editor.Index);
                Invoke(placed, 0);
                Assert.Equal("2, 32", editor.Position);
                Assert.Equal(0, editor.Current!.Placement!.Rotation);
                OpenRow(placed, 1);
                Invoke(placed, 2);
                Assert.True(editor.Hidden);
                OpenRow(placed, 1);
                Assert.Equal("Show on canvas", Headers(placed)[2]);
                Invoke(placed, 2);
                OpenRow(placed, 1);
                Invoke(placed, 3);
                OpenRow(placed, 1);
                Assert.Equal("Enable", Headers(placed)[3]);
                Assert.False(((MenuItem)placed.ContextMenu!.Items[2]!).IsEnabled);
                Invoke(placed, 3);
                OpenRow(placed, 1);
                Invoke(placed, 4);
                Assert.Null(placed.SelectedItem);
                Assert.Same(editor.SelectedUnplaced, unplaced.SelectedItem);
                Assert.False(window.LayoutsView.FindControl<CheckBox>("EnableStrip")!.IsEffectivelyEnabled);
                Assert.Equal(46, editor.Frame!.Samples.Length);
                placed.SelectedIndex = 0;
                Assert.Null(unplaced.SelectedItem);
                OpenRow(unplaced, 0);
                Assert.Null(placed.SelectedItem);
                Assert.Equal(["Add to canvas"], Headers(unplaced));
                Invoke(unplaced, 0);
                Assert.Same(editor.SelectedPlaced, placed.SelectedItem);
                Assert.Equal(1, placed.SelectedIndex);
                Assert.Null(unplaced.SelectedItem);
                Assert.Equal(106, editor.Frame.Samples.Length);
                editor.RemoveFromCanvas();
                window.UpdateLayout();
                QuickAdd(unplaced, 0);
                Assert.Equal(1, placed.SelectedIndex);
                Assert.Equal(["Keyboard", "Mouse", "Desk Strip"], editor.UnplacedDevices.Select(d => d.Label));
                editor.ToggleEnabled();
                QuickAdd(placed, 1);
                Assert.True(editor.Enabled);

                void QuickAdd(ListBox list, int index)
                {
                    window.UpdateLayout();
                    var row = (ListBoxItem)list.ContainerFromIndex(index)!;
                    window.MouseMove(row.TranslatePoint(new Point(10, 10), window)!.Value);
                    window.UpdateLayout();
                    var add = row.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("quickAdd"));
                    Assert.True(add.IsEffectivelyVisible);
                    var point = add.TranslatePoint(new Point(10, 12), window)!.Value;
                    window.MouseDown(point, MouseButton.Left);
                    window.MouseUp(point, MouseButton.Left);
                    window.UpdateLayout();
                }

                void OpenRow(ListBox list, int index)
                {
                    window.UpdateLayout();
                    RightClick((ListBoxItem)list.ContainerFromIndex(index)!, new Point(15, 12));
                }

                void RightClick(Control target, Point point)
                {
                    var screen = target.TranslatePoint(point, window)!.Value;
                    window.MouseDown(screen, MouseButton.Right);
                    window.MouseUp(screen, MouseButton.Right);
                    window.UpdateLayout();
                }

                static string[] Headers(Control target)
                {
                    Assert.True(target.ContextMenu?.IsOpen);
                    return target.ContextMenu!.Items.Cast<MenuItem>().Select(item => (string)item.Header!).ToArray();
                }

                void Invoke(Control target, int index)
                {
                    var menu = target.ContextMenu!;
                    var item = (MenuItem)menu.Items[index]!;
                    Assert.True(item.IsEnabled);
                    item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    menu.Close();
                    window.UpdateLayout();
                }
            }
            finally
            {
                window.AllowClose();
                window.Close();
            }
        }

        [AvaloniaFact]
        public void Canvas_HidesOutlinesAndAllowsDraggingUnderneath_WhenLightingStaysEnabled()
        {
            var model = MainWindowViewModel.CreatePreview(LegacyLayouts.Create());
            var editor = model.LayoutEditor;
            editor.Effect = editor.Effects[0]; // Keep the frame stable while the click pumps the dispatcher.
            var monitor = editor.Current!;
            var wall = editor.Draft.Strips[1];
            var window = new MainWindow(model) { Height = 1100 };
            window.Show();
            try
            {
                var tabs = window.FindControl<TabControl>("MainTabs")!;
                tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(t => Equals(t.Header, "Layouts"));
                window.UpdateLayout();
                var canvas = window.LayoutsView.FindControl<LayoutCanvas>("LedCanvas")!;
                var hide = window.LayoutsView.FindControl<CheckBox>("HideStrip")!;
                var enable = window.LayoutsView.FindControl<CheckBox>("EnableStrip")!;
                var drawing = new DrawingGroup();
                using (var context = drawing.Open())
                {
                    canvas.Render(context);
                }
                var border = canvas.LedBounds(wall, 0).Union(canvas.LedBounds(wall, 59)).Inflate(6);
                Assert.Contains(drawing.Children.OfType<GeometryDrawing>(), d =>
                    d.Geometry?.Bounds == border && d.Pen is not null);
                var visible = OutlineCount();
                var frame = editor.Frame!;
                Click(hide);
                Assert.True(hide.IsChecked);
                Assert.False(editor.IsDirty);
                Assert.False(editor.CanTransform);
                Assert.True(hide.IsEnabled);
                Assert.Equal("Hidden", editor.Devices[0].Mode);
                Assert.Same(frame, editor.Frame);
                Assert.Equal(106, editor.Frame!.Samples.Length);
                var hidden = OutlineCount();
                Assert.True(hidden < visible);
                editor.Effect = editor.Effects[5];
                editor.SetPhase(17d / 64);
                Assert.Equal(Colors.Lime, editor.Devices[0].Swatch);
                Assert.Equal(new Rgb(0, 255, 0), editor.Frame.Samples[0].Color);
                Assert.False(editor.IsDirty);
                Click(enable);
                Assert.True(editor.IsDirty);
                Assert.Equal("Disabled", editor.Devices[0].Mode);
                Assert.Equal(Colors.Transparent, editor.Devices[0].Swatch);
                Assert.DoesNotContain(editor.Frame!.Samples, s => s.Target.DeviceId == monitor.DeviceId);
                Assert.Equal(hidden, OutlineCount());
                Click(enable);
                Click(hide);
                Assert.Equal(visible, OutlineCount());
                Assert.False(editor.IsDirty);

                editor.Index = 1;
                editor.Transform(dx: monitor.Placement!.X - wall.Placement!.X,
                    dy: monitor.Placement.Y - wall.Placement.Y);
                var aligned = editor.Current!.Placement;
                editor.Index = 0;
                Click(hide);
                var start = canvas.TranslatePoint(canvas.LedBounds(monitor, 0).Center, window)!.Value;
                var end = start + new Vector(18, 12);
                window.MouseDown(start, MouseButton.Left);
                window.MouseMove(end, RawInputModifiers.LeftMouseButton);
                window.MouseUp(end, MouseButton.Left);
                Assert.Equal(1, editor.Index);
                Assert.NotEqual(aligned, editor.Current!.Placement);
                Assert.Equal(monitor, editor.Draft.Strips[0]);

                void Click(CheckBox box)
                {
                    window.UpdateLayout();
                    var point = box.TranslatePoint(new Point(10, 12), window)!.Value;
                    window.MouseDown(point, MouseButton.Left);
                    window.MouseUp(point, MouseButton.Left);
                }

                int OutlineCount()
                {
                    var drawing = new DrawingGroup();
                    using (var context = drawing.Open())
                    {
                        canvas.Render(context);
                    }
                    return drawing.Children.OfType<GeometryDrawing>().Count(item => item.Pen is not null);
                }
            }
            finally
            {
                window.AllowClose();
                window.Close();
            }
        }

        [AvaloniaFact]
        public void Canvas_UsesSquareCellsAndKeepsCoordinates_WhenStackingAndZooming()
        {
            var model = MainWindowViewModel.CreatePreview(LegacyLayouts.Create());
            var editor = model.LayoutEditor;
            var window = new MainWindow(model);
            window.Show();
            try
            {
                var tabs = window.FindControl<TabControl>("MainTabs")!;
                tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(t => Equals(t.Header, "Layouts"));
                window.UpdateLayout();
                var canvas = window.LayoutsView.FindControl<LayoutCanvas>("LedCanvas")!;
                var grid = window.LayoutsView.FindControl<CheckBox>("LayoutGrid")!;
                var point = grid.TranslatePoint(new Rect(grid.Bounds.Size).Center, window)!.Value;
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                Assert.True(editor.Grid);
                foreach (var strip in editor.Draft.Strips)
                {
                    for (var i = 1; i < strip.Leds.Length; i++)
                    {
                        var previous = canvas.LedBounds(strip, i - 1);
                        var next = canvas.LedBounds(strip, i);
                        Assert.Equal(previous.Right, next.Left, 8);
                        Assert.Equal(previous.Top, next.Top);
                    }
                }
                var monitor = editor.Current!;
                var rect = canvas.LedBounds(monitor, 0);
                Assert.Equal(canvas.Cell, rect.Width);
                Assert.Equal(rect.Width, rect.Height);
                canvas.Focus();
                window.KeyPress(Key.OemPlus, RawInputModifiers.None, PhysicalKey.Equal, null);
                Assert.True(canvas.Cell > rect.Width);
                Assert.False(editor.IsDirty);
                Assert.Same(monitor, editor.Current);
                var devices = window.LayoutsView.FindControl<ListBox>("PlacedDevices")!;
                devices.SelectedIndex = 1;
                editor.Transform(dx: monitor.Placement!.X - editor.Current!.Placement!.X,
                    dy: monitor.Placement.Y - editor.Current.Placement.Y);
                Assert.Equal(canvas.LedBounds(monitor, 0), canvas.LedBounds(editor.Current!, 0));
                Assert.Equal(106, editor.Frame!.Samples.Length);
                devices.SelectedIndex = 0;
                Assert.Same(monitor, editor.Current);
                var effect = window.LayoutsView.FindControl<ComboBox>("PreviewEffect")!;
                effect.SelectedIndex = 4;
                Assert.Equal("rainbow", editor.Effect.Id);
                editor.Transform(dx: 0.006, angle: 13);
                var width = canvas.Cell * 64;
                var left = (canvas.Bounds.Width - width) / 2;
                foreach (var sample in editor.Frame.Samples)
                {
                    var strip = editor.Draft.Strips.Single(s => s.DeviceId == sample.Target.DeviceId);
                    var square = canvas.LedBounds(strip, sample.Index);
                    var x = (square.Center.X - left) / width;
                    Assert.Equal(editor.Effect.Sample(new(x, 0)), sample.Color);
                }
            }
            finally
            {
                window.AllowClose();
                window.Close();
            }
        }
    }
}
