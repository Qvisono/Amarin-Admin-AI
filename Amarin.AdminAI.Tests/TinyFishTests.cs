using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Amarin.Core;
using Amarin.Tools;

namespace Amarin.AdminAI.Tests;

public sealed class TinyFishTests
{
    private const string Query = "Поиск C# & \"JSON\"";

    private static WebSearchPlan Plan(string? key = null) => ModelSlots.WebSearch(new AppSettings
    {
        WebSearchProvider = LlmProvider.TinyFish,
        WebSearchKeyId = key,
        WebSearchEngine = "exa",
        WebSearchEngineMode = "deep"
    });

    private static ApiKeyProvider Keys()
    {
        var keys = new ApiKeyProvider();
        keys.Use(new ApiCredential(LlmProvider.OpenRouter, "chat-secret"), null,
        [
            new KeyHandle("chat", LlmProvider.OpenRouter, "chat-secret"),
            new KeyHandle("first", LlmProvider.TinyFish, "first-secret"),
            new KeyHandle("second", LlmProvider.TinyFish, "second-secret")
        ]);
        return keys;
    }

    private sealed class Handler(Func<HttpRequestMessage, JsonNode, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://agent.tinyfish.ai/mcp", request.RequestUri?.AbsoluteUri);
            Assert.Null(request.Headers.Authorization);
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Assert.DoesNotContain("secret", body);
            return respond(request, JsonNode.Parse(body)!);
        }
    }

    private static HttpResponseMessage Reply(string body, string type = "application/json") =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, type) };

    [Fact]
    public async Task Keyless_search_uses_no_credentials_or_chat_model_even_if_a_key_exists()
    {
        var plan = Plan();
        Assert.False(plan.FollowsTurn);
        Assert.True(plan.UseTinyFish);
        Assert.Null(plan.Engine);
        Assert.Null(plan.Mode);
        Assert.Empty(plan.Binding.ModelId);

        using var search = new HttpClient(new Handler((request, body) =>
        {
            Assert.False(request.Headers.Contains("X-API-Key"));
            Assert.Equal("keyless", Assert.Single(request.Headers.GetValues("X-TinyFish-Access-Mode")));
            Assert.Equal("tools/call", (string?)body["method"]);
            Assert.Equal("search", (string?)body["params"]!["name"]);
            Assert.Equal(Query, (string?)body["params"]!["arguments"]!["query"]);
            const string text = """
                {"results":[{"title":"Test","snippet":"Details","url":"https://test.example/path?q=1"},
                            {"title":"Second","url":"https://test.example/path?q=1"},
                            {"title":"Bad","url":"file:///x"}]}
                """;
            var data = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 1, result = new { content = new[] { new { type = "text", text } } }
            });
            return Reply("data: {\"id\":2,\"result\":{}}\n\ndata: " + data, "text/event-stream");
        }));
        using var chat = new HttpClient(new Handler((_, _) => throw new InvalidOperationException()));
        var client = new VeniceClient(chat, new AgentOptions
        {
            Keys = Keys(), TinyFishHttp = search,
            SpendGate = (_, _) => throw new InvalidOperationException()
        });
        var tool = new WebSearchTool((query, token) => client.SearchWebAsync(query, plan, token));
        var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { query = Query }));
        Assert.True(result.Success, result.Output);
        Assert.Contains("Test", result.Output);
        Assert.Contains("Details", result.Output);
        Assert.DoesNotContain("Bad", result.Output);
        Assert.DoesNotContain("Second", result.Output);
        Assert.EndsWith("https://test.example/path?q=1", result.Output);
    }

    [Fact]
    public async Task Selected_key_uses_its_own_session_and_spend_gate_and_is_never_sent_in_keyless_mode()
    {
        var methods = new List<string>();
        var charges = new List<ApiCredential>();
        using var http = new HttpClient(new Handler((request, body) =>
        {
            var method = (string)body["method"]!;
            methods.Add(method);
            if (request.Headers.Contains("X-TinyFish-Access-Mode"))
            {
                Assert.False(request.Headers.Contains("X-API-Key"));
                Assert.False(request.Headers.Contains("Mcp-Session-Id"));
                return Reply("""{"id":1,"result":{"structuredContent":{"results":[]}}}""");
            }

            Assert.Equal("second-secret", Assert.Single(request.Headers.GetValues("X-API-Key")));
            if (method == "initialize")
            {
                var response = Reply("""{"id":1,"result":{"protocolVersion":"2025-06-18"}}""");
                response.Headers.Add("Mcp-Session-Id", "session");
                return response;
            }

            Assert.Equal("session", Assert.Single(request.Headers.GetValues("Mcp-Session-Id")));
            return method == "notifications/initialized"
                ? new HttpResponseMessage(HttpStatusCode.Accepted)
                : Reply("""{"id":2,"result":{"structuredContent":{"results":[{"url":"https://example.org/"}]}}}""");
        }));
        var client = new VeniceClient(http, new AgentOptions
        {
            Keys = Keys(),
            SpendGate = (credential, _) => { charges.Add(credential); return Task.CompletedTask; }
        });
        var key = new ApiCredential(LlmProvider.TinyFish, "second-secret");
        await client.CheckKeyAsync(key, CancellationToken.None);
        Assert.Empty(charges);
        Assert.Equal(["initialize", "notifications/initialized"], methods);
        methods.Clear();
        Assert.EndsWith("https://example.org/", await client.SearchWebAsync(Query, Plan("second")));
        Assert.Equal(Loc.Get("S.Tool.Search.Nothing"), await client.SearchWebAsync(Query, Plan()));
        Assert.Equal(["initialize", "notifications/initialized", "tools/call", "tools/call"], methods);
        Assert.Equal(key, Assert.Single(charges));
        Assert.False(http.DefaultRequestHeaders.Contains("X-API-Key"));
    }

    [Theory]
    [InlineData("chat")]
    [InlineData("missing")]
    public async Task A_missing_or_foreign_key_does_not_change_the_account_or_mode(string key)
    {
        using var http = new HttpClient(new Handler((_, _) => throw new InvalidOperationException()));
        var client = new VeniceClient(http, new AgentOptions { Keys = Keys() });
        var error = await Assert.ThrowsAsync<VeniceApiException>(() => client.SearchWebAsync(Query, Plan(key)));
        Assert.Equal(Loc.Get("S.Search.TinyFish.MissingKey"), error.Message);
    }

    [Theory]
    [InlineData(429, "private-error")]
    [InlineData(200, """{"id":1,"error":{"message":"private-error"}}""")]
    [InlineData(200, """{"id":1,"result":{"isError":true,"content":[{"type":"text","text":"private-error"}]}}""")]
    [InlineData(200, """{"id":1,"result":{"content":[{"type":"text","text":"private-error"}]}}""")]
    [InlineData(200, """{"id":1,"result":{"structuredContent":{"results":null}}}""")]
    public async Task Failures_are_not_empty_results_or_raw_server_text(int status, string body)
    {
        using var http = new HttpClient(new Handler((_, _) =>
            new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body) }));
        var client = new VeniceClient(http, new AgentOptions());
        var error = await Assert.ThrowsAsync<VeniceApiException>(() => client.SearchWebAsync(Query, Plan()));
        Assert.DoesNotContain("private-error", error.Message);
        Assert.Equal(status == 429 ? 429 : (int?)null, error.StatusCode);
        if (status == 429)
        {
            Assert.Equal(Loc.Get("S.Search.TinyFish.Limit"), error.Message);
        }
    }

    [Fact]
    public async Task A_keyed_search_stops_if_the_session_header_is_missing()
    {
        using var http = new HttpClient(new Handler((_, body) =>
        {
            Assert.Equal("initialize", (string?)body["method"]);
            return Reply("""{"id":1,"result":{"protocolVersion":"2025-06-18"}}""");
        }));
        var client = new VeniceClient(http, new AgentOptions { Keys = Keys() });
        await Assert.ThrowsAsync<VeniceApiException>(() => client.SearchWebAsync(Query, Plan("second")));
    }

    [Fact]
    public async Task Cancellation_reaches_the_caller()
    {
        using var cancellation = new CancellationTokenSource();
        using var http = new HttpClient(new Handler((_, _) =>
        {
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        }));
        var client = new VeniceClient(http, new AgentOptions());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.SearchWebAsync(Query, Plan(), cancellation.Token));
    }
}
