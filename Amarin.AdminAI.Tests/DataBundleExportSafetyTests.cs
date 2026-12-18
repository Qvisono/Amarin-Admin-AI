using System.IO.Compression;
using Amarin.Core;

namespace Amarin.AdminAI.Tests;

public sealed class DataBundleExportSafetyTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("amarin-export-").FullName;

    private string Archive => Path.Combine(_root, "copy" + DataBundle.FileExtension);
    private string Settings => Path.Combine(_root, "settings.json");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private byte[] WriteGoodCopy()
    {
        new AppSettingsStore(_root).Save(AppSettings.CreateDefault());
        new DataBundleExporter(_root).Write(Archive, DataCategory.Settings);
        return File.ReadAllBytes(Archive);
    }

    [Theory]
    [InlineData(DataCategory.Settings)]
    [InlineData(DataCategory.All)]
    public void Locked_settings_never_replace_a_good_copy_even_when_other_files_are_available(DataCategory categories)
    {
        var before = WriteGoodCopy();
        using var locked = File.Open(Settings, FileMode.Open, FileAccess.Read, FileShare.None);

        var error = Assert.Throws<DataBundleExportException>(() => new DataBundleExporter(_root).Write(Archive, categories));

        Assert.Equal(DataBundleError.Unreadable, error.Error);
        Assert.Equal(before, File.ReadAllBytes(Archive));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
    }

    [Fact]
    public void A_failed_backup_with_a_locked_secondary_profile_does_not_prune_the_previous_copy()
    {
        var profiles = new ProfileStore(_root);
        var registry = profiles.Load();
        registry.Profiles.Add(new UserProfile { Id = "second12", Name = "Второй" });
        profiles.Save(registry);
        var second = new AppSettingsStore(profiles.DataRootFor("second12"));
        second.Save(AppSettings.CreateDefault());
        var folder = Path.Combine(_root, "copies");
        var now = new DateTime(2026, 12, 15, 11, 0, 0);
        var previous = Backups.Run(_root, ProfileStore.DefaultProfileId, folder, 1, now, CancellationToken.None);
        using var locked = File.Open(second.FilePath, FileMode.Open, FileAccess.Read, FileShare.None);

        Assert.ThrowsAny<IOException>(() =>
            Backups.Run(_root, ProfileStore.DefaultProfileId, folder, 1, now.AddDays(1), CancellationToken.None));

        Assert.Equal(previous.Path, Assert.Single(Directory.GetFiles(folder)));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{\"appearance\":false}")]
    public void Unreadable_settings_do_not_replace_a_good_copy_even_when_a_bak_exists(string json)
    {
        var before = WriteGoodCopy();
        File.WriteAllText(Settings, json);

        var error = Assert.Throws<DataBundleExportException>(() =>
            new DataBundleExporter(_root).Write(Archive, DataCategory.Settings));

        Assert.Equal(DataBundleError.Unreadable, error.Error);
        Assert.Equal(before, File.ReadAllBytes(Archive));
        Assert.Equal(json, File.ReadAllText(Settings));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
    }

    [Fact]
    public void The_neighboring_tmp_survives_success_and_an_empty_export()
    {
        File.WriteAllText(Archive + ".tmp", "чужой файл");
        var before = WriteGoodCopy();
        Assert.Equal("чужой файл", File.ReadAllText(Archive + ".tmp"));

        var error = Assert.Throws<DataBundleExportException>(() =>
            new DataBundleExporter(_root).Write(Archive, DataCategory.Chats));

        Assert.Equal(DataBundleError.EmptyArchive, error.Error);
        Assert.Equal(before, File.ReadAllBytes(Archive));
        Assert.Equal("чужой файл", File.ReadAllText(Archive + ".tmp"));
    }

    [Fact]
    public void The_neighboring_tmp_survives_a_password_protected_export()
    {
        var plain = Path.Combine(_root, "plain.zip");
        var opened = Path.Combine(_root, "opened.zip");
        File.WriteAllText(Archive + ".tmp", "чужой файл");
        File.WriteAllText(Settings, "{}");
        new DataBundleExporter(_root).Write(plain, DataCategory.Settings);

        PasswordEnvelope.SealFile(plain, Archive, "пароль", iterations: 1_000);
        PasswordEnvelope.OpenFile(Archive, opened, "пароль");

        Assert.Equal(File.ReadAllBytes(plain), File.ReadAllBytes(opened));
        Assert.Equal("чужой файл", File.ReadAllText(Archive + ".tmp"));
    }

    [Fact]
    public void A_secondary_profile_exports_languages_only_from_the_shared_location()
    {
        var profiles = new ProfileStore(_root);
        var secondary = profiles.Create(profiles.Load(), "Второй");
        var local = Directory.CreateDirectory(Path.Combine(profiles.DataRootFor(secondary.Id), "languages"));
        var shared = Directory.CreateDirectory(Path.Combine(_root, "languages"));
        File.WriteAllText(Path.Combine(local.FullName, "ru.json"), "посторонний файл");
        File.WriteAllText(Path.Combine(shared.FullName, "ru.json"), "{}");

        var exporter = new DataBundleExporter(_root, secondary.Id);
        var manifest = exporter.Write(Archive, DataCategory.Languages);

        Assert.Equal("data/languages/ru.json", Assert.Single(manifest.Entries).Path);
        using var archive = ZipFile.OpenRead(Archive);
        using var reader = new StreamReader(archive.GetEntry("data/languages/ru.json")!.Open());
        Assert.Equal("{}", reader.ReadToEnd());
    }

    [Fact]
    public void The_plan_and_the_archive_only_include_files_in_their_store_locations()
    {
        File.WriteAllText(Settings, "{}");
        string[] foreign =
        [
            "shared/settings.json", "other/prompts.json", "handoff/schedule.json",
            "instructions/notes.txt", "instructions/archive/old.md", "recipes/other.txt",
            "shared/instructions/other.md", "recipes/archive/old.json", "usage/notes.local.json",
            "other/usage/0123456789abcdef.local.json", "shared/avatar.png", "shared/chats/abc.json",
            "languages/archive/ru.json", "audit/archive/log.jsonl", "fox/other.json"
        ];
        foreach (var relative in foreign)
        {
            var file = Path.Combine(_root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "посторонний файл");
        }

        var exporter = new DataBundleExporter(_root);
        const DataCategory categories = DataCategory.All & ~DataCategory.Profiles;
        var plan = exporter.Plan(categories);
        var manifest = exporter.Write(Archive, categories);

        Assert.Equal(1, plan.Files);
        Assert.Equal("data/settings.json", Assert.Single(manifest.Entries).Path);
        using var archive = ZipFile.OpenRead(Archive);
        Assert.Equal(["data/settings.json", DataBundle.ManifestName], archive.Entries.Select(entry => entry.FullName));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_plan_counts_pending_settings_once_and_reports_the_size_that_will_be_written(bool existing)
    {
        if (existing)
        {
            File.WriteAllText(Settings, "{}");
        }

        var store = new AppSettingsStore(_root);
        var settings = AppSettings.CreateDefault();
        settings.ChatModelId = "модель для переноса";
        store.SaveDeferred(settings);
        var exporter = new DataBundleExporter(_root);

        var plan = exporter.Plan(DataCategory.All);
        var info = Assert.Single(plan.ByCategory, item => item.Category == DataCategory.Settings);
        var manifest = exporter.Write(Archive, DataCategory.Settings);

        Assert.Equal(1, info.Items);
        Assert.Equal(Assert.Single(manifest.Entries).Bytes, info.Bytes);
        using var archive = ZipFile.OpenRead(Archive);
        using var reader = new StreamReader(archive.GetEntry("data/settings.json")!.Open());
        Assert.Equal(File.ReadAllText(Settings), reader.ReadToEnd());
    }

    [Fact]
    public void Chat_organization_is_exported_but_not_counted_as_a_conversation()
    {
        var chats = Directory.CreateDirectory(Path.Combine(_root, "chats")).FullName;
        File.WriteAllText(Path.Combine(chats, "index.json"), "[]");
        File.WriteAllText(Path.Combine(chats, ChatOrganizer.FileName), "{}");
        File.WriteAllText(Path.Combine(chats, "example.json"), "{}");

        var plan = new DataBundleExporter(_root).Plan(DataCategory.Chats);

        Assert.Equal(3, plan.Files);
        Assert.Equal(1, Assert.Single(plan.ByCategory).Items);
    }
}
