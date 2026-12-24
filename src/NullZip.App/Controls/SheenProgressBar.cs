using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace NullZip.App.Controls;

/// <summary>
/// A pill-shaped white progress bar with a soft silver sheen that sweeps across the fill.
/// When <see cref="AnimateSheen"/> is false (reduced motion), it shows a calm static fill.
/// </summary>
public sealed class SheenProgressBar : ProgressBar
{
    public static readonly DependencyProperty AnimateSheenProperty = DependencyProperty.Register(
        nameof(AnimateSheen),
        typeof(bool),
        typeof(SheenProgressBar),
        new PropertyMetadata(true, OnAnimateSheenChanged));

    private TranslateTransform? _transform;

    public bool AnimateSheen
    {
        get => (bool)GetValue(AnimateSheenProperty);
        set => SetValue(AnimateSheenProperty, value);
    }

    private static void OnAnimateSheenChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((SheenProgressBar)d).ApplyState();

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();

        _transform = null;
        if (GetTemplateChild("PART_Indicator") is Border indicator && indicator.Background is GradientBrush brush)
        {
            // Each bar gets its own brush clone so its animation is independent.
            var clone = brush.Clone();
            var transform = new TranslateTransform();
            clone.RelativeTransform = transform;
            indicator.Background = clone;
            _transform = transform;
        }

        ApplyState();
    }

    private void ApplyState()
    {
        if (_transform is null)
        {
            return;
        }

        if (AnimateSheen)
        {
            var animation = new DoubleAnimation(-1.15, 1.15, new Duration(TimeSpan.FromSeconds(2.3)))
            {
                RepeatBehavior = RepeatBehavior.Forever
            };
            _transform.BeginAnimation(TranslateTransform.XProperty, animation);
        }
        else
        {
            _transform.BeginAnimation(TranslateTransform.XProperty, null);
            _transform.X = 0;
        }
    }
}
