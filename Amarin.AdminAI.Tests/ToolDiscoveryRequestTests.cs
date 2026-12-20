using System.Net;
using System.Text;
using System.Text.Json;
using Amarin.Core;
using Amarin.Tools;
using Xunit.Abstractions;

namespace Amarin.AdminAI.Tests;

// Смотрим именно JSON, который уходит провайдеру. Инструменты только подставные.
public sealed class ToolDiscoveryRequestTests(ITestOutputHelper output)
{
    [Fact]
    public async Task A_new_chat_sends_a_smaller_prompt_and_fewer_tool_definitions()
    {
        var requests = new List<JsonElement>();
        using var http = new HttpClient(new Handler(body =>
        {
            requests.Add(body);
            return Final();
        }));
        var settings = AppSettings.CreateDefault();
        settings.MainPrompt = "";
        var engine = Chat(http, settings, ChatPromptRuleTests.ChatTools(Path.GetTempPath()));
        var session = new ChatSession { Id = "size", SelectedModelId = "grok-4-6" };
        await engine.RunTurnAsync(session, "Hello", SilentTurnObserver.Instance, CancellationToken.None);
        session.Discovery.Open(ToolDiscovery.ChatGroups.Select(group => group.Id));
        await engine.RunTurnAsync(session, "Hello", SilentTurnObserver.Instance, CancellationToken.None);
        Assert.Equal(2, requests.Count);
        var small = requests[0];
        var expanded = requests[1];
        Assert.Contains("tool_search", Names(small));
        Assert.Contains("init_agent", Names(small));
        Assert.DoesNotContain("create_document", Names(small));
        Assert.Contains("create_document", Names(expanded));
        Assert.DoesNotContain("FILES AND DOCUMENTS", SystemText(small), StringComparison.Ordinal);
        Assert.Contains("FILES AND DOCUMENTS", SystemText(expanded), StringComparison.Ordinal);
        Assert.True(SystemText(small).Length < SystemText(expanded).Length);
        Assert.True(Names(small).Length < Names(expanded).Length);
        foreach (var request in requests)
        {
            output.WriteLine($"Tools {Names(request).Length}, system characters {SystemText(request).Length}, tool JSON characters {request.GetProperty("tools").GetRawText().Length}");
        }
    }

    [Fact]
    public async Task An_agent_report_unlocks_follow_up_only_in_its_chat()
    {
        var requests = new List<JsonElement>();
        using var http = new HttpClient(new Handler(body =>
        {
            requests.Add(body);
            return requests.Count == 1 ? Call("init_agent", new { prompt = "task" }) : Final();
        }));
        var settings = AppSettings.CreateDefault();
        settings.AgentMemory = AgentMemory.Session;
        var engine = Chat(http, settings, [new Probe("init_agent"), new Probe("message_agent"), new Probe("agent_refused")]);
        var first = new ChatSession { Id = "first", SelectedModelId = "grok-4-6" };
        var other = new ChatSession { Id = "other", SelectedModelId = "grok-4-6" };
        await engine.RunTurnAsync(first, "start", SilentTurnObserver.Instance, CancellationToken.None);
        await engine.RunTurnAsync(other, "hello", SilentTurnObserver.Instance, CancellationToken.None);
        Assert.Equal(3, requests.Count);
        Assert.DoesNotContain("message_agent", Names(requests[0]));
        Assert.Contains("message_agent", Names(requests[1]));
        Assert.Contains("AGENT LIFETIME", SystemText(requests[1]), StringComparison.Ordinal);
        Assert.DoesNotContain("agent_refused", Names(requests[2]));
        Assert.DoesNotContain("AGENT LIFETIME", SystemText(requests[2]), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Manual_chat_discovers_its_own_schemas_and_rechecks_settings_on_the_next_turn()
    {
        var requests = new List<JsonElement>();
        var image = new Probe("fetch_image");
        var foreign = new Probe("system_info");
        using var http = new HttpClient(new Handler(body =>
        {
            requests.Add(body);
            return requests.Count switch
            {
                1 => Call("fetch_image"),
                2 => Call("tool_search", new { query = "images" }),
                3 => Call("fetch_image"),
                4 => Call("system_info"),
                _ => Final()
            };
        }));
        var settings = AppSettings.CreateDefault();
        settings.SynGuardEnabled = false;
        var engine = Chat(http, settings, [image, foreign, new Probe("deferred_task")]);
        var first = new ChatSession { Id = "one", SelectedModelId = "grok-4-6" };
        await engine.RunTurnAsync(first, "find a photo", SilentTurnObserver.Instance, CancellationToken.None);

        Assert.Equal(5, requests.Count);
        Assert.Equal(1, image.Runs);
        Assert.Equal(0, foreign.Runs);
        Assert.All(requests, body =>
        {
            Assert.DoesNotContain("system_info", Names(body));
            Assert.DoesNotContain("deferred_task", Names(body));
        });
        Assert.Contains("tool_search", Names(requests[0]));
        Assert.DoesNotContain("fetch_image", Names(requests[0]));
        Assert.DoesNotContain("IMAGES", SystemText(requests[0]), StringComparison.Ordinal);
        Assert.Contains(ToolDiscovery.HiddenReply, requests[1].GetProperty("messages").ToString(), StringComparison.Ordinal);
        Assert.Contains("fetch_image", Names(requests[2]));
        Assert.Contains("IMAGES", SystemText(requests[2]), StringComparison.Ordinal);

        await engine.RunTurnAsync(first, "again", SilentTurnObserver.Instance, CancellationToken.None);
        Assert.Contains("fetch_image", Names(requests[^1]));
        var other = new ChatSession { Id = "two", SelectedModelId = "grok-4-6" };
        await engine.RunTurnAsync(other, "hello", SilentTurnObserver.Instance, CancellationToken.None);
        Assert.DoesNotContain("fetch_image", Names(requests[^1]));

        settings.DisabledTools = ["fetch_image"];
        await engine.RunTurnAsync(first, "again", SilentTurnObserver.Instance, CancellationToken.None);
        Assert.DoesNotContain("fetch_image", Names(requests[^1]));
        Assert.DoesNotContain("IMAGES", SystemText(requests[^1]), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Auto_chat_selects_tier_and_groups_in_the_same_request()
    {
        var requests = new List<JsonElement>();
        using var http = new HttpClient(new Handler(body =>
        {
            requests.Add(body);
            return requests.Count == 1
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"choices":[{"message":{"role":"assistant","content":"heavy images system bogus"}}]}""",
                        Encoding.UTF8, "application/json")
                }
                : Final();
        }));
        var settings = AppSettings.CreateDefault();
        settings.RouterModelId = "router";
        settings.HeavyModelId = "deep-model";
        var engine = Chat(http, settings, [new Probe("fetch_image"), new Probe("run_powershell"), new Probe("analyze_table")]);
        var session = new ChatSession { Id = "chat", SelectedModelId = VeniceModelCatalog.AutoId };
        await engine.RunTurnAsync(session, "photo", SilentTurnObserver.Instance, CancellationToken.None);

        Assert.Equal(2, requests.Count);
        Assert.Contains("images", SystemText(requests[0]), StringComparison.Ordinal);
        Assert.DoesNotContain("PowerShell", SystemText(requests[0]), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("deep-model", requests[1].GetProperty("model").GetString());
        Assert.Contains("fetch_image", Names(requests[1]));
        Assert.DoesNotContain("analyze_table", Names(requests[1]));
        Assert.DoesNotContain("run_powershell", Names(requests[1]));
        Assert.Contains("IMAGES", SystemText(requests[1]), StringComparison.Ordinal);
    }

    private static ChatEngine Chat(HttpClient http, AppSettings settings, List<ITool> tools)
    {
        http.BaseAddress = new Uri("https://api.venice.ai/api/v1/");
        var options = new AgentOptions { ApiKey = "test", Model = "grok-4-6", MaxToolRounds = 7 };
        return new ChatEngine(new VeniceClient(http, options), options, () => settings, new ToolRegistry(tools));
    }

    private static string[] Names(JsonElement body) => body.GetProperty("tools").EnumerateArray()
        .Select(tool => tool.GetProperty("function").GetProperty("name").GetString()!).ToArray();

    private static string SystemText(JsonElement body) =>
        body.GetProperty("messages")[0].GetProperty("content").ToString();

    private static HttpResponseMessage Call(string name, object? args = null) =>
        Stream(new { tool_calls = new[] { new { index = 0, id = Guid.NewGuid().ToString("N"),
            function = new { name, arguments = JsonSerializer.Serialize(args ?? new { }) } } } }, "tool_calls");

    private static HttpResponseMessage Final() => Stream(new { content = "ok" }, "stop");

    private static HttpResponseMessage Stream(object delta, string reason) => new(HttpStatusCode.OK)
    {
        Content = new StringContent("data: " + JsonSerializer.Serialize(new
        {
            choices = new[] { new { delta, finish_reason = reason } }
        }) + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
    };

    private sealed class Handler(Func<JsonElement, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(cancellationToken)));
    }

    private sealed class Probe(string name) : ITool
    {
        public int Runs { get; private set; }
        public string Name => name;
        public string Description => "test";
        public JsonElement ParametersSchema => JsonSchema.Parse("""{"type":"object","properties":{}}""");
        public Task<ToolResult> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default)
        {
            Runs++;
            if (Name == "init_agent")
            {
                AgentRunScope.Current!.Conversations!.Keep(new AgentConversation
                {
                    Id = "a1", Prompt = "task", Tier = "lite", History = []
                });
            }
            return Task.FromResult(ToolResult.Ok("ok"));
        }
    }
}
