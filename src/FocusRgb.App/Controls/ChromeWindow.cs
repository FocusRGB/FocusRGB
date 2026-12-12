using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;

namespace FocusRgb.App
{
    /// <summary>
    /// A window without native chrome. It draws FocusRGB's own title bar and caption buttons,
    /// while keeping the native resize border, snapping, and drag behavior.
    /// </summary>
    public class ChromeWindow : Window
    {
        public static readonly StyledProperty<object?> TitleBarContentProperty =
            AvaloniaProperty.Register<ChromeWindow, object?>(nameof(TitleBarContent));

        public static readonly StyledProperty<bool> ShowMinimizeButtonProperty =
            AvaloniaProperty.Register<ChromeWindow, bool>(nameof(ShowMinimizeButton), true);

        public ChromeWindow()
        {
            WindowDecorations = WindowDecorations.BorderOnly;
            ExtendClientAreaToDecorationsHint = true;
        }

        /// <summary>Optional content shown in the title bar, before the caption buttons.</summary>
        public object? TitleBarContent
        {
            get => GetValue(TitleBarContentProperty);
            set => SetValue(TitleBarContentProperty, value);
        }

        /// <summary>Dialogs hide the minimize button.</summary>
        public bool ShowMinimizeButton
        {
            get => GetValue(ShowMinimizeButtonProperty);
            set => SetValue(ShowMinimizeButtonProperty, value);
        }

        protected override Type StyleKeyOverride => typeof(ChromeWindow);

        protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
        {
            base.OnApplyTemplate(e);
            if (e.NameScope.Find<Button>("PART_MinimizeButton") is { } minimize)
            {
                minimize.Click += (_, _) => WindowState = WindowState.Minimized;
            }
            if (e.NameScope.Find<Button>("PART_MaximizeButton") is { } maximize)
            {
                maximize.Click += (_, _) => ToggleMaximize();
            }
            if (e.NameScope.Find<Button>("PART_CloseButton") is { } close)
            {
                close.Click += OnCloseClick;
            }
            UpdateMaximizedState();
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);
            if (change.Property == WindowStateProperty)
            {
                UpdateMaximizedState();
            }
        }

        private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

        private void ToggleMaximize()
        {
            if (CanResize)
            {
                WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            }
        }

        private void UpdateMaximizedState() =>
            PseudoClasses.Set(":maximized", WindowState == WindowState.Maximized);
    }
}
