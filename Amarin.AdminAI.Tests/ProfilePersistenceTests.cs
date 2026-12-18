using Amarin.Core;

namespace Amarin.AdminAI.Tests;

public sealed class ProfilePersistenceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("amarin-persistence-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Failed_chat_or_index_write_retries_the_latest_version_without_blocking_other_chats(bool lockIndex)
    {
        var store = new ChatStore(_root);
        var session = store.CreateNew();
        session.Messages.Add(new ChatDisplayMessage { Id = "m", Role = "user", Text = "Текст" });
        session.Title = "Старый";
        store.Save(session);
        Assert.True(store.TryFlush());
        var path = Path.Combine(_root, "chats", lockIndex ? "index.json" : session.Id + ".json");
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            session.Title = "Промежуточный";
            store.Save(session);
            Assert.False(store.TryFlush());
            session.Title = "Последний";
            store.Save(session);
            var other = store.CreateNew();
            other.Messages.Add(new ChatDisplayMessage { Id = "n", Role = "user", Text = "Второй" });
            store.Save(other);
            Assert.False(store.TryFlush());
            Assert.True(File.Exists(Path.Combine(_root, "chats", other.Id + ".json")));
        }

        Assert.True(store.TryFlush());
        var reopened = new ChatStore(_root);
        Assert.Equal("Последний", reopened.TryLoad(session.Id)?.Title);
        Assert.Equal("Последний", Assert.Single(reopened.List(), e => e.Id == session.Id).Title);
    }

    [Fact]
    public void Failed_spend_write_survives_retry_and_cannot_move_to_another_profile()
    {
        var ledger = new SpendLedger(_root);
        var cost = new VeniceCost { HasData = true, InputTokens = 100, Usd = 0.01m };
        ledger.Record("sample", cost, "test");
        Assert.True(ledger.TryFlush());
        var path = Assert.Single(Directory.GetFiles(Path.Combine(_root, SpendLedger.FolderName)));
        var second = Path.Combine(_root, "second");
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            ledger.Record("sample", cost, "test");
            Assert.False(ledger.TryFlush());
            Assert.Throws<IOException>(() => ledger.UseRoot(second));
            ledger.Record("sample", cost, "test");
        }

        Assert.True(ledger.TryFlush());
        ledger.UseRoot(second);
        Assert.Equal(0, ledger.TokensUsed("sample"));
        Assert.Equal(300, new SpendLedger(_root).TokensUsed("sample"));
    }

    [Fact]
    public void Spending_import_reports_a_failed_write_until_the_live_ledger_can_be_saved()
    {
        var source = Path.Combine(_root, "source");
        var target = Path.Combine(_root, "target");
        var cost = new VeniceCost { HasData = true, InputTokens = 100, Usd = 0.01m };
        var other = new SpendLedger(source);
        other.Record("sample", cost, "test");
        other.Record("sample", cost, "test");
        Assert.True(other.TryFlush());
        var archive = Path.Combine(_root, "copy" + DataBundle.FileExtension);
        new DataBundleExporter(source).Write(archive, DataCategory.Settings);

        var live = new SpendLedger(target);
        live.Record("sample", cost, "test");
        Assert.True(live.TryFlush());
        var importer = new DataBundleImporter(target) { LiveLedger = live };
        var path = Assert.Single(Directory.GetFiles(Path.Combine(target, SpendLedger.FolderName)));
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(DataBundleError.WriteFailed, importer.Apply(archive, DataCategory.Settings, DataImportMode.Merge).Error);
            Assert.Equal(DataBundleError.WriteFailed, importer.Apply(archive, DataCategory.Settings, DataImportMode.Merge).Error);
        }

        Assert.True(importer.Apply(archive, DataCategory.Settings, DataImportMode.Merge).Ok);
        Assert.Equal(200, new SpendLedger(target).TokensUsed("sample"));
    }

    [Fact]
    public void Failed_immediate_save_keeps_the_previous_deferred_settings()
    {
        var store = new AppSettingsStore(_root);
        var settings = AppSettings.CreateDefault();
        store.Save(settings);
        using (File.Open(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            settings.MainPrompt = "Отложенный";
            store.SaveDeferred(settings);
            settings.MainPrompt = "Срочный";
            var error = Record.Exception(() => store.Save(settings));
            Assert.True(error is IOException or UnauthorizedAccessException);
        }

        store.Flush();
        Assert.Equal("Отложенный", new AppSettingsStore(_root).Load().MainPrompt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Restore_keeps_local_protection_for_active_and_secondary_profiles(bool synGuard)
    {
        var source = Path.Combine(_root, "source");
        var target = Path.Combine(_root, "target");
        var profiles = new ProfileStore(source);
        var registry = profiles.Load();
        var work = profiles.Create(registry, "Работа");
        var local = new ProfileStore(target);
        local.Save(registry);
        foreach (var id in new[] { ProfileStore.DefaultProfileId, work.Id })
        {
            var archived = AppSettings.CreateDefault();
            archived.MainPrompt = "Из архива";
            archived.SynGuardEnabled = !synGuard;
            new AppSettingsStore(profiles.DataRootFor(id)).Save(archived);
            var mine = AppSettings.CreateDefault();
            mine.ApprovalMode = ApprovalMode.ReadOnly;
            mine.SynGuardEnabled = synGuard;
            mine.EncryptChats = true;
            mine.AutoLockMinutes = 15;
            new AppSettingsStore(local.DataRootFor(id)).Save(mine);
        }

        const DataCategory categories = DataCategory.Settings | DataCategory.Profiles;
        var archive = Path.Combine(_root, "copy" + DataBundle.FileExtension);
        new DataBundleExporter(source).Write(archive, categories);
        Assert.True(new DataBundleImporter(target).Apply(archive, categories, DataImportMode.Replace).Ok);
        foreach (var id in new[] { ProfileStore.DefaultProfileId, work.Id })
        {
            var restored = new AppSettingsStore(local.DataRootFor(id)).Load();
            Assert.Equal("Из архива", restored.MainPrompt);
            Assert.Equal(ApprovalMode.ReadOnly, restored.ApprovalMode);
            Assert.Equal(synGuard, restored.SynGuardEnabled);
            Assert.True(restored.EncryptChats);
            Assert.Equal(15, restored.AutoLockMinutes);
        }
    }
}
