using Amarin.Core;

namespace Amarin.AdminAI.Tests;

/// <summary>
/// Ядро лисёнка Розы (1.35.0): слот модели, настройки и своя строка в тратах.
/// </summary>
public sealed class FoxCoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "amarin-fox-core-" + Guid.NewGuid().ToString("N"));

    public FoxCoreTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>
    /// Новые слоты не сдвигают ни одного прежнего.
    /// </summary>
    [Fact]
    public void The_fox_slot_keeps_its_ordinal()
    {
        Assert.Equal(9, (int)ModelSlot.Summary);
        Assert.Equal(10, (int)ModelSlot.Fox);
        Assert.False(Enum.IsDefined((ModelSlot)11));
        Assert.Equal(12, (int)ModelSlot.Fast);
        Assert.Contains(ModelSlots.All, entry => entry.Slot == ModelSlot.Fox);
    }

    [Fact]
    public void The_fox_slot_reads_and_writes_its_model_and_key()
    {
        var settings = AppSettings.CreateDefault();
        ModelSlots.WriteBinding(settings, ModelSlot.Fox, new ModelBinding("openrouter:google/gemini-2.5-flash", "key-o"));

        Assert.Equal("openrouter:google/gemini-2.5-flash", settings.FoxModelId);
        Assert.Equal(new ModelBinding("openrouter:google/gemini-2.5-flash", "key-o"), ModelSlots.Binding(settings, ModelSlot.Fox));
    }

    [Fact]
    public void A_new_profile_defaults_to_a_small_disabled_fox()
    {
        var store = new AppSettingsStore(_root);
        var settings = store.Load();
        Assert.False(settings.Fox.Enabled);
        Assert.Equal(FoxSettings.SmallSize, settings.Fox.Size);

        store.Save(settings);
        var reopened = new AppSettingsStore(_root).Load();
        Assert.False(reopened.Fox.Enabled);
        Assert.Equal(FoxSettings.SmallSize, reopened.Fox.Size);
    }

    [Fact]
    public void Older_settings_without_fox_keep_the_previous_defaults()
    {
        File.WriteAllText(Path.Combine(_root, "settings.json"), """{ "ChatModelId": "glm-5", "FactoryModelsRevision": 1 }""");

        var settings = new AppSettingsStore(_root).Load();

        Assert.True(settings.Fox.Enabled);
        Assert.Equal(FoxSettings.MediumSize, settings.Fox.Size);
        Assert.True(settings.Fox.Mischief);
        Assert.True(settings.Fox.ReadChat);
        Assert.True(settings.Fox.WebSearch);
        Assert.Equal(AppSettings.FactoryFoxModelId, settings.FoxModelId);
        Assert.True(settings.FoxReasoning.DisableThinking);
    }

    [Theory]
    [InlineData("""{"Enabled":false,"Size":96}""", false, FoxSettings.LargeSize)]
    [InlineData("""{"Enabled":true,"Size":72}""", true, FoxSettings.MediumSize)]
    [InlineData("""{"Enabled":false}""", false, FoxSettings.MediumSize)]
    [InlineData("""{"Size":96}""", true, FoxSettings.LargeSize)]
    public void Older_settings_keep_saved_fox_choices_and_implicit_values(string fox, bool enabled, int size)
    {
        var store = new AppSettingsStore(_root);
        File.WriteAllText(store.FilePath, $$"""{"Fox":{{fox}},"FactoryModelsRevision":{{AppSettings.CurrentFactoryModels}}}""");

        var chosen = store.Load().Fox;

        Assert.Equal(enabled, chosen.Enabled);
        Assert.Equal(size, chosen.Size);
    }

    /// <summary>Пустые объекты в руками поправленном файле не роняют чтение: Роза заводской.</summary>
    [Fact]
    public void Null_fox_sections_are_healed_on_load()
    {
        File.WriteAllText(Path.Combine(_root, "settings.json"), """{ "Fox": null, "FoxReasoning": null, "FactoryModelsRevision": 1 }""");

        var settings = new AppSettingsStore(_root).Load();

        Assert.NotNull(settings.Fox);
        Assert.NotNull(settings.FoxReasoning);
        Assert.True(settings.FoxReasoning.DisableThinking);
    }

    [Theory]
    [InlineData(48, 48)]
    [InlineData(72, 72)]
    [InlineData(96, 96)]
    [InlineData(0, 48)]
    [InlineData(60, 48)]
    [InlineData(70, 72)]
    [InlineData(80, 72)]
    [InlineData(85, 96)]
    [InlineData(500, 96)]
    public void A_hand_edited_size_snaps_to_a_supported_one(int written, int expected)
    {
        var fox = new FoxSettings { Size = written };

        Assert.Equal(written != expected, fox.Normalize());
        Assert.Equal(expected, fox.Size);
    }

    /// <summary>Роза зовут часто: пропавшую модель слота заменяет дешёвая, а не флагман.</summary>
    [Fact]
    public void The_fox_slot_falls_back_to_a_cheap_model()
    {
        IReadOnlyList<VeniceModelInfo> catalog =
        [
            new() { Id = "openrouter:anthropic/claude-sonnet-4.5" },
            new() { Id = "openrouter:google/gemini-2.5-flash" }
        ];

        Assert.Equal("openrouter:google/gemini-2.5-flash", ModelSlotDefaults.Resolve(LlmProvider.OpenRouter, ModelSlot.Fox, catalog));
    }

    /// <summary>Траты Розы — своя строка «Роза», а не «прочее» и не строка модели.</summary>
    [Fact]
    public void Fox_requests_get_their_own_spending_line()
    {
        var identity = VeniceSku.Resolve(VeniceSku.Fox, known: null);

        Assert.Null(identity.ModelId);
        Assert.Equal("S.Spend.Kind.Fox", identity.KindKey);
    }
}
