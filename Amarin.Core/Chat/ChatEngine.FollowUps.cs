using System.Text.Json;
using Amarin.Tools;

namespace Amarin.Core;

internal sealed partial class ChatEngine
{
    // Обе точки запуска, включая /agent, должны закрыть все tool_calls до вставки реплики.
    private async Task<bool> RunObservedRoundAsync(
        ToolRound round, List<ChatMessage> messages, ChatSession session, ChatDisplayMessage assistant,
        IChatTurnObserver observer, IReadOnlyList<ToolDefinition> offered, CancellationToken cancellationToken,
        string? forcedTier = null, bool planAllowed = true)
    {
        var taken = new List<string>();
        using var watch = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var watcher = WatchFollowUpsAsync(session, assistant, observer, round, taken, watch.Token);
        bool queued;
        try
        {
            await ExecuteRoundAsync(round, messages, session, assistant, observer, taken, offered,
                    cancellationToken, forcedTier, planAllowed)
                .ConfigureAwait(false);
        }
        finally
        {
            await watch.CancelAsync().ConfigureAwait(false);
            await watcher.ConfigureAwait(false);
            queued = DrainQueued(session, observer, messages, taken);
        }

        return queued;
    }

    // Наблюдатель и параллельные вызовы читают одну очередь. Все снятые строки по порядку
    // попадут и к маршрутизатору, и в историю независимо от того, кто заметил их первым.
    private static bool CollectFollowUps(IChatTurnObserver observer, List<string> taken)
    {
        lock (taken)
        {
            while (observer.TryTakeQueuedMessage(out var text))
            {
                if (!string.IsNullOrWhiteSpace(text))
                {
                    taken.Add(text.Trim());
                }
            }

            return taken.Count > 0;
        }
    }

    /// <summary>
    /// Слушает композер, пока идёт раунд инструментов, и решает судьбу работающих агентов.
    /// </summary>
    /// <remarks>
    /// Граница раунда — единственное место, где дописанное сообщение можно положить в
    /// стенограмму, но не единственное, где оно нужно: агент живёт внутри вызова инструмента и
    /// к границе уже отработает. Просьба «стоп» или «быстрее», дождавшаяся границы, опаздывает
    /// ровно на всю работу, которую просили не делать. Поэтому строка снимается с очереди сразу
    /// (в контекст она попадёт всё равно — <see cref="DrainQueued"/> получит её списком), а
    /// решение принимает отдельный короткий запрос: основная модель в этот момент занята
    /// ожиданием инструментов и ответить не может.
    /// <para>
    /// Ни одна ошибка отсюда не должна ронять ход: это помощник, а не часть ответа.
    /// </para>
    /// </remarks>
    private async Task WatchFollowUpsAsync(
        ChatSession session,
        ChatDisplayMessage assistant,
        IChatTurnObserver observer,
        ToolRound round,
        List<string> taken,
        CancellationToken cancellationToken)
    {
        try
        {
            var processed = 0;
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(FollowUpPoll, cancellationToken).ConfigureAwait(false);

                CollectFollowUps(observer, taken);
                List<string> fresh;
                lock (taken)
                {
                    if (taken.Count == processed)
                    {
                        continue;
                    }

                    fresh = taken.GetRange(processed, taken.Count - processed);
                    processed = taken.Count;
                }

                // Человеку видно, что его услышали, ещё до того, как модель что-то скажет.
                round.FollowUpNote = Loc.Get("S.Tools.FollowUpSeen");
                observer.OnToolsChanged(assistant);

                var running = _agents?.ListFor(session.Id) ?? [];
                // Регистрация следует за выбором модели. До неё реплика остаётся у наблюдателя.
                while (running.Count == 0 && _agents is not null &&
                       round.Calls.Any(call => ToolCatalog.IsAgentCall(call.Name) &&
                           call.Status is ToolCallStatus.Pending or ToolCallStatus.Running))
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken).ConfigureAwait(false);
                    running = _agents.ListFor(session.Id);
                }
                if (running.Count == 0)
                {
                    continue;
                }

                var decide = FollowUpDecider ?? DecideOnFollowUpAsync;
                var decision = await decide(
                        string.Join(Environment.NewLine, fresh), running, cancellationToken)
                    .ConfigureAwait(false);

                if (decision.Kind == AgentInterruptKind.None)
                {
                    continue;
                }

                var kind = decision.Kind;
                var sent = false;
                foreach (var id in decision.AgentIds)
                {
                    var agent = running.FirstOrDefault(item =>
                        string.Equals(item.Id, id, StringComparison.Ordinal));
                    if (agent is null || _agents?.ListFor(session.Id).Contains(agent) != true)
                    {
                        continue;
                    }

                    sent = true;
                    // Пересадка на тот уровень, на котором агент уже работает, — та же модель с нуля:
                    // до 1.37.0-beta.8 быстрый агент на «быстрее» начинал задачу заново и терял найденное.
                    // Такая просьба — вводная, а не пересадка.
                    var sameTier = decision.Kind == AgentInterruptKind.Switch &&
                                   string.Equals(agent.Complexity, decision.Complexity, StringComparison.OrdinalIgnoreCase);

                    // Вводная не прерывает: агент дорабатывает шаг и читает её на границе раунда.
                    // Прервать его ради уточнения значило бы выбросить то, что он уже нашёл.
                    if (decision.Kind == AgentInterruptKind.Tell)
                    {
                        agent.Tell(decision.Message);
                    }
                    else if (sameTier)
                    {
                        agent.Tell(string.Join(Environment.NewLine, fresh));
                        kind = AgentInterruptKind.Tell;
                    }
                    else
                    {
                        agent.Request(new AgentInterrupt(decision.Kind, decision.Complexity));
                    }
                }

                if (!sent || kind == AgentInterruptKind.Tell)
                {
                    // Получение подтверждает AgentUiAdapter.UserNote, когда очередь действительно прочитана.
                    continue;
                }

                round.FollowUpNote = string.IsNullOrWhiteSpace(decision.Note) || kind != decision.Kind
                    ? Loc.Get(kind switch
                    {
                        AgentInterruptKind.Stop => "S.Tools.AgentStopped",
                        AgentInterruptKind.Tell => "S.Tools.AgentTold",
                        _ => "S.Tools.AgentSwitched"
                    })
                    : decision.Note;
                observer.OnToolsChanged(assistant);
            }
        }
        catch (OperationCanceledException)
        {
            // Раунд закончился или ход отменили — обычный конец наблюдения.
        }
        catch (Exception)
        {
            // Сбой помощника не имеет права стать сбоем ответа.
        }
    }

    /// <summary>Быстрая модель из настроек: решение нужно за секунды и почти даром.</summary>
    private async Task<FollowUpDecision> DecideOnFollowUpAsync(
        string text,
        IReadOnlyList<RunningAgent> agents,
        CancellationToken cancellationToken)
    {
        var settings = _settings();
        var modelId = string.IsNullOrWhiteSpace(settings.AgentFastModelId)
            ? AgentHost.ForcedAgentModelId
            : settings.AgentFastModelId.Trim();

        // Свой HttpClient по той же причине, что и у агента: у служебного запроса свой короткий
        // таймаут, а у клиента — свой счёт потраченного, который не должен смешиваться с ходом.
        using var http = HttpClients.Create(HttpClients.ServiceTimeout);
        return await FollowUpDirector
            .DecideAsync(
                new VeniceClient(http, _options),
                modelId,
                text,
                agents,
                cancellationToken,
                KeyFor(SlotBinding(ModelSlot.AgentFast, modelId)))
            .ConfigureAwait(false);
    }

}
