using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Amarin.Core;

public enum ScheduleKind
{
    Daily,
    Weekly,
    EveryHours,
    AtStartup
}

public enum ScheduleStatus
{
    Unknown,
    Ok,
    Attention,
    Problem,
    Failed
}

public sealed class ScheduledJob
{
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public string Prompt { get; set; } = "";

    public ScheduleKind Kind { get; set; } = ScheduleKind.Daily;

    public string Time { get; set; } = "09:00";

    public List<DayOfWeek> Days { get; set; } = [DayOfWeek.Monday];

    public int EveryHours { get; set; } = 6;

    public bool Enabled { get; set; } = true;

    public DateTime Created { get; set; }

    public DateTime? LastRun { get; set; }

    public ScheduleStatus? LastStatus { get; set; }

    public string? LastChatId { get; set; }

    /// <summary>Потолок цены одного прогона в долларах; null — без потолка.</summary>
    public decimal? MaxCostUsd { get; set; }

    /// <summary>
    /// Может ли прогон управлять компьютером мышью (1.36.0). С ней пишет только мышь, остальное
    /// по-прежнему только читает; действует лишь при верной печати (<see cref="ComputerSeal"/>) и
    /// включённом управлении в «Безопасности».
    /// </summary>
    public bool Computer { get; set; }

    public string? ComputerSeal { get; set; }
}

/// <summary>
/// Сроки задач. Чистые функции от «сейчас»: часы подменяются в тестах, а не ждутся.
/// </summary>
/// <remarks>
/// Задача с пропущенными сроками (компьютер был выключен) запускается <b>один</b> раз: срок
/// считается наступившим, если последний плановый момент позже последнего прогона, — сколько
/// бы моментов ни прошло с тех пор. Новая задача отсчитывается от создания, а не от начала
/// времён: иначе созданная в полдень «ежедневно в 9:00» запустилась бы тут же.
/// </remarks>
internal static class ScheduleClock
{
    public static TimeSpan TimeOfDay(ScheduledJob job) =>
        TimeSpan.TryParseExact(job.Time?.Trim(), @"h\:mm", CultureInfo.InvariantCulture, out var time) &&
        time >= TimeSpan.Zero && time < TimeSpan.FromDays(1)
            ? time
            : new TimeSpan(9, 0, 0);

    public static int Hours(ScheduledJob job) => Math.Clamp(job.EveryHours, 1, 24 * 7);

    /// <summary>Последний плановый момент не позже <paramref name="now"/>; null — таких нет.</summary>
    public static DateTime? LastOccurrence(ScheduledJob job, DateTime now) => job.Kind switch
    {
        ScheduleKind.Daily => RecurrenceMath.LastOccurrence(TimeOfDay(job), null, now),
        ScheduleKind.Weekly => RecurrenceMath.LastOccurrence(TimeOfDay(job), job.Days ?? [], now),
        _ => null
    };

    public static bool IsDue(ScheduledJob job, DateTime now, DateTime appStartedAt)
    {
        if (!job.Enabled || string.IsNullOrWhiteSpace(job.Prompt))
        {
            return false;
        }

        var baseline = job.LastRun ?? job.Created;
        return job.Kind switch
        {
            ScheduleKind.AtStartup => (job.LastRun ?? DateTime.MinValue) < appStartedAt,
            ScheduleKind.EveryHours => now - baseline >= TimeSpan.FromHours(Hours(job)),
            _ => LastOccurrence(job, now) is { } occurrence && occurrence > baseline
        };
    }

    /// <summary>Следующий плановый момент — для подписи в списке; null — при следующем запуске программы.</summary>
    public static DateTime? Next(ScheduledJob job, DateTime now)
    {
        switch (job.Kind)
        {
            case ScheduleKind.EveryHours:
            {
                var next = (job.LastRun ?? job.Created).AddHours(Hours(job));
                return next < now ? now : next;
            }

            case ScheduleKind.Daily:
                return RecurrenceMath.NextOccurrence(TimeOfDay(job), null, now);

            case ScheduleKind.Weekly:
                return RecurrenceMath.NextOccurrence(TimeOfDay(job), job.Days ?? [], now);

            default:
                return null;
        }
    }
}

internal static partial class ScheduleReport
{
    public const string Rule = """

        This task runs on a schedule with nobody watching. Only read and inspect: nothing on this PC may be changed.
        End the report with one last line exactly in this form: STATUS: OK, STATUS: ATTENTION or STATUS: PROBLEM.
        OK means nothing needs the user; ATTENTION means something is worth a look; PROBLEM means something is wrong.
        """;

    /// <summary>
    /// Правило прогона, которому человек разрешил мышь (1.36.0): окна программ — через
    /// <c>computer</c>, всё прочее по-прежнему только читает. Той же строкой статуса.
    /// </summary>
    public const string ComputerRule = """

        This task runs on a schedule with nobody watching. When the task needs program windows, do that work with
        the computer tool. Every other tool may only read and inspect, and nothing else on this PC may be changed.
        End the report with one last line exactly in this form: STATUS: OK, STATUS: ATTENTION or STATUS: PROBLEM.
        OK means nothing needs the user; ATTENTION means something is worth a look; PROBLEM means something is wrong.
        """;

    public static ScheduleStatus Parse(string? report)
    {
        if (string.IsNullOrWhiteSpace(report))
        {
            return ScheduleStatus.Unknown;
        }

        var matches = StatusLine().Matches(report);
        if (matches.Count == 0)
        {
            return ScheduleStatus.Unknown;
        }

        return matches[^1].Groups[1].Value.ToUpperInvariant() switch
        {
            "OK" => ScheduleStatus.Ok,
            "ATTENTION" => ScheduleStatus.Attention,
            "PROBLEM" => ScheduleStatus.Problem,
            _ => ScheduleStatus.Unknown
        };
    }

    public static string Strip(string? report) =>
        StatusLine().Replace(report ?? "", "").TrimEnd();

    /// <summary>Нужно ли звать человека: находки или сбой.</summary>
    public static bool Notable(ScheduleStatus status) =>
        status is ScheduleStatus.Attention or ScheduleStatus.Problem or ScheduleStatus.Failed;

    [GeneratedRegex(@"^[ \t*_`]*STATUS:\s*(OK|ATTENTION|PROBLEM)\b[^\r\n]*$",
        RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex StatusLine();
}

public sealed record ScheduleRunEntry(
    DateTime Time,
    string JobId,
    string Name,
    ScheduleStatus Status,
    decimal CostUsd,
    string? ChatId,
    string? Error = null);

/// <summary>
/// Задачи профиля (<c>schedule.json</c>) и журнал их прогонов (<c>schedule-runs.jsonl</c>).
/// </summary>
internal sealed class ScheduleBook
{
    internal const string FileName = "schedule.json";
    internal const string LogName = "schedule-runs.jsonl";

    private readonly Lock _gate = new();
    // У одного и того же пути может быть уже другая очередь после импорта или возврата
    // к профилю. Сравнение по ссылке отличает её от ожидавших в старой очереди заданий.
    internal sealed class Binding(string root)
    {
        public string Root { get; } = root;
    }

    private Binding _binding;

    public ScheduleBook(string root) => _binding = new Binding(root);

    public void UseRoot(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        lock (_gate)
        {
            _binding = new Binding(root);
        }
    }

    internal Binding Current
    {
        get
        {
            lock (_gate)
            {
                return _binding;
            }
        }
    }

    /// <summary>Все задачи. Нет файла или он битый — пусто; никогда не бросает.</summary>
    public List<ScheduledJob> Load() => LoadFrom(Current.Root);

    public bool Save(IReadOnlyList<ScheduledJob> jobs)
    {
        lock (_gate)
        {
            return SaveTo(_binding.Root, jobs);
        }
    }

    public bool Update(string id, Action<ScheduledJob> change)
    {
        lock (_gate)
        {
            var jobs = LoadFrom(_binding.Root);
            var job = jobs.FirstOrDefault(item => item.Id == id);
            if (job is null)
            {
                return false;
            }

            change(job);
            return SaveTo(_binding.Root, jobs);
        }
    }

    /// <summary>Редактор не должен затереть отметку о прогоне, начавшемся, пока он был открыт.</summary>
    public bool SaveJob(ScheduledJob job, bool creating)
    {
        lock (_gate)
        {
            if (ReadJobs(_binding.Root) is not { } jobs)
            {
                return false;
            }

            var index = jobs.FindIndex(item => item.Id == job.Id);
            if (creating != (index < 0))
            {
                return false;
            }

            if (index >= 0)
            {
                var stored = jobs[index];
                job.LastRun = stored.LastRun;
                job.LastStatus = stored.LastStatus;
                job.LastChatId = stored.LastChatId;
                jobs[index] = job;
            }
            else
            {
                jobs.Add(job);
            }

            return SaveTo(_binding.Root, jobs);
        }
    }

    public bool Delete(string id)
    {
        lock (_gate)
        {
            var jobs = LoadFrom(_binding.Root);
            return jobs.RemoveAll(item => item.Id == id) > 0 && SaveTo(_binding.Root, jobs);
        }
    }

    internal ScheduledJob? TryStart(Binding binding, string id, DateTime now, DateTime? autoStartedAt, out bool saveFailed)
    {
        lock (_gate)
        {
            saveFailed = false;
            if (_binding != binding)
            {
                return null;
            }

            var jobs = LoadFrom(binding.Root);
            var job = jobs.FirstOrDefault(item => item.Id == id);
            if (job is null || string.IsNullOrWhiteSpace(job.Prompt) ||
                (autoStartedAt is { } startup && !ScheduleClock.IsDue(job, now, startup)))
            {
                return null;
            }

            job.LastRun = now;
            saveFailed = !SaveTo(binding.Root, jobs);
            return saveFailed ? null : job;
        }
    }

    internal void Finish(Binding binding, ScheduleRunEntry entry)
    {
        lock (_gate)
        {
            // Не переносим результат в другую папку даже при совпадении id задачи.
            var jobs = LoadFrom(binding.Root);
            if (jobs.FirstOrDefault(job => job.Id == entry.JobId && job.LastRun == entry.Time) is { } stored)
            {
                stored.LastStatus = entry.Status;
                stored.LastChatId = entry.ChatId ?? stored.LastChatId;
                SaveTo(binding.Root, jobs);
            }

            AppendTo(binding.Root, entry);
        }
    }

    private static List<ScheduledJob> LoadFrom(string root) => ReadJobs(root) ?? [];

    private static List<ScheduledJob>? ReadJobs(string root)
    {
        var path = Path.Combine(root, FileName);
        try
        {
            var jobs = JsonSerializer.Deserialize<List<ScheduledJob>>(File.ReadAllText(path), AppJson.Options);
            return jobs?.Where(job => job is not null && !string.IsNullOrWhiteSpace(job.Id)).ToList();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static bool SaveTo(string root, IReadOnlyList<ScheduledJob> jobs)
    {
        try
        {
            AppDataFile.WriteAtomic(Path.Combine(root, FileName), JsonSerializer.Serialize(jobs, AppJson.Options));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void Append(ScheduleRunEntry entry)
    {
        lock (_gate)
        {
            AppendTo(_binding.Root, entry);
        }
    }

    private static void AppendTo(string root, ScheduleRunEntry entry)
    {
        try
        {
            File.AppendAllText(Path.Combine(root, LogName),
                JsonSerializer.Serialize(entry, CompactJson) + Environment.NewLine);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Журнал прогонов — справка: без строки в нём прогон всё равно лежит чатом.
        }
    }

    /// <summary>Последние прогоны, новые первыми. Битые строки пропускаются.</summary>
    public List<ScheduleRunEntry> Recent(int count)
    {
        var path = Path.Combine(Current.Root, LogName);
        var entries = new List<ScheduleRunEntry>();
        try
        {
            if (!File.Exists(path))
            {
                return entries;
            }

            foreach (var line in File.ReadLines(path).Reverse().Take(count * 2))
            {
                try
                {
                    if (JsonSerializer.Deserialize<ScheduleRunEntry>(line, CompactJson) is { } entry)
                    {
                        entries.Add(entry);
                    }
                }
                catch (JsonException)
                {
                }

                if (entries.Count >= count)
                {
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return entries;
    }

    /// <summary>
    /// Дописывает в журнал прогоны из архива данных, которых в нём ещё нет.
    /// </summary>
    /// <remarks>
    /// Журнал — справка о том, что уже случилось, и стирать своё ради чужого незачем ни в каком
    /// режиме импорта, как и у аудита. Прогон узнаётся по времени и задаче, поэтому тот же архив,
    /// импортированный дважды, ничего не удвоит.
    /// </remarks>
    /// <returns>Сколько строк дописано.</returns>
    public int MergeRuns(IEnumerable<ScheduleRunEntry> incoming)
    {
        ArgumentNullException.ThrowIfNull(incoming);

        lock (_gate)
        {
            var path = Path.Combine(_binding.Root, LogName);
            var known = new HashSet<(long, string)>();
            try
            {
                if (File.Exists(path))
                {
                    foreach (var line in File.ReadLines(path))
                    {
                        if (ParseRun(line) is { } entry)
                        {
                            known.Add((entry.Time.Ticks, entry.JobId));
                        }
                    }
                }

                var fresh = incoming
                    .Where(entry => known.Add((entry.Time.Ticks, entry.JobId)))
                    .OrderBy(entry => entry.Time)
                    .Select(entry => JsonSerializer.Serialize(entry, CompactJson) + Environment.NewLine)
                    .ToList();
                if (fresh.Count > 0)
                {
                    File.AppendAllText(path, string.Concat(fresh));
                }

                return fresh.Count;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return 0;
            }
        }
    }

    /// <summary>Строка журнала прогонов; битая или пустая — null.</summary>
    internal static ScheduleRunEntry? ParseRun(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<ScheduleRunEntry>(line, CompactJson) is { JobId: not null } entry
                ? entry
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static readonly JsonSerializerOptions CompactJson = new(AppJson.Options) { WriteIndented = false };
}

internal sealed record ScheduleRunOutcome(ScheduleStatus Status, decimal CostUsd, string? ChatId, string? Error = null);

/// <summary>
/// Проверяет сроки раз в минуту и запускает наступившие задачи по одной.
/// </summary>
/// <remarks>
/// По одной, а не разом: задачи идут без человека, и две проверки параллельно — это двойной
/// счёт и чужие ответы вперемешку. Отметка о прогоне ставится <b>до</b> запуска: иначе минутный
/// таймер, сработавший посреди долгого прогона, запустил бы ту же задачу второй раз.
/// </remarks>
internal sealed class ScheduleRunner : IDisposable
{
    private readonly ScheduleBook _book;
    private readonly Func<ScheduledJob, CancellationToken, Task<ScheduleRunOutcome>> _run;
    private readonly Func<DateTime> _clock;
    private readonly DateTime _startedAt;
    private readonly SemaphoreSlim _busy = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private Timer? _timer;

    public ScheduleRunner(
        ScheduleBook book,
        Func<ScheduledJob, CancellationToken, Task<ScheduleRunOutcome>> run,
        Func<DateTime>? clock = null)
    {
        _book = book;
        _run = run;
        _clock = clock ?? (() => DateTime.Now);
        _startedAt = _clock();
    }

    public event Action<ScheduledJob, ScheduleRunOutcome>? Completed;

    public event Action? StartSaveFailed;

    /// <summary>
    /// Смена профиля и импорт используют те же службы, что и агент. Проверка без захвата
    /// семафора оставила бы таймеру возможность стартовать посреди переключения.
    /// </summary>
    public IDisposable? TryPause() => _busy.Wait(0) ? new Pause(_busy) : null;

    private sealed class Pause(SemaphoreSlim busy) : IDisposable
    {
        private SemaphoreSlim? _semaphore = busy;

        public void Dispose() => Interlocked.Exchange(ref _semaphore, null)?.Release();
    }

    /// <summary>
    /// Запускает таймер. Первая проверка — через <paramref name="firstDelay"/>: запуск программы и
    /// так нагружен, а пропущенная задача подождёт полминуты.
    /// </summary>
    public void Start(TimeSpan firstDelay) =>
        _timer ??= new Timer(_ => _ = TickQuietlyAsync(), null, firstDelay, TimeSpan.FromMinutes(1));

    /// <summary>Тик таймера: исключение здесь некому поймать, а следующий тик должен состояться.</summary>
    private async Task TickQuietlyAsync()
    {
        try
        {
            await TickAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Сбой одной проверки не повод гасить расписание: через минуту будет следующая.
        }
    }

    internal async Task TickAsync()
    {
        if (!await _busy.WaitAsync(0).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            var binding = _book.Current;
            var now = _clock();
            foreach (var job in _book.Load().Where(job => ScheduleClock.IsDue(job, now, _startedAt)))
            {
                if (_stop.IsCancellationRequested || _book.Current != binding)
                {
                    return;
                }

                await RunOneAsync(binding, job.Id, manual: false).ConfigureAwait(false);
            }
        }
        finally
        {
            _busy.Release();
        }
    }

    /// <summary>«Запустить сейчас»: вне очереди сроков, но не параллельно идущему прогону.</summary>
    public async Task<bool> RunNowAsync(string id)
    {
        // Запрос принадлежит профилю на момент нажатия. Текст задания читаем уже после ожидания.
        var binding = _book.Current;
        await _busy.WaitAsync(_stop.Token).ConfigureAwait(false);
        try
        {
            return await RunOneAsync(binding, id, manual: true).ConfigureAwait(false);
        }
        finally
        {
            _busy.Release();
        }
    }

    private async Task<bool> RunOneAsync(ScheduleBook.Binding binding, string id, bool manual)
    {
        var started = _clock();
        var job = _book.TryStart(binding, id, started, manual ? null : _startedAt, out var saveFailed);
        if (job is null)
        {
            if (saveFailed)
            {
                StartSaveFailed?.Invoke();
            }

            return false;
        }

        ScheduleRunOutcome outcome;
        try
        {
            outcome = await _run(job, _stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            outcome = new ScheduleRunOutcome(ScheduleStatus.Failed, 0m, null, ex.Message);
        }

        _book.Finish(binding, new ScheduleRunEntry(started, job.Id, job.Name, outcome.Status, outcome.CostUsd, outcome.ChatId, outcome.Error));
        if (binding == _book.Current)
        {
            Completed?.Invoke(job, outcome);
        }

        return true;
    }

    public void Dispose()
    {
        _stop.Cancel();
        _timer?.Dispose();
        _timer = null;
    }
}

internal static class ScheduleTemplates
{
    public static ScheduledJob HealthCheck() => new()
    {
        Name = Loc.Get("S.Schedule.HealthName"),
        Prompt = Loc.Get("S.Schedule.HealthPrompt"),
        Kind = ScheduleKind.Daily,
        Time = "09:00",
        Created = DateTime.Now
    };
}
