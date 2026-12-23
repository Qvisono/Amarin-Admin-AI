using System.Text;
using System.Text.Json;
using Amarin.Core;
using Amarin.Tools;

namespace Amarin.AdminAI.Tests;

public sealed class CsvTurnCacheTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("amarin-csv-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static VeniceTurnContext Turn() => new() { ModelId = "test", RequestedModelId = "test" };

    private DocumentSource Write(string name = "sales.csv")
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, "Name;Amount;Note\n\"А;Б\";\"1,5\";\"текст \"\"да\"\"\"\nЮг;2;\n", Encoding.UTF8);
        return DocumentSource.File(path);
    }

    private static JsonElement Query(string path) => JsonSerializer.SerializeToElement(new
    {
        path,
        aggregate = new[] { new { column = "Amount", fn = "sum" } }
    });

    [Fact]
    public async Task Same_path_size_and_time_do_not_hide_a_rewrite_or_a_lost_read_permission()
    {
        var source = Write();
        var originalTime = File.GetLastWriteTimeUtc(source.Path);
        var turn = Turn();
        using var scope = VeniceTurnScope.Push(turn);
        var tool = new AnalyzeTableTool();
        var args = Query(source.Path);
        var first = await tool.ExecuteAsync(args);
        Assert.True(first.Success, first.Output);
        var table = turn.CsvTables.Load(source, null, default);
        Assert.Same(table, turn.CsvTables.Load(source, null, default));
        Assert.Equal("1,5", table.Rows[0][1]);

        File.WriteAllText(source.Path, File.ReadAllText(source.Path).Replace("1,5", "8,5", StringComparison.Ordinal), Encoding.UTF8);
        File.SetLastWriteTimeUtc(source.Path, originalTime);
        var changed = await tool.ExecuteAsync(args);
        Assert.True(changed.Success);
        Assert.NotEqual(first.Output, changed.Output);
        Assert.Equal("8,5", turn.CsvTables.Load(source, null, default).Rows[0][1]);

        using (File.Open(source.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var denied = await tool.ExecuteAsync(args);
            Assert.False(denied.Success);
            Assert.DoesNotContain("8,5", denied.Output);
        }
        Assert.Equal(changed, await tool.ExecuteAsync(args));
        File.Delete(source.Path);
        Assert.False((await tool.ExecuteAsync(args)).Success);
    }

    [Fact]
    public async Task Cached_table_is_scoped_to_turn_and_every_query_is_recomputed()
    {
        var source = Write();
        var turn = Turn();
        var tool = new AnalyzeTableTool();
        var query = Query(source.Path);
        var chart = JsonSerializer.SerializeToElement(new
        {
            path = source.Path,
            group_by = new[] { "Name" },
            aggregate = new[] { new { column = "Amount", fn = "sum" } },
            chart = new { type = "bar", title = "Регионы" }
        });
        var baseline = await Task.WhenAll(tool.ExecuteAsync(query), tool.ExecuteAsync(chart));
        Assert.All(baseline, item => Assert.True(item.Success, item.Output));
        Assert.Contains("chart", baseline[1].Output);
        TableData original;
        using (VeniceTurnScope.Push(turn))
        {
            original = turn.CsvTables.Load(source, null, default);
            var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(i => tool.ExecuteAsync(i % 2 == 0 ? query : chart)));
            for (var i = 0; i < results.Length; i++)
            {
                Assert.Equal(baseline[i % 2], results[i]);
            }
            Assert.Same(original, turn.CsvTables.Load(source, null, default));
            using (VeniceTurnScope.Suppress())
            {
                Assert.Null(VeniceTurnScope.Current);
            }
            var other = Turn();
            using (VeniceTurnScope.Push(other))
            {
                Assert.NotSame(original, other.CsvTables.Load(source, null, default));
            }
            Assert.Same(original, turn.CsvTables.Load(source, null, default));
        }
        var after = turn.CsvTables.Load(source, null, default);
        Assert.NotSame(original, after);
        Assert.NotSame(after, turn.CsvTables.Load(source, null, default));
    }

    [Fact]
    public async Task Cache_never_grants_access_and_live_opt_out_evicts_the_previous_table()
    {
        var source = Write();
        var turn = Turn();
        using var scope = VeniceTurnScope.Push(turn);
        var enabled = true;
        var tool = new AnalyzeTableTool { CacheEnabled = () => enabled };
        var first = turn.CsvTables.Load(source, null, default);
        var args = Query(source.Path);
        Assert.True((await tool.ExecuteAsync(args)).Success);
        Assert.Same(first, turn.CsvTables.Load(source, null, default));
        enabled = false;
        Assert.True((await tool.ExecuteAsync(args)).Success);
        Assert.NotSame(first, turn.CsvTables.Load(source, null, default));
        enabled = true;
        Directory.CreateDirectory(Path.Combine(_root, ".ssh"));
        var secret = Write(Path.Combine(".ssh", "sales.csv"));
        Assert.False((await tool.ExecuteAsync(Query(secret.Path))).Success);
        Assert.NotNull(ToolGate.Check("analyze_table", args, new AppSettings { DisabledTools = ["analyze_table"] }).Refusal);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tool.ExecuteAsync(args, cts.Token));
    }

    [Fact]
    public void Snapshot_matches_the_excel_parser_for_mixed_cells_encodings_and_ragged_rows()
    {
        var source = Write();
        string[] fields = ["", " ", " \t ", "Я", "😀", "007", "1,5", "00.03", " = 2+3 ", "false",
            " TrUe ", " 12% ", "2026-01-03", "2024-02-29 12:45", "= ", " 1 200,50 ", "a;b", "ц\"я", "\""];
        var random = new Random(20261221);
        foreach (var encoding in new[] { Encoding.UTF8, Encoding.Unicode, Encoding.BigEndianUnicode, new UTF8Encoding(false) })
        {
            foreach (var separator in new[] { ';', ',', '\t' })
            {
                var csv = new StringBuilder("\r\nName").Append(separator).Append(separator).Append("Value\r");
                for (var i = 0; i < 180; i++)
                {
                    var width = i == 179 ? 31 : random.Next(1, 10);
                    for (var column = 0; column < width; column++)
                    {
                        if (column > 0)
                        {
                            csv.Append(separator);
                        }
                        var field = fields[random.Next(fields.Length)];
                        csv.Append('"').Append(field.Replace("\"", "\"\"", StringComparison.Ordinal)).Append('"');
                    }
                    csv.Append(i % 2 == 0 ? "\r\n" : "\n");
                }
                File.WriteAllText(source.Path, csv.ToString(), encoding);
                var expected = TableQuery.Load(source, null);
                var cache = new CsvTurnCache();
                var actual = cache.Load(source, null, default);
                Assert.Same(actual, cache.Load(source, null, default));
                Assert.Equal(expected.Header, actual.Header);
                Assert.Equal(31, actual.Header.Count);
                Assert.Equal(expected.Rows.Count, actual.Rows.Count);
                for (var i = 0; i < actual.Rows.Count; i++)
                {
                    Assert.Equal(expected.Rows[i], actual.Rows[i]);
                    Assert.Equal(expected.Rows[i][30], actual.Rows[i][30]);
                }
            }
        }
    }

    [Theory]
    [InlineData("\r\n\n")]
    [InlineData(" ; ; \n;;\n")]
    [InlineData("a;b\n\0;2")]
    public async Task Rejected_replacement_never_returns_the_previous_table(string invalid)
    {
        var source = Write();
        var args = Query(source.Path);
        using var scope = VeniceTurnScope.Push(Turn());
        var tool = new AnalyzeTableTool();
        Assert.True((await tool.ExecuteAsync(args)).Success);
        File.WriteAllText(source.Path, invalid, Encoding.UTF8);
        var actual = await tool.ExecuteAsync(args);
        Assert.False(actual.Success);
        var baseline = new AnalyzeTableTool { CacheEnabled = () => false };
        Assert.Equal(await baseline.ExecuteAsync(args), actual);
    }

    [Fact]
    public void Wide_last_row_counts_against_the_limit_even_with_virtual_padding()
    {
        var source = Write();
        File.WriteAllText(source.Path, "Key;Value\n" + string.Concat(Enumerable.Repeat("x\n", 400)) +
            new string(';', 400) + "last\n");
        var cache = new CsvTurnCache();
        var table = cache.Load(source, null, default);
        Assert.Equal(401, table.Header.Count);
        Assert.Equal("", table.Rows[0][400]);
        Assert.Equal("last", table.Rows[^1][400]);
        Assert.NotSame(table, cache.Load(source, null, default));
    }

    [Fact]
    public void Only_one_bounded_disk_csv_is_retained()
    {
        var cache = new CsvTurnCache();
        var csv = Write();
        var first = cache.Load(csv, null, default);
        var other = Write("other.csv");
        Assert.NotSame(first, cache.Load(other, null, default));
        Assert.NotSame(first, cache.Load(csv, null, default));
        var memory = new DocumentSource(csv.Path, File.ReadAllBytes(csv.Path));
        var tsv = Write("other.tsv");
        foreach (var source in new[] { memory, tsv })
        {
            Assert.NotSame(cache.Load(source, null, default), cache.Load(source, null, default));
        }

        File.WriteAllText(csv.Path, "a,b\n" + string.Concat(Enumerable.Repeat("x,y\n", 60_001)));
        Assert.NotSame(cache.Load(csv, null, default), cache.Load(csv, null, default));
        File.WriteAllText(csv.Path, "col\n" + new string('x', CsvTurnCache.MaxBytes + 1));
        Assert.NotSame(cache.Load(csv, null, default), cache.Load(csv, null, default));
    }
}
