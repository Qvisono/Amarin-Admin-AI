namespace Amarin.Core;

/// <summary>Одна разобранная таблица на ход. Не хранит ответы или право доступа к файлу.</summary>
internal sealed class CsvTurnCache
{
    internal const int MaxBytes = 2 * 1024 * 1024;
    internal const int MaxCells = 120_000;
    private const int MaxRetained = 12 * 1024 * 1024;
    private readonly Lock _gate = new();
    private Saved? _saved;
    private bool _closed;
    private long _generation;

    private sealed record Saved(string Path, byte[] Bytes, TableData Table);

    internal TableData Load(DocumentSource source, string? sheet, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (source.InMemory || !string.Equals(Path.GetExtension(source.Path), ".csv", StringComparison.OrdinalIgnoreCase))
        {
            return TableQuery.Load(source, sheet);
        }

        long generation;
        lock (_gate)
        {
            generation = _generation;
        }

        // Разрешения и содержимое могли измениться даже без изменения размера и даты.
        // В том числе при попадании открываем файл заново. Читаем и разбираем один снимок.
        byte[] bytes;
        try
        {
            using var stream = File.OpenRead(source.Path);
            var length = stream.Length;
            if (length is <= 0 or > MaxBytes)
            {
                Forget();
                return TableQuery.Load(source, sheet);
            }
            bytes = new byte[(int)length];
            stream.ReadExactly(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Forget();
            throw;
        }

        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_saved is { } hit && hit.Path == source.Path && bytes.AsSpan().SequenceEqual(hit.Bytes))
            {
                return hit.Table;
            }
            _saved = null;
        }

        // Не блокируем другие вызовы и завершение хода на время разбора.
        var table = TableQuery.LoadCsvSnapshot(source.Path, bytes, token);
        token.ThrowIfCancellationRequested();
        if (Fits(table, bytes.Length))
        {
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (!_closed && generation == _generation)
                {
                    _saved = new Saved(source.Path, bytes, table);
                }
            }
        }
        return table;
    }

    private static bool Fits(TableData table, int length)
    {
        // TableQuery выравнивает все строки по ширине заголовка. Учитываем даже
        // пустые ячейки, буфер и до двух байтов UTF-16 на входной байт без повторного обхода.
        var rows = table.Rows.Count + 1L;
        var cells = rows * table.Header.Count;
        return cells <= MaxCells && 3L * length + 96L * rows + 64L * cells <= MaxRetained;
    }

    internal void Forget()
    {
        lock (_gate)
        {
            _generation++;
            _saved = null;
        }
    }

    internal void Close()
    {
        lock (_gate)
        {
            _closed = true;
            _saved = null;
        }
    }
}
