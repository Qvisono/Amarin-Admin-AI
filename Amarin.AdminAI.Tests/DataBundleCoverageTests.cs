using System.Collections;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Amarin.Core;

namespace Amarin.AdminAI.Tests;

/// <summary>
/// Сторожа полноты архива данных: он обязан увозить всё, что у человека есть, а не всё, о чём
/// помнили в день, когда его писали.
/// </summary>
/// <remarks>
/// Оба теста написаны так, чтобы падать от чужой правки, а не от своей. Первый обходит
/// <see cref="AppSettings"/> отражением и потому узнаёт о новом поле в настройках сам; второй
/// перечисляет виды файлов, которые программа кладёт под корень данных, и требует категорию
/// каждому — новый вид файла без категории молча не уехал бы в архив, и заметили бы это только
/// развернув копию на другой машине.
/// </remarks>
public sealed class DataBundleCoverageTests
{
    /// <summary>
    /// Эти поля импорт намеренно оставляет свои — см. <c>DataBundleImporter.ApplySettings</c>.
    /// Белый список загрузок, режим доступа, выключенные инструменты, шифрование на диске и
    /// автоблокировка — настройки безопасности, и приезжать из чужого файла они не должны.
    /// </summary>
    private static readonly string[] NeverImported =
    [
        nameof(AppSettings.DownloadAllowedDomains),
        nameof(AppSettings.ApprovalMode),
        nameof(AppSettings.SynGuardEnabled),
        nameof(AppSettings.DisabledTools),
        nameof(AppSettings.ContentSearchEnabled),
        nameof(AppSettings.CompactEventLog),
        nameof(AppSettings.DisableCsvTurnCache),
        nameof(AppSettings.EncryptChats),
        nameof(AppSettings.AutoLockMinutes),

        // Лимиты трат — защита по тому же правилу; резервные копии — настройки этой машины.
        nameof(AppSettings.SpendLimits),
        nameof(AppSettings.Backup),

        // Хранение чатов: автоудаление, приехавшее в архиве, стёрло бы переписки без спроса.
        nameof(AppSettings.Retention),

        // Автозапуск, Проводник, трей и глобальные сочетания — настройки этой машины.
        nameof(AppSettings.Windows),

        // Управление компьютером мышью: снимки экрана уходят провайдеру, включают его здесь.
        nameof(AppSettings.ComputerControl),

        // 1.37.0: браузер агента, загрузка с любого сайта и приватность OpenRouter — та же защита.
        nameof(AppSettings.AgentBrowser),
        nameof(AppSettings.DownloadAnySite),
        nameof(AppSettings.OpenRouterNoRetention),

        // Копия журнала аудита в журнал Windows — защита этой машины, по тому же правилу.
        nameof(AppSettings.AuditToWindowsLog)
    ];

    [Fact]
    public void Every_setting_survives_an_export_and_an_import()
    {
        var source = NewRoot();
        var target = NewRoot();
        var archive = Path.Combine(Path.GetTempPath(), "amarin-all-" + Guid.NewGuid().ToString("N") + DataBundle.FileExtension);

        try
        {
            // Каждому полю — значение, отличное от умолчания: иначе потерянное поле совпало бы
            // с тем, что на другой стороне и так лежит, и тест бы этого не заметил.
            var mutated = AppSettings.CreateDefault();
            Mutate(mutated);
            ModelSlots.WriteKey(mutated, ModelSlot.QuickAsk, "quick-ask-key");
            new AppSettingsStore(source).Save(mutated);

            // Считаем от того, что легло на диск, а не от того, что мы насочиняли: часть полей
            // хранилище правит при чтении (цвет обязан быть цветом, масштаб — из списка), и
            // сравнивать надо два одинаково приведённых файла, иначе тест ловил бы нормализацию,
            // а не потерю.
            var original = new AppSettingsStore(source).Load();

            new DataBundleExporter(source).Write(archive, DataCategory.All);
            var result = new DataBundleImporter(target).Apply(archive, DataCategory.All, DataImportMode.Replace);
            Assert.True(result.Ok, result.Error.ToString());

            var restored = new AppSettingsStore(target).Load();
            foreach (var property in NeverImported)
            {
                var field = typeof(AppSettings).GetProperty(property)!;
                field.SetValue(restored, field.GetValue(original));
            }

            // Сравниваем целиком, а не по списку полей: список пришлось бы дописывать руками,
            // и ровно то поле, о котором забыли, из него бы и выпало.
            Assert.Equal(Json(original), Json(restored));
        }
        finally
        {
            Cleanup(source);
            Cleanup(target);
            TryDeleteFile(archive);
        }
    }

    [Fact]
    public void Every_setting_survives_into_a_profile_the_import_creates()
    {
        // Профиль, который заводит импорт, получает и настройки защиты (1.35.0): своих у него
        // ещё нет. Исключения — «подтверждать всё автоматически» и управление компьютером мышью
        // (1.36.0): оба включают на этой машине, а не в чужом файле.
        var source = NewRoot();
        var target = NewRoot();
        var archive = Path.Combine(Path.GetTempPath(), "amarin-new-" + Guid.NewGuid().ToString("N") + DataBundle.FileExtension);

        try
        {
            var store = new ProfileStore(source);
            store.Save(new ProfileRegistry
            {
                ActiveProfileId = ProfileStore.DefaultProfileId,
                Profiles = [new UserProfile { Id = ProfileStore.DefaultProfileId }, new UserProfile { Id = "work0001" }]
            });

            var work = store.DataRootFor("work0001");
            var mutated = AppSettings.CreateDefault();
            Mutate(mutated);
            ModelSlots.WriteKey(mutated, ModelSlot.QuickAsk, "quick-ask-key");
            mutated.ApprovalMode = ApprovalMode.ReadOnly;
            new AppSettingsStore(work).Save(mutated);
            var original = new AppSettingsStore(work).Load();

            new DataBundleExporter(source).Write(archive, DataCategory.All);
            var result = new DataBundleImporter(target).Apply(archive, DataCategory.All, DataImportMode.Merge);
            Assert.True(result.Ok, result.Error.ToString());

            var restored = new AppSettingsStore(new ProfileStore(target).DataRootFor("work0001")).Load();
            Assert.True(original.ComputerControl);
            Assert.False(restored.ComputerControl);
            restored.ComputerControl = original.ComputerControl;

            // Браузер агента и загрузка с любого сайта (1.37.0) включают здесь же, по тому же правилу.
            Assert.True(original.AgentBrowser);
            Assert.False(restored.AgentBrowser);
            restored.AgentBrowser = original.AgentBrowser;
            Assert.True(original.ContentSearchEnabled);
            Assert.False(restored.ContentSearchEnabled);
            restored.ContentSearchEnabled = original.ContentSearchEnabled;
            Assert.True(original.CompactEventLog);
            Assert.False(restored.CompactEventLog);
            restored.CompactEventLog = original.CompactEventLog;
            Assert.True(original.DownloadAnySite);
            Assert.False(restored.DownloadAnySite);
            restored.DownloadAnySite = original.DownloadAnySite;
            Assert.Equal(Json(original), Json(restored));
        }
        finally
        {
            Cleanup(source);
            Cleanup(target);
            TryDeleteFile(archive);
        }
    }

    [Theory]
    [InlineData(true, null, false)]
    [InlineData(true, 2048, false)]
    [InlineData(false, 2048, false)]
    [InlineData(true, null, true)]
    [InlineData(true, 2048, true)]
    [InlineData(false, 2048, true)]
    public void The_download_limit_and_its_saved_size_survive_the_archive(bool enabled, int? maxMb, bool newProfile)
    {
        var source = NewRoot();
        var target = NewRoot();
        var archive = Path.Combine(Path.GetTempPath(), "amarin-download-" + Guid.NewGuid().ToString("N") + DataBundle.FileExtension);
        try
        {
            var profileId = newProfile ? "work0001" : ProfileStore.DefaultProfileId;
            var profiles = new ProfileStore(source);
            profiles.Save(new ProfileRegistry
            {
                ActiveProfileId = ProfileStore.DefaultProfileId,
                Profiles = [new UserProfile { Id = ProfileStore.DefaultProfileId }, new UserProfile { Id = "work0001" }]
            });
            var settings = AppSettings.CreateDefault();
            settings.DownloadSizeLimitEnabled = enabled;
            settings.DownloadMaxSizeMb = maxMb;
            new AppSettingsStore(profiles.DataRootFor(profileId)).Save(settings);

            new DataBundleExporter(source).Write(archive, DataCategory.All);
            var imported = new DataBundleImporter(target).Apply(archive, DataCategory.All,
                newProfile ? DataImportMode.Merge : DataImportMode.Replace);

            Assert.True(imported.Ok, imported.Error.ToString());
            var restored = new AppSettingsStore(new ProfileStore(target).DataRootFor(profileId)).Load();
            Assert.Equal(enabled, restored.DownloadSizeLimitEnabled);
            Assert.Equal(maxMb, restored.DownloadMaxSizeMb);
        }
        finally
        {
            Cleanup(source);
            Cleanup(target);
            TryDeleteFile(archive);
        }
    }

    [Theory]
    [InlineData("settings.json", DataCategory.Settings)]
    [InlineData("prompts.json", DataCategory.Settings)]
    [InlineData("instructions/a1b2c3d4.md", DataCategory.Settings)]
    [InlineData("profiles.json", DataCategory.Profiles)]
    [InlineData("chats/index.json", DataCategory.Chats)]
    [InlineData("chats/abc.json", DataCategory.Chats)]
    [InlineData("languages/ru.json", DataCategory.Languages)]
    [InlineData("avatar.png", DataCategory.Appearance)]
    [InlineData("background.jpg", DataCategory.Appearance)]
    [InlineData("audit/2026-09.jsonl", DataCategory.Audit)]
    // До 1.35.0 рецепты и расписание уезжали в архив, но импорт их выбрасывал, а траты не
    // уезжали вовсе.
    [InlineData("recipes/disk1.json", DataCategory.Settings)]
    [InlineData("schedule.json", DataCategory.Settings)]
    [InlineData("schedule-runs.jsonl", DataCategory.Settings)]
    [InlineData("usage/0123456789abcdef.local.json", DataCategory.Settings)]
    [InlineData("profiles/work0001/usage/0123456789abcdef.local.json", DataCategory.Settings)]
    public void Every_kind_of_file_the_app_writes_has_a_category(string relative, DataCategory expected) =>
        Assert.Equal(expected, CategoryOf(relative));

    [Theory]
    // Кэш баланса Venice: перетрётся при первом же ходе, везти его на другую машину незачем.
    [InlineData("balance.json")]
    // Готовые выгрузки чатов — это уже копии, и класть копии в копию смысла нет.
    [InlineData("shared/chat-1.json")]
    // Записка от второго запуска программы: живёт секунды.
    [InlineData("handoff/aaa.json")]
    // Недописанный файл от AppDataFile.WriteAtomic.
    [InlineData("settings.json.tmp")]
    // Вложения, вынесенные из чата (F4): экспорт возвращает их внутрь файла чата.
    [InlineData("chats/abc/attachments/0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef.bin")]
    // Ключи — секреты; кэш журнала Venice рядом с журналом трат скачивается заново.
    [InlineData("keys.json")]
    [InlineData("usage/0123456789abcdef.json")]
    public void What_stays_out_of_the_archive_stays_out(string relative) =>
        Assert.Equal(DataCategory.None, CategoryOf(relative));

    [Fact]
    public void A_full_data_folder_arrives_in_the_archive_whole()
    {
        // Сквозная проверка того же, что перечислено по одному выше: кладём на диск по файлу
        // каждого вида и смотрим, что доехало. Опись сравнивается множеством целиком — лишний
        // файл в архиве такой же баг, как потерянный.
        var root = NewRoot();
        var archive = Path.Combine(Path.GetTempPath(), "amarin-whole-" + Guid.NewGuid().ToString("N") + DataBundle.FileExtension);

        try
        {
            new AppSettingsStore(root).Save(AppSettings.CreateDefault());
            new ProfileStore(root).Save(new ProfileRegistry());
            File.WriteAllText(Path.Combine(root, "prompts.json"), "[]");
            Directory.CreateDirectory(Path.Combine(root, "instructions"));
            File.WriteAllText(Path.Combine(root, "instructions", "a1b2c3d4.md"), "текст");
            File.WriteAllText(Path.Combine(root, "chats", "index.json"), "[]");
            File.WriteAllText(Path.Combine(root, "chats", "one.json"), "{}");
            Directory.CreateDirectory(Path.Combine(root, "languages"));
            File.WriteAllText(Path.Combine(root, "languages", "de.json"), "{}");
            File.WriteAllBytes(Path.Combine(root, "avatar.png"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(root, "background.jpg"), [4, 5, 6]);
            Directory.CreateDirectory(Path.Combine(root, "audit"));
            File.WriteAllText(Path.Combine(root, "audit", "2026-09.jsonl"), "{}\n");
            Directory.CreateDirectory(Path.Combine(root, "recipes"));
            File.WriteAllText(Path.Combine(root, "recipes", "disk1.json"), "{}");
            File.WriteAllText(Path.Combine(root, "schedule.json"), "[]");
            File.WriteAllText(Path.Combine(root, "schedule-runs.jsonl"), "{}\n");
            Directory.CreateDirectory(Path.Combine(root, "usage"));
            File.WriteAllText(Path.Combine(root, "usage", "0123456789abcdef.local.json"), "{}");

            // А это остаётся дома, и каждое по своей причине — см. What_stays_out_of_the_archive.
            File.WriteAllText(Path.Combine(root, "balance.json"), "{}");
            File.WriteAllText(Path.Combine(root, "usage", "0123456789abcdef.json"), "{}");
            Directory.CreateDirectory(Path.Combine(root, "shared"));
            File.WriteAllText(Path.Combine(root, "shared", "chat-1.json"), "{}");
            Directory.CreateDirectory(Path.Combine(root, "handoff"));
            File.WriteAllText(Path.Combine(root, "handoff", "aaa.json"), "{}");
            File.WriteAllText(Path.Combine(root, "settings.json.tmp"), "{}");

            var manifest = new DataBundleExporter(root).Write(archive, DataCategory.All);

            Assert.Equal(
                new SortedSet<string>(StringComparer.Ordinal)
                {
                    "data/audit/2026-09.jsonl",
                    "data/avatar.png",
                    "data/background.jpg",
                    "data/chats/index.json",
                    "data/chats/one.json",
                    "data/instructions/a1b2c3d4.md",
                    "data/languages/de.json",
                    "data/profiles.json",
                    "data/prompts.json",
                    "data/recipes/disk1.json",
                    "data/schedule-runs.jsonl",
                    "data/schedule.json",
                    "data/settings.json",
                    "data/usage/0123456789abcdef.local.json"
                },
                new SortedSet<string>(manifest.Entries.Select(entry => entry.Path), StringComparer.Ordinal));
        }
        finally
        {
            Cleanup(root);
            TryDeleteFile(archive);
        }
    }

    [Fact]
    public void A_backdrop_the_archive_cannot_carry_is_never_stored()
    {
        // Выбор фона предлагает и фильтр «Все файлы». Файл с расширением вне закрытого списка
        // уехал бы мимо архива молча, поэтому до диска он теперь не доходит вовсе.
        Assert.True(DataBundle.IsSupportedImageName("background.png"));
        Assert.True(DataBundle.IsSupportedImageName("background.JPEG"));
        Assert.False(DataBundle.IsSupportedImageName("background.webp"));
        Assert.False(DataBundle.IsSupportedImageName("background.img"));
        Assert.False(DataBundle.IsSupportedImageName("background"));
        Assert.False(DataBundle.IsSupportedImageName(null));
    }

    /// <summary>Классификатор архива — тот же, что решает судьбу файла при экспорте.</summary>
    private static DataCategory CategoryOf(string relative)
    {
        var method = typeof(DataBundle).GetMethod(
            "CategoryOf",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        return (DataCategory)method.Invoke(null, [relative])!;
    }

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private static string Json(AppSettings settings) => JsonSerializer.Serialize(settings, Indented);

    /// <summary>
    /// Меняет каждое свойство на что-нибудь непохожее на умолчание, вглубь по вложенным объектам.
    /// </summary>
    private static void Mutate(object target)
    {
        foreach (var property in target.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!property.CanRead || property.GetIndexParameters().Length > 0)
            {
                continue;
            }

            var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            var current = property.GetValue(target);

            if (!property.CanWrite)
            {
                continue;
            }

            if (type == typeof(bool))
            {
                property.SetValue(target, !(current as bool? ?? false));
            }
            else if (type == typeof(int))
            {
                property.SetValue(target, (current as int? ?? 0) + 7);
            }
            else if (type == typeof(double))
            {
                property.SetValue(target, (current as double? ?? 0) + 0.25);
            }
            else if (type == typeof(string))
            {
                property.SetValue(target, (current as string ?? "") + "-" + property.Name);
            }
            else if (type == typeof(DateTime))
            {
                property.SetValue(target, new DateTime(2026, 2, 3, 4, 5, 6, DateTimeKind.Utc));
            }
            else if (type.IsEnum)
            {
                property.SetValue(target, Other(type, current));
            }
            else if (typeof(IList).IsAssignableFrom(type) && type.IsGenericType)
            {
                var list = (IList)Activator.CreateInstance(type)!;
                list.Add("example.test");
                property.SetValue(target, list);
            }
            else if (type.IsClass)
            {
                current ??= Activator.CreateInstance(type);
                if (current is not null)
                {
                    Mutate(current);
                    property.SetValue(target, current);
                }
            }
        }
    }

    private static object Other(Type enumType, object? current)
    {
        foreach (var value in Enum.GetValues(enumType))
        {
            if (!Equals(value, current))
            {
                return value;
            }
        }

        return current!;
    }

    private static string NewRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "amarin-cover-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "chats"));
        return root;
    }

    private static void Cleanup(string root)
    {
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
