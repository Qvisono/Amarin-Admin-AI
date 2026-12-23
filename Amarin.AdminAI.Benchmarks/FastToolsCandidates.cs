using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Amarin.Core;
using Amarin.Tools;

namespace Amarin.AdminAI.Benchmarks;

internal static partial class FastToolsLab
{
    private static async Task CompareCandidatesAsync(string root, string run, int samples)
    {
        var bin = Path.Combine(root, "cli");
        var work = Directory.CreateDirectory(Path.Combine(run, "work")).FullName;
        var versions = new Dictionary<string, string>();
        var processes = new Dictionary<string, FastToolsProcess>();
        try
        {
            foreach (var name in new[] { "diskus", "dust", "dua", "jaq", "hyperfine" })
            {
                var cli = new FastToolsProcess(bin, name, work);
                processes.Add(name, cli);
                versions[name] = (await cli.RunAsync(["--version"])).Output.Trim();
            }

            var data = Directory.CreateDirectory(Path.Combine(run, "sizes")).FullName;
            long bytes = 0;
            for (var i = 0; i < 1000; i++)
            {
                var dir = Directory.CreateDirectory(Path.Combine(data, $"часть {i / 100}"));
                var length = 128 + i * 19 % 2048;
                File.WriteAllBytes(Path.Combine(dir.FullName, $"{i}.bin"), new byte[length]);
                bytes += length;
            }
            var json = Path.Combine(run, "values.json");
            var items = Enumerable.Range(0, 10000).Select(i => new { id = i, ok = i % 3 == 0, text = "путь" }).ToArray();
            File.WriteAllBytes(json, JsonSerializer.SerializeToUtf8Bytes(items));
            var sum = items.Where(row => row.ok).Sum(row => row.id);
            var variants = new Dictionary<string, string[]>
            {
                ["size"] = ["net", "diskus", "dust", "dua"],
                ["json"] = ["net", "jaq"]
            };
            File.WriteAllText(Path.Combine(run, "manifest.json"), JsonSerializer.Serialize(new { versions, bytes, sum, variants }));
            using var rows = File.CreateText(Path.Combine(run, "observations.jsonl"));
            foreach (var (scenario, order) in variants)
            {
                for (var pair = -3; pair < samples; pair++)
                {
                    for (var index = 0; index < order.Length; index++)
                    {
                        var variant = order[(index + pair + 3) % order.Length];
                        FastToolsProcess.Result? child = null;
                        long actual;
                        var timer = Stopwatch.StartNew();
                        if (variant == "net" && scenario == "size")
                        {
                            actual = DiskSpaceTool.DirSizeBytes(data, 15000) ?? -1;
                        }
                        else if (variant == "net")
                        {
                            using var document = JsonDocument.Parse(File.ReadAllBytes(json));
                            actual = document.RootElement.EnumerateArray().Where(item => item.GetProperty("ok").GetBoolean())
                                .Sum(item => item.GetProperty("id").GetInt64());
                        }
                        else
                        {
                            string[] args = variant switch
                            {
                                "diskus" => ["--verbose", "--directories", "excluded", data],
                                "dua" => ["aggregate", "--apparent-size", "--count-hard-links", "--format", "bytes", data],
                                // Без фильтра dust добавляет размер самих каталогов к файлам.
                                "dust" => ["-s", "-j", "-o", "b", "-d", "0", "-e", @"\.bin$", data],
                                "jaq" => ["-c", "[.[] | select(.ok) | .id] | add", json],
                                _ => throw new InvalidOperationException()
                            };
                            child = await processes[variant].RunAsync(args);
                            if (child.Exit != 0 || !string.IsNullOrWhiteSpace(child.Error))
                            {
                                throw new InvalidDataException($"{variant} exit {child.Exit}: {child.Error}");
                            }
                            var value = child.Output.Trim();
                            if (variant == "dust")
                            {
                                using var tree = JsonDocument.Parse(value);
                                value = tree.RootElement.GetProperty("size").GetString()!.TrimEnd('B');
                            }
                            if (variant == "dua")
                            {
                                var last = value.Split('\n')[^1].Trim();
                                if (!last.EndsWith(" b total", StringComparison.Ordinal))
                                {
                                    throw new InvalidDataException("Missing dua total");
                                }
                                value = last.Split(' ')[0];
                            }
                            actual = long.Parse(value, CultureInfo.InvariantCulture);
                        }
                        timer.Stop();
                        var expected = scenario == "size" ? bytes : sum;
                        if (actual != expected)
                        {
                            throw new InvalidDataException($"{variant}: {actual} instead of {expected}");
                        }
                        rows.WriteLine(JsonSerializer.Serialize(new { scenario, pair, variant, ms = timer.Elapsed.TotalMilliseconds,
                            actual, expected, child?.PeakBytes }));
                    }
                }
            }

            // Фиксированная команда без оболочки. Копия уже проверенного файла снова проверяется и удерживается.
            File.Copy(Path.Combine(bin, "diskus.exe"), Path.Combine(work, "diskus.exe"));
            using var trusted = new FastToolsProcess(work, "diskus", work);
            var check = await processes["hyperfine"].RunAsync(["--shell=none", "--runs", "20", "--warmup", "3",
                "--export-json", "hyperfine.json", "./diskus.exe --directories excluded ../sizes"]);
            if (check.Exit != 0 || !File.Exists(Path.Combine(work, "hyperfine.json")))
            {
                throw new InvalidDataException(check.Error);
            }
            File.Copy(Path.Combine(work, "hyperfine.json"), Path.Combine(run, "hyperfine.json"));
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
