using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Amarin.Core;
using Amarin.Tools;

namespace Amarin.AdminAI.Benchmarks;

internal static partial class FastToolsLab
{
    // Два разных запроса за ход. В каждом варианте новый контекст, одинаковый CSV и полный путь инструмента.
    private static async Task CompareCsvAsync(string run, int samples, bool useStore)
    {
        int[] sizes = [100, 10_000, 30_000];
        string[] values = ["Имя;А", "Б"];
        File.WriteAllText(Path.Combine(run, "manifest.json"), JsonSerializer.Serialize(new
        {
            sizes, calls = 2, useStore, CsvTurnCache.MaxBytes, CsvTurnCache.MaxCells
        }));
        // Отдельные настройки в каталоге прогона. Выполняем тот же Load, что в AppComposition.
        var stores = new Dictionary<bool, AppSettingsStore>();
        if (useStore)
        {
            foreach (var enabled in new[] { false, true })
            {
                var store = new AppSettingsStore(Path.Combine(run, enabled ? "on" : "off"));
                var profile = AppSettings.CreateDefault();
                profile.DisableCsvTurnCache = !enabled;
                store.Save(profile);
                if (store.Load().DisableCsvTurnCache == enabled)
                {
                    throw new InvalidDataException("CSV settings mismatch");
                }
                stores.Add(enabled, store);
            }
        }
        using var rows = File.CreateText(Path.Combine(run, "csv.jsonl"));
        foreach (var size in sizes)
        {
            var path = Path.Combine(run, $"amounts-{size}.csv");
            using (var stream = new StreamWriter(path, false, Encoding.UTF8))
            {
                stream.WriteLine("Name;Amount;Note");
                for (var i = 0; i < size; i++)
                {
                    stream.WriteLine(i % 2 == 0 ? "\"Имя;А\";\"1,5\";\"текст \"\"да\"\"\"" : "Б;2;");
                }
            }
            var args = values.Select(value => JsonSerializer.SerializeToElement(new
            {
                path,
                filter = new[] { new { column = "Name", op = "eq", value } },
                aggregate = new[] { new { column = "Amount", fn = "sum" } }
            })).ToArray();
            var length = new FileInfo(path).Length;
            var settings = new AppSettings { ApprovalMode = ApprovalMode.ReadOnly };
            for (var pair = -3; pair < samples; pair++)
            {
                var expected = new string?[2];
                for (var slot = 0; slot < 2; slot++)
                {
                    var enabled = (pair + slot) % 2 == 0;
                    var tool = new AnalyzeTableTool
                    {
                        CacheEnabled = () => useStore ? !stores[enabled].Load().DisableCsvTurnCache : enabled
                    };
                    using var scope = VeniceTurnScope.Push(new VeniceTurnContext { RequestedModelId = "test", ModelId = "test" });
                    for (var call = 0; call < args.Length; call++)
                    {
                        var start = Stopwatch.GetTimestamp();
                        var allocated = GC.GetTotalAllocatedBytes(precise: true);
                        var check = ToolGate.Check(tool.Name, args[call], settings);
                        if (check.Refusal is not null)
                        {
                            throw new InvalidDataException("Gate refused the fixture");
                        }
                        var result = await tool.ExecuteAsync(check.Arguments);
                        var message = ChatToolPreview.FormatCallForApi(tool.Name, result);
                        var allocation = GC.GetTotalAllocatedBytes(precise: true) - allocated;
                        var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                        expected[call] ??= message;
                        var sum = call == 0 ? size * 3 / 4 : size;
                        var correct = result.Success && message == expected[call] &&
                            message.Contains($"| {sum} |", StringComparison.Ordinal) &&
                            message.Contains($"{size / 2} of {size} rows matched", StringComparison.Ordinal);
                        var output = Encoding.UTF8.GetBytes(message);
                        rows.WriteLine(JsonSerializer.Serialize(new { size, length, pair, enabled, call, ms,
                            allocation, correct, bytes = output.Length, sha256 = Convert.ToHexString(SHA256.HashData(output)) }));
                        if (!correct)
                        {
                            throw new InvalidDataException($"CSV {size}/{call}: {message}");
                        }
                    }
                }
            }
        }
    }
}
