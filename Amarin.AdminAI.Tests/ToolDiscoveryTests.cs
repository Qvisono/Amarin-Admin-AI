using System.Net;
using System.Text;
using System.Text.Json;
using Amarin.Core;
using Amarin.Tools;

namespace Amarin.AdminAI.Tests;

public sealed class ToolDiscoveryTests
{
    [Fact]
    public void Even_a_mixed_registry_only_exposes_the_current_role()
    {
        var tools = ToolCatalog.All.Concat(ToolCatalog.SwitchOf.Keys)
            .Concat(["computer", "browser", "i_refuse", "addon__lookup"]).Select(Definition).ToList();
        var chat = new ChatSession().Discovery;
        var agent = new ToolDiscovery(ToolRole.Agent);
        var settings = new AppSettings();
        Assert.Equal(["edit_file", "i_refuse", "init_agent", "read_file", "read_instruction", "search_web",
                "tool_search", "write_file"], Names(chat.Active(tools, settings)));
        Assert.Equal(["filesystem", "i_refuse", "read_instruction", "search_web", "system_info", "tool_search"],
            Names(agent.Active(tools, settings)));

        var ids = ToolDiscovery.ChatGroups.Concat(ToolDiscovery.AgentGroups).Select(group => group.Id);
        chat.Open(ids);
        agent.Open(ids);
        Assert.Equal(ToolCatalog.Chat.Concat(ToolCatalog.SwitchOf.Keys)
                .Concat(["i_refuse", "tool_search", "addon__lookup"]).Order(StringComparer.Ordinal),
            Names(chat.Active(tools, settings, hasAgent: true)));
        Assert.Equal(ToolCatalog.Agent.Concat(ToolCatalog.Shared)
                .Concat(["computer", "browser", "read_instruction", "i_refuse", "tool_search", "addon__lookup"])
                .Order(StringComparer.Ordinal),
            Names(agent.Active(tools, settings)));
    }

    [Theory]
    [InlineData("documents")]
    [InlineData("EDIT_DOCUMENT")]
    [InlineData("Excel spreadsheets")]
    public void Search_adds_a_group_to_the_next_round_in_this_session_only(string query)
    {
        var tools = new[] { "edit_document", "analyze_table", "save_image", "registry" }.Select(Definition).ToList();
        var settings = new AppSettings();
        var first = new ChatSession().Discovery;
        var second = new ChatSession().Discovery;
        var sent = first.Active(tools, settings);
        var search = Assert.Single(sent).Function;
        Assert.Equal("tool_search", search.Name);
        Assert.DoesNotContain("registry", search.Description, StringComparison.OrdinalIgnoreCase);
        var answer = first.Search(ToolArguments.Parse(JsonSerializer.Serialize(new { query })), tools);
        Assert.True(answer.Success);
        Assert.False(ToolDiscovery.Offered(sent, "edit_document"));
        Assert.Equal(["analyze_table", "edit_document", "tool_search"], Names(first.Active(tools, settings)));
        Assert.Equal(["tool_search"], Names(second.Active(tools, settings)));

        settings.DisabledTools = ["edit_document"];
        var filtered = ToolGate.WithoutDisabled(tools, settings);
        Assert.Equal(["analyze_table", "tool_search"], Names(first.Active(filtered, settings)));
        Assert.False(first.Search(ToolArguments.Parse("""{"query":"registry"}"""), filtered).Success);
        Assert.False(first.Search(ToolArguments.Parse("{}"), filtered).Success);
    }

    [Fact]
    public void Remote_target_search_never_offers_local_only_tools()
    {
        using var scope = ExecutionTarget.Push(new RemoteMachine { Name = "test" });
        var settings = new AppSettings();
        var agent = new ToolDiscovery(ToolRole.Agent);
        var available = ToolDiscovery.Allowed([Definition("run_powershell"), Definition("registry"),
            Definition("system_info"), Refusals.Definition], settings);
        Assert.False(agent.Search(ToolArguments.Parse("""{"query":"registry"}"""), available).Success);
        Assert.True(agent.Search(ToolArguments.Parse("""{"query":"system"}"""), available).Success);
        Assert.Equal(["i_refuse", "run_powershell", "tool_search"], Names(agent.Active(available, settings)));
    }

    [Fact]
    public void Search_is_local_and_read_only_but_gate_still_has_the_last_word()
    {
        var args = ToolArguments.Parse("""{"query":"computer"}""");
        var settings = new AppSettings { ApprovalMode = ApprovalMode.ReadOnly };
        var check = ToolGate.Check("tool_search", args, settings);
        Assert.Equal(ToolEffect.Read, check.Effect);
        Assert.Null(check.Refusal);
        Assert.True(SynGuard.NeverJudged("tool_search"));
        settings.DisabledTools = ["tool_search"];
        Assert.NotNull(ToolGate.Check("tool_search", args, settings).Refusal);
    }

    [Fact]
    public async Task Decisions_returns_agent_groups_tier_hurry_and_cost_in_one_request()
    {
        const string model = "openrouter:typesafe/jev";
        using var handler = new Handler("""
            {"answers":{
              "tier":{"type":"choice","choice":"heavy"},
              "shortcut":{"type":"noul","noul":0.95},
              "tools_computer":{"type":"noul","noul":0.9},
              "tools_web":{"type":"noul","noul":0.5},
              "tools_documents":{"type":"noul","noul":0.99}
            },"usage":{"cost":0.003,"input_tokens":40,"output_tokens":2}}
            """);
        using var http = new HttpClient(handler);
        var client = new VeniceClient(http, new AgentOptions
        {
            Binding = new ApiCredential(LlmProvider.OpenRouter, "test"), Model = model
        }) { ResolveModelInfo = _ => new VeniceModelInfo { Id = model, Type = "decisions" } };
        var groups = ToolDiscovery.Available(ToolDiscovery.AgentGroups,
            [Definition("computer"), Definition("fetch_image"), Definition("registry"), Definition("create_document")]);
        var decision = await AgentTierRouter.DecideAsync(client, model, "MODELS", "task", null,
            new ReasoningSettings().ToChoice(), CancellationToken.None, humanWords: "quickly", toolGroups: groups);
        using var json = JsonDocument.Parse(Assert.Single(handler.Requests));
        var questions = json.RootElement.GetProperty("questions");
        Assert.Equal(["shortcut", "tier", "tools_computer", "tools_system", "tools_web"],
            questions.EnumerateObject().Select(field => field.Name).Order(StringComparer.Ordinal));
        Assert.Equal("fast", decision.Tier);
        Assert.Equal(["computer"], decision.Groups);
        Assert.Equal(0.003m, decision.Cost?.Usd);
        Assert.Equal(0.003m, client.RequestCost.Usd);
    }

    [Fact]
    public async Task A_text_router_gets_only_the_chat_catalog_and_unknown_ids_are_ignored()
    {
        const string model = "grok-4-6";
        using var handler = new Handler("""
            {"choices":[{"message":{"role":"assistant","content":"lite documents browser documents images"}}]}
            """);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.venice.ai/api/v1/") };
        var client = new VeniceClient(http, new AgentOptions { ApiKey = "test", Model = model });
        var groups = ToolDiscovery.Available(ToolDiscovery.ChatGroups,
            [Definition("create_document"), Definition("fetch_image"), Definition("browser")]);
        var response = await client.CreateRoutingCompletionAsync(model, ChatEngine.RouterSystemPrompt, "request",
            ["fast", "lite", "heavy"], RoutingDecisions.ChatQuestion("MODELS"), new VeniceParameters(),
            CancellationToken.None, new ReasoningSettings().ToChoice(), toolGroups: groups);
        var body = Assert.Single(handler.Requests);
        Assert.Contains("documents:", body, StringComparison.Ordinal);
        Assert.DoesNotContain("browser:", body, StringComparison.Ordinal);
        var reply = ChatContent.ReadText(response.Choices[0].Message.Content)!;
        Assert.Equal("lite", ChatEngine.ParseRouterComplexity(reply));
        Assert.Equal(["documents", "images"], RoutingDecisions.SelectedGroups(reply, groups));
        Assert.Empty(RoutingDecisions.SelectedGroups("unknown documents", groups));
    }

    private static IEnumerable<string> Names(IEnumerable<ToolDefinition> tools) =>
        tools.Select(tool => tool.Function.Name).Order(StringComparer.Ordinal);

    private static ToolDefinition Definition(string name) => new()
    {
        Function = new FunctionDefinition { Name = name, Description = name, Parameters = ToolArguments.Empty() }
    };

    private sealed class Handler(string response) : HttpMessageHandler
    {
        internal List<string> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(response, Encoding.UTF8, "application/json")
            };
        }
    }
}
