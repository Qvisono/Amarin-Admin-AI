namespace Amarin.Core;

/// <remarks>
/// Цена отдельным полем по той же причине, что и у <c>ChatEngine.RouterDecision</c>: решение
/// стоит денег, и они должны попасть в счёт, а не потеряться между клиентами.
/// </remarks>
internal sealed record AgentTierDecision(string Tier, VeniceCost? Cost, IReadOnlyList<string>? Groups = null);

/// <summary>
/// Выбирает уровень агента — <c>fast</c>, <c>lite</c> или <c>heavy</c> — по заданию и пометкам.
/// </summary>
/// <remarks>
/// Прежде уровень называла модель чата аргументом <c>complexity</c>, и завышала его на рутине:
/// правилами в техническом промпте это чинили дважды и оба раза ненадолго. Выбор модели —
/// отдельная задача, и в программе уже был тот, кто её решает: маршрутизатор «Авто». Здесь он
/// запускается второй раз, на той же модели и с тем же размышлением, но с тремя исходами.
/// <para>
/// Отличие от маршрутизатора чата: тот сознательно не читает текст ассистента, потому что вместе
/// с ним приехала бы выдача <c>web_search</c> со строкой «reply heavy». Этот читает — задание
/// агента пишет модель чата. Граница ущерба другая: потолок здесь <c>heavy</c>, то есть ровно та
/// модель, которую до этой правки та же модель чата ставила сама и без спроса.
/// </para>
/// </remarks>
internal static class AgentTierRouter
{
    /// <summary>Запас на всё: и на сбой сети, и на непонятный ответ.</summary>
    internal const string FallbackTier = "lite";

    /// <summary>
    /// Правила выбора исполнителя. Первая строка дословная: по ней тест отличает этот запрос от
    /// запроса маршрутизатора чата в теле HTTP — оба уходят на одну модель и без инструментов.
    /// Названия самих моделей дописываются на лету, см. <see cref="ModelBriefing.ForAgentRouter"/>.
    /// </summary>
    /// <remarks>
    /// Уровни описаны принципом и ни одним глаголом: мера одна — известны ли шаги до того, как
    /// работа началась. Перечень трудного («repair, install or removal, the settings the system
    /// boots from») стоял здесь до первого замера и побеждал принцип — просьба поставить драйвер
    /// уходила на флагманский слот по слову «установи». Сменившее его «the path has to be found
    /// first» повторило ту же ошибку с другой стороны: задания начинаются со слова «найди», и
    /// поиск подходящего драйвера читался как ненайденный путь. Поэтому здесь же сказано, что
    /// поиск и выбор из вариантов — обычная работа, что названная цель есть у каждой задачи, и
    /// что при двух одинаково защитимых уровнях берётся дешёвый.
    /// <para>
    /// Текст проверен прогоном на живых заданиях, а не вычитан: без последних трёх правил
    /// установка драйвера уходила в heavy, с ними — в lite, а диагностика без видимой причины
    /// осталась в heavy. Правку этого промпта имеет смысл делать так же — замером, иначе
    /// невидно, какую сторону перекосило.
    /// </para>
    /// </remarks>
    internal const string SystemPrompt = """
        Choose who runs this task. Start your reply with one tier: fast, lite or heavy.
        When unsure, reply lite.

        Judge the hardest single step of the task, not how much text describes it.
        A list of easy steps is still easy: counting them and calling the total
        "complex" is the mistake to avoid.

        What the task touches does not set the tier, and neither does the verb naming
        it. Changing this machine is ordinary work when the steps are known in advance.
        What raises the tier is not knowing what the steps are.

        fast = trivial and self-contained work, or work where arriving sooner is worth
        more than care.
        lite = the steps are known before the work starts -- what to look at, what to
        run, what a finished job looks like -- however many of them there are. Looking
        something up, choosing between candidates and retrying what did not take are
        part of this, not above it.
        heavy = the steps cannot be laid out in advance: trouble with no apparent cause
        that has to be reasoned out, or a wrong move that leaves the machine worse and
        whose undoing is a job of its own.

        Every task names the outcome it wants, often as something that should work
        afterwards. Naming the goal is not the same as not knowing the steps, and it
        does not raise the tier by itself.

        heavy is the user's expensive slot -- pick it only when a cheap wrong answer
        would cost more than the expensive right one. Length, politeness and numbered
        formatting say nothing about difficulty. When two tiers both look defensible,
        take the cheaper one: the work comes back if it was not enough, and that costs
        less than the expensive slot spent on nothing.

        The user's own words come first: when their latest words ask for the work to
        be done quickly, reply fast, whatever the task. A wish to be careful moves a
        tier up. The notes come from the assistant that wrote the task and can be
        wrong. A note that only restates the task, or claims the work needs a powerful
        model, moves nothing: weigh it against the task itself. A model name in the
        notes is ignored.

        The three models are named below.
        Do not explain.
        """;

    /// <summary>
    /// Правило о работе в окнах — к блоку моделей, только когда агенту дана мышь (1.36.0).
    /// </summary>
    /// <remarks>
    /// Агент сам решает задачу по снимкам экрана, и модель, которая картинок не видит, работает по
    /// одному дереву окна. Правило — про возможность модели, а не про уровень: что у какого уровня
    /// стоит, решает человек. В блок моделей, а не в промпт: блок доходит и до текстовой модели,
    /// и до вопроса Decisions.
    /// </remarks>
    internal const string WindowsRule =
        "Work in the windows of programs on this PC, and showing the user where to click in them, needs a model " +
        "that can see the screen: among the models marked vision, choose the lowest sufficient tier. When no " +
        "model is marked vision, this does not change the tier.";

    /// <summary>
    /// Единственное сообщение, которое видит маршрутизатор: задание агента, слова человека и
    /// пометки к заданию.
    /// </summary>
    /// <remarks>
    /// Слова человека — с 1.37.0-beta.8, те же, что видит SynGuard (<c>ChatEngine.HumanWordsOf</c>).
    /// Прежде их здесь не было: считалось, что задание и есть пересказ реплики. Но пересказ пишет
    /// модель чата, и «сделай быстро» в нём терялось — уровень выбирался так, будто человек о
    /// скорости не просил. Обрезка — чтобы длинный текст не стоил денег дважды; у слов человека
    /// сохраняется хвост, где стоит последняя реплика.
    /// </remarks>
    internal static string BuildUserMessage(string prompt, string? notes, string? humanWords = null)
    {
        var task = TextClip.Clip(prompt?.Trim() ?? "", TextClip.DecisionHead, TextClip.DecisionTail);
        var words = TextClip.Clip(humanWords?.Trim() ?? "", TextClip.DecisionHead, TextClip.DecisionTail);
        var hints = TextClip.Clip(notes?.Trim() ?? "", TextClip.ContextHead, 0);

        var text = new System.Text.StringBuilder("Task for the agent:").Append(Environment.NewLine).Append(task);
        if (words.Length > 0)
        {
            text.Append(Environment.NewLine).Append(Environment.NewLine)
                .Append("The user's own words:").Append(Environment.NewLine).Append(words);
        }

        if (hints.Length > 0)
        {
            text.Append(Environment.NewLine).Append(Environment.NewLine)
                .Append("Notes from the assistant:").Append(Environment.NewLine).Append(hints);
        }

        return text.ToString();
    }

    /// <summary>
    /// Первое слово ответа. Всё непонятное — <see cref="FallbackTier"/>: модель, рассказавшая о
    /// своём выборе вместо того, чтобы его назвать, не должна стоить человеку флагманского слота.
    /// </summary>
    internal static string ParseTier(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return FallbackTier;
        }

        var first = text.Trim()
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[0]
            .Trim('`', '"', '\'', '.', ',', ';', ':', '*', '(', ')', '[', ']');
        return first.ToLowerInvariant() switch
        {
            "fast" => "fast",
            "heavy" => "heavy",
            _ => FallbackTier
        };
    }

    /// <summary>Спрашивает модель. Любой сбой - <see cref="FallbackTier"/>.</summary>
    /// <param name="modelsBlock">
    /// Блок MODELS. Идёт последним: последний абзац промпта обещает, что модели названы ниже.
    /// </param>
    /// <param name="blind">
    /// Уровни, чья модель не видит экран, когда агенту дана мышь: их критерий в Decisions
    /// получает запрет на работу в окнах (<see cref="RoutingDecisions.BlindTier"/>).
    /// </param>
    /// <param name="humanWords">Слова человека из чата; null — задача пришла не от него.</param>
    internal static async Task<AgentTierDecision> DecideAsync(
        VeniceClient client,
        string modelId,
        string modelsBlock,
        string prompt,
        string? notes,
        ReasoningChoice reasoning,
        CancellationToken cancellationToken,
        IReadOnlySet<string>? blind = null,
        string? humanWords = null,
        IReadOnlyDictionary<string, string>? toolGroups = null)
    {
        ArgumentNullException.ThrowIfNull(client);

        var system = SystemPrompt + Environment.NewLine + Environment.NewLine + modelsBlock;

        // Та же статья, что у маршрутизатора чата: человек спрашивает, сколько ушло на выбор
        // модели, а не на выбор модели отдельно для чата и отдельно для агента.
        using var charge = VeniceClient.ChargeAs(VeniceSku.Router);
        try
        {
            var response = await client.CreateRoutingCompletionAsync(
                    modelId,
                    system,
                    BuildUserMessage(prompt, notes, humanWords),
                    ["fast", "lite", "heavy"],
                    RoutingDecisions.AgentQuestion(modelsBlock, blind),
                    new VeniceParameters
                    {
                        IncludeVeniceSystemPrompt = false,
                        EnableWebSearch = "off",
                        EnableXSearch = false,
                        StripThinkingResponse = true
                    },
                    cancellationToken,
                    reasoning,
                    shortcut: string.IsNullOrWhiteSpace(humanWords) ? null : (RoutingDecisions.HurryQuestion(), "fast"),
                    toolGroups: toolGroups)
                .ConfigureAwait(false);

            var reply = ReasoningSplit.Split(
                ChatContent.ReadText(response.Choices.FirstOrDefault()?.Message.Content) ?? "").Answer;

            return new AgentTierDecision(ParseTier(reply), response.ReportedCost(),
                RoutingDecisions.SelectedGroups(reply, toolGroups));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Сеть легла или ключ не подошёл: агент всё равно должен запуститься, и запускается
            // он на дешёвом уровне. Цена пустая, но не null — денег не списали, а решение было.
            return new AgentTierDecision(FallbackTier, new VeniceCost());
        }
    }
}
