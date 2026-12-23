using System.Text.Json;
using Amarin.Tools;

namespace Amarin.Core;

internal enum ToolRole { Chat, Agent }

/// <summary>Группы одной роли. В сеансе хранятся только имена, схемы каждый раз берутся из реестра.</summary>
internal sealed class ToolDiscovery(ToolRole role)
{
    private readonly IReadOnlyList<ToolGroup> _groups = role == ToolRole.Chat ? ChatGroups : AgentGroups;

    internal const string SearchName = "tool_search";
    internal const string HiddenReply =
        "Not executed. Call tool_search with the tool name or purpose first. Only use tools listed in the next request.";

    private static readonly ToolGroup Mcp = new("mcp", "external integrations and connected servers");

    internal static IReadOnlyList<ToolGroup> ChatGroups { get; } =
    [
        new("folders", "create directories", "create_folder"),
        new("documents", "create or edit Word, Excel, PowerPoint, PDF, analyze tables and spreadsheets",
            "create_document", "edit_document", "analyze_table"),
        new("images", "find, save pictures, read text by OCR", "fetch_image", "save_image", "recognize_text"),
        new("video", "YouTube captions and transcripts", "youtube_transcript"),
        new("schedule", "deferred tasks, reminders and recurring work", "deferred_task"),
        Mcp
    ];

    internal static IReadOnlyList<ToolGroup> AgentGroups { get; } =
    [
        new("files", "folder analysis, locks, permissions", "analyze_folder", "file_locks", "permissions", "search_content"),
        new("web", "download files, read pages, fetch images", "download_file", "scrape_url", "fetch_image"),
        new("desktop", "screenshots and clipboard", "capture_screenshot", "read_clipboard", "write_clipboard"),
        new("computer", "control windows using mouse and keyboard", "computer"),
        new("browser", "interact with websites", "browser"),
        new("diagnostics", "events, crashes, WMI and performance",
            "event_log", "wmi_query", "reliability", "performance", "perf_record"),
        new("system", "PowerShell, registry, services, processes, environment and scheduled tasks",
            "run_powershell", "registry", "windows_service", "windows_process", "environment", "scheduled_task"),
        new("security", "Defender, credentials, accounts, firewall and remote access",
            "security_status", "credentials", "local_users", "firewall_rules", "remote_access"),
        new("network", "internet, DNS, ports, shares and connection quality",
            "network", "dns_config", "port_listener", "shares", "network_quality"),
        new("storage", "disks, space, repair, restore and rollback",
            "disk_management", "disk_space", "system_repair", "restore_point", "change_rollback"),
        new("apps", "software, Store, startup, updates, Windows features and virtualization",
            "software_inventory", "store_apps", "startup_programs", "windows_update", "windows_features", "virtualization"),
        new("devices", "hardware, audio, Bluetooth, printers and power",
            "devices", "audio", "bluetooth", "print_queue", "power"),
        Mcp
    ];

    private readonly HashSet<string> _opened = new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonElement SearchSchema = JsonSchema.Parse("""
        {
          "type": "object",
          "properties": { "query": { "type": "string", "description": "Group id, tool name or short English purpose." } },
          "required": ["query"],
          "additionalProperties": false
        }
        """);

    internal static string MissingToolReply(IReadOnlyList<ToolDefinition> offered) =>
        Offered(offered, SearchName) ? HiddenReply : "Not executed. This tool is unavailable. Use only the supplied tools.";

    // Та же граница удалённой машины, что при исполнении. i_refuse обрабатывает сам движок.
    internal static List<ToolDefinition> Allowed(List<ToolDefinition> definitions, AppSettings settings)
    {
        var tools = ToolGate.WithoutDisabled(definitions, settings);
        return ExecutionTarget.Current is null ? tools :
            tools.Where(tool => tool.Function.Name == Refusals.ToolName || RemoteSupport.Allows(tool.Function.Name)).ToList();
    }

    internal static IReadOnlyDictionary<string, string> Available(
        IReadOnlyList<ToolGroup> catalog, IReadOnlyList<ToolDefinition> tools) =>
        catalog.Where(group => tools.Any(tool => group.Contains(tool.Function.Name)))
            .ToDictionary(group => group.Id, group => group.Description(tools), StringComparer.OrdinalIgnoreCase);

    internal void Open(IEnumerable<string>? ids)
    {
        if (ids is null)
        {
            return;
        }

        lock (_opened)
        {
            _opened.UnionWith(_groups.Where(group => ids.Contains(group.Id, StringComparer.OrdinalIgnoreCase))
                .Select(group => group.Id));
        }
    }

    internal List<ToolDefinition> Active(List<ToolDefinition> tools, AppSettings settings, bool hasAgent = false)
    {
        var available = Available(_groups, tools);
        var search = available.Count > 0 && !ToolGate.IsDisabled(settings, SearchName);
        var result = new List<ToolDefinition>();
        lock (_opened)
        {
            foreach (var tool in tools)
            {
                var name = tool.Function.Name;
                var group = _groups.FirstOrDefault(candidate => candidate.Contains(name));
                if (group is not null ? _opened.Contains(group.Id) : IsBase(name, hasAgent))
                {
                    result.Add(tool);
                }
            }
        }

        if (search)
        {
            result.Add(new ToolDefinition
            {
                Function = new FunctionDefinition
                {
                    Name = SearchName,
                    Description = "Find more tools locally. Matching tools become callable in the next round. Groups: " +
                        string.Join("; ", available.Select(pair => pair.Key + ": " + pair.Value)),
                    Parameters = SearchSchema
                }
            });
        }

        return result;
    }

    private bool IsBase(string name, bool hasAgent)
    {
        if (name is Refusals.ToolName or "read_instruction" or "search_web")
        {
            return true;
        }

        if (role == ToolRole.Chat)
        {
            return name is "read_file" or "write_file" or "edit_file" or "init_agent" ||
                   hasAgent && name is "message_agent" or "agent_refused";
        }

        return name is "system_info" or "filesystem";
    }

    internal ToolResult Search(JsonElement arguments, List<ToolDefinition> tools)
    {
        if (!AgentToolArguments.TryRead(arguments, "query", out var query))
        {
            return ToolResult.Fail("Supply a group id, tool name or short English purpose as query.");
        }

        var matches = _groups.Select(group => (Group: group,
                Tools: tools.Where(tool => group.Contains(tool.Function.Name)).ToList()))
            .Where(item => item.Tools.Count > 0).ToList();
        var exact = matches.FirstOrDefault(item =>
            item.Group.Id.Equals(query, StringComparison.OrdinalIgnoreCase) ||
            item.Tools.Any(tool => tool.Function.Name.Equals(query, StringComparison.OrdinalIgnoreCase)));
        // Точное имя чужого или отключённого инструмента не должно открывать другую
        // группу из-за случайного совпадения части слова в описании.
        if (exact.Group is null && !ToolCatalog.All.Contains(query, StringComparer.OrdinalIgnoreCase) &&
            !ToolCatalog.IsAgentCall(query) && !McpNames.IsMcp(query) &&
            !query.Equals("browser", StringComparison.OrdinalIgnoreCase) &&
            !query.Equals("computer", StringComparison.OrdinalIgnoreCase))
        {
            var words = query.Split([' ', ',', '-', '_'], StringSplitOptions.RemoveEmptyEntries)
                .Where(word => word.Length >= 3).Distinct(StringComparer.OrdinalIgnoreCase).Take(12).ToList();
            exact = matches.Select(item =>
                (Item: item, Score: words.Sum(word => item.Group.Score(word, item.Tools))))
                .Where(hit => hit.Score > 0).OrderByDescending(hit => hit.Score).Select(hit => hit.Item).FirstOrDefault();
        }

        if (exact.Group is null)
        {
            return ToolResult.Fail("No available match. Try a group id: " +
                string.Join(", ", matches.Select(item => item.Group.Id)));
        }

        Open([exact.Group.Id]);
        return ToolResult.Ok("Available next round: " + string.Join(", ", exact.Tools.Select(tool => tool.Function.Name)));
    }

    internal static bool Offered(IReadOnlyList<ToolDefinition> tools, string name) =>
        tools.Any(tool => tool.Function.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
}

internal sealed record ToolGroup(string Id, string Purpose, params string[] Names)
{
    internal string Description(IReadOnlyList<ToolDefinition> tools) =>
        Id == "files" && ToolDiscovery.Offered(tools, "search_content")
            ? Purpose + ", search text inside files"
            : Purpose;

    internal bool Contains(string name) =>
        Id == "mcp" ? McpNames.IsMcp(name) : Names.Contains(name, StringComparer.OrdinalIgnoreCase);

    internal int Score(string word, List<ToolDefinition> tools)
    {
        if (Id.Contains(word, StringComparison.OrdinalIgnoreCase) ||
            tools.Any(tool => tool.Function.Name.Contains(word, StringComparison.OrdinalIgnoreCase)))
        {
            return 4;
        }

        if (Description(tools).Contains(word, StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        return tools.Any(tool => tool.Function.Description.Contains(word, StringComparison.OrdinalIgnoreCase)) ? 1 : 0;
    }
}
