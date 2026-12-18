using Amarin.Core;

namespace Amarin.AdminAI.Tests;

public sealed class ChatOrganizerTransferTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("amarin-layout-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task Reformat_and_subsequent_edits_preserve_the_layout_and_profile_encryption()
    {
        var settings = new AppSettingsStore(_root);
        var scope = new ProfileScope(_root, settings, settings.Load(), new ApiKeyProvider(), new SpendLedger(_root), new InstructionLibrary(_root));
        var organizer = scope.Organizer;
        var folder = organizer.CreateFolder("Работа");
        var tag = organizer.CreateTag("Важно", ChatOrganizer.TagColors[0]);
        organizer.MoveToFolder(["chat"], folder.Id);
        organizer.ToggleTag(["chat"], tag.Id);
        Assert.False(AtRestCipher.IsEncrypted(File.ReadAllBytes(Layout(_root))));

        scope.Settings.EncryptChats = true;
        await scope.ChatStore.EnsureFormat();
        Assert.True(AtRestCipher.IsEncrypted(File.ReadAllBytes(Layout(_root))));
        var reopened = new ChatOrganizer(_root);
        Assert.Equal(folder.Id, reopened.PlacementOf("chat").FolderId);
        Assert.Equal(tag.Id, Assert.Single(reopened.PlacementOf("chat").Tags));

        organizer.RenameFolder(folder.Id, "Проект");
        Assert.True(AtRestCipher.IsEncrypted(File.ReadAllBytes(Layout(_root))));
        Assert.Equal("Проект", Assert.Single(new ChatOrganizer(_root).Snapshot().Folders).Name);

        scope.Settings.EncryptChats = false;
        await scope.ChatStore.EnsureFormat();
        Assert.False(AtRestCipher.IsEncrypted(File.ReadAllBytes(Layout(_root))));
        Assert.Equal(tag.Id, Assert.Single(new ChatOrganizer(_root).PlacementOf("chat").Tags));
    }

    [Fact]
    public void Empty_folders_are_reported_as_imported_without_counting_them_as_chats()
    {
        var source = Path.Combine(_root, "source");
        var target = Path.Combine(_root, "target");
        var archive = Path.Combine(_root, "backup.amrnbak");
        new ChatOrganizer(source).CreateFolder("Новая");
        new DataBundleExporter(source).Write(archive, DataCategory.Chats);

        var result = new DataBundleImporter(target).Apply(archive, DataCategory.Chats, DataImportMode.Merge);

        Assert.True(result.Ok);
        Assert.True(result.ChangedAnything);
        Assert.True(result.LayoutChanged);
        Assert.Equal(0, result.ChatsAdded);
        Assert.Equal("Новая", Assert.Single(new ChatOrganizer(target).Snapshot().Folders).Name);
    }

    [Fact]
    public void An_unreadable_layout_is_not_overwritten_by_the_next_edit()
    {
        Directory.CreateDirectory(Path.Combine(_root, "chats"));
        byte[] damaged = [.. AtRestCipher.FileMagic, 1, 2, 3];
        File.WriteAllBytes(Layout(_root), damaged);
        var organizer = new ChatOrganizer(_root);

        organizer.CreateFolder("Новая");

        Assert.Equal(damaged, File.ReadAllBytes(Layout(_root)));
    }

    [Fact]
    public void Merge_keeps_an_unreadable_chat_and_its_assignment_even_if_the_archive_has_no_layout()
    {
        var source = Path.Combine(_root, "source");
        var target = Path.Combine(_root, "target");
        var archive = Path.Combine(_root, "backup.amrnbak");
        SaveChat(source, "Из архива");
        new DataBundleExporter(source).Write(archive, DataCategory.Chats);

        SaveChat(target, "Местный");
        new ChatOrganizer(target).SetArchived(["shared"], true);
        var local = Path.Combine(target, "chats", "shared.json");
        byte[] damaged = [.. AtRestCipher.FileMagic, 4, 5, 6];
        File.WriteAllBytes(local, damaged);

        var result = new DataBundleImporter(target).Apply(archive, DataCategory.Chats, DataImportMode.Merge);

        Assert.True(result.Ok);
        Assert.Equal(damaged, File.ReadAllBytes(local));
        var imported = Assert.Single(new ChatStore(target).List(), chat => chat.Id != "shared");
        var organizer = new ChatOrganizer(target);
        Assert.True(organizer.PlacementOf("shared").Archived);
        Assert.True(organizer.PlacementOf(imported.Id).IsEmpty);
    }

    [Theory]
    [InlineData(DataImportMode.Merge)]
    [InlineData(DataImportMode.Replace)]
    public void Encrypted_layout_follows_imported_chat_ids_without_changing_local_assignments(DataImportMode mode)
    {
        var source = Path.Combine(_root, "source");
        var target = Path.Combine(_root, "target");
        var archive = Path.Combine(_root, "backup.amrnbak");
        SaveChat(source, "Из архива");
        var original = new ChatOrganizer(source, () => true);
        var folder = original.CreateFolder("Проект");
        var tag = original.CreateTag("Важно", ChatOrganizer.TagColors[1]);
        original.SetCollapsed(folder.Id, true);
        original.MoveToFolder(["shared"], folder.Id);
        original.ToggleTag(["shared"], tag.Id);
        original.SetArchived(["shared", "missing"], true);
        new DataBundleExporter(source).Write(archive, DataCategory.Chats);

        // Копии профиля разошлись после создания папки и тега. Идентификаторы совпадают.
        SaveChat(target, "Местный");
        new AppSettingsStore(target).Save(new AppSettings { EncryptChats = true });
        File.Copy(Layout(source), Layout(target));
        var live = new ChatOrganizer(target);
        live.RenameFolder(folder.Id, "Местная");
        live.UpdateTag(tag.Id, "Свой", ChatOrganizer.TagColors[2]);
        live.SetArchived(["shared", "missing"], false);
        Assert.True(AtRestCipher.IsEncrypted(File.ReadAllBytes(Layout(target))));

        var result = new DataBundleImporter(target).Apply(archive, DataCategory.Chats, mode);

        Assert.True(result.Ok);
        Assert.Equal(0, result.Skipped);
        Assert.Equal(1, result.ChatsAdded + result.ChatsReplaced);
        Assert.True(AtRestCipher.IsEncrypted(File.ReadAllBytes(Layout(target))));
        live.UseRoot(target);
        var state = live.Snapshot();
        var imported = Assert.Single(new ChatStore(target).List(), chat => chat.Title.StartsWith("Из архива", StringComparison.Ordinal));
        var restoredFolder = Assert.Single(state.Folders, item => item.Name == "Проект");
        var restoredTag = Assert.Single(state.Tags, item => item.Name == "Важно");
        Assert.True(restoredFolder.Collapsed);
        Assert.Equal(tag.Color, restoredTag.Color);
        Assert.True(state.Chats[imported.Id].Archived);
        Assert.Equal(restoredFolder.Id, state.Chats[imported.Id].FolderId);
        Assert.Equal(restoredTag.Id, Assert.Single(state.Chats[imported.Id].Tags));
        Assert.DoesNotContain("missing", state.Chats.Keys);
        if (mode == DataImportMode.Merge)
        {
            Assert.NotEqual("shared", imported.Id);
            Assert.NotEqual(folder.Id, restoredFolder.Id);
            Assert.NotEqual(tag.Id, restoredTag.Id);
            Assert.Equal(folder.Id, state.Chats["shared"].FolderId);
            Assert.Equal(tag.Id, Assert.Single(state.Chats["shared"].Tags));
            Assert.False(state.Chats["shared"].Archived);
        }
        else
        {
            Assert.Equal("shared", imported.Id);
            Assert.Equal(folder.Id, Assert.Single(state.Folders).Id);
            Assert.Equal(tag.Id, Assert.Single(state.Tags).Id);
        }
    }

    private static string Layout(string root) => Path.Combine(root, "chats", ChatOrganizer.FileName);

    private static void SaveChat(string root, string title)
    {
        var store = new ChatStore(root) { Encrypt = () => true };
        store.Save(new ChatSession
        {
            Id = "shared",
            Title = title,
            CreatedAt = DateTime.Now,
            UpdatedAt = DateTime.Now,
            Messages = [new ChatDisplayMessage { Id = "msg", Role = "user", Text = "Привет" }]
        });
        store.Flush();
    }
}
