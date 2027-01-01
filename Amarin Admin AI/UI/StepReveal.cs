using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Amarin.UI;

/// <summary>Обрезаем содержимое по высоте. Текст и значки внутри остаются в натуральном размере.</summary>
public sealed class StepReveal : Decorator
{
    public static readonly DependencyProperty IsOpenProperty = DependencyProperty.Register(
        nameof(IsOpen), typeof(bool), typeof(StepReveal), new PropertyMetadata(false, Changed));

    private static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
        "Progress", typeof(double), typeof(StepReveal),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public bool IsOpen
    {
        get => (bool)GetValue(IsOpenProperty);
        set => SetValue(IsOpenProperty, value);
    }

    internal event Action? Closed;

    private double Progress => (double)GetValue(ProgressProperty);

    public StepReveal()
    {
        ClipToBounds = true;
        Visibility = Visibility.Collapsed;
    }

    private static void Changed(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var view = (StepReveal)sender;
        var open = (bool)args.NewValue;
        var animate = UiMotion.Enabled && view.IsLoaded && VisualTreeHelper.GetParent(view) is UIElement { IsVisible: true };
        var from = view.Progress;
        var to = open ? 1d : 0d;
        view.IsHitTestVisible = open;
        view.Visibility = Visibility.Visible;
        if (view.TemplatedParent is Expander owner && owner.Template.FindName("Chevron", owner) is FrameworkElement arrow)
        {
            if (arrow.RenderTransform is not RotateTransform rotation || rotation.IsFrozen)
            {
                rotation = new RotateTransform();
                arrow.RenderTransform = rotation;
            }
            UiMotion.Turn(rotation, open ? 90 : 0, animate, 180);
        }

        view.SetValue(ProgressProperty, to);
        if (!animate || Math.Abs(to - from) < .001)
        {
            view.BeginAnimation(ProgressProperty, null);
            view.BeginAnimation(OpacityProperty, null);
            view.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            if (!open) { view.Closed?.Invoke(); }
            return;
        }

        var duration = TimeSpan.FromMilliseconds(open ? 225 : 175);
        var motion = new DoubleAnimation(from, to, duration)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        motion.Completed += (_, _) =>
        {
            if (!view.IsOpen && view.Progress <= .001)
            {
                view.Visibility = Visibility.Collapsed;
                view.Closed?.Invoke();
            }
        };
        view.BeginAnimation(ProgressProperty, motion);
        view.BeginAnimation(OpacityProperty, new DoubleAnimation(from, to, duration)
        {
            DecelerationRatio = .8, FillBehavior = FillBehavior.Stop
        });
    }

    // Блик меняет только прозрачность, поэтому сохраняет цвета темы и не трогает разметку.
    internal static void Shimmer(FrameworkElement target)
    {
        if (!UiMotion.Enabled)
        {
            return;
        }

        target.IsVisibleChanged += (_, e) =>
        {
            if (!(bool)e.NewValue || !UiMotion.Enabled)
            {
                target.OpacityMask = null;
                return;
            }

            var shift = new TranslateTransform();
            var dim = Color.FromArgb(155, 0, 0, 0);
            target.OpacityMask = new LinearGradientBrush
            {
                StartPoint = new Point(0, .5), EndPoint = new Point(1, .5), RelativeTransform = shift,
                GradientStops = { new GradientStop(dim, .18), new GradientStop(Colors.Black, .5), new GradientStop(dim, .82) }
            };
            shift.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(-.85, .85, TimeSpan.FromSeconds(1.7)) { RepeatBehavior = RepeatBehavior.Forever });
        };
    }

    protected override Size MeasureOverride(Size constraint)
    {
        var desired = base.MeasureOverride(constraint);
        return new Size(desired.Width, desired.Height * Progress);
    }

    protected override Size ArrangeOverride(Size size)
    {
        Child?.Arrange(new Rect(0, 0, size.Width, Math.Max(size.Height, Child.DesiredSize.Height)));
        return size;
    }
}
