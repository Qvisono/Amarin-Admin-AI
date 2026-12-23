using System.Net;
using System.Text;
using System.Text.Json;
using Amarin.Core;
using Amarin.Tools;

namespace Amarin.AdminAI.Tests;

/// <summary>
/// При ручном и автоматическом выборе модели первый отказ завершает ответ.
/// </summary>
public sealed class ChatRefusalTests
{
    private const string Lite = "model-lite";
    private const string Heavy = "model-heavy";

    [Theory]
    [InlineData("model-picked-by-hand", "model-picked-by-hand")]
    [InlineData("auto", Lite)]
    [InlineData(Lite, Lite)]
    [InlineData(Heavy, Heavy)]
    public async Task Refusal_is_final_and_keeps_the_selected_model(string selected, string resolved)
    {
        var streamed = new List<string>();
        var (engine, session) = Engine(Refusing(streamed, refuse: [resolved]), Settings(selected));

        await engine.RunTurnAsync(session, "user request", new TextObserver(), CancellationToken.None);

        Assert.Equal([resolved], streamed);
        var expected = Refusals.FinalText(resolved, "the-reasons");
        var assistant = Assert.Single(session.Messages, message => message.Role == "assistant");
        Assert.Equal(resolved, assistant.ResolvedModelId);
        Assert.Empty(assistant.ToolRounds);
        Assert.Equal(expected, assistant.Text);
        Assert.Equal(AssistantStatus.Complete, assistant.Status);

        // В истории модели — обычный текст отказа, без вызова, который ждал бы ответа.
        var last = session.ApiMessages[^1];
        Assert.Equal("assistant", last.Role);
        Assert.Null(last.ToolCalls);
        Assert.Equal(expected, ChatContent.ReadText(last.Content));
    }

    [Fact]
    public void The_refusal_tool_is_offered_to_the_chat_model()
    {
        var (engine, _) = Engine(Refusing([], refuse: []), Settings());

        Assert.Contains(engine.ToolsFor([]), tool => tool.Function.Name == Refusals.ToolName);
        Assert.False(ToolCatalog.IsAgentCall("agent_refused"));
    }

    private static AppSettings Settings(string chat = Lite)
    {
        var settings = AppSettings.CreateDefault();
        settings.ChatModelId = chat;
        settings.LiteModelId = Lite;
        settings.HeavyModelId = Heavy;
        settings.RouterModelId = Lite;
        return settings;
    }

    private static (ChatEngine Engine, ChatSession Session) Engine(ScriptedHandler handler, AppSettings settings)
    {
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.venice.ai/api/v1/") };
        var options = new AgentOptions { ApiKey = "test", BaseUrl = "https://api.venice.ai/api/v1", Model = Lite, MaxToolRounds = 4 };
        return (
            new ChatEngine(new VeniceClient(http, options), options, () => settings, new ToolRegistry([])),
            new ChatSession { Id = "s1", SelectedModelId = settings.ChatModelId });
    }

    /// <summary>Модели из <paramref name="refuse"/> отказываются вызовом, остальные отвечают «done».</summary>
    private static ScriptedHandler Refusing(List<string> streamed, string[] refuse, string router = "lite") =>
        new(body =>
        {
            if (!body.Contains("\"stream\":true", StringComparison.Ordinal))
            {
                return Json("{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"" + router + "\"}}]}");
            }

            using var json = JsonDocument.Parse(body);
            var model = json.RootElement.GetProperty("model").GetString() ?? "";
            streamed.Add(model);
            return refuse.Contains(model)
                ? Stream(
                    "data: {\"choices\":[{\"delta\":{\"content\":\"refusing-text\"}}]}\n" +
                    "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c1\",\"function\":{\"name\":\"" +
                    Refusals.ToolName + "\",\"arguments\":" + JsonSerializer.Serialize("{\"reasons\":\"the-reasons\"}") + "}}]}}]}\n" +
                    "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n" +
                    "data: [DONE]\n")
                : Stream(
                    "data: {\"choices\":[{\"delta\":{\"content\":\"done\"}}]}\n" +
                    "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n" +
                    "data: [DONE]\n");
        });

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Stream(string payload) =>
        new(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "text/event-stream") };

    private sealed class ScriptedHandler(Func<string, HttpResponseMessage> script) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            return script(body);
        }
    }

    private sealed class TextObserver : IChatTurnObserver
    {
        public void OnUserAdded(ChatDisplayMessage message) { }

        public void OnAssistantStarted(ChatDisplayMessage message) { }

        public void OnAssistantText(ChatDisplayMessage message) { }

        public void OnToolsChanged(ChatDisplayMessage message) { }

        public void OnAssistantCompleted(ChatDisplayMessage message) { }

        public void OnAssistantCancelled(ChatDisplayMessage message) { }

        public void OnUserAppended(ChatDisplayMessage message) { }

        public void OnError(string message) { }
    }
}
