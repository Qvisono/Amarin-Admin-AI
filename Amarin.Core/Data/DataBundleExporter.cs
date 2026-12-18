using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace Amarin.Core;

/// <summary>Сколько всего в одной категории — то, что видно в строке с галочкой.</summary>
/// <param name="Items">Человеческое число: чатов, профилей, языков. Для прочего — число файлов.</param>
public sealed record DataBundleCategoryInfo(DataCategory Category, int Items, long Bytes);

/// <summary>Что уедет в архив.</summary>
/// <param name="ByCategory">Только непустые категории: «0 файлов» в списке — шум.</param>
public sealed record DataBundlePlan(
    IReadOnlyList<DataBundleCategoryInfo> ByCategory,
    int Files,
    long Bytes)
{
    public static DataBundlePlan Empty { get; } = new([], 0, 0);
}

/// <summary>Отказ до публикации архива, для которого окно может подсказать причину.</summary>
internal sealed class DataBundleExportException(DataBundleError error, Exception? inner = null)
    : IOException(Loc.Get(error == DataBundleError.EmptyArchive
        ? "S.Bundle.Export.Empty"
        : DataBundle.ErrorKey(error)), inner)
{
    public DataBundleError Error { get; } = error;
}

/// <summary>
/// Сборка архива с данными пользователя.
/// </summary>
/// <remarks>
/// Ходит по диску, поэтому зовётся не с потока интерфейса. Раскладку архива и правило двух осей
/// описывает <see cref="DataBundle"/>.
/// </remarks>
public sealed class DataBundleExporter
{
    private readonly string _root;
    private readonly string _activeProfileId;

    /// <param name="rootDirectory">
    /// Корень данных. <c>null</c> — <see cref="AppPaths.Root"/>; тесты передают временную папку,
    /// чтобы не трогать файлы живого пользователя.
    /// </param>
    /// <param name="activeProfileId">Чей профиль ляжет в корень архива.</param>
    public DataBundleExporter(string? rootDirectory = null, string? activeProfileId = null)
    {
        _root = string.IsNullOrWhiteSpace(rootDirectory) ? AppPaths.Root : rootDirectory;
        _activeProfileId = string.IsNullOrWhiteSpace(activeProfileId)
            ? ProfileStore.DefaultProfileId
            : activeProfileId;
    }

    /// <summary>Сколько и чего уедет, без записи на диск.</summary>
    public DataBundlePlan Plan(DataCategory categories, CancellationToken cancellationToken = default)
    {
        var sources = Collect(categories, cancellationToken);
        if (sources.Count == 0)
        {
            return DataBundlePlan.Empty;
        }

        var byCategory = sources
            .GroupBy(source => source.Category)
            .Select(group => new DataBundleCategoryInfo(
                group.Key,
                CountItems(group.Key, group),
                group.Sum(source => source.Bytes)))
            .OrderBy(info => Order(info.Category))
            .ToList();

        return new DataBundlePlan(byCategory, sources.Count, sources.Sum(source => source.Bytes));
    }

    /// <summary>
    /// Пишет архив и возвращает его опись.
    /// </summary>
    /// <remarks>
    /// Сначала во временный файл рядом, потом переименование: прерванный на середине экспорт не
    /// должен оставить полуфабрикат под правильным именем — человек решит, что копия у него есть.
    /// </remarks>
    /// <exception cref="IOException">Диск полон, файл занят, путь недоступен.</exception>
    public DataBundleManifest Write(
        string archivePath,
        DataCategory categories,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);

        var sources = Collect(categories, cancellationToken, flushSettings: true);
        var manifest = new DataBundleManifest
        {
            AppVersion = AppVersion(),
            CreatedAt = DateTime.Now,
            ActiveProfileId = _activeProfileId,
            Categories = DataBundle.All.Where(c => categories.HasFlag(c)).ToList()
        };

        // Удалять при сбое можно только созданный нами файл, поэтому открываем его до try.
        var temporary = Path.Combine(Path.GetDirectoryName(archivePath) ?? "", $".{Guid.NewGuid():N}.tmp");
        var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (file)
            {
                // Optimal, а не SmallestSize: чаты — это в основном base64 вложений, где разница
                // между уровнями сжатия исчисляется процентами, а временем — минутами.
                using var archive = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true);

                foreach (var source in sources)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var bytes = ReadSource(source);
                    if (bytes is null)
                    {
                        continue;
                    }

                    var entry = archive.CreateEntry(source.ArchivePath, CompressionLevel.Optimal);
                    using (var stream = entry.Open())
                    {
                        stream.Write(bytes);
                    }

                    manifest.Entries.Add(new DataBundleEntry
                    {
                        Path = source.ArchivePath,
                        Category = source.Category,
                        ProfileId = source.ProfileId,
                        Bytes = bytes.Length
                    });
                }

                if (manifest.Entries.Count == 0)
                {
                    throw new DataBundleExportException(DataBundleError.EmptyArchive);
                }

                var description = archive.CreateEntry(DataBundle.ManifestName, CompressionLevel.Optimal);
                using var writer = new StreamWriter(description.Open(), new UTF8Encoding(false));
                writer.Write(JsonSerializer.Serialize(manifest, DataBundle.Json));
            }

            File.Move(temporary, archivePath, overwrite: true);
            return manifest;
        }
        catch
        {
            TryDelete(temporary);
            throw;
        }
    }

    /// <summary>Один файл, отобранный для архива.</summary>
    /// <param name="SourcePath">Где лежит на диске; пусто для собранного на лету реестра.</param>
    /// <param name="ArchivePath">Куда ляжет внутри архива.</param>
    /// <param name="ProfileId">Пусто — активный профиль, он живёт в корне архива.</param>
    /// <param name="Payload">Готовое содержимое: так едет санированный profiles.json.</param>
    private sealed record Source(
        string SourcePath,
        string ArchivePath,
        DataCategory Category,
        string ProfileId,
        long Bytes,
        byte[]? Payload = null);

    private List<Source> Collect(DataCategory categories, CancellationToken cancellationToken, bool flushSettings = false)
    {
        var sources = new List<Source>();
        if (categories == DataCategory.None || !Directory.Exists(_root))
        {
            return sources;
        }

        var registry = new ProfileStore(_root).Load();
        var activeRoot = DataRootFor(_activeProfileId);

        // Активный профиль — в корень архива, чем бы он ни был. Так его чаты приезжают к
        // получателю как чаты того профиля, под которым тот работает.
        var isDefault = ProfileStore.IsDefault(_activeProfileId);
        var activeCategories = isDefault ? categories : categories & ~DataCategory.Languages;
        AddFolder(sources, activeRoot, DataBundle.DataPrefix, "", "", activeCategories, cancellationToken, flushSettings);

        // Языки общие для всех профилей и лежат только в корне данных, поэтому у неосновного
        // активного профиля их надо забрать отдельным проходом — в его папке их нет.
        if (!isDefault)
        {
            AddFolder(
                sources,
                Path.Combine(_root, "languages"),
                DataBundle.DataPrefix + "languages/",
                "languages/",
                "",
                categories & DataCategory.Languages,
                cancellationToken,
                flushSettings);
        }

        if (!categories.HasFlag(DataCategory.Profiles))
        {
            return sources;
        }

        // Реестр — из хранилища, а не байтами с диска: так в архив едет то, что программа
        // прочла и признала, а не запасная копия или недописанный файл. С 1.35.0 — вместе с
        // паролями профилей: человек переносит профили на новую машину и ждёт их там с теми же
        // паролями. Какой пароль импорт поставит, а какой нет, решает DataBundleImporter.Adopt.
        var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(registry, AppJson.Options));
        sources.Add(new Source(
            "",
            DataBundle.DataPrefix + "profiles.json",
            DataCategory.Profiles,
            "",
            payload.Length,
            payload));

        // Все остальные профили — в свои папки, включая default, если активен не он: его данные
        // лежат в корне данных, но в корень архива уже уехал активный.
        foreach (var profile in registry.Profiles)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (profile.Id == _activeProfileId)
            {
                continue;
            }

            AddFolder(
                sources,
                DataRootFor(profile.Id),
                $"{DataBundle.DataPrefix}{DataBundle.ProfilesFolder}/{profile.Id}/",
                "",
                profile.Id,

                // Языки общие на программу и уже уехали в корень архива: у default-профиля,
                // если активен не он, папка languages лежит прямо в его корне данных, и без
                // этой оговорки переводы попали бы в архив дважды.
                categories & ~DataCategory.Languages,
                cancellationToken,
                flushSettings);
        }

        return sources;
    }

    /// <summary>Складывает в список всё подходящее из одной папки, вместе с вложенными.</summary>
    /// <param name="classifyPrefix">
    /// Приставка, которую видит классификатор. Нужна, когда папку обходят саму по себе: по имени
    /// «ru.json» категорию не определить, а по «languages/ru.json» — можно.
    /// </param>
    private static void AddFolder(
        List<Source> sources,
        string folder,
        string archivePrefix,
        string classifyPrefix,
        string profileId,
        DataCategory categories,
        CancellationToken cancellationToken,
        bool flushSettings)
    {
        if (categories == DataCategory.None || !Directory.Exists(folder))
        {
            return;
        }

        var hasPendingSettings = false;
        if (categories.HasFlag(DataCategory.Settings))
        {
            var store = new AppSettingsStore(folder);
            if (flushSettings)
            {
                // В отличие от тихого сброса при выходе, здесь ошибка должна остановить экспорт.
                store.Flush();
            }
            else if (store.PendingText is { } text)
            {
                // Сводка ничего не записывает. Учитываем и первую запись, и замену старого
                // файла, включая метку UTF-8, которую добавит AppDataFile.WriteAtomic.
                hasPendingSettings = true;
                var size = Encoding.UTF8.Preamble.Length + Encoding.UTF8.GetByteCount(text);
                sources.Add(new Source(store.FilePath, archivePrefix + "settings.json", DataCategory.Settings, profileId, size));
            }
        }

        foreach (var file in FileWalk.Files(folder, cancellationToken))
        {
            var relative = DataBundle.Relative(folder, file.FullName);

            // Папки профилей лежат под тем же корнем, что и default-профиль: без этого их файлы
            // уехали бы дважды — и в корень архива, и в свою папку.
            if (relative.StartsWith(DataBundle.ProfilesFolder + "/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var category = DataBundle.CategoryOf(classifyPrefix + relative);
            if (category == DataCategory.None || !categories.HasFlag(category))
            {
                continue;
            }

            // Реестр профилей едет отдельно, прочитанным из хранилища (см. Collect): забрать его
            // здесь заодно значило бы положить в архив вторую копию того же файла.
            if (string.Equals(relative, "profiles.json", StringComparison.OrdinalIgnoreCase) ||
                (hasPendingSettings && string.Equals(relative, "settings.json", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (category == DataCategory.Appearance && file.Length > DataBundle.MaxImageBytes)
            {
                continue;
            }

            sources.Add(new Source(
                file.FullName,
                archivePrefix + relative,
                category,
                profileId,
                file.Length));
        }
    }

    private string DataRootFor(string profileId) => new ProfileStore(_root).DataRootFor(profileId);

    /// <summary>Место категории в списке — чтобы сводка шла в том же порядке, что и галочки.</summary>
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

    private static int CountItems(DataCategory category, IEnumerable<Source> sources) => category switch
    {
        // Человек считает чатами переписки. Индекс, раскладка, память и дневник Розы
        // едут в той же категории, но чатами не считаются.
        DataCategory.Chats => sources.Count(source =>
            !source.ArchivePath.EndsWith("/index.json", StringComparison.OrdinalIgnoreCase) &&
            !source.ArchivePath.EndsWith("/" + ChatOrganizer.FileName, StringComparison.OrdinalIgnoreCase) &&
            !source.ArchivePath.Contains("/" + FoxData.FolderName + "/", StringComparison.OrdinalIgnoreCase)),
        _ => sources.Count()
    };

    private static byte[]? ReadSource(Source source)
    {
        if (source.Payload is not null)
        {
            return source.Payload;
        }

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(source.SourcePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Живые журналы и чаты могут исчезнуть между обходом и чтением. Потеря выбранных
            // настроек критична: неполная копия могла бы заменить последнюю исправную.
            if (source.Category == DataCategory.Settings)
            {
                throw new DataBundleExportException(DataBundleError.Unreadable, ex);
            }

            return null;
        }

        if (source.Category == DataCategory.Settings &&
            string.Equals(Path.GetFileName(source.SourcePath), "settings.json", StringComparison.OrdinalIgnoreCase))
        {
            // Проверяем именно те байты, которые попадут в архив. Load() мог бы вместо них
            // вернуть запасную копию или заводские значения.
            using var reader = new StreamReader(new MemoryStream(bytes, writable: false));
            try
            {
                if (!AppSettingsStore.IsReadable(reader.ReadToEnd()))
                {
                    throw new DataBundleExportException(DataBundleError.Unreadable);
                }
            }
            catch (JsonException ex)
            {
                throw new DataBundleExportException(DataBundleError.Unreadable, ex);
            }
        }

        return source.Category switch
        {
            DataCategory.Chats => OpenChat(bytes, source.SourcePath),
            DataCategory.Audit => OpenAudit(bytes),
            _ => bytes
        };
    }

    /// <summary>
    /// Чат в архив — открытым текстом, даже если на диске он зашифрован.
    /// </summary>
    /// <remarks>
    /// Шифр DPAPI привязан к учётной записи Windows, и на другой машине такой файл не прочтёт
    /// никто, включая владельца: архив ради переноса стал бы бесполезен. Не расшифровавшийся
    /// здесь файл (сам перенесён с другой машины) пропускается — его и так никто не прочтёт.
    /// Защитить сам архив можно паролем (<see cref="PasswordEnvelope"/>).
    /// </remarks>
    /// <remarks>
    /// Вложения, вынесенные в папку чата (F4), возвращаются внутрь файла: архив — это перенос,
    /// а импорт на той стороне вынесет их снова по своим правилам. Папки вложений в архив поэтому
    /// не входят вовсе (<see cref="DataBundle.CategoryOf"/>).
    /// </remarks>
    private static byte[]? OpenChat(byte[] bytes, string path)
    {
        if (AtRestCipher.DecryptFile(bytes) is not { } text)
        {
            return null;
        }

        if (!ChatAttachmentFiles.HasRefs(text))
        {
            return AtRestCipher.IsEncrypted(bytes) ? Encoding.UTF8.GetBytes(text) : bytes;
        }

        var folder = ChatAttachmentFiles.FolderOf(Path.GetDirectoryName(path) ?? "", Path.GetFileNameWithoutExtension(path));
        return Encoding.UTF8.GetBytes(ChatAttachmentFiles.Inline(text, sha => ChatStore.ReadBlob(folder, sha)));
    }

    /// <summary>Журнал аудита — построчно: зашифрованные строки раскрываются, чужие отбрасываются.</summary>
    private static byte[] OpenAudit(byte[] bytes)
    {
        var text = AtRestCipher.DecodeText(bytes);
        if (!text.Contains(AtRestCipher.LinePrefix, StringComparison.Ordinal))
        {
            return bytes;
        }

        var lines = text
            .Split('\n')
            .Select(line => AtRestCipher.DecryptLine(line.TrimEnd('\r')))
            .Where(line => !string.IsNullOrEmpty(line));
        return Encoding.UTF8.GetBytes(string.Join('\n', lines) + "\n");
    }

    private static string AppVersion()
    {
        var version = typeof(DataBundle).Assembly.GetName().Version;
        return version is null ? "" : $"{version.Major}.{version.Minor}.{version.Build}";
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Останется мусорный .tmp — это лучше, чем подменить исходную ошибку этой.
        }
    }
}
