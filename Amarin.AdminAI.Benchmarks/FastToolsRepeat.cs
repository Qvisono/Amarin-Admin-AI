using System.Diagnostics;
using System.IO.Enumeration;
using System.Text;
using System.Text.Json;
using Amarin.Core;
using Amarin.Tools;

namespace Amarin.AdminAI.Benchmarks;

internal static partial class FastToolsLab
{
    // Оценка верхней границы выгоды на неизменном наборе. Имена в памяти не являются разрешением на чтение.
    private static void CompareRepeatedRequests(string run, int samples)
    {
        const int size = 10_000;
        var (data, expected) = GenerateTree(run, size);
        var query = new FileSearchQuery(data, "*.log", null, null, null, null, 200, 8);
        var csv = Path.Combine(run, "amounts.csv");
        using (var stream = new StreamWriter(csv, false, Encoding.UTF8))
        {
            stream.WriteLine("Name;Amount;Note");
            for (var i = 0; i < size; i++)
            {
                stream.WriteLine(i % 2 == 0 ? "\"Имя;А\";\"1,5\";\"текст \"\"да\"\"\"" : "Б;2;");
            }
        }
        var request = new TableRequest([new("Name", "eq", "Имя;А")], [], [new("Amount", "sum")], [], [], 10, false);
        var names = Index();
        var parsed = Load();
        var variants = new Dictionary<string, string[]>
        {
            ["names"] = ["net", "cold", "warm"],
            ["csv"] = ["net", "warm"]
        };
        File.WriteAllText(Path.Combine(run, "manifest.json"), JsonSerializer.Serialize(new
        {
            size, expected, variants, csvBytes = new FileInfo(csv).Length, csvSum = 7500,
            nameChars = names.Sum(name => name.Length)
        }));
        using var rows = File.CreateText(Path.Combine(run, "observations.jsonl"));
        foreach (var (scenario, order) in variants)
        {
            for (var pair = -3; pair < samples; pair++)
            {
                for (var slot = 0; slot < order.Length; slot++)
                {
                    var variant = order[(slot + pair + 3) % order.Length];
                    var start = Stopwatch.GetTimestamp();
                    var allocated = GC.GetAllocatedBytesForCurrentThread();
                    long actual;
                    if (scenario == "names")
                    {
                        var found = variant == "net" ? FileSearch.Run(query, default).Found : FromIndex(variant == "cold" ? Index() : names);
                        var paths = found.Select(item => Path.GetRelativePath(data, item.FullName)).Order(StringComparer.Ordinal);
                        actual = paths.SequenceEqual(expected) ? found.Count : -1;
                    }
                    else
                    {
                        var result = TableQuery.Run(variant == "net" ? Load() : parsed, request);
                        actual = result.Total == size && result.Matched == size / 2 && result.Rows.Count == 1 &&
                            TableQuery.TryNumber(result.Rows[0][0], out var total) && total == 7500 ? 7500 : -1;
                    }
                    var allocation = GC.GetAllocatedBytesForCurrentThread() - allocated;
                    var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    if (actual < 0)
                    {
                        throw new InvalidDataException(scenario);
                    }
                    rows.WriteLine(JsonSerializer.Serialize(new { scenario, pair, variant, ms, actual, allocation }));
                }
            }
        }
        // Контроль устаревания. Новый файл должен обнаружиться при обходе и отсутствовать в снимке.
        File.WriteAllText(Path.Combine(data, "added.log"), "new");
        if (FromIndex(names).Count != expected.Count || FileSearch.Run(query, default).Found.Count != expected.Count + 1)
        {
            throw new InvalidDataException("Staleness check failed.");
        }
        File.WriteAllText(Path.Combine(run, "stale.json"), """{"snapshot":21,"fresh":22}""");

        string[] Index() => Directory.GetFiles(data, "*", SearchOption.AllDirectories);
        TableData Load() => TableQuery.Load(DocumentSource.File(csv), null);
        static List<FileInfo> FromIndex(string[] files) =>
            files.Where(file => FileSystemName.MatchesSimpleExpression("*.log", Path.GetFileName(file)) &&
                !SensitivePaths.IsSensitive(file, out _)).Select(file => new FileInfo(file))
                .Where(info => info.Exists && info.Length >= 0 && info.LastWriteTime != default).ToList();
    }
}
