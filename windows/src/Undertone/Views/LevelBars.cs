using System.Windows;
using System.Windows.Media;

namespace Undertone.Desktop.Views;

/// <summary>Four small bars that show how loud a source is.</summary>
public sealed class LevelBars : FrameworkElement
{
    public static readonly DependencyProperty LevelProperty = DependencyProperty.Register(
        nameof(Level), typeof(double), typeof(LevelBars), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Brush On = new SolidColorBrush(Color.FromRgb(236, 235, 246));
    private static readonly Brush Off = new SolidColorBrush(Color.FromArgb(56, 236, 235, 246));

    static LevelBars()
    {
        On.Freeze();
        Off.Freeze();
    }

    public LevelBars()
    {
        Width = 18;
        Height = 16;
    }

    /// <summary>0 to 1.</summary>
    public double Level
    {
        get => (double)GetValue(LevelProperty);
        set => SetValue(LevelProperty, value);
    }

    protected override void OnRender(DrawingContext context)
    {
        for (var i = 0; i < 4; i++)
        {
            var height = 6 + i * 3;
            var rect = new Rect(i * 5, (ActualHeight - height) / 2, 3, height);
            context.DrawRoundedRectangle(i < Level * 5 ? On : Off, null, rect, 1, 1);
        }
    }
}
