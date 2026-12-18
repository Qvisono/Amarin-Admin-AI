using System.Windows;
using Amarin.Core;
using Amarin.Tools;

namespace Amarin.UI
{
    public partial class MainWindow
    {
        private void SummarizeStartButton_Click(object sender, RoutedEventArgs e)
        {
            if (_services is null)
            {
                return;
            }

            if (IsBusy(_session.Id))
            {
                ShowSummarizeError(Loc.Get("S.Summarize.WaitTurn"));
                return;
            }

            var url = YoutubeUrlBox.Text.Trim();
            if (url.Length == 0)
            {
                ShowSummarizeError(Loc.Get("S.Summarize.PasteLink"));
                return;
            }

            if (YouTubeTranscriptTool.TryReadVideoId(url) is not { } videoId)
            {
                ShowSummarizeError(Loc.Get("S.Summarize.NotYoutube"));
                return;
            }

            var canonical = $"https://www.youtube.com/watch?v={videoId}";

            // Закрываем и сбрасываем меню до начала хода: оно лежит поверх ленты, где сейчас
            // появится ответ.
            SummarizeError.Visibility = Visibility.Collapsed;
            YoutubeUrlBox.Clear();
            SummarizeToggle.IsChecked = false;
            AttachButton.IsChecked = false;

            MessageTextBox.Text = TranscriptPrompt(canonical);
            Detached.Run(SendAsync(), "send");
        }

        private static string TranscriptPrompt(string url) =>
            $"""
             Получи расшифровку этого видео через youtube_transcript: {url}

             Верни её полностью, как есть, разбив на читаемые абзацы и не пересказывая своими
             словами. В конце добавь короткое резюме на 3–5 пунктов.
             """;

        private void ShowSummarizeError(string message)
        {
            SummarizeError.Text = message;
            SummarizeError.Visibility = Visibility.Visible;
        }
    }
}
