using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Amarin.Core;
using Amarin.Tools;
using BenchmarkDotNet.Attributes;

namespace Amarin.AdminAI.Benchmarks;

/// <summary>Микроизмерения в памяти. Запуск EXE измеряет отдельный режим --fast-tools.</summary>
public class FastToolsBenchmarks
{
    private readonly ToolResult _log = ToolResult.Ok(FastToolsLab.Events);

    [Benchmark(Baseline = true)]
    public string Original() => Agent.FormatToolResult(_log);

    [Benchmark]
    public string Counts() => Agent.FormatToolResult(ToolResult.Ok(FastToolsLab.CountRepeats(_log.Output)));
}

internal static partial class FastToolsLab
{
    internal static readonly string Events = string.Concat(Enumerable.Repeat("ERROR event 1001 failed\n", 40)) +
                                             "ERROR event 1002 failed";

    // Сравниваем только соседние, полностью равные строки. Числа и пути значимы.
    internal static string CountRepeats(string input)
    {
        var lines = input.Split('\n');
        var result = new StringBuilder();
        for (var start = 0; start < lines.Length;)
        {
            var end = start + 1;
            while (end < lines.Length && lines[end] == lines[start])
            {
                end++;
            }
            if (start > 0)
            {
                result.Append('\n');
            }
            if (end > start + 1)
            {
                result.Append('[').Append(end - start).Append("x] ");
            }
            result.Append(lines[start]);
            start = end;
        }
        return result.ToString();
    }

    private sealed record Fixture(string Id, string Input, string[] Required, bool Failed = false);
    private sealed record Row(string Case, int Pair, string Variant, double Ms, double ProcessCpuMs, long SampledPeak,
        int InputBytes, int AgentBytes, int ChatBytes, int Exit, string[] Missing, bool Changed);

    internal static async Task RunAsync(string directory, string scenario, int samples)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(samples);
        if (scenario is not ("base" or "rtk" or "small" or "medium" or "large" or "ps-small" or "ps-medium" or "ps-large"
            or "candidates" or "quality" or "repeat" or "csv" or "csv-store"))
        {
            throw new ArgumentException("Unknown fast-tools scenario.", nameof(scenario));
        }
        var root = Path.GetFullPath(directory);
        var run = Directory.CreateDirectory(Path.Combine(root, $"{scenario}-{Guid.NewGuid():N}")).FullName;
        Console.WriteLine(run);
        File.WriteAllText(Path.Combine(run, "environment.json"), JsonSerializer.Serialize(new
        {
            corpus = 1, samples, RuntimeInformation.OSDescription, RuntimeInformation.FrameworkDescription,
            RuntimeInformation.ProcessArchitecture, Environment.ProcessorCount,
            cpu = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"),
            memory = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes
        }));
        switch (scenario)
        {
            case "csv":
            case "csv-store":
                await CompareCsvAsync(run, samples, scenario == "csv-store");
                break;
            case "repeat":
                CompareRepeatedRequests(run, samples);
                break;
            case "candidates":
                await CompareCandidatesAsync(root, run, samples);
                break;
            case "quality":
                CompareDiagnostics(run, samples);
                break;
            case "base":
            case "rtk":
                await CompareLogsAsync(root, run, samples, scenario == "rtk");
                break;
            case "ps-small":
            case "ps-medium":
            case "ps-large":
                await ComparePowerShellAsync(run, samples, scenario switch { "ps-small" => 100, "ps-medium" => 10_000, _ => 100_000 });
                break;
            default:
                await CompareSearchAsync(root, run, samples, scenario switch { "small" => 100, "medium" => 10_000, _ => 100_000 });
                break;
        }
    }

    private static IEnumerable<Fixture> Corpus()
    {
        yield return new("short", "OK", ["OK"]);
        yield return new("ids", Events, ["1001", "1002"]);
        yield return new("events", string.Concat(Enumerable.Repeat(
            "[2026-01-02 12:34:56] Ошибка | ID 1001 | Service\nОшибка запуска\n", 60)) +
            "[2026-01-02 12:35:00] Ошибка | ID 1002 | Driver\nНет доступа",
            ["12:34:56", "1001 | Service", "Ошибка запуска", "12:35:00", "1002 | Driver", "Нет доступа"]);
        yield return new("build", string.Concat(Enumerable.Repeat("INFO compiling module\n", 300)) +
            "Build succeeded.\n0 Warning(s)\n0 Error(s)", ["Build succeeded.", "0 Warning(s)", "0 Error(s)"]);
        yield return new("failed", string.Concat(Enumerable.Repeat("src/a.cs(18): warning W1020\n", 210)) +
            "Build succeeded.\nsrc/б.cs(37): error E9021\n   at App.Main()\nExit code: 1",
            ["src/a.cs(18)", "W1020", "src/б.cs(37)", "E9021", "at App.Main()", "Exit code: 1"], true);
        yield return new("tests", string.Concat(Enumerable.Repeat("INFO running tests\n", 140)) +
            "Passed: 1145\nSkipped: 4\nFailed: 2\nExit code: 1", ["Passed: 1145", "Skipped: 4", "Failed: 2", "Exit code: 1"], true);
        yield return new("tail", string.Concat(Enumerable.Repeat("WARN C:/src/Проект.cs:25 retry\n", 510)) +
            "ERROR critical 8821 at src/end.cs:44", ["Проект.cs:25", "8821", "src/end.cs:44"], true);
        foreach (var limit in new[] { 4000, 12000, 16000, 24000, 32000, 48000 })
        {
            foreach (var n in new[] { limit - 1, limit, limit + 1 })
            {
                yield return new($"line-{n}", new string('z', n - 4) + "TAIL", ["TAIL"]);
            }
        }
    }

    private static async Task CompareLogsAsync(string root, string run, int samples, bool external)
    {
        var fixtures = Corpus().ToArray();
        File.WriteAllText(Path.Combine(run, "manifest.json"), JsonSerializer.Serialize(fixtures));
        using var rows = File.CreateText(Path.Combine(run, "logs.jsonl"));
        var variants = external ? new[] { "A", "B", "pipe", "log" } : ["A", "B"];
        var processes = new Dictionary<string, FastToolsProcess>(StringComparer.Ordinal);
        try
        {
            foreach (var variant in variants.Skip(2))
            {
                var work = Directory.CreateDirectory(Path.Combine(run, variant)).FullName;
                foreach (var config in new[] { "rtk", "rtk/config", ".config/rtk" })
                {
                    var folder = Directory.CreateDirectory(Path.Combine(work, config));
                    File.WriteAllText(Path.Combine(folder.FullName, "config.toml"),
                        "[tracking]\nenabled = false\n[telemetry]\nenabled = false\n");
                }
                var process = new FastToolsProcess(root, "rtk", work);
                processes.Add(variant, process);
                string[][] probes = [["--version"], [variant, "--help"], ["pipe", "-f", "dotnet"]];
                foreach (var flags in probes)
                {
                    var probe = await process.RunAsync(flags);
                    File.AppendAllText(Path.Combine(run, "probes.jsonl"), JsonSerializer.Serialize(new { flags, probe }) + "\n");
                }
            }

            foreach (var fixture in fixtures)
            {
                // На границах и коротких строках проверяется корректность. Частые сценарии идут парами.
                var repetitions = fixture.Id is "ids" or "events" or "tail" ? samples : 1;
                for (var pair = repetitions > 1 ? -3 : 0; pair < repetitions; pair++)
                {
                    for (var index = 0; index < variants.Length; index++)
                    {
                        var variant = variants[(index + pair + variants.Length * 2) % variants.Length];
                        var timer = Stopwatch.StartNew();
                        FastToolsProcess.Result? child = null;
                        if (processes.TryGetValue(variant, out var process))
                        {
                            child = await process.RunAsync(variant == "log" ? ["log"] : ["pipe", "-f", "log"], fixture.Input);
                        }

                        var output = child?.Output ?? (variant == "B" ? CountRepeats(fixture.Input) : fixture.Input);
                        var result = new ToolResult(!fixture.Failed, output);
                        var agent = Agent.FormatToolResult(result);
                        timer.Stop();
                        // Эталон предыдущей серии сохраняет отсечение по префиксу.
                        var chat = ChatToolPreview.FormatForApi(result);
                        var missing = fixture.Required.Where(fact => !agent.Contains(fact, StringComparison.Ordinal) ||
                            !chat.Contains(fact, StringComparison.Ordinal)).ToArray();
                        var row = new Row(fixture.Id, pair, variant, timer.Elapsed.TotalMilliseconds,
                            child?.CpuMs ?? 0, child?.PeakBytes ?? 0, Encoding.UTF8.GetByteCount(fixture.Input),
                            Encoding.UTF8.GetByteCount(agent), Encoding.UTF8.GetByteCount(chat),
                            child?.Exit ?? 0, missing, output != fixture.Input);
                        rows.WriteLine(JsonSerializer.Serialize(row));
                        if (pair == 0)
                        {
                            File.WriteAllText(Path.Combine(run, $"{fixture.Id}-{variant}.json"),
                                JsonSerializer.Serialize(new { agent, chat, error = child?.Error }));
                        }
                    }
                }
            }
        }
        finally
        {
            foreach (var process in processes.Values)
            {
                process.Dispose();
            }
        }
    }
}
