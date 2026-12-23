using System.Net;
using System.Text;
using System.Text.Json;
using Amarin.Core;
using Amarin.Tools;

namespace Amarin.AdminAI.Tests;

// Прежде единственной кнопкой была «Повторить», а она усекает переписку до последней просьбы
// человека — вместе с работой инструментов, за которую уже заплачено. Здесь проверяется, что
// продолжение не выбрасывает ничего: ни блоков инструментов, ни денег, ни времени, — и что
// стенограмма после обрыва остаётся такой, что её вообще можно продолжить.
public sealed class ResumeTurnTests
{
    private static AgentOptions Options() => new()
    {
        ApiKey = "test",
        BaseUrl = "https://api.venice.ai/api/v1",
        Model = "grok-4-6",
        MaxToolRounds = 4
    };

    private static ChatEngine Engine(HttpMessageHandler handler, ITool tool, out HttpClient http,
        AppSettings? settings = null, ApiKeyProvider? keys = null)
    {
        var options = Options() with { Keys = keys };
        http = new HttpClient(handler) { BaseAddress = new Uri("https://api.venice.ai/api/v1/") };
        settings ??= AppSettings.CreateDefault();
        return new ChatEngine(
            new VeniceClient(http, options), options, () => settings, new ToolRegistry([tool]));
    }

    private static ChatSession Interrupted(string requested, string resolved) => new()
    {
        Id = "resume",
        SelectedModelId = requested,
        Messages =
        [
            new() { Role = "user", Id = "u", Text = "user-request" },
            new()
            {
                Role = "assistant", Id = "a", Text = "old-draft", Status = AssistantStatus.Cancelled,
                RequestedModelId = requested, ResolvedModelId = resolved
            }
        ],
        ApiMessages = [new() { Role = "user", Content = ChatContent.Text("user-request") }]
    };

    [Theory]
    [InlineData("auto")]
    [InlineData("grok-4-6")]
    public async Task Continuing_uses_the_model_key_and_reasoning_now_selected_in_the_chat(string initial)
    {
        var session = Interrupted(initial, "grok-4-6");
        var answer = session.Messages[^1];
        session.SelectedModelId = "openrouter:vendor/selected";
        session.SelectedKeyId = "picked";
        session.DisableThinking = false;
        session.ReasoningEffort = "high";
        var keys = new ApiKeyProvider();
        keys.Use(new ApiCredential(LlmProvider.Venice, "old"), null,
            [new("default", LlmProvider.OpenRouter, "other"), new("picked", LlmProvider.OpenRouter, "new")]);
        var handler = new ScriptedHandler(_ => Sse("Готово."));
        var engine = Engine(handler, new SilentTool(), out var http, keys: keys);
        using (http)
        {
            await engine.ResumeAssistantAsync(session, answer, new SilentObserver(), CancellationToken.None);
        }

        var sent = Assert.Single(handler.Requests);
        Assert.Equal("vendor/selected", sent.Body.GetProperty("model").GetString());
        Assert.Equal("openrouter.ai", sent.Host);
        Assert.Equal("new", sent.Key);
        Assert.Equal(session.Reasoning, sent.Reasoning);
        Assert.Equal(session.SelectedModelId, answer.RequestedModelId);
        Assert.Equal(session.SelectedModelId, answer.ResolvedModelId);
        Assert.Equal(AssistantStatus.Complete, answer.Status);
        Assert.DoesNotContain("old-draft", sent.Body.GetRawText(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("grok-4-6")]
    [InlineData("auto")]
    public async Task New_or_unresolved_auto_routes_once_and_reuses_the_exact_slot_after_reopening(string initial)
    {
        var session = Interrupted(initial, initial);
        session.SelectedModelId = "auto";
        var answer = session.Messages[^1];
        answer.RouterCost = new VeniceCost { HasData = true, Usd = 0.003m };
        var settings = new AppSettings
        {
            RouterModelId = "router", LiteModelId = "grok-4-6", FastModelId = "grok-4-6",
            FastReasoning = new ReasoningSettings { DisableThinking = false, ReasoningEffort = "low" }
        };
        ModelSlots.WriteKey(settings, ModelSlot.Fast, "slot");
        var keys = new ApiKeyProvider();
        keys.Use(new ApiCredential(LlmProvider.Venice, "default"), null,
            [new("slot", LlmProvider.Venice, "fast-key")]);
        var count = 0;
        var handler = new ScriptedHandler(_ => ++count == 1
            ? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"choices":[{"message":{"role":"assistant","content":"fast"}}],"cost":{"usd":0.001}}
                    """, Encoding.UTF8, "application/json")
            }
            : Sse(""));
        var engine = Engine(handler, new SilentTool(), out var http, settings, keys);
        using (http)
        {
            await engine.ResumeAssistantAsync(session, answer, new SilentObserver(), CancellationToken.None);
            Assert.Equal(AssistantStatus.Error, answer.Status);
            Assert.Equal(ModelSlot.Fast, answer.AutoSlot);
            Assert.Equal(0.004m, answer.RouterCost?.Usd);
            var routed = handler.Requests[0].Body;
            Assert.Equal("router", routed.GetProperty("model").GetString());
            Assert.Contains("user-request", routed.GetRawText(), StringComparison.Ordinal);
            Assert.DoesNotContain("old-draft", routed.GetRawText(), StringComparison.Ordinal);

            var saved = JsonSerializer.Serialize(session, AppJson.Options);
            Assert.DoesNotContain("fast-key", saved, StringComparison.Ordinal);
            var reopened = JsonSerializer.Deserialize<ChatSession>(saved, AppJson.Options)!;
            handler.Script = _ => Sse("Готово.");
            await engine.ResumeAssistantAsync(reopened, reopened.Messages[^1], new SilentObserver(), CancellationToken.None);
            Assert.Equal(AssistantStatus.Complete, reopened.Messages[^1].Status);
            Assert.Equal(0.004m, reopened.Messages[^1].Cost?.Usd);
        }

        Assert.Equal(4, handler.Requests.Count);
        Assert.All(handler.Requests.Skip(1), sent =>
        {
            Assert.Equal("grok-4-6", sent.Body.GetProperty("model").GetString());
            Assert.Equal("fast-key", sent.Key);
            Assert.Equal(settings.FastReasoning.ToChoice(), sent.Reasoning);
        });
    }

    [Fact]
    public async Task Continuing_auto_keeps_its_model_when_the_slot_moves_to_another_provider()
    {
        var session = Interrupted("auto", "grok-4-6");
        session.Messages[^1].AutoSlot = ModelSlot.Heavy;
        var settings = new AppSettings();
        ModelSlots.WriteBinding(settings, ModelSlot.Heavy, new("openrouter:vendor/another", "other"));
        var keys = new ApiKeyProvider();
        keys.Use(new ApiCredential(LlmProvider.Venice, "original"), null,
            [new("other", LlmProvider.OpenRouter, "foreign")]);
        var handler = new ScriptedHandler(_ => Sse("Готово."));
        var engine = Engine(handler, new SilentTool(), out var http, settings, keys);
        using (http)
        {
            await engine.ResumeAssistantAsync(session, session.Messages[^1], new SilentObserver(), CancellationToken.None);
        }

        var sent = Assert.Single(handler.Requests);
        Assert.Equal("grok-4-6", sent.Body.GetProperty("model").GetString());
        Assert.Equal("original", sent.Key);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reasoning_only_after_a_tool_never_becomes_an_answer_and_the_turn_can_still_resume(bool inline)
    {
        var session = Interrupted("grok-4-6", "grok-4-6");
        var answer = session.Messages[^1];
        var calls = 0;
        var handler = new ScriptedHandler(_ => ++calls == 1
            ? SseWithToolCall("before-tool", "read_file")
            : inline ? Sse("<think>private-thought</think>")
            : new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    data: {"choices":[{"delta":{"reasoning_content":"private-thought"},"finish_reason":"length"}],"cost":{"usd":0.01}}
                    data: [DONE]
                    """, Encoding.UTF8, "text/event-stream")
            });
        var engine = Engine(handler, new SilentTool(), out var http);
        using (http)
        {
            await engine.ResumeAssistantAsync(session, answer, new SilentObserver(), CancellationToken.None);
            Assert.Equal(3, calls);
            Assert.Equal(AssistantStatus.Error, answer.Status);
            Assert.NotEmpty(answer.Text);
            Assert.DoesNotContain("before-tool", answer.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("private-thought", answer.Text, StringComparison.Ordinal);
            Assert.Equal("tool", session.ApiMessages[^1].Role);
            var diagnostic = answer.Text;
            handler.Script = _ => Sse("Готово.");
            await engine.ResumeAssistantAsync(session, answer, new SilentObserver(), CancellationToken.None);
            Assert.Equal(AssistantStatus.Complete, answer.Status);
            Assert.Equal("Готово.", answer.Text);
            Assert.Single(answer.ToolRounds);
            Assert.Equal(inline ? 0m : 0.02m, answer.Cost?.Usd);
            Assert.DoesNotContain(session.ApiMessages, message => ChatContent.ReadText(message.Content) == diagnostic);
            Assert.DoesNotContain("private-thought", handler.Requests[^1].Body.GetRawText(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_late_closing_think_tag_clears_the_draft_even_if_the_retry_is_cancelled()
    {
        var session = Interrupted("grok-4-6", "grok-4-6");
        var answer = session.Messages[^1];
        var handler = new ScriptedHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                data: {"choices":[{"delta":{"content":"private-thought"}}]}
                data: {"choices":[{"delta":{"content":"</think>"},"finish_reason":"stop"}]}
                data: [DONE]
                """, Encoding.UTF8, "text/event-stream")
        });
        var first = handler.Script;
        handler.Script = request => handler.Requests.Count == 1 ? first(request) : throw new OperationCanceledException();
        var engine = Engine(handler, new SilentTool(), out var http);
        using (http)
        {
            await engine.ResumeAssistantAsync(session, answer, new SilentObserver(), CancellationToken.None);
        }

        Assert.Equal(AssistantStatus.Cancelled, answer.Status);
        Assert.Empty(answer.Text);
        Assert.Single(session.ApiMessages);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Signed_thinking_is_replayed_only_for_the_same_model(bool sameModel)
    {
        var session = Interrupted("anthropic:source", "anthropic:source");
        session.SelectedModelId = sameModel ? "anthropic:source" : "anthropic:target";
        session.ApiMessages.Add(new ChatMessage
        {
            Role = "assistant",
            ToolCalls = [new() { Id = "c1", Function = new FunctionCall { Name = "read_file", Arguments = "{}" } }],
            ReplayBlocks = JsonSerializer.Deserialize<JsonElement>("""
                [{"type":"thinking","thinking":"earlier-thought","signature":"original-signature"}]
                """)
        });
        session.ApiMessages.Add(new ChatMessage { Role = "tool", ToolCallId = "c1", Content = ChatContent.Text("kept-data") });
        var handler = new ScriptedHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"done"}}
                data: {"type":"message_delta","delta":{"stop_reason":"end_turn"}}
                """, Encoding.UTF8, "text/event-stream")
        });
        var engine = Engine(handler, new SilentTool(), out var http, keys: new ApiKeyProvider("test", LlmProvider.Anthropic));
        using (http)
        {
            await engine.ResumeAssistantAsync(session, session.Messages[^1], new SilentObserver(), CancellationToken.None);
        }

        var body = Assert.Single(handler.Requests).Body.GetRawText();
        Assert.Contains("kept-data", body, StringComparison.Ordinal);
        Assert.Equal(sameModel, body.Contains("original-signature", StringComparison.Ordinal));
        Assert.Equal("done", session.Messages[^1].Text);
    }

    [Fact]
    public async Task A_turn_cancelled_inside_a_tool_round_leaves_a_transcript_that_can_be_continued()
    {
        // Отмена приходит, пока инструмент работает, — самый неприятный момент: в стенограмме
        // уже лежит assistant с tool_calls, и без ответов на них следующий запрос отвергнет
        // сам API.
        using var cancellation = new CancellationTokenSource();
        var tool = new SlowTool(cancellation);
        var handler = new ScriptedHandler(_ => SseWithToolCall("Смотрю.", "read_file"));

        var engine = Engine(handler, tool, out var http);
        using (http)
        {
            var session = new ChatSession { Id = "s", SelectedModelId = "grok-4-6" };
            await engine.RunTurnAsync(
                session, "проверь диск C", new SilentObserver(), cancellation.Token);

            for (var i = 0; i < session.ApiMessages.Count; i++)
            {
                if (session.ApiMessages[i].ToolCalls is { Count: > 0 })
                {
                    Assert.True(
                        i + 1 < session.ApiMessages.Count && session.ApiMessages[i + 1].Role == "tool",
                        "у вызова инструмента нет ответа - продолжить такую стенограмму нельзя");
                }
            }

            var assistant = session.Messages.Last(m => m.Role == "assistant");
            Assert.Equal(AssistantStatus.Cancelled, assistant.Status);
            Assert.Single(assistant.ToolRounds);
        }
    }

    [Fact]
    public async Task Continuing_writes_into_the_same_message_and_keeps_the_tool_work()
    {
        using var cancellation = new CancellationTokenSource();
        var tool = new SlowTool(cancellation);
        var handler = new ScriptedHandler(_ => SseWithToolCall("Смотрю.", "read_file"));

        var engine = Engine(handler, tool, out var http);
        using (http)
        {
            var session = new ChatSession { Id = "s", SelectedModelId = "grok-4-6" };
            await engine.RunTurnAsync(
                session, "проверь диск C", new SilentObserver(), cancellation.Token);

            var assistant = session.Messages.Last(m => m.Role == "assistant");
            var before = session.Messages.Count;
            var rounds = assistant.ToolRounds.Count;

            handler.Script = _ => Sse("Диск в порядке.");
            await engine.ResumeAssistantAsync(
                session, assistant, new SilentObserver(), CancellationToken.None);

            Assert.Equal(before, session.Messages.Count);
            Assert.Same(assistant, session.Messages.Last(m => m.Role == "assistant"));
            Assert.Equal(rounds, assistant.ToolRounds.Count);
            Assert.Equal(AssistantStatus.Complete, assistant.Status);
            Assert.Equal("Диск в порядке.", assistant.Text);
        }
    }

    [Fact]
    public async Task Continuing_keeps_the_money_the_interrupted_turn_had_already_spent()
    {
        // ApplyCosts — пересчёт, а не прибавление. Без возврата уже списанного строка «Модель»
        // обнулилась бы, и деньги прерванного хода молча пропали бы из счёта.
        var handler = new ScriptedHandler(_ => Sse("Готово."));
        var engine = Engine(handler, new SilentTool(), out var http);
        using (http)
        {
            var session = new ChatSession { Id = "s", SelectedModelId = "grok-4-6" };
            var assistant = new ChatDisplayMessage
            {
                Role = "assistant",
                Id = "a1",
                RequestedModelId = "grok-4-6",
                ResolvedModelId = "grok-4-6",
                Status = AssistantStatus.Cancelled,
                Text = "я начал отвеч",
                Duration = TimeSpan.FromSeconds(42),
                ModelCost = new VeniceCost { Usd = 0.02m, HasData = true },
                Cost = new VeniceCost { Usd = 0.12m, HasData = true },
                ToolRounds =
                [
                    new ToolRound
                    {
                        Calls =
                        [
                            new ToolCallRecord
                            {
                                Id = "c1",
                                Name = "generate_image",
                                Status = ToolCallStatus.Done,
                                Success = true,
                                Cost = new VeniceCost { Usd = 0.10m, HasData = true }
                            }
                        ]
                    }
                ]
            };
            session.Messages.Add(assistant);

            await engine.ResumeAssistantAsync(
                session, assistant, new SilentObserver(), CancellationToken.None);

            Assert.True(assistant.ModelCost!.Usd >= 0.02m, "разговор прерванного хода пропал из счёта");
            Assert.True(assistant.Cost!.Usd >= 0.12m, "итог после продолжения меньше, чем был до него");
            Assert.True(
                assistant.Duration >= TimeSpan.FromSeconds(42),
                "часы ответа обнулились вместе с продолжением");
        }
    }

    [Fact]
    public async Task Cancelling_stops_the_spinner_inside_the_agent_too()
    {
        // Раунды вложенного агента прежде не обходились вовсе: агента обрывали на середине его
        // собственного инструмента, и его строка оставалась крутиться в «выполняется» навсегда —
        // ход закончился, а дописать её было уже некому.
        using var cancellation = new CancellationTokenSource();
        var tool = new NestedAgentTool(cancellation);
        var handler = new ScriptedHandler(_ => SseWithToolCall("Запускаю агента.", "read_file"));

        var engine = Engine(handler, tool, out var http);
        using (http)
        {
            var session = new ChatSession { Id = "s", SelectedModelId = "grok-4-6" };
            await engine.RunTurnAsync(
                session, "почини звук", new SilentObserver(), cancellation.Token);

            var assistant = session.Messages.Last(m => m.Role == "assistant");
            Assert.Equal(AssistantStatus.Cancelled, assistant.Status);

            var nested = assistant.ToolRounds
                .SelectMany(round => round.Calls)
                .Select(call => call.NestedAgent)
                .OfType<AgentRunRecord>()
                .SelectMany(agent => agent.ToolRounds)
                .SelectMany(round => round.Calls)
                .ToList();

            Assert.NotEmpty(nested);
            Assert.DoesNotContain(
                nested,
                call => call.Status is ToolCallStatus.Pending or ToolCallStatus.Running);
        }
    }

    private static HttpResponseMessage Sse(string text)
    {
        var payload =
            "data: {\"model\":\"grok-4-6\",\"choices\":[{\"delta\":{\"content\":" +
            JsonSerializer.Serialize(text) + "}}]}\n" +
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n" +
            "data: [DONE]\n";
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(payload, Encoding.UTF8, "text/event-stream")
        };
    }

    private static HttpResponseMessage SseWithToolCall(string text, string tool)
    {
        var payload =
            "data: {\"model\":\"grok-4-6\",\"choices\":[{\"delta\":{\"content\":" +
            JsonSerializer.Serialize(text) + "}}]}\n" +
            "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c1\"," +
            "\"function\":{\"name\":\"" + tool + "\",\"arguments\":\"{}\"}}]}}]}\n" +
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n" +
            "data: [DONE]\n";
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(payload, Encoding.UTF8, "text/event-stream")
        };
    }

    private sealed class ScriptedHandler(Func<HttpRequestMessage, HttpResponseMessage> script)
        : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Script { get; set; } = script;

        public List<(JsonElement Body, string? Key, string? Host, ReasoningChoice? Reasoning)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Requests.Add((JsonSerializer.Deserialize<JsonElement>(body), request.Headers.Authorization?.Parameter,
                request.RequestUri?.Host, VeniceTurnScope.Current?.Reasoning));
            return Script(request);
        }
    }

    /// <summary>Отменяет ход изнутри собственного вызова — так же, как кнопка «стоп».</summary>
    private sealed class SlowTool(CancellationTokenSource cancellation) : ITool
    {
        public string Name => "read_file";

        public string Description => "stub";

        public JsonElement ParametersSchema =>
            JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone();

        public Task<ToolResult> ExecuteAsync(
            JsonElement arguments,
            CancellationToken cancellationToken = default)
        {
            cancellation.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(ToolResult.Ok("не дойдёт"));
        }
    }

    private sealed class SilentTool : ITool
    {
        public string Name => "read_file";

        public string Description => "stub";

        public JsonElement ParametersSchema =>
            JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone();

        public Task<ToolResult> ExecuteAsync(
            JsonElement arguments,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ToolResult.Ok("содержимое"));
    }

    /// <summary>
    /// Стоит вместо <c>init_agent</c>: вешает на свою строку запись агента с начатым, но не
    /// законченным вызовом — и обрывает ход ровно в этот момент.
    /// </summary>
    private sealed class NestedAgentTool(CancellationTokenSource cancellation) : ITool
    {
        public string Name => "read_file";

        public string Description => "stub";

        public JsonElement ParametersSchema =>
            JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone();

        public Task<ToolResult> ExecuteAsync(
            JsonElement arguments,
            CancellationToken cancellationToken = default)
        {
            AgentRunScope.Current!.Call.NestedAgent = new AgentRunRecord
            {
                ModelId = "grok-4-6",
                DisplayName = "Агент grok-4-6",
                Status = AgentRunStatus.Running,
                ToolRounds =
                [
                    new ToolRound
                    {
                        Calls =
                        [
                            new ToolCallRecord
                            {
                                Id = "n1",
                                Name = "run_powershell",
                                Status = ToolCallStatus.Running
                            }
                        ]
                    }
                ]
            };

            cancellation.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(ToolResult.Ok("не дойдёт"));
        }
    }

    private sealed class SilentObserver : IChatTurnObserver
    {
        public void OnUserAppended(ChatDisplayMessage user)
        {
        }

        public void OnAssistantStarted(ChatDisplayMessage assistant)
        {
        }

        public void OnAssistantText(ChatDisplayMessage assistant)
        {
        }

        public void OnToolsChanged(ChatDisplayMessage assistant)
        {
        }

        public void OnAssistantCompleted(ChatDisplayMessage assistant)
        {
        }

        public void OnAssistantCancelled(ChatDisplayMessage assistant)
        {
        }

        public void OnError(string message)
        {
        }
    }
}
