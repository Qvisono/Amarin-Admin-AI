using Amarin.Core;

namespace Amarin.AdminAI.Tests;

/// <summary>
/// Чем заполнить слот, когда выбранной модели в каталоге больше нет.
/// </summary>
/// <remarks>
/// До версии 1.23.0 запасное значение бралось из умолчаний — то есть из идентификаторов Venice.
/// На ключе OpenRouter ни один из них каталогу не подходил, и все восемь служебных слотов
/// схлопывались бы в первую попавшуюся строку каталога: маршрутизатор, заголовок, защита и три
/// уровня агента оказались бы одной моделью, возможно дорогой.
/// </remarks>
public sealed class ModelSlotDefaultsTests
{
    private static VeniceModelInfo Model(string id) => new() { Id = id };

    private static IReadOnlyList<VeniceModelInfo> Catalog() =>
    [
        Model("openrouter:anthropic/claude-sonnet-4.5"),
        Model("openrouter:google/gemini-2.5-flash"),
        Model("openrouter:cohere/command-r")
    ];

    [Fact]
    public void The_slots_do_not_all_collapse_onto_one_model()
    {
        var picked = ModelSlots.All
            .Select(slot => ModelSlotDefaults.Resolve(LlmProvider.OpenRouter, slot.Slot, Catalog()))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        Assert.True(picked.Count > 1, "все слоты получили одну и ту же модель: " + string.Join(", ", picked));
    }

    /// <summary>Дешёвому слоту — дешёвая модель, тяжёлому — сильная. Иначе заголовки чатов разорят.</summary>
    [Fact]
    public void A_cheap_slot_gets_a_cheap_model()
    {
        Assert.Equal(
            "openrouter:google/gemini-2.5-flash",
            ModelSlotDefaults.Resolve(LlmProvider.OpenRouter, ModelSlot.Title, Catalog()));
        Assert.Equal(
            "openrouter:anthropic/claude-sonnet-4.5",
            ModelSlotDefaults.Resolve(LlmProvider.OpenRouter, ModelSlot.Heavy, Catalog()));
    }

    /// <summary>
    /// Идентификаторы у OpenRouter — слаги, которые он изредка переименовывает. Когда списка
    /// предпочтений в каталоге нет вовсе, подбор идёт по приметам, а не отдаёт пустоту.
    /// </summary>
    [Fact]
    public void An_unknown_catalogue_is_picked_through_by_hints()
    {
        IReadOnlyList<VeniceModelInfo> odd =
        [
            Model("openrouter:some/big-brain"),
            Model("openrouter:some/tiny-flash")
        ];

        Assert.Equal(
            "openrouter:some/tiny-flash",
            ModelSlotDefaults.Resolve(LlmProvider.OpenRouter, ModelSlot.Router, odd));
        Assert.Equal(
            "openrouter:some/big-brain",
            ModelSlotDefaults.Resolve(LlmProvider.OpenRouter, ModelSlot.Heavy, odd));
    }

    /// <summary>
    /// Каталог не доехал — судить не о чем, но и пустую строку возвращать нельзя: у этого
    /// провайдера её не из чего вывести, и запрос ушёл бы без модели.
    /// </summary>
    [Fact]
    public void Without_a_catalogue_there_is_still_a_model()
    {
        var picked = ModelSlotDefaults.Resolve(LlmProvider.OpenRouter, ModelSlot.Chat, catalog: null);

        Assert.NotEqual("", picked);
        Assert.Equal(LlmProvider.OpenRouter, ModelRef.Of(picked));
    }

    [Theory]
    [InlineData("openRouter", "openrouter:deepseek/deepseek-v4.1-flash-1017", "openrouter:deepseek/deepseek-v4.1-flash-1017:nitro")]
    [InlineData("venice", "deepseek-v4-1-flash-1017", "deepseek-v4-1-flash-1017")]
    [InlineData("deepSeek", "deepseek:deepseek-flash", "deepseek:deepseek-flash")]
    [InlineData("polza", "polza:deepseek/deepseek-v4.1-flash-1017", "polza:deepseek/deepseek-v4.1-flash-1017")]
    public void The_quick_question_prefers_its_own_flash_model_for_the_provider(string providerId, string model, string expected)
    {
        var provider = LlmProvider.Parse(providerId);
        var other = ModelRef.Qualify(provider, "vendor/other-flash");
        Assert.Equal(expected, ModelSlotDefaults.Resolve(provider, ModelSlot.QuickAsk, catalog: null));
        Assert.Equal(expected, ModelSlotDefaults.Resolve(provider, ModelSlot.QuickAsk, [Model(other), Model(model)]));
    }

    /// <summary>У Venice ничего не изменилось: умолчания те же, что и были в настройках.</summary>
    [Fact]
    public void Venice_gets_the_same_models_as_the_openrouter_defaults_or_its_own()
    {
        // 1.37.0-beta.8: заводские модели — у OpenRouter; у Venice — та же модель семейством, а у
        // быстрого агента и обхода — своя (ShippedElsewhere). Быстрая чата (1.37.1) — DeepSeek Flash.
        var venice = new[]
        {
            Model("deepseek-v4-flash-0731"), Model("claude-sonnet-5-5"), Model("claude-haiku-5-5"),
            Model("minimax-m3-1-flash"), Model("grok-4-3"), Model("abliteration-abliterated-model-large-flash")
        };

        Assert.Equal("deepseek-v4-flash-0731", ModelSlotDefaults.Resolve(LlmProvider.Venice, ModelSlot.Title, venice));
        Assert.Equal("claude-sonnet-5-5", ModelSlotDefaults.Resolve(LlmProvider.Venice, ModelSlot.Heavy, venice));
        Assert.Equal("claude-haiku-5-5", ModelSlotDefaults.Resolve(LlmProvider.Venice, ModelSlot.Fox, venice));
        Assert.Equal("deepseek-v4-flash-0731", ModelSlotDefaults.Resolve(LlmProvider.Venice, ModelSlot.Fast, venice));
        Assert.Equal("minimax-m3-1-flash", ModelSlotDefaults.Resolve(LlmProvider.Venice, ModelSlot.AgentFast, venice));
        Assert.Equal("abliteration-abliterated-model-large-flash", ModelSlotDefaults.Resolve(LlmProvider.Venice, ModelSlot.Bypass, venice));
        Assert.Equal("claude-haiku-5-5", ModelSlotDefaults.Resolve(LlmProvider.Venice, ModelSlot.Lite, catalog: null));

        // У OpenRouter заводская модель остаётся собой, nitro-близнец — тоже.
        Assert.Equal(AppSettings.ShippedFastModelId, ModelSlotDefaults.Resolve(LlmProvider.OpenRouter, ModelSlot.Fast, catalog: null));
        Assert.Equal(AppSettings.FactoryBypassModelId, ModelSlotDefaults.Resolve(LlmProvider.OpenRouter, ModelSlot.Bypass, catalog: null));
        Assert.Equal("anthropic:claude-haiku-5-5", ModelSlotDefaults.Resolve(LlmProvider.Anthropic, ModelSlot.Lite, catalog: null));
    }

    /// <summary>
    /// Последняя соломинка там, где в коде зашит идентификатор Venice. У Venice она его и
    /// возвращает, у остальных — подбирает свой: иначе на ключе OpenRouter запрос ушёл бы
    /// к модели Venice, то есть в четырёхсотку «модель не найдена».
    /// </summary>
    [Fact]
    public void A_hardcoded_venice_id_is_replaced_for_another_provider()
    {
        Assert.Equal(
            "openai-gpt-56-luna",
            ModelSlotDefaults.LastResort(LlmProvider.Venice, ModelSlot.Lite, "openai-gpt-56-luna"));

        var replaced = ModelSlotDefaults.LastResort(
            LlmProvider.OpenRouter, ModelSlot.Lite, "openai-gpt-56-luna");

        Assert.Equal(LlmProvider.OpenRouter, ModelRef.Of(replaced));
    }
}

/// <summary>Каталог знает, чей он, — по этому признаку выпадашка выбирает набор «Рекомендуемых».</summary>
public sealed class ProviderCatalogTests
{
    [Fact]
    public void The_catalogue_names_its_provider()
    {
        Assert.Equal(
            LlmProvider.OpenRouter,
            VeniceModelCatalog.ProviderOf([new VeniceModelInfo { Id = "openrouter:openai/gpt-5" }]));
        Assert.Equal(
            LlmProvider.Venice,
            VeniceModelCatalog.ProviderOf([new VeniceModelInfo { Id = "grok-4-6" }]));
    }

    /// <summary>Пустой каталог — судить не о чем, и остаётся Venice: он был единственным.</summary>
    [Fact]
    public void An_empty_catalogue_stays_venice() =>
        Assert.Equal(LlmProvider.Venice, VeniceModelCatalog.ProviderOf([]));

}
