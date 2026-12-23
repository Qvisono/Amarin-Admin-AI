using System.Net;
using Amarin.Core;
using Amarin.UI;

namespace Amarin.AdminAI.Tests;

[Collection(WpfCollection.Name)]
[Trait(WpfCollection.Category, WpfCollection.Trait)]
public sealed class ChatSummarySettingsTests(WpfFixture wpf)
{
    [Fact]
    public async Task Turning_off_automatic_summaries_keeps_the_slot_and_allows_manual_rebuild()
    {
        var root = Directory.CreateTempSubdirectory("amarin-summary-");
        try
        {
            await wpf.Ui.Invoke(async () =>
            {
                using var server = new SummaryServer();
                using var services = UiServices.Build(root.FullName, "test", server);
                services.Settings.NotifyOnResponseComplete = false;
                services.Settings.SummaryModelId = "grok-4-6";
                var window = new MainWindow();
                window.AttachServices(services);
                try
                {
                    var toggle = window.SettingsUi.Page<SettingsModelsPage>().AutoChatSummaryToggle;
                    Assert.True(toggle.IsChecked);
                    toggle.IsChecked = false;
                    var saved = new AppSettingsStore(root.FullName).Load();
                    Assert.False(saved.AutoChatSummary);
                    Assert.Equal("grok-4-6", saved.SummaryModelId);

                    var chat = services.ChatStore.CreateNew();
                    chat.Summary = "Старый текст";
                    chat.SummaryStale = true;
                    var reply = new ChatDisplayMessage { Id = "a", Role = "assistant", Text = "Ответ" };
                    chat.Messages.Add(new ChatDisplayMessage { Id = "u", Role = "user", Text = "Вопрос" });
                    chat.Messages.Add(reply);
                    var turn = window.Turns.TryStart(chat, TurnKind.Send, DateTime.Now).Turn!;
                    try
                    {
                        ((IChatTurnUi)window).TurnAssistantCompleted(turn, reply);
                        Assert.Equal(0, server.Requests);
                        Assert.Equal("Старый текст", chat.Summary);
                        Assert.True(chat.SummaryStale);

                        Assert.True(await window.RebuildSummaryAsync(chat.Id, CancellationToken.None));
                        Assert.Equal(1, server.Requests);
                        Assert.Equal("Новая сводка", chat.Summary);
                        Assert.False(chat.SummaryStale);

                        toggle.IsChecked = true;
                        ((IChatTurnUi)window).TurnAssistantCompleted(turn, reply);
                        Assert.Equal(2, server.Requests);
                    }
                    finally
                    {
                        window.FinishTurn(turn);
                    }
                }
                finally
                {
                    window.Close();
                }

                return true;
            });
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private sealed class SummaryServer : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Post)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"message":{"role":"assistant","content":"Новая сводка"}}]}""")
            });
        }
    }
}
