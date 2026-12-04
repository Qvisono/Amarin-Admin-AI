namespace Amarin.Core;

/// <summary>
/// Чем заполнить слот модели, когда выбранного в каталоге больше нет.
/// </summary>
/// <remarks>
/// До версии 1.23.0 запасное значение бралось из <c>new AppSettings()</c> — то есть из
/// идентификаторов Venice. На ключе OpenRouter ни один из них каталогу не подходит, и все
/// восемь служебных слотов схлопывались бы в первую попавшуюся строку каталога: маршрутизатор,
/// заголовок, защита и три уровня агента оказались бы одной моделью, возможно дорогой.
/// <para>
/// Поэтому список предпочтений свой у каждого провайдера и у каждого слота, а сверяется он
/// с живым каталогом: идентификаторы у OpenRouter — слаги, которые он изредка меняет, и
/// зашитая строка когда-нибудь перестанет существовать. Если не подошло ничего, слот
/// заполняется по приметам — дешёвый ищет дешёвую модель, тяжёлый берёт первую, — лишь бы не
/// назначить одну и ту же модель на всё сразу.
/// </remarks>
public static class ModelSlotDefaults
{
    /// <summary>Слоты, которым нужна быстрая и дешёвая модель, а не самая умная.</summary>
    private static readonly ModelSlot[] CheapSlots =
    [
        ModelSlot.Lite, ModelSlot.Router, ModelSlot.Title, ModelSlot.AgentFast,
        ModelSlot.AgentLite, ModelSlot.SynGuard, ModelSlot.Summary, ModelSlot.Fox, ModelSlot.Fast, ModelSlot.QuickAsk
    ];

    /// <summary>
    /// Заводская модель слота у провайдера, у которого нет самой заводской и семейство её не находит
    /// (1.37.0): у Venice нет nitro-близнеца MiniMax, а обход там — своя модель, а не тот же Grok.
    /// Быстрой модели чата (DeepSeek Flash, 1.37.1) строка не нужна: её Venice находит семейством.
    /// </summary>
    private static readonly Dictionary<(ModelSlot Slot, LlmProvider Provider), string> ShippedElsewhere = new()
    {
        [(ModelSlot.AgentFast, LlmProvider.Venice)] = "minimax-m3-1-flash",
        [(ModelSlot.Bypass, LlmProvider.Venice)] = "abliteration-abliterated-model-large-flash"
    };

    /// <summary>Приметы дешёвой модели в идентификаторе — на случай, когда список не подошёл.</summary>
    private static readonly string[] CheapNeedles =
    [
        "flash", "mini", "haiku", "small", "lite", "nano", "turbo", "fast"
    ];

    /// <summary>
    /// Запас OpenRouter, когда заводского семейства в его каталоге нет. Сверяется с живым
    /// каталогом: слаги он изредка меняет.
    /// </summary>
    private static readonly string[] OpenRouterStrong =
    [
        "openrouter:anthropic/claude-sonnet-5.5",
        "openrouter:x-ai/grok-4.7",
        "openrouter:anthropic/claude-sonnet-4.5",
        "openrouter:openai/gpt-5"
    ];

    private static readonly string[] OpenRouterCheap =
    [
        "openrouter:anthropic/claude-haiku-5.5",
        "openrouter:deepseek/deepseek-v4-flash-0731",
        "openrouter:google/gemini-2.5-flash",
        "openrouter:openai/gpt-5-mini",
        "openrouter:anthropic/claude-haiku-4.5"
    ];

    /// <summary>
    /// Чем заполнить слот. Пустая строка означает «оставить как есть» и возвращается только
    /// для модели чата у Venice: там пустая строка — не отсутствие модели, а «взять ту, что
    /// указана в appsettings.json».
    /// </summary>
    /// <remarks>
    /// Сначала — сама заводская модель, если она этого провайдера; затем заводская модель слота у
    /// этого провайдера (<see cref="ShippedElsewhere"/>); затем то же семейство (<see cref="ModelFamily"/>):
    /// Claude Haiku 5.5 у Venice, Anthropic или перепродавца — та же модель, что у OpenRouter.
    /// Нет её — запасной список OpenRouter, затем приметы.
    /// </remarks>
    /// <param name="catalog">
    /// Загруженный каталог. Пустой — подбирать не из чего, и слот остаётся нетронутым.
    /// </param>
    public static string Resolve(
        LlmProvider provider,
        ModelSlot slot,
        IReadOnlyList<VeniceModelInfo>? catalog)
    {
        var shipped = Shipped(slot);
        var available = catalog is null ? null : VeniceModelCatalog.ForSlot(catalog, slot);
        var policy = OrganizationPolicy.Current;
        var hasRouteRestriction = provider == LlmProvider.OpenRouter &&
                                  catalog is { Count: > 0 } && policy.AllowedModels.Count > 0;
        // Маршрут заводской модели может быть разрешён сам по себе, даже когда политика
        // скрывает её обычную запись. Сверяем точный ID и используем каталог для метаданных.
        var shippedIsSelectable = ModelRef.OpenRouterRouting(shipped).Length == 0
            ? (!hasRouteRestriction || policy.AllowsModel(shipped)) && VeniceModelCatalog.IsSelectable(available, shipped)
            : policy.AllowsModel(shipped) && VeniceModelCatalog.IsSelectable(catalog, shipped);
        if (shipped.Length > 0 && ModelRef.Of(shipped) == provider && shippedIsSelectable)
        {
            return shipped;
        }

        if (ShippedElsewhere.GetValueOrDefault((slot, provider)) is { } own && VeniceModelCatalog.IsSelectable(available, own))
        {
            return own;
        }

        var familyModel = slot == ModelSlot.QuickAsk ? ModelRef.WithoutOpenRouterRouting(shipped) : shipped;
        if (ModelFamily.Find(ModelFamily.KeyOf(familyModel), provider, available) is { } same &&
            (!hasRouteRestriction || policy.AllowsModel(same)) &&
            VeniceModelCatalog.IsSelectable(available, same))
        {
            return same;
        }

        // Чужой провайдер слагов OpenRouter не знает: ему — только подбор по его же каталогу.
        if (provider != LlmProvider.OpenRouter)
        {
            return Pick(slot, available);
        }

        var preferred = IsCheap(slot) ? OpenRouterCheap : OpenRouterStrong;

        // При точном списке разрешений обычная запись может быть скрыта, а её маршрут доступен.
        if (hasRouteRestriction && available is { Count: 0 } && catalog is not null)
        {
            foreach (var model in VeniceModelCatalog.ForSlot(catalog, slot, includeRoutingSources: true))
            {
                foreach (var route in ModelRef.OpenRouterRoutingVariants)
                {
                    var id = ModelRef.WithOpenRouterRouting(model.Id, route);
                    if (policy.AllowsModel(id))
                    {
                        return id;
                    }
                }
            }

            return "";
        }

        // Каталога нет — судить не о чем, и первое предпочтение лучше пустоты: пустая строка
        // означала бы «модель не выбрана», а у этого провайдера её не из чего вывести.
        if (available is null || available.Count == 0)
        {
            return preferred[0];
        }

        foreach (var candidate in preferred)
        {
            if (Contains(available, candidate))
            {
                return candidate;
            }
        }

        return Pick(slot, available);
    }

    /// <summary>
    /// Последняя соломинка там, где в коде зашит идентификатор Venice.
    /// </summary>
    /// <remarks>
    /// Такие места остались с тех пор, как провайдер был один: если слот в настройках пуст,
    /// брать модель неоткуда. Обычно слот не пуст — его заполняет лечение выбора моделей, —
    /// но лечение молчит, пока не доехал каталог, и в эту щель на ключе OpenRouter уходил бы
    /// запрос к модели Venice, то есть четырёхсотка «модель не найдена».
    /// </remarks>
    public static string LastResort(LlmProvider provider, ModelSlot slot, string veniceId) =>
        provider == LlmProvider.Venice ? veniceId : Resolve(provider, slot, catalog: null);

    /// <summary>Заводская ли это модель слота — её переносят к другому провайдеру по <see cref="Resolve"/>.</summary>
    public static bool IsShipped(ModelSlot slot, string? modelId) =>
        !string.IsNullOrWhiteSpace(modelId) && Shipped(slot).Equals(modelId.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>Значение, с которым программа приезжает к человеку впервые.</summary>
    /// <remarks>
    /// Модель чата — всегда «оставить как есть»: заводское «Авто» не модель, и подставить его туда,
    /// где нужна настоящая модель, значило бы отправить провайдеру запрос к «auto».
    /// </remarks>
    private static string Shipped(ModelSlot slot)
    {
        if (slot == ModelSlot.Chat)
        {
            return "";
        }

        var defaults = AppSettings.CreateDefault();
        foreach (var (candidate, read, _) in ModelSlots.All)
        {
            if (candidate == slot)
            {
                return read(defaults) ?? "";
            }
        }

        return "";
    }

    /// <summary>
    /// Подбор по приметам, когда список предпочтений не пригодился: дешёвому слоту — модель
    /// с «flash» или «mini» в имени, остальным — первая в каталоге.
    /// </summary>
    private static string Pick(ModelSlot slot, IReadOnlyList<VeniceModelInfo>? catalog)
    {
        if (catalog is null || catalog.Count == 0)
        {
            return "";
        }

        if (IsCheap(slot))
        {
            foreach (var needle in CheapNeedles)
            {
                foreach (var model in catalog)
                {
                    if (model.Id.Contains(needle, StringComparison.OrdinalIgnoreCase))
                    {
                        return model.Id;
                    }
                }
            }
        }

        return catalog[0].Id;
    }

    private static bool IsCheap(ModelSlot slot) => CheapSlots.Contains(slot);

    private static bool Contains(IReadOnlyList<VeniceModelInfo>? catalog, string id)
    {
        if (catalog is null)
        {
            return false;
        }

        foreach (var model in catalog)
        {
            if (id.Equals(model.Id, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
