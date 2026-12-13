using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using FocusRgb.App.ViewModels;
using FocusRgb.Core.Persistence;
using FocusRgb.TestSupport;

namespace FocusRgb.App.HeadlessTests
{
    public sealed class LayoutCanvasTests
    {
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
                    var picker = window.FindControl<ComboBox>("LayoutPicker")!;
                    CheckSelection(0, "Starter");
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
            var startup = (await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!;
            var model = MainWindowViewModel.CreatePersistent(startup, store);
            var window = new MainWindow(model);
            window.Show();
            try
            {
                var tabs = window.FindControl<TabControl>("MainTabs")!;
                tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(t => Equals(t.Header, "Layouts"));
                window.UpdateLayout();
                window.FindControl<TextBox>("LayoutName")!.Text = "Desk only";
                var devices = window.FindControl<ListBox>("LayoutDevices")!;
                var include = window.FindControl<CheckBox>("IncludeStrip")!;
                for (var i = 0; i < 2; i++)
                {
                    devices.SelectedIndex = i;
                    Assert.True(include.IsChecked);
                    Click(include);
                    Assert.False(include.IsChecked);
                }
                Assert.Equal(16, model.LayoutEditor.Frame!.Samples.Length);
                Assert.False(window.FindControl<ComboBox>("LayoutPicker")!.IsEnabled);
                Click(window.FindControl<Button>("CopyLayout")!);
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
            var model = MainWindowViewModel.CreatePreview();
            var editor = model.LayoutEditor;
            var window = new MainWindow(model);
            window.Show();
            try
            {
                var tabs = window.FindControl<TabControl>("MainTabs")!;
                tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(t => Equals(t.Header, "Layouts"));
                window.UpdateLayout();
                var canvas = window.FindControl<LayoutCanvas>("LedCanvas")!;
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
                window.KeyPress(Key.X, RawInputModifiers.None, PhysicalKey.X, null);
                window.KeyPress(Key.Y, RawInputModifiers.Shift, PhysicalKey.Y, null);
                window.KeyPress(Key.R, RawInputModifiers.None, PhysicalKey.R, null);
                Assert.Equal(5, editor.Current.Placement.Rotation);
                Assert.True(editor.Current.Placement.ScaleX > moved.ScaleX);
                Assert.True(editor.Current.Placement.ScaleY < moved.ScaleY);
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
        public void Canvas_UsesSquareCellsAndKeepsCoordinates_WhenStackingAndZooming()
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
                var canvas = window.FindControl<LayoutCanvas>("LedCanvas")!;
                var grid = window.FindControl<CheckBox>("LayoutGrid")!;
                var point = grid.TranslatePoint(new Rect(grid.Bounds.Size).Center, window)!.Value;
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                Assert.True(editor.Grid);
                var monitor = editor.Current!;
                var rect = canvas.LedBounds(monitor, 0);
                Assert.Equal(canvas.Cell, rect.Width);
                Assert.Equal(rect.Width, rect.Height);
                canvas.Focus();
                window.KeyPress(Key.OemPlus, RawInputModifiers.None, PhysicalKey.Equal, null);
                Assert.True(canvas.Cell > rect.Width);
                Assert.False(editor.IsDirty);
                Assert.Same(monitor, editor.Current);
                var devices = window.FindControl<ListBox>("LayoutDevices")!;
                devices.SelectedIndex = 1;
                editor.Transform(dx: 0.25, dy: 0.2);
                Assert.Equal(canvas.LedBounds(monitor, 0), canvas.LedBounds(editor.Current!, 0));
                Assert.Equal(106, editor.Frame!.Samples.Length);
                devices.SelectedIndex = 0;
                Assert.Same(monitor, editor.Current);
                var effect = window.FindControl<ComboBox>("PreviewEffect")!;
                effect.SelectedIndex = 4;
                Assert.Equal("rainbow", editor.Effect.Id);
                var direct = window.FindControl<CheckBox>("DirectStrip")!;
                var toggle = direct.TranslatePoint(new Point(10, 12), window)!.Value;
                window.MouseDown(toggle, MouseButton.Left);
                window.MouseUp(toggle, MouseButton.Left);
                Assert.True(editor.Direct);
                Assert.Equal("Direct only", editor.Devices[0].Mode);
                Assert.Null(editor.Current!.Placement);
            }
            finally
            {
                window.AllowClose();
                window.Close();
            }
        }
    }
}
