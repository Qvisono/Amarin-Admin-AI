using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Amarin.Core;
using Amarin.Tools;

namespace Amarin.AdminAI.Benchmarks;

internal static partial class FastToolsLab
{
    // Только дерево, созданное этим запуском. Путь к пользовательской папке и аргументы EXE не принимаются.
    private static async Task CompareSearchAsync(string root, string run, int samples, int size)
    {
        var work = Directory.CreateDirectory(Path.Combine(run, "work")).FullName;
        using var rg = new FastToolsProcess(root, "rg", work);
        using var fd = new FastToolsProcess(root, "fd", work);
        const string needle = "needle-1024";
        var timer = Stopwatch.StartNew();
        var (data, expected) = GenerateTree(run, size);
        File.WriteAllText(Path.Combine(run, "manifest.json"), JsonSerializer.Serialize(new
        {
            size, expected, generationMs = timer.Elapsed.TotalMilliseconds,
            fd = (await fd.RunAsync(["--version"])).Output, rg = (await rg.RunAsync(["--version"])).Output
        }));
        await MeasureSearchAsync(run, samples, data, expected, needle, rg, fd);
    }

    private static (string Data, List<string> Expected) GenerateTree(string run, int size)
    {
        const string needle = "needle-1024";
        var data = Directory.CreateDirectory(Path.Combine(run, "data")).FullName;
        var expected = new List<string>();
        for (var i = 0; i < size; i++)
        {
            var folder = Path.Combine(data, $"part {i / 500}", i % 2 == 0 ? "кириллица" : "src");
            Directory.CreateDirectory(folder);
            var match = i % Math.Max(1, size / 20) == 0 || i == size - 1;
            var path = Path.Combine(folder, $"-file-{i:D6}" + (match ? ".log" : ".txt"));
            File.WriteAllText(path, match ? "start\n" + needle + "\nend" : "other",
                i % 3 == 0 ? Encoding.Unicode : Encoding.UTF8);
            if (match)
            {
                expected.Add(Path.GetRelativePath(data, path));
            }
        }
        expected.Sort(StringComparer.Ordinal);
        return (data, expected);
    }

    private static async Task MeasureSearchAsync(string run, int samples, string data, List<string> expected,
        string needle, FastToolsProcess rg, FastToolsProcess fd)
    {
        var timer = new Stopwatch();
        var settings = new AppSettings { ContentSearchEnabled = true, ApprovalMode = ApprovalMode.ReadOnly };
        var search = new SearchContentTool(() => settings);
        var args = JsonSerializer.SerializeToElement(new { path = data, pattern = "*.log", text = needle, max_results = 50 });
        var query = new FileSearchQuery(data, "*.log", null, null, null, null, 200, 8);
        var baseline = FileSearch.Run(query, CancellationToken.None);
        var firstPage = baseline.Found.Select(f => Path.GetRelativePath(data, f.FullName)).ToArray();
        using var rows = File.CreateText(Path.Combine(run, "search.jsonl"));
        string[] variants = ["FileSearch", "fd", "ContentSearch", "rg", "preselected"];
        for (var pair = -3; pair < samples; pair++)
        {
            for (var i = 0; i < variants.Length; i++)
            {
                var variant = variants[(i + pair + variants.Length) % variants.Length];
                var found = new List<string>();
                FastToolsProcess.Result? child = null;
                string output;
                timer.Restart();
                if (variant is "fd" or "FileSearch")
                {
                    List<FileInfo> files;
                    if (variant == "fd")
                    {
                        child = await fd.RunAsync(["--hidden", "--no-ignore", "--color", "never", "--type", "f",
                            "--max-depth", "9", "--absolute-path", "--print0", "--ignore-case", "--glob", "*.log", data]);
                        files = child.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                            .Where(path => !SensitivePaths.IsSensitive(path, out _)).Select(path => new FileInfo(path)).ToList();
                    }
                    else
                    {
                        files = FileSearch.Run(query, CancellationToken.None).Found;
                    }
                    output = FileSearch.Format(files, false, query.MaxResults);
                    found.AddRange(files.Select(f => Path.GetRelativePath(data, f.FullName)));
                }
                else if (variant == "ContentSearch")
                {
                    var result = await search.ExecuteAsync(args);
                    output = result.Output;
                    if (result.Success && output.Contains("Incomplete: no", StringComparison.Ordinal))
                    {
                        var lines = output.Split('\n');
                        for (var line = 1; line + 1 < lines.Length; line++)
                        {
                            if (lines[line].EndsWith(":2", StringComparison.Ordinal) && lines[line + 1] == "> " + needle)
                            {
                                found.Add(lines[line][..^2]);
                            }
                        }
                    }
                }
                else
                {
                    // Подготовка списка файлов входит во время rg. Корпус ограничен 21 явным путём.
                    var allowed = FileSearch.Run(query, CancellationToken.None).Found;
                    if (allowed.Count is 0 or > 21 || allowed.Sum(f => f.FullName.Length) > 28_000)
                    {
                        throw new InvalidDataException("Unexpected file list");
                    }
                    var text = new StringBuilder();
                    if (variant == "rg")
                    {
                        child = await rg.RunAsync(["--no-config", "--json", "--fixed-strings", "--ignore-case",
                            "--", needle, .. allowed.Select(file => file.FullName)]);
                        foreach (var line in child.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                        {
                            using var json = JsonDocument.Parse(line);
                            var item = json.RootElement;
                            if (item.GetProperty("type").GetString() == "match")
                            {
                                var hit = item.GetProperty("data");
                                Append(JsonText(hit.GetProperty("path")), hit.GetProperty("line_number").GetInt32(),
                                    JsonText(hit.GetProperty("lines")).TrimEnd('\r', '\n'));
                            }
                        }
                    }
                    else
                    {
                        foreach (var file in allowed)
                        {
                            var lineNumber = 0;
                            foreach (var value in File.ReadLines(file.FullName))
                            {
                                lineNumber++;
                                if (value.Contains(needle, StringComparison.OrdinalIgnoreCase))
                                {
                                    Append(file.FullName, lineNumber, value);
                                }
                            }
                        }
                    }
                    output = $"Matching lines shown: {found.Count}. Incomplete: no.\n" + text;

                    void Append(string fullPath, int number, string value)
                    {
                        var path = Path.GetRelativePath(data, fullPath);
                        if (number == 2 && value == needle)
                        {
                            found.Add(path);
                        }
                        text.Append(path).Append(':').Append(number).Append("\n> ").Append(value).Append('\n');
                    }
                }

                var message = Agent.FormatToolResult(ToolResult.Ok(output));
                timer.Stop();
                var correct = (child is null || (child.Exit == 0 && child.Error.Length == 0)) &&
                              expected.SequenceEqual(found.Order(StringComparer.Ordinal));
                rows.WriteLine(JsonSerializer.Serialize(new
                {
                    variant, pair, ms = timer.Elapsed.TotalMilliseconds, correct, sameOrder = firstPage.SequenceEqual(found),
                    bytes = Encoding.UTF8.GetByteCount(message), child?.CpuMs, child?.PeakBytes
                }));
                if (!correct)
                {
                    throw new InvalidDataException($"Mismatch: {variant}, {found.Count}/{expected.Count} matches.");
                }
            }
        }
    }

    private static string JsonText(JsonElement value) =>
        value.TryGetProperty("text", out var text) ? text.GetString()! :
            Encoding.UTF8.GetString(value.GetProperty("bytes").GetBytesFromBase64());
}
