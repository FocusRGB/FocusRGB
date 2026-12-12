using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace FocusRgb.App
{
    /// <summary>Draws a 24x24 stroke icon geometry scaled to the control size, tinted by the inherited foreground.</summary>
    public sealed class FxIcon : Control
    {
        private const double ViewBox = 24;

        public static readonly StyledProperty<Geometry?> DataProperty =
            AvaloniaProperty.Register<FxIcon, Geometry?>(nameof(Data));

        public static readonly StyledProperty<IBrush?> ForegroundProperty =
            TextElement.ForegroundProperty.AddOwner<FxIcon>();

        public static readonly StyledProperty<double> StrokeThicknessProperty =
            AvaloniaProperty.Register<FxIcon, double>(nameof(StrokeThickness), 1.75);

        static FxIcon()
        {
            AffectsRender<FxIcon>(DataProperty, ForegroundProperty, StrokeThicknessProperty);
            AffectsMeasure<FxIcon>(DataProperty);
        }

        public Geometry? Data
        {
            get => GetValue(DataProperty);
            set => SetValue(DataProperty, value);
        }

        public IBrush? Foreground
        {
            get => GetValue(ForegroundProperty);
            set => SetValue(ForegroundProperty, value);
        }

        public double StrokeThickness
        {
            get => GetValue(StrokeThicknessProperty);
            set => SetValue(StrokeThicknessProperty, value);
        }

        protected override Size MeasureOverride(Size availableSize) =>
            Data is null ? default : new Size(
                double.IsFinite(Width) ? Width : 16,
                double.IsFinite(Height) ? Height : 16);

        public override void Render(DrawingContext context)
        {
            if (Data is not { } geometry || Foreground is not { } brush || Bounds.Width <= 0 || Bounds.Height <= 0)
            {
                return;
            }
            var scale = Math.Min(Bounds.Width, Bounds.Height) / ViewBox;
            var offset = new Vector((Bounds.Width - ViewBox * scale) / 2, (Bounds.Height - ViewBox * scale) / 2);
            // Stroke width is expressed in 24-unit icon space, so the transform scales it with the glyph.
            var pen = new Pen(brush, StrokeThickness, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
            using (context.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(offset)))
            {
                context.DrawGeometry(null, pen, geometry);
            }
        }
    }
}
