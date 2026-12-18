using System.Text.Json;

namespace Amarin.Core;

/// <summary>
/// Собственный журнал трат программы: то, что она сама заплатила, по дням и по моделям.
/// </summary>
/// <remarks>
/// Venice ведёт свой, куда более полный журнал, но отдаёт его только админ-ключу
/// (<c>billing/usage-history</c> отвечает обычному ключу <c>401 Admin API key required</c>),
/// а для запросов к моделям человек держит обычный. Поэтому основным источником графика
/// служит этот журнал, а журнал Venice подхватывается, когда ключ его всё-таки отдаёт.
/// <para>
/// Пишется из единственной точки учёта денег — <c>VeniceClient.AddCost</c>, — через которую
/// проходят ответы, придуманные заголовки чатов, скрытые сводки, поиск в сети, чтение страниц,
/// картинки, агент и SynGuard. Чего он не видит: трат вне программы и неудачных попыток из
/// цепочки замен модели — те списываются, а до <c>AddCost</c> не доходят.
/// </para>
/// <para>
/// Запись отложенная. Деньги учитываются на каждый ответ, а то и чаще, и писать файл на
/// каждое списание значило бы дёргать диск посреди печати ответа.
/// </para>
/// </remarks>
internal sealed class SpendLedger
{
    internal const string FolderName = "usage";

    /// <summary>
    /// Окончание файла журнала ключа. Рядом в той же папке лежит кэш истории Venice
    /// (<c>&lt;отпечаток&gt;.json</c>, <see cref="SpendHistoryStore"/>), и различаются они только им.
    /// </summary>
    internal const string FileSuffix = ".local.json";

    private static readonly TimeSpan WriteEvery = TimeSpan.FromSeconds(20);

    private readonly Lock _gate = new();
    private readonly Lock _disk = new();
    private readonly Dictionary<string, SpendHistoryFile> _files = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dirty = new(StringComparer.Ordinal);

    private string _root;
    private DateTime _lastWrite = DateTime.MinValue;

    /// <summary>Прочитаны ли уже с диска журналы всех ключей профиля — для лимитов (E1).</summary>
    private bool _scanned;

    public SpendLedger(string root) => _root = root;

    public void UseRoot(string root)
    {
        lock (_disk)
        lock (_gate)
        {
            if (!FlushCore())
            {
                throw new IOException(Loc.Get("S.Profile.FlushFailed"));
            }

            _root = root;
            _files.Clear();
            _scanned = false;
        }
    }

    private string PathFor(string fingerprint) =>
        Path.Combine(_root, FolderName, fingerprint + FileSuffix);

    /// <summary>
    /// Записывает списание в сегодняшнюю корзину.
    /// </summary>
    /// <remarks>
    /// Зовётся из потока хода, а ходов до трёх сразу плюс инструменты в параллель — отсюда замок.
    /// Ничего не бросает: потерянная копейка в журнале не повод ронять ответ.
    /// </remarks>
    public void Record(string? secret, VeniceCost cost, string sku)
    {
        // Без денег, но с токенами — тоже запись: у провайдера, не назвавшего цену, и у ключа,
        // выданного пакетом токенов, это единственный учёт расхода.
        if (cost is null || (cost.Usd <= 0 && cost.Diem <= 0 && cost.InputTokens <= 0 && cost.OutputTokens <= 0))
        {
            return;
        }

        var fingerprint = ApiKeyStore.Fingerprint(secret);
        var today = DateTime.Now.Date;
        var label = string.IsNullOrWhiteSpace(sku) ? SpendFold.OtherSku : sku.Trim();

        lock (_gate)
        {
            var file = Loaded(fingerprint);
            var day = file.Days.FirstOrDefault(item => item.Date == today);
            if (day is null)
            {
                day = new SpendDay { Date = today };
                file.Days.Add(day);
                file.Days.Sort((left, right) => left.Date.CompareTo(right.Date));
            }

            var bucket = day.Skus.FirstOrDefault(
                item => string.Equals(item.Sku, label, StringComparison.Ordinal));
            if (bucket is null)
            {
                bucket = new SpendSkuBucket { Sku = label };
                day.Skus.Add(bucket);
            }

            bucket.Requests++;
            bucket.Usd += cost.Usd;
            bucket.Diem += cost.Diem;
            bucket.Estimated |= cost.Estimated;
            day.Usd += cost.Usd;
            day.Diem += cost.Diem;
            day.Estimated |= cost.Estimated;

            var tokens = Math.Max(0, cost.InputTokens) + Math.Max(0, cost.OutputTokens);
            if (tokens > 0)
            {
                bucket.InputTokens = (bucket.InputTokens ?? 0) + Math.Max(0, cost.InputTokens);
                bucket.OutputTokens = (bucket.OutputTokens ?? 0) + Math.Max(0, cost.OutputTokens);
                day.Tokens = (day.Tokens ?? 0) + tokens;
            }

            _dirty.Add(fingerprint);
        }

        if (DateTime.UtcNow - _lastWrite > WriteEvery)
        {
            Flush();
        }
    }

    /// <summary>
    /// Сколько токенов прошло через ключ за всё время, по счёту программы.
    /// </summary>
    /// <remarks>
    /// Расход ключа, выданного пакетом токенов. Счёт программы, а не перепродавца: тот списывает
    /// с коэффициентом модели, и цифры у него будут больше — об этом говорит подсказка.
    /// </remarks>
    public long TokensUsed(string? secret)
    {
        lock (_gate)
        {
            return Loaded(ApiKeyStore.Fingerprint(secret)).Days.Sum(day => day.Tokens ?? 0);
        }
    }

    /// <summary>Журнал этого ключа со всем, что ещё не легло на диск.</summary>
    public SpendHistoryFile Read(string? secret)
    {
        lock (_gate)
        {
            return Loaded(ApiKeyStore.Fingerprint(secret));
        }
    }

    /// <summary>
    /// Копия журнала ключа для выгрузки (E5). Копия, а не сам журнал: ход дописывает в него из
    /// своего потока, и обход живого списка дней мог бы упасть посреди записи файла.
    /// </summary>
    public SpendHistoryFile Copy(string? secret)
    {
        lock (_gate)
        {
            var source = Loaded(ApiKeyStore.Fingerprint(secret));
            return new SpendHistoryFile
            {
                Days = source.Days.Select(day => new SpendDay
                {
                    Date = day.Date,
                    Usd = day.Usd,
                    Diem = day.Diem,
                    Estimated = day.Estimated,
                    Skus = day.Skus.Select(bucket => new SpendSkuBucket
                    {
                        Sku = bucket.Sku,
                        Usd = bucket.Usd,
                        Diem = bucket.Diem,
                        Estimated = bucket.Estimated,
                        Requests = bucket.Requests
                    }).ToList()
                }).ToList()
            };
        }
    }

    /// <summary>
    /// Вливает журнал ключа из архива данных.
    /// </summary>
    /// <remarks>
    /// Через сам журнал и под его замком, а не файлом в обход: журнал держит ключи в памяти и
    /// сбрасывает их на диск раз в двадцать секунд, и записанный мимо него файл он затёр бы своей
    /// прежней копией. Правило слияния — <see cref="MergeInto"/>.
    /// </remarks>
    /// <returns>Сколько суток добавилось или заменилось.</returns>
    public int Merge(string fingerprint, SpendHistoryFile incoming)
    {
        ArgumentNullException.ThrowIfNull(incoming);

        int changed;
        lock (_gate)
        {
            changed = MergeInto(Loaded(fingerprint), incoming);
            if (changed > 0)
            {
                _dirty.Add(fingerprint);
            }
        }

        if (changed > 0)
        {
            Flush();
        }

        return changed;
    }

    /// <remarks>
    /// <para>
    /// В журнале лежат суточные корзины без номеров записей, поэтому точного объединения не
    /// бывает: те же сутки в двух файлах — это либо одни и те же деньги (архив своей же машины),
    /// либо разные (ключ работал на двух ПК). Сложить их значило бы удваивать траты на каждом
    /// повторном импорте одного и того же архива. Поэтому сутки, которых здесь нет, берутся из
    /// архива, а сутки с обеих сторон — целиком те, где запросов больше (поровну — где больше
    /// денег): так повторный импорт ничего не меняет, а сутки остаются согласованы со своими
    /// корзинами. Цена правила — ключ, в один день работавший на двух ПК, покажет за этот день
    /// большее из двух.
    /// </para>
    /// <para>
    /// Пояс файла из архива не проверяется: чужие сутки сдвинуты на часы, но это лучше, чем
    /// потерять их; при записи файл получает местный пояс.
    /// </para>
    /// </remarks>
    internal static int MergeInto(SpendHistoryFile mine, SpendHistoryFile incoming)
    {
        var changed = 0;
        foreach (var day in incoming.Days ?? [])
        {
            if (day?.Skus is null || day.Date == default)
            {
                continue;
            }

            var date = day.Date.Date;
            var local = mine.Days.FirstOrDefault(item => item.Date.Date == date);
            if (local is not null && !Richer(day, local))
            {
                if (MergeEstimates(local, day))
                {
                    changed++;
                }

                continue;
            }

            if (local is not null)
            {
                mine.Days.Remove(local);
            }

            var copy = CopyDay(day, date);
            if (local is not null)
            {
                _ = MergeEstimates(copy, local);
            }

            mine.Days.Add(copy);
            changed++;
        }

        // Перенос из переписок считается сделанным с самой ранней отметки: позже он только
        // удвоил бы то, что уже лежит в корзинах.
        if (incoming.BackfilledAt is { } stamp && (mine.BackfilledAt is null || stamp < mine.BackfilledAt))
        {
            mine.BackfilledAt = stamp;
            changed++;
        }

        mine.Days.Sort((left, right) => left.Date.CompareTo(right.Date));
        return changed;
    }

    private static bool Richer(SpendDay candidate, SpendDay local)
    {
        var theirs = candidate.Skus.Sum(bucket => bucket?.Requests ?? 0);
        var ours = local.Skus.Sum(bucket => bucket?.Requests ?? 0);
        return theirs != ours ? theirs > ours : candidate.Usd > local.Usd;
    }

    /// <summary>Более полный импорт не превращает ранее оценённую сумму в точную.</summary>
    private static bool MergeEstimates(SpendDay target, SpendDay source)
    {
        var changed = false;
        foreach (var bucket in source.Skus.Where(bucket => bucket is { Estimated: true }))
        {
            var into = target.Skus.FirstOrDefault(item => string.Equals(item.Sku, bucket.Sku, StringComparison.Ordinal));
            if (into is { Estimated: false })
            {
                into.Estimated = true;
                changed = true;
            }
        }

        if (!target.Estimated && (source.Estimated || source.Skus.Any(bucket => bucket is { Estimated: true }) ||
                                  target.Skus.Any(bucket => bucket is { Estimated: true })))
        {
            target.Estimated = true;
            changed = true;
        }

        return changed;
    }

    private static SpendDay CopyDay(SpendDay day, DateTime date) => new()
    {
        Date = date,
        Usd = Math.Max(0m, day.Usd),
        Diem = Math.Max(0m, day.Diem),
        Estimated = day.Estimated || day.Skus.Any(bucket => bucket is { Estimated: true }),
        Tokens = day.Tokens,
        Skus = day.Skus
            .Where(bucket => bucket is not null)
            .Select(bucket => new SpendSkuBucket
            {
                Sku = bucket.Sku ?? SpendFold.OtherSku,
                Usd = Math.Max(0m, bucket.Usd),
                Diem = Math.Max(0m, bucket.Diem),
                Estimated = bucket.Estimated,
                Requests = Math.Max(0, bucket.Requests),
                InputTokens = bucket.InputTokens,
                OutputTokens = bucket.OutputTokens
            })
            .ToList()
    };

    /// <summary>
    /// Годится ли имя файла журнала: отпечаток ключа (<see cref="ApiKeyStore.Fingerprint"/>) —
    /// шестнадцать строчных шестнадцатеричных знаков или «none» у запросов без ключа.
    /// </summary>
    internal static bool IsFingerprint(string? name) =>
        name == "none" || (name is { Length: 16 } && name.All(char.IsAsciiHexDigitLower));

    /// <summary>
    /// Потрачено сегодня и в этом календарном месяце: ключом <paramref name="secret"/> и всеми
    /// ключами профиля. Для лимитов трат (E1).
    /// </summary>
    /// <remarks>
    /// Зовётся перед каждым платным запросом, поэтому без диска: журналы всех ключей читаются
    /// один раз за профиль и дальше живут в памяти, как и журнал любого ключа здесь. «Все
    /// ключи» — это все журналы в папке профиля, включая ключи, уже убранные из списка: деньги
    /// ими потрачены этим профилем.
    /// </remarks>
    public SpendTotals Totals(string? secret, DateTime now)
    {
        var fingerprint = ApiKeyStore.Fingerprint(secret);
        var today = now.Date;
        var monthStart = new DateTime(today.Year, today.Month, 1);
        decimal keyDay = 0, keyMonth = 0, allDay = 0, allMonth = 0;

        lock (_gate)
        {
            LoadAll();
            foreach (var (owner, file) in _files)
            {
                var mine = string.Equals(owner, fingerprint, StringComparison.Ordinal);

                // Все дни, без расчёта на порядок: перенос из переписок дописывает старые даты,
                // а дней в журнале сотни — дешевле пройти, чем полагаться на сортировку.
                foreach (var day in file.Days)
                {
                    var date = day.Date.Date;
                    if (date < monthStart || date > today)
                    {
                        continue;
                    }

                    allMonth += day.Usd;
                    if (mine)
                    {
                        keyMonth += day.Usd;
                    }

                    if (date == today)
                    {
                        allDay += day.Usd;
                        if (mine)
                        {
                            keyDay += day.Usd;
                        }
                    }
                }
            }
        }

        return new SpendTotals(keyDay, keyMonth, allDay, allMonth);
    }

    private void LoadAll()
    {
        if (_scanned)
        {
            return;
        }

        _scanned = true;
        try
        {
            var folder = Path.Combine(_root, FolderName);
            if (!Directory.Exists(folder))
            {
                return;
            }

            foreach (var path in Directory.EnumerateFiles(folder, "*" + FileSuffix))
            {
                var name = Path.GetFileName(path);
                Loaded(name[..^FileSuffix.Length]);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Нечитаемая папка — лимит считает то, что есть в памяти; ронять запрос незачем.
        }
    }

    /// <summary>
    /// Переносит в журнал траты, уже записанные в переписках.
    /// </summary>
    /// <remarks>
    /// Иначе у человека, обновившегося на эту версию, график был бы пуст, хотя цена каждого
    /// ответа давно лежит в его же файлах чатов. Делается ровно один раз: отметка
    /// <see cref="SpendHistoryFile.BackfilledAt"/> закрывает эту дверь навсегда, и живой учёт
    /// после неё не удваивает те же деньги — он пишет только то, что платится сейчас.
    /// </remarks>
    /// <param name="sessions">Переписки с диска; читаются вызывающим, ему же известен их корень.</param>
    public bool Backfill(string? secret, IEnumerable<ChatSession> sessions)
    {
        ArgumentNullException.ThrowIfNull(sessions);

        var fingerprint = ApiKeyStore.Fingerprint(secret);

        // Отметка ставится сразу и под коротким замком: обход диска долгий, и второй заход,
        // начатый пока идёт первый, не должен перенести те же деньги второй раз.
        lock (_gate)
        {
            var claimed = Loaded(fingerprint);
            if (claimed.BackfilledAt is not null)
            {
                return false;
            }

            claimed.BackfilledAt = DateTime.Now;
            _dirty.Add(fingerprint);
        }

        // Чтение переписок — вне замка. Внутри него оно заморозило бы учёт денег у идущих
        // ходов: файлы чатов бывают в мегабайты, и ответ ждал бы конца обхода.
        var collected = Collect(sessions, before: null);

        lock (_gate)
        {
            Apply(Loaded(fingerprint), collected, add: true);
            _dirty.Add(fingerprint);
        }

        Flush();
        return true;
    }

    /// <summary>
    /// Убирает повторные переносы, доставшиеся ключам, которые завели позже.
    /// </summary>
    /// <remarks>
    /// Перенос помечался у ключа, а переписки принадлежат профилю: каждый новый ключ забирал
    /// себе всю историю чатов, оплаченную предыдущим, и график по нему повторял чужой рубль
    /// в рубль. Настоящим считается самый ранний перенос — он один и случился до того, как в
    /// программе появился второй ключ; остальные вычитаются.
    /// <para>
    /// Вычитается ровно то, что перенос и принёс: те же корзины, пересчитанные из тех же
    /// переписок, и только по сообщениям старше отметки переноса — написанное после неё в
    /// импорт не попадало, а живым учётом записано верно. Потому вычитание точное, а не
    /// «примерно»: удалённая с тех пор переписка лишь оставит немного лишнего, но своих денег
    /// не отнимет.
    /// </para>
    /// </remarks>
    /// <returns>Сколько ключей починили.</returns>
    public int RepairDuplicateBackfills(IEnumerable<ChatSession> sessions)
    {
        ArgumentNullException.ThrowIfNull(sessions);

        var marked = BackfilledFiles();
        if (marked.Count < 2)
        {
            return 0;
        }

        var earliest = marked.Min(item => item.BackfilledAt);
        var duplicates = marked.Where(item => item.BackfilledAt > earliest).ToList();
        if (duplicates.Count == 0)
        {
            return 0;
        }

        foreach (var (fingerprint, backfilledAt) in duplicates)
        {
            var collected = Collect(sessions, before: backfilledAt);
            lock (_gate)
            {
                Apply(Loaded(fingerprint), collected, add: false);
                _dirty.Add(fingerprint);
            }
        }

        Flush();
        return duplicates.Count;
    }

    private List<(string Fingerprint, DateTime BackfilledAt)> BackfilledFiles()
    {
        var marked = new List<(string, DateTime)>();
        List<string> paths;
        try
        {
            var folder = Path.Combine(_root, FolderName);
            paths = Directory.Exists(folder)
                ? [.. Directory.EnumerateFiles(folder, "*" + FileSuffix)]
                : [];
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            return marked;
        }

        lock (_gate)
        {
            foreach (var path in paths)
            {
                var name = Path.GetFileName(path);
                if (name.Length <= FileSuffix.Length)
                {
                    continue;
                }

                // Через тот же кэш, что и всё остальное: у ключа, с которого сейчас платят,
                // в памяти лежат ещё не записанные корзины, и читать его файл с диска значило
                // бы чинить устаревшую копию.
                if (Loaded(name[..^FileSuffix.Length]).BackfilledAt is { } stamp)
                {
                    marked.Add((name[..^FileSuffix.Length], stamp));
                }
            }
        }

        return marked;
    }

    /// <summary>
    /// Складывает цены ответов из переписок в дневные корзины по статьям расхода.
    /// </summary>
    /// <param name="before">
    /// Брать только то, что написано раньше этой минуты. <c>null</c> — брать всё.
    /// </param>
    private static Dictionary<DateTime, Dictionary<string, SpendSkuBucket>> Collect(
        IEnumerable<ChatSession> sessions,
        DateTime? before)
    {
        var collected = new Dictionary<DateTime, Dictionary<string, SpendSkuBucket>>();
        var today = DateTime.Now.Date;

        // Все варианты, а не только показанный: спрятанный ответ оплачен так же, как видимый.
        foreach (var message in sessions.SelectMany(ChatBranches.AllMessages))
        {
            if (!string.Equals(message.Role, "assistant", StringComparison.Ordinal) ||
                message.Cost is not { HasData: true } cost ||
                (cost.Usd <= 0 && cost.Diem <= 0))
            {
                continue;
            }

            if (before is { } edge && message.CreatedAt >= edge)
            {
                continue;
            }

            var date = message.CreatedAt.Date;
            if (date == default || date > today)
            {
                continue;
            }

            if (!collected.TryGetValue(date, out var buckets))
            {
                buckets = new Dictionary<string, SpendSkuBucket>(StringComparer.Ordinal);
                collected[date] = buckets;
            }

            // Цена сообщения — весь его счёт целиком: ответ, инструменты, заголовок чата,
            // сводка и защитник. Это ровно то, что ушло с ключа за этот ход.
            var sku = message.ResolvedModelId ?? message.RequestedModelId ?? SpendFold.OtherSku;
            if (!buckets.TryGetValue(sku, out var bucket))
            {
                bucket = new SpendSkuBucket { Sku = sku };
                buckets[sku] = bucket;
            }

            bucket.Requests++;
            bucket.Usd += cost.Usd;
            bucket.Diem += cost.Diem;
            bucket.Estimated |= cost.Estimated;
        }

        return collected;
    }

    /// <summary>
    /// Вносит собранные корзины в журнал ключа — со знаком плюс при переносе и со знаком
    /// минус, когда перенос отменяют.
    /// </summary>
    /// <remarks>
    /// Вычитание упирается в ноль и убирает опустевшие строки: отрицательная трата читалась бы
    /// как «модель заплатила человеку», а нулевая строка заняла бы место в разбивке «на что
    /// ушло», ничего о деньгах не сказав.
    /// </remarks>
    private static void Apply(
        SpendHistoryFile file,
        Dictionary<DateTime, Dictionary<string, SpendSkuBucket>> collected,
        bool add)
    {
        foreach (var (date, buckets) in collected)
        {
            var day = file.Days.FirstOrDefault(item => item.Date == date);
            if (day is null)
            {
                if (!add)
                {
                    continue;
                }

                day = new SpendDay { Date = date };
                file.Days.Add(day);
            }

            foreach (var bucket in buckets.Values)
            {
                var existing = day.Skus.FirstOrDefault(
                    item => string.Equals(item.Sku, bucket.Sku, StringComparison.Ordinal));
                if (existing is null)
                {
                    if (!add)
                    {
                        continue;
                    }

                    existing = new SpendSkuBucket { Sku = bucket.Sku };
                    day.Skus.Add(existing);
                }

                var sign = add ? 1 : -1;
                existing.Requests = Math.Max(0, existing.Requests + (sign * bucket.Requests));
                existing.Usd = Math.Max(0m, existing.Usd + (sign * bucket.Usd));
                existing.Diem = Math.Max(0m, existing.Diem + (sign * bucket.Diem));
                // После вычитания часть SKU может остаться смешанной: без отдельных проводок
                // доказать её точность нельзя, поэтому признак оценки сохраняется.
                existing.Estimated |= bucket.Estimated;
            }

            day.Skus.RemoveAll(item => item.Usd <= 0m && item.Diem <= 0m);
            day.Usd = day.Skus.Sum(item => item.Usd);
            day.Diem = day.Skus.Sum(item => item.Diem);
            day.Estimated = day.Skus.Any(item => item.Estimated);
        }

        file.Days.RemoveAll(item => item.Skus.Count == 0);
        file.Days.Sort((left, right) => left.Date.CompareTo(right.Date));
    }

    public void Flush() => TryFlush();

    internal bool TryFlush()
    {
        // Пока снимок пишется, можно учитывать следующие ответы. Другой снимок
        // и смена папки ждут, чтобы старая версия не легла поверх новой.
        lock (_disk)
        {
            return FlushCore();
        }
    }

    private bool FlushCore()
    {
        List<(string Fingerprint, string Json)> pending;
        lock (_gate)
        {
            if (_dirty.Count == 0)
            {
                return true;
            }

            pending = [];
            foreach (var fingerprint in _dirty)
            {
                var file = _files[fingerprint];
                file.TimeZoneId = TimeZoneInfo.Local.Id;
                SpendHistoryStore.Trim(file);
                pending.Add((fingerprint, JsonSerializer.Serialize(file, AppJson.Options)));
            }

            _dirty.Clear();
            _lastWrite = DateTime.UtcNow;
        }

        var saved = true;
        foreach (var (fingerprint, json) in pending)
        {
            try
            {
                Directory.CreateDirectory(Path.Combine(_root, FolderName));
                AppDataFile.WriteAtomic(PathFor(fingerprint), json);
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                lock (_gate)
                {
                    _dirty.Add(fingerprint);
                }

                saved = false;
            }
        }

        return saved;
    }

    /// <summary>Читает файл ключа с диска один раз за запуск и дальше держит его в памяти.</summary>
    private SpendHistoryFile Loaded(string fingerprint)
    {
        if (_files.TryGetValue(fingerprint, out var cached))
        {
            return cached;
        }

        var file = ReadFile(PathFor(fingerprint));
        _files[fingerprint] = file;
        return file;
    }

    private static SpendHistoryFile ReadFile(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return new SpendHistoryFile();
            }

            var file = JsonSerializer.Deserialize<SpendHistoryFile>(
                File.ReadAllText(path), AppJson.Options) ?? new SpendHistoryFile();
            file.Days ??= [];

            // Пояс сменился — «вчера» в корзинах уже не то «вчера», которое увидит человек.
            return string.Equals(file.TimeZoneId, TimeZoneInfo.Local.Id, StringComparison.Ordinal)
                ? file
                : new SpendHistoryFile();
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return new SpendHistoryFile();
        }
    }
}
