using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Amarin.Core;
using Amarin.UI;

namespace Amarin.AdminAI.Tests;

[Collection(WpfCollection.Name)]
[Trait(WpfCollection.Category, WpfCollection.Trait)]
public sealed class QuickAskModelTests(WpfFixture wpf)
{
    [Theory]
    [InlineData(null, true, "openrouter.ai", "deepseek/deepseek-v4.1-flash-1017:nitro", "router-default")]
    [InlineData(null, false, "api.venice.ai", "deepseek-v4-1-flash-1017", "venice-active")]
    [InlineData("openrouter:vendor/quick-model", true, "openrouter.ai", "vendor/quick-model", "router-assigned")]
    public async Task A_quick_question_sends_the_slot_model_and_key(string? selected, bool hasOpenRouterKey,
        string host, string model, string key)
    {
        var root = Path.Combine(Path.GetTempPath(), "amarin-quick-model-" + Guid.NewGuid().ToString("N"));
        try
        {
            await wpf.Ui.Invoke(async () =>
            {
                var active = new ApiCredential(LlmProvider.Venice, "venice-active");
                KeyHandle[] available = hasOpenRouterKey
                    ? [new("default", LlmProvider.OpenRouter, "router-default"), new("assigned", LlmProvider.OpenRouter, "router-assigned")]
                    : [];
                var keys = new ApiKeyProvider();
                keys.Use(active, active, available);
                using var handler = new QuickAnswerHandler();
                using var http = new HttpClient(handler);
                using var services = UiServices.Build(root, new AgentOptions
                {
                    Keys = keys,
                    BaseUrl = "https://api.venice.ai/api/v1",
                    Model = "unrelated-chat-model",
                    MaxToolRounds = 2
                }, http);
                services.Keys.Use(active, active, available);
                services.Settings.ChatModelId = "unrelated-chat-model";
                if (selected is not null)
                {
                    ModelSlots.WriteBinding(services.Settings, ModelSlot.QuickAsk, new ModelBinding(selected, "assigned"));
                }

                var window = new MainWindow();
                window.AttachServices(services);
                try
                {
                    await window.AskQuickAsync("Сколько будет 3 + 4?");
                    var sent = Assert.Single(handler.Requests);
                    Assert.Equal((host, model, key), (sent.Host, sent.Model, sent.Key));
                    if (host == "openrouter.ai")
                    {
                        Assert.Equal("low", sent.Effort);
                    }

                    Assert.Equal("7", window.QuickAsk!.ShownText);
                    Assert.Equal("unrelated-chat-model", services.Settings.ChatModelId);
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
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private sealed class QuickAnswerHandler : HttpMessageHandler
    {
        public ConcurrentQueue<(string Host, string Model, string? Key, string? Effort)> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Post || request.RequestUri is not { } uri)
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var payload = body.RootElement;
            var model = payload.GetProperty("model").GetString()!;
            var effort = payload.TryGetProperty("reasoning", out var reasoning) && reasoning.TryGetProperty("effort", out var value)
                ? value.GetString()
                : null;
            Requests.Enqueue((uri.Host, model, request.Headers.Authorization?.Parameter, effort));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    data: {"choices":[{"delta":{"content":"7"}}]}

                    data: {"choices":[{"delta":{},"finish_reason":"stop"}]}

                    data: [DONE]

                    """, Encoding.UTF8, "text/event-stream")
            };
        }
    }
}
