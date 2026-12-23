using System.IO.Compression;
using System.Text.Json;

namespace Amarin.Core;

/// <summary>Что программа увидела в архиве, не тронув ни одного своего файла.</summary>
/// <param name="Available">Категории, которые в архиве действительно есть.</param>
public sealed record DataBundleInspection(
    DataBundleError Error,
    DataCategory Available,
    IReadOnlyList<DataBundleCategoryInfo> Categories,
    string AppVersion,
    DateTime CreatedAt,
    long TotalBytes,
    string ActiveProfileId)
{
    public bool Ok => Error == DataBundleError.None;

    public static DataBundleInspection Failed(DataBundleError error) =>
        new(error, DataCategory.None, [], "", default, 0, "");
}

/// <summary>Что импорт сделал. Числа отсюда человек читает в окне «готово».</summary>
/// <param name="Skipped">Повреждённые файлы, которые пропустили поштучно.</param>
/// <param name="JobsImported">
/// Задачи по расписанию, приехавшие выключенными (см. <c>DataBundleImporter.ApplySchedule</c>):
/// человеку надо сказать, что их нужно включить.
/// </param>
public sealed record DataImportResult(
    DataBundleError Error,
    int ChatsAdded,
    int ChatsReplaced,
    int ProfilesAdded,
    int LanguagesAdded,
    bool SettingsChanged,
    bool AppearanceChanged,
    int Skipped,
    int JobsImported = 0)
{
    public bool Ok => Error == DataBundleError.None;

    public bool LayoutChanged { get; init; }

    public bool ChangedAnything =>
        ChatsAdded > 0 || ChatsReplaced > 0 || ProfilesAdded > 0 ||
        LanguagesAdded > 0 || SettingsChanged || AppearanceChanged || LayoutChanged;

    public static DataImportResult Failed(DataBundleError error) =>
        new(error, 0, 0, 0, 0, false, false, 0);
}

/// <summary>
/// Разбор архива с данными и раскладка его содержимого по папкам программы.
/// </summary>
/// <remarks>
/// <para>
/// Работа идёт в две фазы: сначала архив целиком распаковывается и проверяется во временную папку
/// под корнем данных, и только потом содержимое переносится на места. Иначе архив, у которого
/// сороковая запись пытается вылезти за пределы папки, успел бы затереть тридцать девять живых
/// файлов, прежде чем его остановили.
/// </para>
/// <para>
/// Ничего из архива не копируется байтами, кроме картинок оформления: JSON проходит через
/// типизированный разбор, поэтому незнакомые поля отбрасываются, а кривой файл превращается в
/// «пропущено», а не в неработающую программу.
/// </para>
/// </remarks>
public sealed class DataBundleImporter
{
    private readonly string _root;
    private readonly string _activeProfileId;
    private readonly DataBundleLimits _limits;
    private readonly ProfileStore _profiles;

    /// <param name="rootDirectory">
    /// Корень данных. <c>null</c> — <see cref="AppPaths.Root"/>; тесты передают временную папку.
    /// </param>
    public DataBundleImporter(
        string? rootDirectory = null,
        string? activeProfileId = null,
        DataBundleLimits? limits = null)
    {
        _root = string.IsNullOrWhiteSpace(rootDirectory) ? AppPaths.Root : rootDirectory;
        _activeProfileId = string.IsNullOrWhiteSpace(activeProfileId)
            ? ProfileStore.DefaultProfileId
            : activeProfileId;
        _limits = limits ?? DataBundleLimits.Default;
        _profiles = new ProfileStore(_root);
    }

    /// <summary>
    /// Живой журнал трат открытого профиля. Траты активного профиля вливаются через него, а не
    /// файлом в обход: журнал держит их в памяти и при следующей записи затёр бы файл своей
    /// копией. Null — журнал не открыт (тесты, импорт без окна), и годится новый на ту же папку.
    /// </summary>
    internal SpendLedger? LiveLedger { get; init; }

    /// <summary>
    /// Живой журнал аудита открытого профиля: строки архива дописываются через него, под его
    /// замком (1.37.0). Свой экземпляр на ту же папку писал бы мимо замка программы, и строка,
    /// которую программа пишет в ту же секунду, терялась бы на совместном доступе к файлу — а с
    /// цепочкой хешей две записи ещё и сослались бы на один хвост. Null — журнал не открыт
    /// (тесты, импорт без окна), и годится новый на ту же папку.
    /// </summary>
    internal AuditLog? LiveAudit { get; init; }

    /// <summary>
    /// Читает одну только опись. Не бросает: чужой или битый файл — обычный ответ, а не авария.
    /// </summary>
    public DataBundleInspection Inspect(string archivePath)
    {
        var (manifest, error) = ReadManifest(archivePath);
        if (manifest is null)
        {
            return DataBundleInspection.Failed(error);
        }

        var available = DataCategory.None;
        foreach (var entry in manifest.Entries)
        {
            available |= entry.Category;
        }

        var categories = manifest.Entries
            .GroupBy(entry => entry.Category)
            .Where(group => group.Key != DataCategory.None)
            .Select(group => new DataBundleCategoryInfo(
                group.Key,
                CountItems(group.Key, group),
                group.Sum(entry => entry.Bytes)))
            .OrderBy(info => Order(info.Category))
            .ToList();

        return new DataBundleInspection(
            DataBundleError.None,
            available,
            categories,
            manifest.AppVersion,
            manifest.CreatedAt,
            manifest.Entries.Sum(entry => entry.Bytes),
            manifest.ActiveProfileId);
    }

    public DataImportResult Apply(
        string archivePath,
        DataCategory categories,
        DataImportMode mode,
        CancellationToken cancellationToken = default)
    {
        var (manifest, error) = ReadManifest(archivePath);
        if (manifest is null)
        {
            return DataImportResult.Failed(error);
        }

        // Временная папка под корнем данных, а не в %TEMP%: перенос на места должен идти в
        // пределах одного тома, иначе File.Move превращается в копирование гигабайтов.
        var staging = Path.Combine(_root, ".import-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var unpacked = Unpack(archivePath, manifest, categories, staging, cancellationToken);
            if (unpacked != DataBundleError.None)
            {
                return DataImportResult.Failed(unpacked);
            }

            return Distribute(staging, categories, mode, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return DataImportResult.Failed(DataBundleError.WriteFailed);
        }
        finally
        {
            TryDeleteFolder(staging);
        }
    }

    private (DataBundleManifest? Manifest, DataBundleError Error) ReadManifest(string archivePath)
    {
        if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
        {
            return (null, DataBundleError.Unreadable);
        }

        try
        {
            using var archive = ZipFile.OpenRead(archivePath);
            if (archive.Entries.Count > _limits.MaxEntries)
            {
                return (null, DataBundleError.TooLarge);
            }

            var description = archive.GetEntry(DataBundle.ManifestName);
            if (description is null)
            {
                return (null, DataBundleError.NotOurArchive);
            }

            // Потолок и на саму опись: без него разжать «сводку» в гигабайт можно было бы ещё до
            // того, как человек увидит окно импорта.
            var bytes = ReadCapped(description, _limits.MaxManifestBytes);
            if (bytes is null)
            {
                return (null, DataBundleError.TooLarge);
            }

            var manifest = JsonSerializer.Deserialize<DataBundleManifest>(bytes, DataBundle.Json);
            if (manifest is null || !string.Equals(manifest.Format, DataBundle.FormatId, StringComparison.Ordinal))
            {
                return (null, DataBundleError.NotOurArchive);
            }

            if (manifest.FormatVersion > DataBundle.FormatVersion)
            {
                return (null, DataBundleError.NewerFormat);
            }

            // Опись, в которой есть путь наружу, — это не «архив с одной плохой записью», а
            // враждебный файл: у честного экспорта такого пути не бывает ни при каких данных.
            // Отказываем целиком и до распаковки, иначе остальное содержимое выглядело бы
            // безобидным и молча приехало бы на диск.
            if (manifest.Entries.Any(entry =>
                    !DataBundle.IsSafeEntryName(entry.Path) ||
                    !entry.Path.StartsWith(DataBundle.DataPrefix, StringComparison.Ordinal)))
            {
                return (null, DataBundleError.Unreadable);
            }

            manifest.Entries.RemoveAll(entry => entry.Category == DataCategory.None);

            if (manifest.Entries.Count == 0)
            {
                return (null, DataBundleError.EmptyArchive);
            }

            if (manifest.Entries.Sum(entry => Math.Max(0, entry.Bytes)) > _limits.MaxUnpackedBytes)
            {
                // Отказать по заявленному размеру дешевле, чем по факту распаковки.
                return (null, DataBundleError.TooLarge);
            }

            return (manifest, DataBundleError.None);
        }
        catch (InvalidDataException)
        {
            return (null, DataBundleError.NotAZip);
        }
        catch (JsonException)
        {
            return (null, DataBundleError.NotOurArchive);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, DataBundleError.Unreadable);
        }
    }

    /// <summary>
    /// Раскладывает архив во временную папку, проверяя каждую запись.
    /// </summary>
    /// <remarks>
    /// Любое нарушение пути — отказ всего импорта, а не пропуск одной записи: архив, который
    /// пытается вылезти за пределы папки данных, не «частично плохой», он враждебный.
    /// </remarks>
    private DataBundleError Unpack(
        string archivePath,
        DataBundleManifest manifest,
        DataCategory categories,
        string staging,
        CancellationToken cancellationToken)
    {
        // Опись работает белым списком: чего в ней нет, того не будет и на диске.
        var allowed = manifest.Entries
            .Where(entry => categories.HasFlag(entry.Category))
            .GroupBy(entry => entry.Path, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        if (allowed.Count == 0)
        {
            return DataBundleError.EmptyArchive;
        }

        Directory.CreateDirectory(staging);
        var stagingFull = Path.GetFullPath(staging) + Path.DirectorySeparatorChar;
        var total = 0L;

        using var archive = ZipFile.OpenRead(archivePath);
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Запись-каталог: имени файла у неё нет, содержимого тоже.
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                continue;
            }

            var name = entry.FullName.Replace('\\', '/');
            if (name == DataBundle.ManifestName)
            {
                continue;
            }

            if (!allowed.ContainsKey(name))
            {
                // Файл не из описи. Это не обязательно злой умысел, но и брать его не за что.
                continue;
            }

            if (!DataBundle.IsSafeEntryName(name) || !name.StartsWith(DataBundle.DataPrefix, StringComparison.Ordinal))
            {
                return DataBundleError.Unreadable;
            }

            var target = Path.GetFullPath(Path.Combine(staging, name.Replace('/', Path.DirectorySeparatorChar)));
            if (!target.StartsWith(stagingFull, StringComparison.OrdinalIgnoreCase))
            {
                // Последний рубеж: имя прошло проверки, а путь всё равно указал наружу.
                return DataBundleError.Unreadable;
            }

            var bytes = ReadCapped(entry, Math.Min(_limits.MaxEntryBytes, _limits.MaxUnpackedBytes - total));
            if (bytes is null)
            {
                return DataBundleError.TooLarge;
            }

            total += bytes.Length;
            if (Path.GetDirectoryName(target) is { } folder)
            {
                Directory.CreateDirectory(folder);
            }

            File.WriteAllBytes(target, bytes);
        }

        return DataBundleError.None;
    }

    /// <remarks>
    /// Ручной цикл, а не CopyTo, и счёт по реально прочитанным байтам, а не по
    /// <c>entry.Length</c>: заголовок ZIP пишет тот, кто собрал архив, и соврать в нём ничего не
    /// стоит. Тот же приём защищает разбор кода чата в <see cref="ChatShareCodec"/>.
    /// </remarks>
    private static byte[]? ReadCapped(ZipArchiveEntry entry, long limit)
    {
        if (limit <= 0)
        {
            return null;
        }

        using var stream = entry.Open();
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];

        while (true)
        {
            var read = stream.Read(chunk, 0, chunk.Length);
            if (read <= 0)
            {
                break;
            }

            if (buffer.Length + read > limit)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private DataImportResult Distribute(
        string staging,
        DataCategory categories,
        DataImportMode mode,
        CancellationToken cancellationToken)
    {
        var data = Path.Combine(staging, "data");
        if (!Directory.Exists(data))
        {
            return DataImportResult.Failed(DataBundleError.EmptyArchive);
        }

        var state = new ImportState();
        var registry = _profiles.Load();
        // Замена пересобирает реестр. Папки профилей, которые уже были у человека,
        // при этом остаются прежними и должны сохранить местные настройки защиты.
        var existingRoots = registry.Profiles.Select(p => _profiles.DataRootFor(p.Id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Профили идут первыми: пока не известно, под каким id ляжет чужой профиль, непонятно и
        // в какую папку раскладывать его чаты.
        var map = ApplyProfiles(data, registry, categories, mode, state);

        var activeRoot = _profiles.DataRootFor(_activeProfileId);
        ApplyTree(
            data,
            activeRoot,
            categories,
            mode,
            isNewProfile: false,
            LiveLedger ?? new SpendLedger(activeRoot),
            LiveAudit,
            state,
            cancellationToken);

        foreach (var (archiveId, localId) in map)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var folder = Path.Combine(data, DataBundle.ProfilesFolder, archiveId);
            if (Directory.Exists(folder))
            {
                var root = _profiles.DataRootFor(localId);
                ApplyTree(
                    folder,
                    root,
                    categories,
                    mode,
                    isNewProfile: !existingRoots.Contains(root) && !new AppSettingsStore(root).Exists,
                    new SpendLedger(root),
                    liveAudit: null,
                    state,
                    cancellationToken);
            }
        }

        if (categories.HasFlag(DataCategory.Languages))
        {
            ApplyLanguages(Path.Combine(data, "languages"), mode, state);
        }

        return new DataImportResult(
            DataBundleError.None,
            state.ChatsAdded,
            state.ChatsReplaced,
            state.ProfilesAdded,
            state.LanguagesAdded,
            state.SettingsChanged,
            state.AppearanceChanged,
            state.Skipped,
            state.JobsImported) { LayoutChanged = state.LayoutChanged };
    }

    private Dictionary<string, string> ApplyProfiles(
        string data,
        ProfileRegistry registry,
        DataCategory categories,
        DataImportMode mode,
        ImportState state)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!categories.HasFlag(DataCategory.Profiles))
        {
            return map;
        }

        var incoming = ReadJson<ProfileRegistry>(Path.Combine(data, "profiles.json"), state);
        if (incoming is null)
        {
            return map;
        }

        if (!ProfileStore.IsValidRegistry(incoming))
        {
            state.Skipped++;
            return map;
        }

        var mine = _profiles.Active(registry);
        var kept = registry.Profiles.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);

        if (mode == DataImportMode.Replace)
        {
            // Активный профиль обязан остаться в реестре: под ним сейчас работает окно, и
            // программа, запущенная под профилем, которого в списке нет, — это сломанный список.
            registry.Profiles = [mine];
            registry.ActiveProfileId = mine.Id;

            // Замена — это восстановление копии, поэтому активный профиль забирает у архива имя
            // и аватар: иначе «переустановил Windows и вернул всё как было» возвращало бы чаты,
            // но оставляло человека «Гостем». Id, пароль и замок остаются своими — они про эту
            // машину, а не про перенесённые данные.
            var source = incoming.Profiles.FirstOrDefault(p => p.Id == incoming.ActiveProfileId);
            if (source is not null && !string.IsNullOrWhiteSpace(source.Name))
            {
                mine.Name = source.Name;
                mine.AvatarFileName = source.AvatarFileName;
            }
        }

        foreach (var profile in incoming.Profiles)
        {
            // Активный профиль архива лежал в его корне, и все его данные только что уехали в
            // папку активного профиля получателя. Завести под него ещё и отдельный профиль
            // значило бы добавить в список пустого двойника.
            if (profile.Id == incoming.ActiveProfileId)
            {
                continue;
            }

            var id = TakeId(profile.Id, registry);
            map[profile.Id] = id;
            registry.Profiles.Add(Adopt(profile, id, kept));
            state.ProfilesAdded++;
        }

        _profiles.Save(registry);
        return map;
    }

    /// <remarks>
    /// Совпадение id ломает <see cref="ProfileStore.DataRootFor"/> — два разных профиля указали бы
    /// в одну папку. Id <c>default</c> не берут никогда: его папка — это сам корень данных, где
    /// уже живёт профиль получателя.
    /// </remarks>
    private static string TakeId(string archiveId, ProfileRegistry registry)
    {
        var taken = ProfileStore.IsDefault(archiveId) ||
                    registry.Profiles.Any(p => string.Equals(p.Id, archiveId, StringComparison.OrdinalIgnoreCase));

        return taken ? Guid.NewGuid().ToString("N")[..12] : archiveId;
    }

    /// <param name="kept">Мои прежние профили: у совпавших по id забираем пароль обратно.</param>
    private static UserProfile Adopt(UserProfile profile, string id, Dictionary<string, UserProfile>? kept)
    {
        UserProfile? mine = null;
        kept?.TryGetValue(profile.Id, out mine);

        return new UserProfile
        {
            Id = id,
            Name = string.IsNullOrWhiteSpace(profile.Name) ? Loc.Get("S.Bundle.ImportedSuffix") : profile.Name,
            AvatarFileName = profile.AvatarFileName,
            CreatedAt = profile.CreatedAt == default ? DateTime.Now : profile.CreatedAt,

            // Пароль (1.35.0): профиль, который заводит этот импорт, приезжает со своим паролем
            // из архива — так решил человек, переносящий профили на новую машину. У профиля,
            // совпавшего с моим по id, остаётся мой: чужой хэш на мой профиль не ложится
            // никогда, иначе подложенный архив запер бы мои же данные. Программу целиком чужой
            // пароль не запирает: при запуске спрашивает только активный профиль, а им
            // приехавший не становится.
            PasswordHash = mine is null ? profile.PasswordHash : mine.PasswordHash,
            PasswordSalt = mine is null ? profile.PasswordSalt : mine.PasswordSalt,
            LockOnStartup = mine?.LockOnStartup ?? (profile.HasPassword && profile.LockOnStartup)
        };
    }

    /// <summary>Чаты, настройки и оформление одного профиля.</summary>
    /// <param name="isNewProfile">
    /// Профиль только что заведён импортом. В слиянии это и есть условие, при котором настройки
    /// и оформление применяются: своё человек менять не просил.
    /// </param>
    /// <param name="ledger">Журнал трат этого профиля — живой у открытого, новый у остальных.</param>
    private static void ApplyTree(
        string source,
        string targetRoot,
        DataCategory categories,
        DataImportMode mode,
        bool isNewProfile,
        SpendLedger ledger,
        AuditLog? liveAudit,
        ImportState state,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(source))
        {
            return;
        }

        var overwrite = mode == DataImportMode.Replace || isNewProfile;

        // Настройки раньше чатов: заведённый импортом профиль получает шифрование из архива, и
        // его чаты должны лечь на диск уже по этому правилу, а не открытым текстом.
        if (categories.HasFlag(DataCategory.Settings) && overwrite)
        {
            ApplySettings(Path.Combine(source, "settings.json"), targetRoot, isNewProfile, state);
        }

        if (categories.HasFlag(DataCategory.Chats))
        {
            ApplyChats(Path.Combine(source, "chats"), targetRoot, mode, state, cancellationToken);
            ApplyFox(Path.Combine(source, FoxData.FolderName), targetRoot, overwrite);
        }

        // Заготовки промптов — список, а не набор полей, поэтому они переносятся и в слиянии,
        // как чаты: «добавить недостающее, своё оставить» для списка выполнимо, а для настроек
        // нет. Условие overwrite здесь поэтому не проверяется.
        if (categories.HasFlag(DataCategory.Settings))
        {
            ApplyPrompts(Path.Combine(source, "prompts.json"), targetRoot, mode, state);

            // Инструкции — такой же список, и правило у них то же: в слиянии добавить недостающие.
            ApplyInstructions(
                Path.Combine(source, InstructionLibrary.FolderName), targetRoot, mode, state);

            // Рецепты и задачи по расписанию — тоже списки. До 1.35.0 экспорт их увозил, а
            // импорт молча выбрасывал.
            ApplyRecipes(Path.Combine(source, RecipeLibrary.FolderName), targetRoot, mode, state);
            ApplySchedule(Path.Combine(source, ScheduleBook.FileName), targetRoot, mode, state);
            ApplyScheduleRuns(Path.Combine(source, ScheduleBook.LogName), targetRoot, state);

            // Траты за всё время — деньги, которые уже ушли, и лимиты считаются от них: только
            // дописываются, в обоих режимах, как журнал аудита.
            ApplyUsage(Path.Combine(source, SpendLedger.FolderName), ledger, state);
        }

        if (categories.HasFlag(DataCategory.Appearance) && overwrite)
        {
            ApplyAppearance(source, targetRoot, state);
        }

        if (categories.HasFlag(DataCategory.Audit))
        {
            ApplyAudit(Path.Combine(source, "audit"), targetRoot, liveAudit, state);
        }
    }

    /// <summary>
    /// Журнал аудита только дописывается — и в слиянии, и в замене.
    /// </summary>
    /// <remarks>
    /// Заменить свой журнал журналом из архива значило бы стереть след того, что делалось на
    /// этой машине, — ровно то, от чего журнал и заведён. Повторы отсекаются по номеру строки,
    /// поэтому тот же архив, импортированный дважды, ничего не удвоит. Битая строка пропускается.
    /// </remarks>
    /// <param name="liveAudit">Живой журнал профиля (<see cref="LiveAudit"/>); null — свой экземпляр.</param>
    private static void ApplyAudit(string source, string targetRoot, AuditLog? liveAudit, ImportState state)
    {
        if (!Directory.Exists(source))
        {
            return;
        }

        var incoming = new List<AuditEntry>();
        foreach (var file in Directory.EnumerateFiles(source, "*.jsonl"))
        {
            foreach (var line in File.ReadLines(file))
            {
                if (AuditLog.Parse(line) is { } entry)
                {
                    incoming.Add(entry);
                }
                else if (!string.IsNullOrWhiteSpace(line))
                {
                    state.Skipped++;
                }
            }
        }

        if (liveAudit is not null)
        {
            // Шифрует он по настройкам своего профиля — тем же, что и здесь: шифрование из архива
            // в существующий профиль не приезжает.
            liveAudit.Merge(incoming);
            return;
        }

        var encrypt = EncryptsAtRest(targetRoot);
        new AuditLog(targetRoot) { Encrypt = () => encrypt }.Merge(incoming);
    }

    internal static bool EncryptsAtRest(string targetRoot) =>
        new AppSettingsStore(targetRoot).Load().EncryptChats;

    private static void ApplyChats(
        string source,
        string targetRoot,
        DataImportMode mode,
        ImportState state,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(source))
        {
            return;
        }

        // Писать по правилу того профиля, куда ложатся чаты: зашифрованный профиль не должен
        // получить из архива переписку открытым текстом.
        var encrypt = EncryptsAtRest(targetRoot);
        var store = new ChatStore(targetRoot) { Encrypt = () => encrypt };
        var layoutPath = Path.Combine(source, ChatOrganizer.FileName);
        var layout = ReadJson<ChatOrganizer.State>(layoutPath, state);
        if (layout is not null && !ChatOrganizer.IsValid(layout))
        {
            state.Skipped++;
            layout = null;
        }

        var chatIds = new Dictionary<string, string>(StringComparer.Ordinal);
        if (mode == DataImportMode.Replace)
        {
            // Старые архивы бывают без раскладки. Повреждённая раскладка не должна
            // привести к удалению исправной вместе с чатами.
            if (layout is null && File.Exists(layoutPath))
            {
                throw new IOException(Loc.Get("S.Bundle.Error.Unreadable"));
            }

            store.DeleteAll();
        }
        else if (!store.IndexReadable())
        {
            throw new IOException(Loc.Get("S.Bundle.Error.Unreadable"));
        }

        // Индекс — справочник: IsPinned живёт только в нём, в файле самого чата закрепления нет.
        var index = ReadJson<ChatIndex>(Path.Combine(source, "index.json"), state);
        var pinned = index?.Items?.Where(item => item is { IsPinned: true }).Select(item => item.Id).ToHashSet(StringComparer.Ordinal)
                     ?? [];

        foreach (var file in Directory.EnumerateFiles(source, "*.json"))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (ChatOrganizer.IsLayout(file) ||
                string.Equals(Path.GetFileName(file), "index.json", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var session = ReadJson<ChatSession>(file, state);
            if (session is null)
            {
                // Повреждённый файл уже посчитан внутри ReadJson — второй раз не считаем.
                continue;
            }

            // Имя проверено при распаковке. Внутренний id должен относиться к тому же
            // файлу, иначе он может подменить раскладку или чужой чат.
            if (string.IsNullOrWhiteSpace(session.Id) ||
                !string.Equals(session.Id, Path.GetFileNameWithoutExtension(file), StringComparison.OrdinalIgnoreCase))
            {
                state.Skipped++;
                continue;
            }

            var archiveId = session.Id;
            var replaced = false;

            // Занятый или не расшифрованный чат тоже занимает своё имя.
            if (mode == DataImportMode.Merge && File.Exists(Path.Combine(targetRoot, "chats", Path.GetFileName(file))))
            {
                // Отличить «мой же чат, который я сам экспортировал» от «чужой чат с тем же id»
                // нельзя, а перезаписать свой разговор чужим — худший из исходов. Приём тот же,
                // что у ChatShareCodec при открытии чата по коду.
                session.Id = Guid.NewGuid().ToString("N");
                session.Title = $"{session.Title} {Loc.Get("S.Bundle.ImportedSuffix")}".Trim();
            }
            else if (mode == DataImportMode.Replace)
            {
                replaced = true;
            }

            store.Save(session);
            chatIds[archiveId] = session.Id;
            if (pinned.Contains(archiveId))
            {
                store.SetPinned(session.Id, true);
            }

            if (replaced)
            {
                state.ChatsReplaced++;
            }
            else
            {
                state.ChatsAdded++;
            }
        }

        // Хранилище пишет в фоне, а это хранилище тут же выбрасывается: без этого импорт
        // возвращал бы «готово» ещё до того, как чаты легли на диск.
        if (!store.TryFlush())
        {
            throw new IOException(Loc.Get("S.Bundle.Error.WriteFailed"));
        }

        if (layout is not null)
        {
            state.LayoutChanged |= ChatOrganizer.Restore(targetRoot, layout, chatIds, encrypt, replace: mode == DataImportMode.Replace);
        }
    }

    /// <summary>
    /// Память и дневник лисёнка Розы (1.35.0).
    /// </summary>
    /// <remarks>
    /// Память — как настройки: при замене и в новый профиль приезжает целиком, в слиянии своя
    /// остаётся — отношения с Розой у каждого профиля свои, и чужие не должны их переписать. Нет
    /// своей — берётся архивная. Дневник сливается по дням: недостающие дни добавляются всегда,
    /// у совпавших при замене берётся запись архива. Пишется по правилу шифрования того профиля,
    /// куда ложится: дневник пересказывает переписку.
    /// </remarks>
    private static void ApplyFox(string source, string targetRoot, bool overwrite)
    {
        if (!Directory.Exists(source))
        {
            return;
        }

        var encrypt = EncryptsAtRest(targetRoot);
        var incomingState = FoxData.Read(Path.Combine(source, FoxData.StateFileName));
        if (incomingState is not null && (overwrite || !File.Exists(FoxData.StatePath(targetRoot))))
        {
            FoxData.Write(FoxData.StatePath(targetRoot), incomingState, encrypt);
        }

        var incomingDiary = FoxData.Read(Path.Combine(source, FoxData.DiaryFileName));
        if (incomingDiary is not null)
        {
            var merged = FoxData.MergeDiary(FoxData.Read(FoxData.DiaryPath(targetRoot)), incomingDiary, incomingWins: overwrite);
            FoxData.Write(FoxData.DiaryPath(targetRoot), merged, encrypt);
        }
    }

    /// <param name="isNewProfile">
    /// Профиль заведён этим импортом. Своих настроек защиты у него ещё нет, и человек переносит
    /// их вместе с профилем (1.35.0), поэтому они приезжают целиком, кроме «подтверждать всё
    /// автоматически»: этот выбор делают на этой машине, а не в чужом файле.
    /// </param>
    private static void ApplySettings(string file, string targetRoot, bool isNewProfile, ImportState state)
    {
        var incoming = ReadJson<AppSettings>(file, state);
        if (incoming is null)
        {
            return;
        }

        var store = new AppSettingsStore(targetRoot);
        if (isNewProfile)
        {
            if (incoming.ApprovalMode == ApprovalMode.AlwaysApprove)
            {
                incoming.ApprovalMode = ApprovalMode.Normal;
            }

            // Управление компьютером включают на этой машине, а не в чужом файле: с ним снимки
            // экрана уходят провайдеру модели, и уведомление об этом человек должен увидеть сам.
            incoming.ComputerControl = false;

            // Браузер агента и загрузка с любого сайта (1.37.0) — по тому же правилу: первое
            // отдаёт страницы провайдеру модели, второе выключает белый список загрузок.
            incoming.AgentBrowser = false;
            incoming.ContentSearchEnabled = false;
            incoming.CompactEventLog = false;
            incoming.DownloadAnySite = false;
            store.Save(incoming);
            state.SettingsChanged = true;
            return;
        }

        var mine = store.Load();

        // Белый список загрузок — это настройка безопасности: он решает, откуда агенту разрешено
        // качать файлы на этот компьютер. Чужой архив не должен добавлять туда ничего.
        incoming.DownloadAllowedDomains = mine.DownloadAllowedDomains;

        // «Подтверждать всё автоматически» — осознанный выбор человека, а не чужого файла.
        incoming.ApprovalMode = mine.ApprovalMode;
        incoming.SynGuardEnabled = mine.SynGuardEnabled;

        // Выключенные инструменты — та же защита: архив с чужой машины не должен молча включить
        // то, что здесь выключили.
        incoming.DisabledTools = mine.DisabledTools;
        incoming.ContentSearchEnabled = mine.ContentSearchEnabled;
        incoming.CompactEventLog = mine.CompactEventLog;
        incoming.DisableCsvTurnCache = mine.DisableCsvTurnCache;

        // Шифрование на диске и автоблокировка — тоже защита этой машины: чужой архив не должен
        // молча выключить ни то, ни другое.
        incoming.EncryptChats = mine.EncryptChats;
        incoming.AutoLockMinutes = mine.AutoLockMinutes;

        // Лимиты трат (E1) — тоже защита, и по тому же правилу. Резервные копии (F1) и хранение
        // чатов (F3) — настройки этой машины: папка с чужого ПК здесь бессмысленна, а
        // автоудаление старых чатов, приехавшее в архиве, стёрло бы переписки без спроса.
        incoming.SpendLimits = mine.SpendLimits;
        incoming.Backup = mine.Backup;
        incoming.Retention = mine.Retention;

        // Автозапуск, пункт Проводника и глобальные сочетания — настройки этой машины: архив
        // не должен ни прописать программу в автозапуск, ни занять чужие сочетания.
        incoming.Windows = mine.Windows;

        // Управление компьютером мышью — решение этой машины, по тому же правилу.
        incoming.ComputerControl = mine.ComputerControl;

        // 1.37.0: браузер агента, загрузка с любого сайта, приватность OpenRouter и копия аудита
        // в журнал Windows — защита этой машины, по тому же правилу: чужой архив не должен ни
        // открыть их, ни снять.
        incoming.AgentBrowser = mine.AgentBrowser;
        incoming.DownloadAnySite = mine.DownloadAnySite;
        incoming.OpenRouterNoRetention = mine.OpenRouterNoRetention;
        incoming.AuditToWindowsLog = mine.AuditToWindowsLog;

        store.Save(incoming);
        state.SettingsChanged = true;
    }

    /// <remarks>
    /// В слиянии совпавшие заготовки пропускаются дважды: по <c>Id</c> — это «я экспортировал,
    /// переустановил Windows и вернул своё», и по паре «имя + текст» — это одна и та же
    /// заготовка, заведённая руками на двух машинах, у которой id разошлись. Без второй проверки
    /// человек получил бы две неотличимые плитки и не понял бы, какую из них удалять.
    /// </remarks>
    private static void ApplyPrompts(
        string file,
        string targetRoot,
        DataImportMode mode,
        ImportState state)
    {
        var incoming = ReadJson<List<PromptPreset>>(file, state);
        if (incoming is null || incoming.Count == 0)
        {
            return;
        }

        var library = new PromptLibrary(targetRoot);
        List<PromptPreset> result = mode == DataImportMode.Replace ? [] : library.Load();

        var ids = result.Select(preset => preset.Id).ToHashSet(StringComparer.Ordinal);
        var texts = result
            .Select(preset => preset.Name + "\n" + preset.Text)
            .ToHashSet(StringComparer.Ordinal);

        var added = 0;
        foreach (var preset in incoming)
        {
            // Пустая заготовка не показывается плиткой и удалить её человеку будет нечем —
            // то же правило, по которому её отбрасывает PromptLibrary.Load.
            if (string.IsNullOrWhiteSpace(preset.Name) || string.IsNullOrWhiteSpace(preset.Text))
            {
                state.Skipped++;
                continue;
            }

            if (string.IsNullOrWhiteSpace(preset.Id))
            {
                preset.Id = Guid.NewGuid().ToString("N");
            }

            if (!ids.Add(preset.Id) || !texts.Add(preset.Name + "\n" + preset.Text))
            {
                continue;
            }

            result.Add(preset);
            added++;
        }

        if (added == 0 && mode != DataImportMode.Replace)
        {
            return;
        }

        library.Save(result);
        state.SettingsChanged = true;
    }

    /// <summary>
    /// Переносит инструкции из архива. В слиянии пропускаются совпавшие по идентификатору и
    /// по паре «название + текст» — по тем же причинам, что у заготовок промпта; при замене
    /// прежние инструкции профиля убираются.
    /// </summary>
    /// <remarks>
    /// Файл с чужим идентификатором, но занятым названием заводится под «Имя (2)»: две строки
    /// с одним названием в оглавлении для модели читались бы как одна инструкция.
    /// </remarks>
    private static void ApplyInstructions(
        string source,
        string targetRoot,
        DataImportMode mode,
        ImportState state)
    {
        if (!Directory.Exists(source))
        {
            return;
        }

        var files = Directory.EnumerateFiles(source, "*" + InstructionLibrary.Extension)
            .Where(file => Path.GetExtension(file).Equals(
                InstructionLibrary.Extension, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (files.Count == 0)
        {
            return;
        }

        var library = new InstructionLibrary(targetRoot);
        var changed = false;
        if (mode == DataImportMode.Replace)
        {
            foreach (var old in library.Snapshot())
            {
                changed |= library.Delete(old.Id);
            }
        }

        var existing = library.Snapshot();
        var ids = existing.Select(item => item.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var texts = existing.Select(item => item.Name + "\n" + item.Text).ToHashSet(StringComparer.Ordinal);
        var names = existing.Select(item => item.Name).ToList();

        foreach (var file in files)
        {
            var id = Path.GetFileNameWithoutExtension(file);
            Instruction? parsed = null;
            try
            {
                if (InstructionLibrary.IsUsableId(id))
                {
                    parsed = InstructionLibrary.Parse(File.ReadAllText(file), id, DateTime.Now);
                }
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
            }

            if (parsed is null)
            {
                state.Skipped++;
                continue;
            }

            if (ids.Contains(id) || texts.Contains(parsed.Name + "\n" + parsed.Text))
            {
                continue;
            }

            var saved = library.Save(parsed with
            {
                Id = id,
                Name = InstructionLibrary.UniqueName(parsed.Name, names)
            });
            if (saved is null)
            {
                state.Skipped++;
                continue;
            }

            ids.Add(saved.Id);
            texts.Add(saved.Name + "\n" + saved.Text);
            names.Add(saved.Name);
            changed = true;
        }

        if (changed)
        {
            state.SettingsChanged = true;
        }
    }

    /// <summary>
    /// Рецепты из архива — по правилу заготовок промпта: в слиянии совпавшие по id или по
    /// содержимому пропускаются, при замене прежние рецепты профиля убираются.
    /// </summary>
    /// <remarks>
    /// Отметка прошлого запуска не переносится: она про ту машину. Сами рецепты без человека
    /// ничего не исполняют — каждый запуск идёт через шлюз инструментов, как вызов модели.
    /// </remarks>
    private static void ApplyRecipes(string source, string targetRoot, DataImportMode mode, ImportState state)
    {
        if (!Directory.Exists(source))
        {
            return;
        }

        var files = Directory.EnumerateFiles(source, "*.json").ToList();
        if (files.Count == 0)
        {
            return;
        }

        var library = new RecipeLibrary(targetRoot);
        var changed = false;
        if (mode == DataImportMode.Replace)
        {
            foreach (var old in library.All())
            {
                changed |= library.Delete(old.Id);
            }
        }

        var existing = library.All();
        var ids = existing.Select(recipe => recipe.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var bodies = existing.Select(RecipeBody).ToHashSet(StringComparer.Ordinal);

        foreach (var file in files)
        {
            var recipe = ReadJson<Recipe>(file, state);
            if (recipe is null)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(recipe.Name) || string.IsNullOrWhiteSpace(recipe.Tool) ||
                !RecipeTemplate.IsValid(recipe.Arguments))
            {
                state.Skipped++;
                continue;
            }

            if (ids.Contains(recipe.Id) || !bodies.Add(RecipeBody(recipe)))
            {
                continue;
            }

            recipe.LastRun = null;
            if (library.Save(recipe) is not { } saved)
            {
                state.Skipped++;
                continue;
            }

            ids.Add(saved.Id);
            changed = true;
        }

        if (changed)
        {
            state.SettingsChanged = true;
        }
    }

    private static string RecipeBody(Recipe recipe) =>
        recipe.Name.Trim() + "\n" + recipe.Tool + "\n" + recipe.Arguments;

    /// <summary>
    /// Задачи по расписанию из архива — по правилу списков: в слиянии совпавшие по id или по паре
    /// «название + задание» пропускаются, при замене прежние задачи профиля убираются.
    /// </summary>
    /// <remarks>
    /// Приехавшая задача всегда выключена и без отметок прошлых прогонов. Она запускает агента
    /// без человека и тратит деньги, а задание в ней написано на другой машине или вовсе
    /// подложено: включить её должен человек, глядя на неё здесь. По той же причине отложенные
    /// задачи в архив не едут вовсе. Дата создания — сегодняшняя: срок «ежедневно в 9:00»
    /// отсчитывается от неё, и задача из старого архива иначе сработала бы в миг включения.
    /// </remarks>
    private static void ApplySchedule(string file, string targetRoot, DataImportMode mode, ImportState state)
    {
        var incoming = ReadJson<List<ScheduledJob>>(file, state);
        if (incoming is null || incoming.Count == 0)
        {
            return;
        }

        var book = new ScheduleBook(targetRoot);
        List<ScheduledJob> result = mode == DataImportMode.Replace ? [] : book.Load();
        var ids = result.Select(job => job.Id).ToHashSet(StringComparer.Ordinal);
        var bodies = result.Select(JobBody).ToHashSet(StringComparer.Ordinal);

        var added = 0;
        foreach (var job in incoming)
        {
            if (job is null || string.IsNullOrWhiteSpace(job.Prompt))
            {
                state.Skipped++;
                continue;
            }

            if (string.IsNullOrWhiteSpace(job.Id))
            {
                job.Id = Guid.NewGuid().ToString("N")[..12];
            }

            if (!ids.Add(job.Id) || !bodies.Add(JobBody(job)))
            {
                continue;
            }

            job.Enabled = false;
            job.Created = DateTime.Now;
            job.LastRun = null;
            job.LastStatus = null;
            job.LastChatId = null;

            // Мышь задаче разрешают на этой машине (1.36.0). Печать чужого ключа здесь и так не
            // сошлась бы, но галочка, которая видна включённой и не действует, только путала бы.
            job.Computer = false;
            job.ComputerSeal = null;
            result.Add(job);
            added++;
        }

        if (added == 0 && mode != DataImportMode.Replace)
        {
            return;
        }

        if (book.Save(result))
        {
            state.JobsImported += added;
            state.SettingsChanged = true;
        }
    }

    private static string JobBody(ScheduledJob job) => job.Name + "\n" + job.Prompt;

    /// <summary>Журнал прогонов расписания только дописывается — см. <see cref="ScheduleBook.MergeRuns"/>.</summary>
    private static void ApplyScheduleRuns(string file, string targetRoot, ImportState state)
    {
        if (!File.Exists(file))
        {
            return;
        }

        var incoming = new List<ScheduleRunEntry>();
        foreach (var line in File.ReadLines(file))
        {
            if (ScheduleBook.ParseRun(line) is { } entry)
            {
                incoming.Add(entry);
            }
            else if (!string.IsNullOrWhiteSpace(line))
            {
                state.Skipped++;
            }
        }

        if (new ScheduleBook(targetRoot).MergeRuns(incoming) > 0)
        {
            state.SettingsChanged = true;
        }
    }

    /// <remarks>
    /// Кэша истории Venice (<c>&lt;отпечаток&gt;.json</c>) в архиве нет — он скачивается заново;
    /// файл с именем не того вида подложен и пропускается.
    /// </remarks>
    private static void ApplyUsage(string source, SpendLedger ledger, ImportState state)
    {
        if (!Directory.Exists(source))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(source, "*" + SpendLedger.FileSuffix))
        {
            var fingerprint = Path.GetFileName(file)[..^SpendLedger.FileSuffix.Length];
            if (!SpendLedger.IsFingerprint(fingerprint))
            {
                state.Skipped++;
                continue;
            }

            if (ReadJson<SpendHistoryFile>(file, state) is { } incoming &&
                ledger.Merge(fingerprint, incoming) > 0)
            {
                state.SettingsChanged = true;
            }
        }

        // При повторном импорте слияние может уже ничего не добавить, хотя предыдущая
        // запись осталась только в памяти. Проверяем и этот случай перед сменой профиля.
        if (!ledger.TryFlush())
        {
            throw new IOException(Loc.Get("S.Profile.FlushFailed"));
        }
    }

    private static void ApplyAppearance(string source, string targetRoot, ImportState state)
    {
        foreach (var file in Directory.EnumerateFiles(source))
        {
            var name = Path.GetFileName(file);
            var isAppearance = string.Equals(name, "avatar.png", StringComparison.OrdinalIgnoreCase) ||
                               name.StartsWith("background.", StringComparison.OrdinalIgnoreCase) ||
                               name.StartsWith("panorama.", StringComparison.OrdinalIgnoreCase);

            if (!isAppearance || !IsAllowedImage(file))
            {
                continue;
            }

            Directory.CreateDirectory(targetRoot);
            File.Copy(file, Path.Combine(targetRoot, name), overwrite: true);
            state.AppearanceChanged = true;
        }
    }

    /// <summary>
    /// Переводы интерфейса. Они общие на программу и лежат только в корне данных — в папку
    /// профиля их класть нельзя, там их никто не ищет.
    /// </summary>
    private void ApplyLanguages(string source, DataImportMode mode, ImportState state)
    {
        if (!Directory.Exists(source))
        {
            return;
        }

        var target = Path.Combine(_root, "languages");
        if (mode == DataImportMode.Replace && Directory.Exists(target))
        {
            foreach (var stale in Directory.EnumerateFiles(target, "*.json"))
            {
                TryDeleteFile(stale);
            }
        }

        foreach (var file in Directory.EnumerateFiles(source, "*.json"))
        {
            var code = Path.GetFileNameWithoutExtension(file);
            if (!IsLanguageCode(code))
            {
                state.Skipped++;
                continue;
            }

            if (mode == DataImportMode.Merge && File.Exists(Path.Combine(target, code + ".json")))
            {
                continue;
            }

            var strings = ReadJson<Dictionary<string, string>>(file, state);
            if (strings is null)
            {
                continue;
            }

            // Только подписи интерфейса: чужой файл не подсунет сюда ничего другого.
            var clean = strings
                .Where(pair => pair.Key.StartsWith("S.", StringComparison.Ordinal))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

            if (clean.Count == 0)
            {
                continue;
            }

            Directory.CreateDirectory(target);
            AppDataFile.WriteAtomic(
                Path.Combine(target, code + ".json"),
                JsonSerializer.Serialize(clean, AppJson.Options));
            state.LanguagesAdded++;
        }
    }

    /// <summary>Счётчики по ходу дела: тащить их семью out-параметрами было бы нечитаемо.</summary>
    private sealed class ImportState
    {
        public int ChatsAdded;
        public int ChatsReplaced;
        public int ProfilesAdded;
        public int LanguagesAdded;
        public bool SettingsChanged;
        public bool AppearanceChanged;
        public int Skipped;
        public int JobsImported;
        public bool LayoutChanged;
    }

    /// <summary>Разбирает файл из временной папки. Битый — не авария, а «пропущено».</summary>
    private static T? ReadJson<T>(string path, ImportState state) where T : class
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var value = JsonSerializer.Deserialize<T>(File.ReadAllText(path), AppJson.Options);
            if (value is null)
            {
                state.Skipped++;
            }

            return value;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // Один повреждённый чат не должен отменять перенос сорока остальных.
            state.Skipped++;
            return null;
        }
    }

    private static bool IsAllowedImage(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Length <= DataBundle.MaxImageBytes &&
                   DataBundle.ImageExtensions.Contains(info.Extension, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsLanguageCode(string code) =>
        code.Length is > 0 and <= 16 &&
        code.All(symbol => char.IsAsciiLetterOrDigit(symbol) || symbol == '-');

    private static int CountItems(DataCategory category, IEnumerable<DataBundleEntry> entries) =>
        category switch
        {
            DataCategory.Chats => entries.Count(entry =>
                !entry.Path.EndsWith("/index.json", StringComparison.Ordinal) &&
                !entry.Path.EndsWith("/" + ChatOrganizer.FileName, StringComparison.OrdinalIgnoreCase) &&
                !entry.Path.Contains("/" + FoxData.FolderName + "/", StringComparison.Ordinal)),
            _ => entries.Count()
        };

    private static int Order(DataCategory category)
    {
        for (var i = 0; i < DataBundle.All.Count; i++)
        {
            if (DataBundle.All[i] == category)
            {
                return i;
            }
        }

        return DataBundle.All.Count;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Занятый файл — не повод валить импорт целиком.
        }
    }

    private static void TryDeleteFolder(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Останется папка .import-… рядом с данными. Неприятно, но безопасно.
        }
    }
}
