using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Amarin.Core;
using Amarin.Tools;

namespace Amarin.AdminAI.Benchmarks;

internal static partial class FastToolsLab
{
    // Только дерево этого запуска. В PowerShell уходит фиксированная программа и путь как данные.
    private static async Task ComparePowerShellAsync(string run, int samples, int size)
    {
        var clock = Stopwatch.StartNew();
        var (data, expected) = GenerateTree(run, size);
        var shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        File.WriteAllText(Path.Combine(run, "manifest.json"), JsonSerializer.Serialize(new
        {
            size, expected, generationMs = clock.Elapsed.TotalMilliseconds,
            shell = FileVersionInfo.GetVersionInfo(shell).FileVersion, pattern = "*.log", text = "needle-1024"
        }));
        var script = PowerShellHelper.WrapScript("""
            $ErrorActionPreference = 'Stop'
            $root = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('TREE'))
            $hits = [Text.StringBuilder]::new()
            $count = 0
            foreach ($path in [IO.Directory]::EnumerateFiles($root,'*.log',[IO.SearchOption]::AllDirectories)) {
                $number = 0
                foreach ($line in [IO.File]::ReadLines($path)) {
                    $number++
                    if ($line.IndexOf('needle-1024',[StringComparison]::OrdinalIgnoreCase) -ge 0) {
                        $count++
                        [void]$hits.AppendLine($path.Substring($root.Length+1)+':'+$number).AppendLine('> '+$line)
                    }
                }
            }
            [Console]::WriteLine("Matching lines shown: $count. Incomplete: no.")
            [Console]::Write($hits.ToString())
            """.Replace("TREE", Convert.ToBase64String(Encoding.UTF8.GetBytes(data)), StringComparison.Ordinal));
        var settings = new AppSettings { ContentSearchEnabled = true, ApprovalMode = ApprovalMode.ReadOnly };
        var search = new SearchContentTool(() => settings);
        var args = JsonSerializer.SerializeToElement(new { path = data, pattern = "*.log", text = "needle-1024", max_results = 50 });
        var order = Array.Empty<string>();
        using var rows = File.CreateText(Path.Combine(run, "search.jsonl"));
        for (var pair = -3; pair < samples; pair++)
        {
            for (var slot = 0; slot < 2; slot++)
            {
                var ps = (pair + slot) % 2 == 0;
                var variant = ps ? "PowerShell" : "ContentSearch";
                clock.Restart();
                var result = ps
                    ? await PowerShellProcessRunner.RunAsync(script, 30, CancellationToken.None, executable: shell)
                    : await search.ExecuteAsync(args);
                var message = Agent.FormatToolResult(result);
                clock.Stop();
                var lines = (ps ? PowerShellHelper.ExtractStdout(message) : message)
                    .ReplaceLineEndings("\n").TrimEnd().Split('\n');
                var found = new List<string>();
                for (var i = 1; i + 1 < lines.Length; i += 2)
                {
                    if (lines[i].EndsWith(":2", StringComparison.Ordinal) && lines[i + 1] == "> needle-1024")
                    {
                        found.Add(lines[i][..^2]);
                    }
                }
                var correct = result.Success && (!ps || (message.StartsWith("Exit code: 0", StringComparison.Ordinal) &&
                    !message.Contains("--- stderr ---", StringComparison.Ordinal))) &&
                    lines.Length == expected.Count * 2 + 1 && lines[0] == $"Matching lines shown: {expected.Count}. Incomplete: no." &&
                    expected.SequenceEqual(found.Order(StringComparer.Ordinal));
                if (order.Length == 0)
                {
                    order = found.ToArray();
                }
                rows.WriteLine(JsonSerializer.Serialize(new
                {
                    variant, pair, ms = clock.Elapsed.TotalMilliseconds, correct, sameOrder = order.SequenceEqual(found),
                    bytes = Encoding.UTF8.GetByteCount(message), PeakBytes = (long?)null
                }));
                if (!correct)
                {
                    throw new InvalidDataException($"Mismatch: {variant}, {found.Count}/{expected.Count} matches. " +
                        (result.Success ? "" : result.Output));
                }
            }
        }
    }
}
