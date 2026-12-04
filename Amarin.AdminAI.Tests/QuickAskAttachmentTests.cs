using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Amarin.Core;
using Amarin.Tools;
using Amarin.UI;

namespace Amarin.AdminAI.Tests;

[Collection(WpfCollection.Name)]
[Trait(WpfCollection.Category, WpfCollection.Trait)]
public sealed class QuickAskAttachmentTests(WpfFixture wpf) : IDisposable
{
    private const string DocumentText = "Метка внутри вложенного документа";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "amarin-quick-attachments-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void File_drop_and_bitmap_data_are_submitted_from_an_empty_quick_ask_field()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "notes.txt");
        var unsupported = Path.Combine(_root, "unknown.bin");
        File.WriteAllText(path, DocumentText);
        File.WriteAllBytes(unsupported, [0, 1, 2]);

        wpf.Ui.Invoke(() =>
        {
            var quick = new QuickAskWindow();
            try
            {
                Assert.False(quick.TryAttachData(new DataObject(DataFormats.UnicodeText, "обычный текст"), "Вставка"));
                Assert.True(quick.TryAttachData(new DataObject(DataFormats.FileDrop, new[] { path, unsupported }), "Перетаскивание"));
                Assert.True(quick.TryAttachData(new DataObject(DataFormats.Bitmap, Bitmap()), "Вставленный снимок"));

                var sent = new List<(string Text, IReadOnlyList<ImageAttachment> Images, IReadOnlyList<FileAttachment> Files)>();
                quick.Asked += (text, images, files) => sent.Add((text, images, files));
                var input = Assert.IsType<TextBox>(quick.FindName("Input"));
                input.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, new TestSource { RootVisual = input }, 0, Key.Enter)
                {
                    RoutedEvent = Keyboard.PreviewKeyDownEvent
                });

                var submission = Assert.Single(sent);
                Assert.Empty(submission.Text);
                var image = Assert.Single(submission.Images);
                Assert.Equal("Вставленный снимок", image.Label);
                Assert.Equal("image/png", image.MimeType);
                var file = Assert.Single(submission.Files);
                Assert.Equal("notes.txt", file.FileName);
                Assert.Equal(DocumentText, Encoding.UTF8.GetString(Convert.FromBase64String(file.Base64)));

                var cards = Assert.IsType<ItemsControl>(quick.FindName("QuickAttachments"));
                var documentCard = Assert.IsType<Border>(cards.Items[1]);
                var remove = Assert.Single(Assert.IsType<StackPanel>(documentCard.Child).Children.OfType<Button>());
                remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Single(cards.Items);
                Assert.Equal(file, Assert.Single(submission.Files));
                return true;
            }
            finally
            {
                quick.Shutdown();
            }
        });
    }

    [Fact]
    public async Task An_attachment_only_turn_reaches_the_provider_and_is_saved_only_when_opened_in_chat()
    {
        await wpf.Ui.Invoke(async () =>
        {
            using var handler = new CaptureQuickAnswer();
            using var services = UiServices.Build(_root, "quick-test-key", handler);
            var key = new ApiCredential(LlmProvider.Venice, "quick-test-key");
            services.Keys.Use(key, key, []);
            ModelSlots.WriteBinding(services.Settings, ModelSlot.QuickAsk, new ModelBinding("grok-4-6", null));
            var window = new MainWindow
            {
                Left = -32000,
                Top = 0,
                ShowActivated = false,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual
            };
            window.AttachServices(services);
            try
            {
                var image = ClipboardImages.TryRead(new DataObject(DataFormats.Bitmap, Bitmap()), "Вставленный снимок")!;
                var bytes = Encoding.UTF8.GetBytes(DocumentText);
                var file = new FileAttachment(Convert.ToBase64String(bytes), "text/plain", "notes.txt", bytes.Length);
                await window.AskQuickAsync("", [image], [file]);

                var parts = Assert.Single(handler.UserContents).EnumerateArray().ToArray();
                var text = Assert.Single(parts, part => part.GetProperty("type").GetString() == "text").GetProperty("text").GetString()!;
                Assert.Contains("notes.txt", text, StringComparison.Ordinal);
                Assert.Contains(DocumentText, text, StringComparison.Ordinal);
                var picture = Assert.Single(parts, part => part.GetProperty("type").GetString() == "image_url");
                Assert.Equal($"data:image/png;base64,{image.Base64}", picture.GetProperty("image_url").GetProperty("url").GetString());
                Assert.Equal("Вложения получены.", window.QuickAsk!.ShownText);

                var session = Assert.IsType<ChatSession>(typeof(MainWindow)
                    .GetField("_quickSession", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window));
                services.ChatStore.Flush();
                Assert.True(session.IsTemporary);
                Assert.Empty(services.ChatStore.List());
                Assert.Null(services.ChatStore.TryLoad(session.Id));

                window.OpenQuickInChat();
                services.ChatStore.Flush();
                var saved = Assert.IsType<ChatSession>(services.ChatStore.TryLoad(session.Id));
                var user = Assert.Single(saved.Messages, message => message.Role == "user");
                Assert.False(saved.IsTemporary);
                Assert.Empty(user.Text);
                Assert.Equal(image, Assert.Single(user.Images));
                Assert.Equal(file, Assert.Single(user.Files));
            }
            finally
            {
                window.Close();
            }

            return true;
        });
    }

    private static BitmapSource Bitmap() => BitmapSource.Create(2, 1, 96, 96, PixelFormats.Bgra32, null,
        new byte[] { 0, 0, 255, 255, 255, 0, 0, 255 }, 8);

    private sealed class TestSource : PresentationSource
    {
        public override Visual? RootVisual { get; set; }
        public override bool IsDisposed => false;
        protected override CompositionTarget? GetCompositionTargetCore() => null;
    }

    private sealed class CaptureQuickAnswer : HttpMessageHandler
    {
        public ConcurrentQueue<JsonElement> UserContents { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Post || request.Content is null)
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            using var body = JsonDocument.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
            if (!body.RootElement.TryGetProperty("stream", out var stream) || stream.ValueKind != JsonValueKind.True)
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            var user = body.RootElement.GetProperty("messages").EnumerateArray()
                .Single(message => message.GetProperty("role").GetString() == "user");
            UserContents.Enqueue(user.GetProperty("content").Clone());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    data: {"choices":[{"delta":{"content":"Вложения получены."}}]}

                    data: {"choices":[{"delta":{},"finish_reason":"stop"}]}

                    data: [DONE]

                    """, Encoding.UTF8, "text/event-stream")
            };
        }
    }
}
