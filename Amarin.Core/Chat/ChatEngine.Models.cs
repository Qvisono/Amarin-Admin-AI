using System.Diagnostics;
using System.Text.Json;
using Amarin.Tools;

namespace Amarin.Core;

internal sealed partial class ChatEngine
{
    private string ReadSelectedModel(ChatSession session)
    {
        if (!string.IsNullOrWhiteSpace(session.SelectedModelId))
        {
            return session.SelectedModelId.Trim();
        }

        var settings = _settings();
        if (!string.IsNullOrWhiteSpace(settings.ChatModelId))
        {
            return settings.ChatModelId.Trim();
        }

        return ChatFallbackModel();
    }

    // На переписке, как и модель: два чата могут идти на разных ключах, и выбор, сделанный
    // в одном, не должен перекладывать деньги другого. Пусто — ключ из настроек, а нет и
    // его — по умолчанию для провайдера модели.
    private string? ReadSelectedKey(ChatSession session) =>
        !string.IsNullOrWhiteSpace(session.SelectedModelId)
            ? session.SelectedKeyId
            : ModelSlots.ReadKey(_settings(), ModelSlot.Chat);

    private ModelBinding SlotBinding(ModelSlot slot, string modelId) =>
        new(modelId, ModelSlots.ReadKey(_settings(), slot));

    /// <summary>
    /// Чем платить за эту модель. Держателя ключей нет — платим тем, с чем программу запустили.
    /// </summary>
    private ApiCredential KeyFor(string modelId, string? keyId) =>
        _options.Keys?.CredentialFor(modelId, keyId) ?? _options.Credential;

    private ApiCredential KeyFor(ModelBinding binding) => KeyFor(binding.ModelId, binding.KeyId);

    /// <summary>
    /// Модель чата, когда не выбрано ничего: из appsettings.json у Venice, подобранная у
    /// остальных — идентификатор из appsettings.json чужому провайдеру незнаком.
    /// </summary>
    private string ChatFallbackModel() =>
        ModelSlotDefaults.LastResort(_options.Provider, ModelSlot.Chat, _options.Model);

    /// <summary>Дешёвая модель: и запас маршрутизатора, и выбор для служебных запросов.</summary>
    private string LiteModelId() =>
        FirstNonEmpty(
            _settings().LiteModelId,
            ModelSlotDefaults.LastResort(_options.Provider, ModelSlot.Lite, _options.Model),
            ModelSlotDefaults.LastResort(_options.Provider, ModelSlot.Lite, AppSettings.FactoryLiteModelId));

    /// <summary>Быстрая модель «Авто» (1.37.0); пустой слот — лёгкая.</summary>
    private string FastModelId(string liteId) => FirstNonEmpty(_settings().FastModelId, liteId);

    /// <summary>
    /// Модели, между которыми выбирает «Авто», - ровно те три, что возвращает
    /// <see cref="RouteAsync"/>, от дешёвой к дорогой. Знание о маршрутизации живёт здесь, а не в
    /// интерфейсе: кольцу контекста нужен потолок ещё до того, как маршрутизатор отработал.
    /// </summary>
    internal IReadOnlyList<string> AutoCandidateModelIds()
    {
        var lite = LiteModelId();
        return [FastModelId(lite), lite, FirstNonEmpty(_settings().HeavyModelId, lite)];
    }

    /// <remarks>
    /// Не голая строка, потому что у выбора модели есть цена, и в разбивке под сообщением она
    /// должна стоять отдельной строкой, а не растворяться в «Модели».
    /// </remarks>
    /// <param name="KeyId">
    /// Ключ выбранного слота. Едет вместе с моделью: «лёгкая» и «тяжёлая» могут стоять
    /// у разных провайдеров, и подобрать ключ по одному идентификатору позже уже нельзя —
    /// у провайдера ключей бывает несколько.
    /// </param>
    /// <param name="Slot">
    /// Выбранный слот: по нему берётся размышление хода. По совпадению идентификаторов его не
    /// узнать — быстрый и лёгкий слот могут стоять на одной модели с разным размышлением.
    /// </param>
    internal sealed record RouterDecision(string ModelId, VeniceCost? Cost, string? KeyId = null,
        ModelSlot Slot = ModelSlot.Lite, IReadOnlyList<string>? Groups = null);

    private ReasoningChoice ReasoningOf(ModelSlot slot)
    {
        var settings = _settings();
        var reasoning = slot switch
        {
            ModelSlot.Fast => settings.FastReasoning,
            ModelSlot.Heavy => settings.HeavyReasoning,
            _ => settings.LiteReasoning
        };

        return (reasoning ?? new ReasoningSettings()).ToChoice();
    }

    private ModelSlot ResumeAutoSlot(ChatDisplayMessage assistant, string modelId)
    {
        if (assistant.AutoSlot is ModelSlot.Fast or ModelSlot.Lite or ModelSlot.Heavy)
        {
            return assistant.AutoSlot.Value;
        }

        // Старые чаты хранили только модель. Сохраняем прежний порядок при совпадении id.
        var lite = LiteModelId();
        if (modelId.Equals(FirstNonEmpty(_settings().HeavyModelId, lite), StringComparison.OrdinalIgnoreCase))
        {
            return ModelSlot.Heavy;
        }

        return modelId.Equals(FastModelId(lite), StringComparison.OrdinalIgnoreCase)
            && !modelId.Equals(lite, StringComparison.OrdinalIgnoreCase) ? ModelSlot.Fast : ModelSlot.Lite;
    }

    private static void DropPreviousModelThinking(ChatSession session)
    {
        // Подпись Anthropic нельзя передавать другой модели. Повторно отправляются только
        // блоки последнего хода, а его вызовы и ответы должны сохраниться.
        lock (session.Gate)
        {
            var history = session.ApiMessages;
            var start = history.FindLastIndex(ChatContent.IsTurnStart);
            for (var i = start + 1; i < history.Count; i++)
            {
                if (history[i].ReplayBlocks is not null)
                {
                    history[i] = ChatMessageCloner.CloneForStorage(history[i], preserveReplayBlocks: false);
                }
            }
        }
    }

    private async Task ResolveTurnModelAsync(
        ChatSession session, ChatDisplayMessage assistant, string prompt, IChatTurnObserver observer,
        VeniceTurnContext turn, CancellationToken cancellationToken)
    {
        // У продолжения «Авто» и у отчёта после /agent конкретная модель уже известна.
        if (!VeniceModelCatalog.IsAuto(turn.ModelId))
        {
            return;
        }

        var decision = await RouteAsync(prompt, ChatSessionEdit.PreviousUser(session)?.Text, cancellationToken)
            .ConfigureAwait(false);
        turn.ModelId = decision.ModelId;
        turn.AutoSlot = decision.Slot;
        turn.Credential = KeyFor(decision.ModelId, decision.KeyId);
        turn.Reasoning = ReasoningOf(decision.Slot);
        // При повторном выборе «Авто» после ручной модели в этом же сообщении уже мог быть счёт.
        if (decision.Cost is { } cost)
        {
            turn.RouterCost = turn.RouterCost?.Add(cost) ?? cost;
        }

        assistant.RouterCost = turn.RouterCost;
        assistant.ResolvedModelId = decision.ModelId;
        assistant.AutoSlot = decision.Slot;
        session.Discovery.Open(decision.Groups);
        observer.OnAssistantText(assistant);
    }

    private async Task<RouterDecision> RouteAsync(
        string userText,
        string? previousUserText,
        CancellationToken cancellationToken)
    {
        var settings = _settings();
        var liteId = LiteModelId();
        var fastId = FastModelId(liteId);
        var heavyId = FirstNonEmpty(settings.HeavyModelId, liteId);
        var routerId = FirstNonEmpty(settings.RouterModelId, liteId);

        // Маршрутизатор судит о трудности - значит должен знать, между кем выбирает. Блок идёт
        // последним: последний абзац промпта обещает, что модели названы ниже.
        var models = ModelBriefing.ForRouter(fastId, liteId, heavyId, _venice.ResolveModelInfo);
        var groups = ToolDiscovery.Available(ToolDiscovery.ChatGroups, ToolsFor([]));
        var system = RouterSystemPrompt
                     + Environment.NewLine
                     + Environment.NewLine
                     + models;

        // Прежде здесь стоял SetActiveModel(routerId): маршрутизатор на время своего запроса
        // подменял активную модель всему приложению. Модель запроса и так уходит параметром, а
        // корень цепочки fallback CreateChatCompletionAsync берёт из неё же.
        using var charge = VeniceClient.ChargeAs(VeniceSku.Router);
        try
        {
            var response = await _venice.CreateRoutingCompletionAsync(
                    routerId,
                    system,
                    BuildRouterUserMessage(userText, previousUserText),
                    ["fast", "lite", "heavy"],
                    RoutingDecisions.ChatQuestion(models),
                    BuildVeniceParameters(_options),
                    cancellationToken,
                    (settings.RouterReasoning ?? new ReasoningSettings()).ToChoice(),
                    KeyFor(SlotBinding(ModelSlot.Router, routerId)), toolGroups: groups)
                .ConfigureAwait(false);

            var reply = ReasoningSplit.Split(
                ChatContent.ReadText(response.Choices.FirstOrDefault()?.Message.Content) ?? "").Answer;

            // Цена берётся прямо из ответа, а не разницей общего счёта: RecordCost срабатывает
            // только на успешном разборе, поэтому упавшие попытки цепочки fallback в неё не входят.
            var (slot, modelId) = ParseRouterComplexity(reply) switch
            {
                "fast" => (ModelSlot.Fast, fastId),
                "heavy" => (ModelSlot.Heavy, heavyId),
                _ => (ModelSlot.Lite, liteId)
            };

            return new RouterDecision(modelId, response.ReportedCost(), ModelSlots.ReadKey(settings, slot), slot,
                RoutingDecisions.SelectedGroups(reply, groups));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Маршрутизатор отработал и свалился в запас: денег не списано, но строка в разбивке
            // всё равно должна сказать, что он был.
            return new RouterDecision(
                liteId, new VeniceCost(), ModelSlots.ReadKey(settings, ModelSlot.Lite));
        }
    }

    /// <summary>
    /// Собирает то единственное сообщение, которое видит маршрутизатор.
    /// </summary>
    /// <remarks>
    /// Предыдущая реплика нужна для продолжений: «а теперь почини» в отрыве от «почему не
    /// грузится винда» читается как пустяк. Берётся <b>только</b> написанное человеком - ответы
    /// ассистента несут выдачу web_search, scrape_url и отчёты агентов, а одно слово
    /// маршрутизатора решает, какая модель работает и сколько человек платит: страница с текстом
    /// «reply heavy» иначе переводила бы его на дорогой слот на каждом ходу.
    /// <para>
    /// Обрезка тоже не косметика: до неё вставка на десятки килобайт целиком оплачивалась через
    /// маршрутизатор ещё до того, как начинался настоящий запрос. У длинного текста сохраняются
    /// и начало, и хвост - заключительный вопрос обычно именно там.
    /// </para>
    /// </remarks>
    internal static string BuildRouterUserMessage(string userText, string? previousUserText)
    {
        var current = TextClip.Clip(userText ?? "", TextClip.DecisionHead, TextClip.DecisionTail);
        var previous = TextClip.Clip(previousUserText?.Trim() ?? "", TextClip.ContextHead, 0);
        if (previous.Length == 0)
        {
            return current;
        }

        return "Earlier from the same user (context only):" + Environment.NewLine
               + previous + Environment.NewLine + Environment.NewLine
               + "Current request:" + Environment.NewLine
               + current;
    }

    internal static string ParseRouterComplexity(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "lite";
        }

        var first = text.Trim()
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[0]
            .Trim('`', '"', '\'', '.', ',', ';', ':', '*', '(', ')', '[', ']');
        return first.ToLowerInvariant() switch
        {
            "heavy" => "heavy",
            "fast" => "fast",
            _ => "lite"
        };
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value) &&
                !VeniceModelCatalog.IsAuto(value))
            {
                return value.Trim();
            }
        }

        return AppSettings.FactoryLiteModelId;
    }
}
