using System.Text.Json;
using System.Text.Json.Nodes;
using Amarin.Core;
using Amarin.Tools;

namespace Amarin.AdminAI.Tests;

/// <summary>Только синтетические запросы подставных HTTP-обработчиков, без заголовков и путей профиля.</summary>
internal static class FastToolsCapture
{
    internal static void Save(string scenario, IEnumerable<JsonElement> bodies)
    {
        if (Environment.GetEnvironmentVariable("AMARIN_FAST_TOOLS_CAPTURE") is not { Length: > 0 } directory)
        {
            return;
        }

        var normalized = Normalize(bodies);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, scenario + ".json"), normalized);
    }

    internal static string Normalize(IEnumerable<JsonElement> bodies)
    {
        var paths = new[]
        {
            (DownloadPaths.DownloadsDirectory, @"C:\Fixture\Downloads"),
            (DownloadPaths.DesktopDirectory, @"C:\Fixture\Desktop"),
            (Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), @"C:\Fixture")
        };
        var calls = new Dictionary<string, string>(StringComparer.Ordinal);
        var requests = new JsonArray();
        foreach (var body in bodies)
        {
            var json = JsonNode.Parse(body.GetRawText())!.AsObject();
            foreach (var message in json["messages"]!.AsArray())
            {
                if (message!["role"]!.GetValue<string>() == "system" && message["content"] is JsonValue content)
                {
                    var text = content.GetValue<string>();
                    foreach (var (path, replacement) in paths.Where(p => p.Item1.Length > 0))
                    {
                        text = text.Replace(path, replacement, StringComparison.OrdinalIgnoreCase);
                    }
                    message["content"] = text.Replace(ChatEngine.DateLine(DateTimeOffset.Now), "[fixture-date]", StringComparison.Ordinal);
                }
                if (message["tool_calls"] is JsonArray tools)
                {
                    foreach (var tool in tools)
                    {
                        var id = tool!["id"]!.GetValue<string>();
                        calls.TryAdd(id, $"call-{calls.Count}");
                        tool["id"] = calls[id];
                    }
                }
                if (message["tool_call_id"] is JsonValue link)
                {
                    message["tool_call_id"] = calls[link.GetValue<string>()];
                }
            }
            requests.Add(json);
        }

        return requests.ToJsonString();
    }
}
