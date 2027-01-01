using System.Net.WebSockets;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Amarin.Core;
using Amarin.UI;

namespace Amarin.AdminAI.Tests;

[Collection(WpfCollection.Name)]
[Trait(WpfCollection.Category, WpfCollection.Trait)]
public sealed class RealtimeVoiceUiTests(WpfFixture wpf)
{
    [Fact]
    public async Task The_free_realtime_model_is_selectable_and_persists_without_a_catalog_request()
    {
        await VoiceSettingsBlock.NativeNamesReady;
        var width = wpf.Ui.Invoke(() =>
        {
            using var root = new TestProfile();
            var block = new VoiceSettingsBlock();
            block.Load(root.Services);
            var combo = (ComboBox)block.FindName("ModelCombo");
            var item = Assert.Single(combo.Items.OfType<ComboBoxItem>(), item => (string)item.Tag == RealtimeVoiceTests.Inworld);
            combo.SelectedItem = item;
            Assert.Equal(RealtimeVoiceTests.Inworld, root.Services.SettingsStore.Load().VoiceModel);
            Assert.Contains("Inworld", ((TextBlock)block.FindName("StatusText")).Text, StringComparison.Ordinal);
            Assert.Null(root.Handler.Request);
            block.Measure(new Size(490, double.PositiveInfinity));
            block.Arrange(new Rect(0, 0, 490, block.DesiredSize.Height));
            Render(block, "voice-settings");
            return combo.ActualWidth;
        });
        Assert.InRange(width, 190, 285);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("cancel")]
    [InlineData("switch")]
    [InlineData("short")]
    public async Task Interim_is_visible_without_changing_the_draft_and_only_stop_inserts_text(string action)
    {
        await wpf.Ui.Invoke(async () =>
        {
            using var root = new TestProfile();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var token = timeout.Token;
            var window = new MainWindow();
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            typeof(MainWindow).GetField("_services", flags)!.SetValue(window, root.Services);
            try
            {
                var box = window.MessageTextBox;
                box.Text = "До после";
                box.CaretIndex = 2;
                // Запись уже открыта для окна, но у тестового экземпляра нет устройства waveIn.
                typeof(MainWindow).GetField("_recorder", flags)!.SetValue(window, new MicRecorder { StreamOnly = true });
                var finish = typeof(MainWindow).GetMethod("FinishRecordingAsync", flags)!;
                var stream = new MainWindow.RealtimeRecording();
                var task = window.RecognizeLiveAsync(stream, RealtimeStt.Find(RealtimeVoiceTests.Inworld)!, "ru");
                stream.Append(new byte[3200]);
                if (action == "short")
                {
                    await (Task)finish.Invoke(window, null)!;
                    await task.WaitAsync(token);
                    Assert.Null(root.Handler.Request);
                    Assert.True(window.MicButton.IsEnabled);
                    Assert.Equal("До после", box.Text);
                    return;
                }

                for (var i = 1; i < 4; i++)
                {
                    stream.Append(new byte[3200]);
                }

                _ = await root.Handler.ReadTextAsync(token);
                for (var i = 0; i < 4; i++)
                {
                    Assert.Equal(3200, (await root.Handler.ReadAsync(WebSocketMessageType.Binary, token)).Length);
                }

                await root.Handler.WriteAsync("""{"result":{"transcription":{"transcript":"Проверяем голосовой ввод"}}}""", token);
                while (window.VoicePreviewText.Text != "Проверяем голосовой ввод")
                {
                    await Task.Delay(10, token);
                }

                Assert.Equal(Visibility.Visible, window.VoicePreview.Visibility);
                Assert.Equal(Visibility.Visible, window.AttachmentsHost.Visibility);
                Assert.Equal("До после", box.Text);
                if (action == "stop")
                {
                    var layout = window.ComposerLayout;
                    layout.Measure(new Size(650, double.PositiveInfinity));
                    layout.Arrange(new Rect(0, 0, 650, layout.DesiredSize.Height));
                    Render(layout, "voice-live");
                    await (Task)finish.Invoke(window, null)!;
                    Assert.False(window.MicButton.IsEnabled);
                    Assert.Equal("""{"closeStream":{}}""", await root.Handler.ReadTextAsync(token));
                    await root.Handler.WriteAsync("""{"result":{"transcription":{"transcript":"диктовка","isFinal":true}}}""", token);
                    await root.Handler.Server.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", token);
                }
                else if (action == "cancel")
                {
                    Assert.True(window.CancelRecording());
                }
                else
                {
                    typeof(MainWindow).GetMethod("StartNewSession", flags)!.Invoke(window, [false]);
                    box.Text = "Другой чат";
                }

                await task.WaitAsync(token);
                Assert.False(window.IsRecording);
                Assert.True(window.MicButton.IsEnabled);
                Assert.Equal(Visibility.Collapsed, window.VoicePreview.Visibility);
                Assert.Empty(window.VoicePreviewText.Text);
                Assert.Equal(action switch { "stop" => "До диктовка после", "switch" => "Другой чат", _ => "До после" }, box.Text);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static void Render(FrameworkElement element, string name)
    {
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth), (int)Math.Ceiling(element.ActualHeight),
            96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        if (Environment.GetEnvironmentVariable("AMARIN_VOICE_SHOTS") is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(directory, name + ".png"));
            encoder.Save(file);
        }
    }

    private sealed class TestProfile : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "amarin-voice-ui-" + Guid.NewGuid().ToString("N"));
        internal RealtimeSocketHandler Handler { get; } = new();
        internal AppServices Services { get; }

        internal TestProfile()
        {
            Services = UiServices.Build(_root, "test-venice", Handler);
            Services.Settings.AutoCheckUpdates = false;
            Services.Settings.VoiceEngine = VoiceEngine.Cloud;
            Services.Keys.Use(new ApiCredential(LlmProvider.OpenRouter, "test-or"));
        }

        public void Dispose()
        {
            Services.Dispose();
            Directory.Delete(_root, recursive: true);
        }
    }
}
