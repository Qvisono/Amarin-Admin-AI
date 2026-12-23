using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Amarin.Core;
using Amarin.Tools;

namespace Amarin.AdminAI.Tests;

public sealed class SearchContentTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("amarin-search-").FullName;
    private readonly AppSettings _settings = new() { ContentSearchEnabled = true, ApprovalMode = ApprovalMode.ReadOnly };

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private Task<ToolResult> Find(object args, CancellationToken token = default) =>
        new SearchContentTool(() => _settings).ExecuteAsync(JsonSerializer.SerializeToElement(args), token);

    [Fact]
    public async Task Literal_search_preserves_lines_paths_and_context_and_never_treats_the_query_as_regex()
    {
        var sub = Directory.CreateDirectory(Path.Combine(_root, "часть 1")).FullName;
        File.WriteAllText(Path.Combine(sub, "-a.TXT"), "before\r\nОШИБКА [.*]\r\nafter", Encoding.Unicode);
        File.WriteAllText(Path.Combine(_root, "other.txt"), "ошибка xx");
        File.WriteAllText(Path.Combine(_root, "other.log"), "ошибка [.*]");
        var result = await Find(new { path = _root, text = "ошибка [.*]", pattern = "*.txt", context = 1 });
        Assert.True(result.Success, result.Output);
        Assert.Contains("shown: 1. Incomplete: no", result.Output);
        Assert.Contains("часть 1\\-a.TXT:2\n  before\n> ОШИБКА [.*]\n  after", result.Output);
        Assert.DoesNotContain(_root, result.Output);
        var empty = await Find(new { path = _root, text = "ошибка [.*]", pattern = "*.txt", case_sensitive = true });
        Assert.True(empty.Success);
        Assert.Contains("shown: 0", empty.Output);
        Assert.Contains("shown: 0", (await Find(new { path = _root, text = "before", max_depth = 0 })).Output);
    }

    [Fact]
    public async Task Limits_are_visible_and_late_matches_are_not_cut_off_by_the_excerpt()
    {
        File.WriteAllText(Path.Combine(_root, "many.txt"), new string('a', 8192) + "mark\nmark\nmark");
        var result = await Find(new { path = _root, text = "mark", max_results = 1 });
        Assert.Contains("shown: 1. Incomplete: yes", result.Output);
        Assert.Contains("mark", result.Output);
        Assert.DoesNotContain("many.txt:2", result.Output);
        Assert.False(ChatToolPreview.IsTruncatedForApi(result));
    }

    [Fact]
    public async Task Protected_paths_invalid_text_and_oversize_files_are_never_returned()
    {
        var secret = Directory.CreateDirectory(Path.Combine(_root, ".ssh")).FullName;
        File.WriteAllText(Path.Combine(secret, "private.txt"), "marker");
        foreach (var name in new[] { "Login Data", "cookies", ".env", "vault.kdbx", "private.pem" })
        {
            File.WriteAllText(Path.Combine(_root, name), "marker");
        }
        File.WriteAllBytes(Path.Combine(_root, "bad.txt"), [0xff, 0x11, .. "marker"u8]);
        File.WriteAllText(Path.Combine(_root, "binary"), "marker\0more");
        File.WriteAllText(Path.Combine(_root, "big.txt"), "marker" + new string('x', 1024 * 1024));
        var result = await Find(new { path = _root, text = "marker" });
        Assert.Equal("Matching lines shown: 0. Incomplete: yes.\n", result.Output);
        foreach (var path in new[] { secret, _root + @"\..", _root + ":stream", @"\\host\share", @"\\?\C:\", @"C:\", "relative" })
        {
            Assert.False((await Find(new { path, text = "marker" })).Success);
        }
        Assert.False((await Find(new { path = _root, text = "marker", pattern = "../*" })).Success);
    }

    [Fact]
    public async Task Hard_links_cannot_publish_the_content_of_an_excluded_file()
    {
        var source = Path.Combine(_root, ".env");
        File.WriteAllText(source, "hidden marker");
        Assert.True(CreateHardLinkW(Path.Combine(_root, "visible.txt"), source, IntPtr.Zero));
        var result = await Find(new { path = _root, text = "marker", pattern = "*.txt" });
        Assert.True(result.Success);
        Assert.Equal("Matching lines shown: 0. Incomplete: yes.\n", result.Output);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool CreateHardLinkW(string link, string target, IntPtr security);

    [Fact]
    public async Task Invalid_options_do_not_expand_the_search()
    {
        Assert.False((await Find(new { path = _root, text = "marker", max_depth = "bad" })).Success);
        Assert.False((await Find(new { path = _root, text = "marker", context = 3 })).Success);
        Assert.False((await Find(new { path = _root, text = "marker", max_results = 0 })).Success);
        Assert.False((await Find(new { path = _root, text = "marker", case_sensitive = "yes" })).Success);
    }

    [Fact]
    public async Task Cancellation_and_disabled_file_access_win_even_after_discovery()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var args = new { path = _root, text = "marker" };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Find(args, cts.Token));

        using var http = new HttpClient();
        var client = new VeniceClient(http, new AgentOptions { ApiKey = "test" });
        var recipes = AgentTools.Create(client, http, new DownloadOptions(), readSettings: () => _settings);
        Assert.DoesNotContain(recipes.All, tool => tool.Name == "search_content");
        Assert.DoesNotContain("search_content", ToolCatalog.RecipeTools);
        var tools = AgentTools.Create(client, http, new DownloadOptions(), readSettings: () => _settings,
            includeContentSearch: true).GetDefinitions();
        var discovery = new ToolDiscovery(ToolRole.Agent);
        var input = JsonSerializer.SerializeToElement(args);
        var sent = discovery.Active(ToolDiscovery.Allowed(tools, _settings), _settings);
        Assert.False(ToolDiscovery.Offered(sent, "search_content"));
        Assert.True(discovery.Search(ToolArguments.Parse("""{"query":"search_content"}"""), tools).Success);
        Assert.False(ToolDiscovery.Offered(sent, "search_content"));
        Assert.True(ToolDiscovery.Offered(discovery.Active(tools, _settings), "search_content"));
        var gate = ToolGate.Check("search_content", input, _settings);
        Assert.Null(gate.Refusal);
        Assert.Equal(ToolEffect.Read, gate.Effect);
        foreach (var blocked in new[] { "filesystem", "search_content" })
        {
            _settings.DisabledTools = [blocked];
            var allowed = ToolDiscovery.Allowed(tools, _settings);
            Assert.False(ToolDiscovery.Offered(discovery.Active(allowed, _settings), "search_content"));
            Assert.DoesNotContain("search text inside", ToolDiscovery.Available(ToolDiscovery.AgentGroups, allowed)["files"]);
            Assert.NotNull(ToolGate.Check("search_content", input, _settings).Refusal);
            Assert.False((await Find(args)).Success);
        }
        _settings.DisabledTools = null;
        Assert.NotNull(ToolGate.Check("search_content", input, new AppSettings()).Refusal);
        using var scope = ExecutionTarget.Push(new RemoteMachine());
        Assert.False((await Find(args)).Success);
        Assert.False(ToolDiscovery.Offered(ToolDiscovery.Allowed(tools, _settings), "search_content"));
        Assert.NotNull(ToolGate.Check("search_content", input, _settings).Refusal);
    }
}
