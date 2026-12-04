using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Amarin.UI;

public partial class QuickAskWindow
{
    private void Root_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true && UiMotion.Enabled)
        {
            var scale = Arrive(0.965, 1, 180);
            OpeningScale.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
            OpeningScale.BeginAnimation(ScaleTransform.ScaleYProperty, scale);
            OpeningShift.BeginAnimation(TranslateTransform.YProperty, Arrive(9, 0, 180));
            Root.BeginAnimation(OpacityProperty, Arrive(0.54, 1, 155));
            return;
        }

        OpeningScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        OpeningScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        OpeningShift.BeginAnimation(TranslateTransform.YProperty, null);
        Root.BeginAnimation(OpacityProperty, null);
        ResetResultMotion();
    }

    private void RevealAnswer()
    {
        if (!UiMotion.Enabled || !Answer.IsVisible)
        {
            return;
        }

        // Текст доступен сразу. Акцент проходит по разделителю лишь при появлении первого ответа.
        Answer.BeginAnimation(OpacityProperty, Arrive(0.68, 1, 150));
        AnswerShift.BeginAnimation(TranslateTransform.YProperty, Arrive(6, 0, 160));
        AnswerRuleScale.BeginAnimation(ScaleTransform.ScaleXProperty, Arrive(0.15, 1, 210));
        var accentOpacity = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
        accentOpacity.KeyFrames.Add(new LinearDoubleKeyFrame(0.68, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        accentOpacity.KeyFrames.Add(new LinearDoubleKeyFrame(0.50, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(75))));
        accentOpacity.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(240))));
        AnswerRule.BeginAnimation(OpacityProperty, accentOpacity);
    }

    private void RevealFooter()
    {
        if (!UiMotion.Enabled || !Footer.IsVisible)
        {
            return;
        }

        Footer.BeginAnimation(OpacityProperty, Arrive(0.63, 1, 160));
        FooterShift.BeginAnimation(TranslateTransform.YProperty, Arrive(5, 0, 165));
    }

    private void ResetResultMotion()
    {
        Answer.BeginAnimation(OpacityProperty, null);
        AnswerShift.BeginAnimation(TranslateTransform.YProperty, null);
        AnswerRule.BeginAnimation(OpacityProperty, null);
        AnswerRuleScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        Footer.BeginAnimation(OpacityProperty, null);
        FooterShift.BeginAnimation(TranslateTransform.YProperty, null);
    }

    private static DoubleAnimation Arrive(double from, double to, int milliseconds) =>
        new(from, to, TimeSpan.FromMilliseconds(milliseconds))
        {
            DecelerationRatio = 0.8,
            FillBehavior = FillBehavior.Stop
        };
}
