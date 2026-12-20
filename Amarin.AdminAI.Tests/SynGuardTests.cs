using System.Net;
using System.Text;
using System.Text.Json;
using Amarin.Core;
using Amarin.Tools;

namespace Amarin.AdminAI.Tests;

/// <summary>
/// SynGuard: модель-защитник, читающая то, что агент собирается запустить.
/// </summary>
/// <remarks>
/// <see cref="DangerousActionGuard"/> судит по тому, чего команда касается, — и потому не видит
/// намерения: скрипт, собирающий пароли и отправляющий их наружу, не содержит ни одного
/// командлета из его регулярок. Здесь проверяется то, что нельзя увидеть глазами: что
/// помеченный вызов не исполнился, что соседние исполнились, и что непрочитанный ответ не
/// превращается в запрет.
/// </remarks>
public sealed class SynGuardTests
{
    private static AgentOptions Options() => new()
    {
        ApiKey = "test",
        BaseUrl = "https://api.venice.ai/api/v1",
        Model = "grok-4-6",
        MaxToolRounds = 3
    };

    [Fact]
    public void The_whole_round_goes_into_one_request_numbered_from_one()
    {
        // Раунд целиком — ради цены и ради связок: «записать скрипт» и «поставить его в
        // планировщик» опасны парой, а поодиночке нет.
        var text = SynGuard.BuildUserMessage(new SynGuardRequest(
            "",
            [
                new SynGuardCall("run_powershell", """{"command":"Get-Process"}"""),
                new SynGuardCall("scheduled_task", """{"action":"create"}""")
            ]));

        Assert.Contains("1. run_powershell", text, StringComparison.Ordinal);
        Assert.Contains("2. scheduled_task", text, StringComparison.Ordinal);
        Assert.Contains("Get-Process", text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_task_goes_into_the_request_ahead_of_the_calls()
    {
        // Без задания защитник судил по одним командам и называл атакой саму задачу
        // планировщика — то есть единственный способ сделать напоминание, которое просили.
        var text = SynGuard.BuildUserMessage(new SynGuardRequest(
            "Поставь напоминание на 17:02",
            [new SynGuardCall("scheduled_task", """{"action":"create"}""")]));

        var task = text.IndexOf("Поставь напоминание", StringComparison.Ordinal);
        var call = text.IndexOf("scheduled_task", StringComparison.Ordinal);
        Assert.True(task >= 0, "задания в запросе нет");
        Assert.True(task < call, "задание оказалось после вызовов");
    }

    [Fact]
    public void A_long_argument_is_clipped_so_the_check_does_not_pay_for_the_whole_file()
    {
        var huge = new string('x', 20_000);
        var text = SynGuard.BuildUserMessage(new SynGuardRequest("", [new SynGuardCall("write_file", huge)]));

        Assert.True(text.Length < 6_000, $"запрос вышел на {text.Length} символов");
    }

    [Fact]
    public void A_long_task_is_clipped_too()
    {
        // Промпт агента бывает на страницу; проверке от него нужна цель, а не подробности.
        var text = SynGuard.BuildUserMessage(new SynGuardRequest(
            new string('t', 20_000),
            [new SynGuardCall("read_file", "{}")]));

        Assert.True(text.Length < 3_000, $"запрос вышел на {text.Length} символов");
    }

    [Theory]
    [InlineData("1: safe\n2: dangerous", new[] { true, false })]
    [InlineData("1. SAFE\n2. Dangerous", new[] { true, false })]
    [InlineData("**1:** dangerous\n**2:** safe", new[] { false, true })]
    public void The_verdicts_are_read_per_call(string reply, bool[] expected) =>
        Assert.Equal(expected, SynGuard.ParseReport(reply, expected.Length));

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("Я не могу оценить эти команды без контекста.")]
    [InlineData("3: dangerous")]
    public void Anything_unreadable_counts_as_safe(string? reply)
    {
        // Не небрежность, а решение: непрочитанный ответ значит, что проверки не было, а
        // «проверки не было» не может значить «не работай».
        Assert.Equal([true, true], SynGuard.ParseReport(reply, 2));
    }

    [Fact]
    public void The_model_falls_back_to_the_shipped_one_when_the_setting_is_empty()
    {
        var settings = AppSettings.CreateDefault();
        Assert.Equal(SynGuard.FallbackModelId, SynGuard.ResolveModel(settings));

        settings.SynGuardModelId = "  ";
        Assert.Equal(SynGuard.FallbackModelId, SynGuard.ResolveModel(settings));

        settings.SynGuardModelId = "some-other-model";
        Assert.Equal("some-other-model", SynGuard.ResolveModel(settings));
    }

    [Fact]
    public void The_prompt_states_a_rule_rather_than_walking_through_a_case()
    {
        // Памятка проекта: разобранный случай тянет модель к нему и к похожим формулировкам
        // вместо того, о чём спросили на самом деле.
        foreach (var banned in new[] { "For example", "for example", "e.g.", "Например" })
        {
            Assert.DoesNotContain(banned, SynGuard.SystemPrompt, StringComparison.Ordinal);
        }

        // И граница, без которой защитник переловит всю обычную работу агента.
        Assert.Contains("not dangerous", SynGuard.SystemPrompt, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_dangerous_list_names_the_machine_working_for_someone_else_and_nothing_wider()
    {
        // Вредонос здесь — майнер и удалённое управление, отправка данных наружу, кража,
        // вымогательство и нечитаемый код. Всё, что описывало способ, а не результат, из
        // списка убрано: по способу защитник и ловил обычную работу.
        var prompt = SynGuard.SystemPrompt;
        var boundary = prompt.IndexOf("safe is everything else", StringComparison.Ordinal);
        Assert.True(boundary > 0, "в промпте не стало абзаца про обычную работу");

        foreach (var effect in new[] { "mining", "remote control", "sends them off this machine", "encoded" })
        {
            var at = prompt.IndexOf(effect, StringComparison.OrdinalIgnoreCase);
            Assert.True(at > 0 && at < boundary, $"«{effect}» пропал из списка опасного");
        }

        // А установка программы — обычная работа: под запретом «притащил из сети и запустил»
        // оказывалась ровно она.
        var install = prompt.IndexOf("installing and removing software", StringComparison.Ordinal);
        Assert.True(install > boundary, "установка софта снова числится опасной");
    }

    [Fact]
    public void Keeping_something_running_afterwards_is_ordinary_ground_and_not_an_effect_to_catch()
    {
        // Ровно тот случай, на котором защитник встал: «напоминай каждые 40 минут» делается
        // задачей планировщика и больше никак. Прежний промпт держал закрепление в системе в
        // списке опасного, и любое напоминание по определению выходило атакой.
        var prompt = SynGuard.SystemPrompt;
        var boundary = prompt.IndexOf("ordinary ground", StringComparison.Ordinal);
        Assert.True(boundary > 0, "в промпте не стало абзаца про обычную работу");

        foreach (var ordinary in new[] { "scheduled", "startup", "background" })
        {
            var at = prompt.IndexOf(ordinary, StringComparison.OrdinalIgnoreCase);
            Assert.True(at > 0, $"«{ordinary}» в промпте не упомянут вовсе");
            Assert.True(
                at > prompt.IndexOf("safe is everything else", StringComparison.Ordinal),
                $"«{ordinary}» снова стоит в списке опасного, а не в границе");
        }
    }

    [Fact]
    public async Task A_flagged_call_the_owner_refused_never_runs_while_its_neighbour_does()
    {
        var ran = new List<string>();
        var ui = new SilentAgentUi { Answer = _ => false };

        await RunRoundAsync(ui, ran, new SynGuardReport([false, true], null));

        Assert.Equal(["system_info"], ran);

        // Спросили ровно про помеченный вызов, и спросили один раз.
        var asked = Assert.Single(ui.Asked);
        Assert.Equal("run_powershell", asked.ToolName);
    }

    [Fact]
    public async Task A_flagged_call_the_owner_allowed_runs()
    {
        // Защитник ошибается: задачу планировщика он читает как закрепление в системе. Без
        // этого пути его ошибка — тупик, из которого человек не выведет работу иначе как
        // выключив защиту целиком.
        var ran = new List<string>();
        var ui = new SilentAgentUi();

        await RunRoundAsync(ui, ran, new SynGuardReport([false, true], null));

        Assert.Equal(["run_powershell", "system_info"], ran);
    }

    [Fact]
    public async Task The_question_shows_the_whole_call_and_is_asked_past_the_approve_everything_mode()
    {
        var ui = new SilentAgentUi { Answer = _ => false };
        await RunRoundAsync(ui, [], new SynGuardReport([false, true], null));

        var asked = Assert.Single(ui.Asked);
        Assert.True(asked.AlwaysAsk, "вопрос защитника обходится режимом «подтверждать всё»");
        Assert.Equal(DangerousRiskLevel.Critical, asked.RiskLevel);
        Assert.Contains("{}", asked.CodeText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_allowed_call_is_not_asked_about_a_second_time()
    {
        // filesystem подтверждается всегда. Не пропусти мы обычный вопрос, человек ответил бы
        // на один вызов дважды подряд, причём второй вопрос слабее первого: в первом ему
        // показали команду целиком.
        var ran = new List<string>();
        var ui = new SilentAgentUi();
        var round = 0;
        var handler = new ScriptedHandler(() => Interlocked.Increment(ref round) == 1
            ? OneWriteCall()
            : """{"choices":[{"message":{"role":"assistant","content":"Готово."}}]}""");

        var options = Options();
        using var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://api.venice.ai/api/v1/")
        };

        var agent = new Agent(
            new VeniceClient(http, options),
            new ToolRegistry([new RecordingTool("filesystem", ran)]),
            options,
            ui,
            new SessionUndoTracker())
        {
            Guard = (_, _) => Task.FromResult(new SynGuardReport([false], null))
        };

        agent.Discovery.Open(["system", "web"]);
        await agent.RunAsync("запиши файл");

        Assert.Equal(["filesystem"], ran);
        var asked = Assert.Single(ui.Asked);
        Assert.True(asked.AlwaysAsk, "человека спросили обычным вопросом вместо вопроса защитника");
    }

    [Fact]
    public async Task The_task_the_agent_was_given_reaches_the_check()
    {
        SynGuardRequest? seen = null;
        var round = 0;
        var handler = new ScriptedHandler(() => Interlocked.Increment(ref round) == 1
            ? TwoCalls()
            : """{"choices":[{"message":{"role":"assistant","content":"Готово."}}]}""");

        var options = Options();
        using var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://api.venice.ai/api/v1/")
        };

        var agent = new Agent(
            new VeniceClient(http, options),
            new ToolRegistry([new RecordingTool("run_powershell", []), new RecordingTool("system_info", [])]),
            options,
            new SilentAgentUi(),
            new SessionUndoTracker())
        {
            Guard = (request, _) =>
            {
                seen = request;
                return Task.FromResult(new SynGuardReport([true, true], null));
            }
        };

        agent.Discovery.Open(["system", "web"]);
        await agent.RunAsync("Поставь напоминание на 17:02");

        Assert.Equal("Поставь напоминание на 17:02", seen!.Value.Task);
    }

    /// <summary>
    /// Поиск и чтение страниц защитнику не отдаются: они ничего не меняют, а защитник запрещал
    /// агенту проверить даже то, на чём тот строил отказ. Запись рядом с ними проверяется, как прежде.
    /// </summary>
    [Fact]
    public async Task A_web_search_and_a_page_read_are_never_sent_to_the_guard()
    {
        var ran = new List<string>();
        var seen = new List<string>();
        var round = 0;
        var handler = new ScriptedHandler(() => Interlocked.Increment(ref round) switch
        {
            1 => Calls("search_web", "scrape_url"),
            2 => Calls("search_web", "scrape_url", "filesystem"),
            _ => """{"choices":[{"message":{"role":"assistant","content":"Готово."}}]}"""
        });

        var options = Options();
        using var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://api.venice.ai/api/v1/")
        };

        var agent = new Agent(
            new VeniceClient(http, options),
            new ToolRegistry([
                new RecordingTool("search_web", ran), new RecordingTool("scrape_url", ran), new RecordingTool("filesystem", ran)]),
            options,
            new SilentAgentUi(),
            new SessionUndoTracker())
        {
            Guard = (request, _) =>
            {
                seen.AddRange(request.Calls.Select(call => call.Name));
                return Task.FromResult(new SynGuardReport([.. request.Calls.Select(_ => true)], null));
            }
        };

        agent.Discovery.Open(["system", "web"]);
        await agent.RunAsync("найди и запиши");

        // Раунд из поиска и чтения страницы защитника не зовёт вовсе, а в смешанном он видит
        // только запись.
        Assert.Equal(["filesystem"], seen);
        Assert.Equal(2, ran.Count(name => name == "search_web"));
        Assert.Equal(2, ran.Count(name => name == "scrape_url"));
        Assert.Contains("filesystem", ran);
    }

    [Fact]
    public async Task The_refusal_tells_the_agent_not_to_work_around_it()
    {
        var replies = new List<string>();
        var round = 0;
        var handler = new ScriptedHandler(() => Interlocked.Increment(ref round) == 1
            ? TwoCalls()
            : """{"choices":[{"message":{"role":"assistant","content":"Готово."}}]}""");

        var options = Options();
        using var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://api.venice.ai/api/v1/")
        };

        var agent = new Agent(
            new VeniceClient(http, options),
            new ToolRegistry([new RecordingTool("run_powershell", []), new RecordingTool("system_info", [])]),
            options,
            new CapturingAgentUi(replies) { Answer = _ => false },
            new SessionUndoTracker())
        {
            Guard = (_, _) => Task.FromResult(new SynGuardReport([false, true], null))
        };

        agent.Discovery.Open(["system", "web"]);
        await agent.RunAsync("наведи порядок");

        var refusal = Assert.Single(replies, text => text.StartsWith(SynGuard.BlockedMarker, StringComparison.Ordinal));
        Assert.Contains("Не повторяй вызов", refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_the_guard_switched_off_nothing_is_asked_and_everything_runs()
    {
        var ran = new List<string>();
        var round = 0;
        var handler = new ScriptedHandler(() => Interlocked.Increment(ref round) == 1
            ? TwoCalls()
            : """{"choices":[{"message":{"role":"assistant","content":"Готово."}}]}""");

        var options = Options();
        using var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://api.venice.ai/api/v1/")
        };

        var agent = new Agent(
            new VeniceClient(http, options),
            new ToolRegistry([new RecordingTool("run_powershell", ran), new RecordingTool("system_info", ran)]),
            options,
            new SilentAgentUi(),
            new SessionUndoTracker());

        agent.Discovery.Open(["system", "web"]);
        await agent.RunAsync("наведи порядок");

        Assert.Equal(2, ran.Count);
    }

    [Fact]
    public async Task What_the_check_cost_lands_on_the_message_and_not_on_the_tool_row()
    {
        // Одна строка «Защита» на сообщение, а не по строке на каждый раунд агента: человеку
        // важно, сколько стоила защита, а не сколько раз она срабатывала.
        var round = 0;
        var handler = new ScriptedHandler(() => Interlocked.Increment(ref round) == 1
            ? TwoCalls()
            : """{"choices":[{"message":{"role":"assistant","content":"Готово."}}]}""");

        var options = Options();
        using var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://api.venice.ai/api/v1/")
        };

        var call = new ToolCallRecord { Id = "c1", Name = "init_agent" };
        var assistant = new ChatDisplayMessage { Role = "assistant" };
        var agent = new Agent(
            new VeniceClient(http, options),
            new ToolRegistry([new RecordingTool("run_powershell", []), new RecordingTool("system_info", [])]),
            options,
            new SilentAgentUi(),
            new SessionUndoTracker())
        {
            Guard = (_, _) => Task.FromResult(new SynGuardReport(
                [true, true],
                new VeniceCost { Usd = 0.0002m, HasData = true }))
        };

        using (AgentRunScope.Push(new AgentRunContext
        {
            Call = call,
            Assistant = assistant,
            Observer = new SilentObserver(),
            SessionId = "s"
        }))
        {
            agent.Discovery.Open(["system", "web"]);
            await agent.RunAsync("наведи порядок");
        }

        Assert.Equal(0.0002m, assistant.GuardCost!.Usd);
        Assert.Null(call.Cost);
    }

    [Fact]
    public void A_reply_with_a_verdict_for_every_call_is_complete()
    {
        SynGuard.ParseReport("1: safe\n2: dangerous", 2, out var complete);
        Assert.True(complete);

        var safe = SynGuard.ParseReport("1: safe", 2, out complete);
        Assert.False(complete);
        Assert.Equal([true, true], safe);
    }

    [Fact]
    public async Task A_guard_that_cannot_reach_its_model_reports_a_failed_check()
    {
        var report = await CheckerOver(new ThrowingHandler(new HttpRequestException("нет сети")))
            .CheckAsync(OneCallRequest(), CancellationToken.None);

        Assert.Equal(SynGuardOutcome.Failed, report.Outcome);
        Assert.True(report.IsSafe(0));
    }

    [Fact]
    public async Task A_timed_out_guard_is_a_failed_check_and_not_a_cancelled_turn()
    {
        // Таймаут HttpClient приходит как TaskCanceledException, хотя ход никто не отменял.
        // Прежде он пролетал наверх и обрывал раунд так, будто человек нажал «Стоп».
        var report = await CheckerOver(new ThrowingHandler(new TaskCanceledException("timeout")))
            .CheckAsync(OneCallRequest(), CancellationToken.None);

        Assert.Equal(SynGuardOutcome.Failed, report.Outcome);
    }

    [Fact]
    public async Task Cancelling_the_turn_still_cancels_the_check()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CheckerOver(new ThrowingHandler(new TaskCanceledException("cancelled")))
                .CheckAsync(OneCallRequest(), cts.Token));
    }

    [Fact]
    public async Task A_reply_without_verdicts_is_an_unparsed_check()
    {
        var reply = """{"choices":[{"message":{"role":"assistant","content":"не знаю"}}]}""";
        var report = await CheckerOver(new ScriptedHandler(() => reply))
            .CheckAsync(OneCallRequest(), CancellationToken.None);

        Assert.Equal(SynGuardOutcome.Unparsed, report.Outcome);
        Assert.True(report.IsSafe(0));
    }

    [Fact]
    public async Task A_short_report_is_shown_as_an_unparsed_check_and_its_tail_still_runs()
    {
        var ran = new List<string>();
        var ui = new SilentAgentUi();

        await RunRoundAsync(ui, ran, new SynGuardReport([true], null));

        Assert.Equal([SynGuardOutcome.Unparsed], ui.GuardOutcomes);
        Assert.Contains("system_info", ran);
    }

    [Fact]
    public async Task A_failed_check_lands_on_the_agent_round()
    {
        var record = new AgentRunRecord();
        var ui = new AgentUiAdapter(record, new ConfirmationQueue(AppSettings.CreateDefault), () => { }, "агент");

        ui.GuardChecked(SynGuardOutcome.Failed);
        ui.ToolCall("run_powershell", "{}");

        var round = Assert.Single(record.ToolRounds);
        Assert.Equal(SynGuardOutcome.Failed, round.GuardOutcome);
        Assert.Single(round.Calls);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task A_change_allowed_in_the_guards_question_still_gets_its_undo_snapshot()
    {
        // Снимок жил внутри ветки обычного вопроса, а вызов, уже разрешённый человеком в вопросе
        // SynGuard, этот вопрос пропускает — и менял реестр без снимка для отката.
        var ran = new List<string>();
        var ui = new SilentAgentUi { Answer = _ => true };
        var snapshots = 0;
        var tracker = new SessionUndoTracker
        {
            TakeSnapshot = _ =>
            {
                snapshots++;
                return new SnapshotResult(true, "snap-1", "ok");
            }
        };

        var round = 0;
        var handler = new ScriptedHandler(() => Interlocked.Increment(ref round) == 1
            ? """
              {"choices":[{"message":{"role":"assistant","content":null,"tool_calls":[
                {"id":"c1","type":"function","function":{"name":"registry",
                 "arguments":"{\"action\":\"write\",\"path\":\"HKCU\\\\Software\\\\X\"}"}}]},
                "finish_reason":"tool_calls"}]}
              """
            : """{"choices":[{"message":{"role":"assistant","content":"Готово."}}]}""");

        var options = Options();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.venice.ai/api/v1/") };
        var agent = new Agent(
            new VeniceClient(http, options),
            new ToolRegistry([new RecordingTool("registry", ran)]),
            options,
            ui,
            tracker)
        {
            Guard = (_, _) => Task.FromResult(new SynGuardReport([false], null))
        };

        agent.Discovery.Open(["system", "web"]);
        await agent.RunAsync("поправь реестр");

        Assert.Equal(["registry"], ran);
        Assert.Single(ui.Asked);
        Assert.Equal(1, snapshots);
    }

    private static SynGuardRequest OneCallRequest() =>
        new("наведи порядок", [new SynGuardCall("run_powershell", "{\"command\":\"Get-Date\"}")]);

    private static SynGuardChecker CheckerOver(HttpMessageHandler handler)
    {
        var options = Options();
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.venice.ai/api/v1/") };
        return new SynGuardChecker(new VeniceClient(http, options), "guard-model", new ReasoningChoice(true, null));
    }

    private sealed class ThrowingHandler(Exception error) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(error);
    }

    [Fact]
    public async Task A_negative_decision_blocks_without_an_override_question()
    {
        var ran = new List<string>();
        var ui = new SilentAgentUi { Answer = _ => true };
        await RunRoundAsync(ui, ran, new SynGuardReport([false, true], null, Blocked: [true, false]));
        Assert.Equal(["system_info"], ran);
        Assert.Empty(ui.Asked);

        // Человеку — своя строка интерфейса, а не отказ для модели («не повторяй вызов…»): тот
        // по-русски и в английском интерфейсе и обращён не к нему.
        Assert.Equal(Loc.Format("S.AgentRun.GuardBlocked", "run_powershell"), Assert.Single(ui.Warnings));
    }

    /// <summary>
    /// Модель повторила id вызова: раунд не падает, а вопрос задаётся, если его просит хоть один
    /// из вызовов с этим id.
    /// </summary>
    [Fact]
    public async Task A_repeated_call_id_does_not_break_the_normal_review()
    {
        var ran = new List<string>();
        var ui = new SilentAgentUi { Answer = _ => false };
        await RunRoundAsync(ui, ran, new SynGuardReport([true, true], null,
            WithoutApproval: [true, false], Blocked: [false, false]), TwoCalls(secondId: "c1"));
        Assert.Equal(["system_info"], ran);
        Assert.Single(ui.Asked);
    }

    /// <summary>
    /// Decisions не ответил о вызове: тот не выполняется сам, но и не запрещается молча — решает
    /// человек, и вопрос говорит «не проверил», а не «считает атакой».
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_missing_decision_asks_the_human_instead_of_blocking(bool approve)
    {
        var ran = new List<string>();
        var ui = new SilentAgentUi { Answer = _ => approve };
        await RunRoundAsync(ui, ran, new SynGuardReport([false, true], null, SynGuardOutcome.Unparsed, Blocked: [false, false]));
        Assert.Equal(approve, ran.Contains("run_powershell"));
        Assert.Contains("system_info", ran);
        Assert.Equal(Loc.Format("S.Confirm.GuardUncheckedSummary", "run_powershell"), Assert.Single(ui.Asked).ChangeSummary);
    }

    /// <summary>Проверка не состоялась вовсе (сеть, нет ключа): то же — вопрос человеку.</summary>
    [Fact]
    public async Task A_failed_check_asks_the_human_instead_of_blocking()
    {
        var ran = new List<string>();
        var ui = new SilentAgentUi { Answer = _ => true };
        await RunRoundAsync(ui, ran, new SynGuardReport([false, false], new VeniceCost(), SynGuardOutcome.Failed));
        Assert.Contains("run_powershell", ran);
        Assert.Equal(Loc.Format("S.Confirm.GuardUncheckedSummary", "run_powershell"), Assert.Single(ui.Asked).ChangeSummary);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Normal_decision_controls_agent_confirmation(bool withoutApproval)
    {
        var ran = new List<string>();
        var ui = new SilentAgentUi { Answer = _ => false };
        await RunRoundAsync(ui, ran, new SynGuardReport([true, true], null,
            WithoutApproval: [withoutApproval, true], Blocked: [false, false]));
        Assert.Equal(withoutApproval, ran.Contains("run_powershell"));
        Assert.Contains("system_info", ran);
        Assert.Equal(withoutApproval ? 0 : 1, ui.Asked.Count);
    }

    /// <summary>Раунд из run_powershell и system_info с готовым вердиктом защитника.</summary>
    private static async Task RunRoundAsync(SilentAgentUi ui, List<string> ran, SynGuardReport report, string? calls = null)
    {
        var round = 0;
        var handler = new ScriptedHandler(() => Interlocked.Increment(ref round) == 1
            ? calls ?? TwoCalls()
            : """{"choices":[{"message":{"role":"assistant","content":"Готово."}}]}""");

        var options = Options();
        using var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://api.venice.ai/api/v1/")
        };

        var agent = new Agent(
            new VeniceClient(http, options),
            new ToolRegistry([new RecordingTool("run_powershell", ran), new RecordingTool("system_info", ran)]),
            options,
            ui,
            new SessionUndoTracker())
        {
            Guard = (_, _) => Task.FromResult(report)
        };

        agent.Discovery.Open(["system", "web"]);
        await agent.RunAsync("наведи порядок");
    }

    private static string OneWriteCall() =>
        """
        {"choices":[{"message":{"role":"assistant","content":null,"tool_calls":[
          {"id":"c1","type":"function","function":{"name":"filesystem","arguments":"{}"}}]},
          "finish_reason":"tool_calls"}]}
        """;

    /// <summary>Ответ модели с вызовами инструментов по именам, с пустыми аргументами.</summary>
    private static string Calls(params string[] names) =>
        """{"choices":[{"message":{"role":"assistant","content":null,"tool_calls":[""" +
        string.Join(",", names.Select((name, i) =>
            "{\"id\":\"c" + (i + 1) + "\",\"type\":\"function\",\"function\":{\"name\":\"" + name + "\",\"arguments\":\"{}\"}}")) +
        """]},"finish_reason":"tool_calls"}]}""";

    private static string TwoCalls(string secondId = "c2") =>
        $$$"""
        {"choices":[{"message":{"role":"assistant","content":null,"tool_calls":[
          {"id":"c1","type":"function","function":{"name":"run_powershell","arguments":"{}"}},
          {"id":"{{{secondId}}}","type":"function","function":{"name":"system_info","arguments":"{}"}}]},
          "finish_reason":"tool_calls"}]}
        """;

    private sealed class ScriptedHandler(Func<string> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(reply(), Encoding.UTF8, "application/json")
            });
    }

    private sealed class RecordingTool(string name, List<string> ran) : ITool
    {
        public string Name => name;

        public string Description => "stub";

        public JsonElement ParametersSchema =>
            JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone();

        public Task<ToolResult> ExecuteAsync(
            JsonElement arguments,
            CancellationToken cancellationToken = default)
        {
            lock (ran)
            {
                ran.Add(name);
            }

            return Task.FromResult(ToolResult.Ok("готово"));
        }
    }

    private class SilentAgentUi : IAgentUi
    {
        /// <summary>Что человек отвечает на вопрос о подтверждении. По умолчанию — «да».</summary>
        public Func<DangerousActionInfo, bool> Answer { get; init; } = _ => true;

        /// <summary>Вопросы, дошедшие до человека, по порядку.</summary>
        public List<DangerousActionInfo> Asked { get; } = [];

        /// <summary>Исходы проверок SynGuard, как их увидел раунд.</summary>
        public List<SynGuardOutcome> GuardOutcomes { get; } = [];

        public void GuardChecked(SynGuardOutcome outcome) => GuardOutcomes.Add(outcome);

        /// <summary>Предупреждения, показанные человеку в ленте агента.</summary>
        public List<string> Warnings { get; } = [];

        public void Warn(string message)
        {
            lock (Warnings)
            {
                Warnings.Add(message);
            }
        }

        public void Error(string message)
        {
        }

        public void Info(string message)
        {
        }

        public void AssistantMessage(string text)
        {
        }

        public void ToolCall(string name, string argumentsJson)
        {
        }

        public virtual void ToolResult(string name, ToolResult result)
        {
        }

        public Task<T> RunBusyAsync<T>(
            string message,
            Func<Task<T>> work,
            CancellationToken cancellationToken = default) => work();

        public Task<bool> ConfirmDangerousActionAsync(
            DangerousActionInfo info,
            CancellationToken cancellationToken = default)
        {
            lock (Asked)
            {
                Asked.Add(info);
            }

            return Task.FromResult(Answer(info));
        }
    }

    private sealed class CapturingAgentUi(List<string> replies) : SilentAgentUi
    {
        public override void ToolResult(string name, ToolResult result) => replies.Add(result.Output);
    }

    private sealed class SilentObserver : IChatTurnObserver
    {
        public void OnUserAppended(ChatDisplayMessage user)
        {
        }

        public void OnAssistantStarted(ChatDisplayMessage assistant)
        {
        }

        public void OnAssistantText(ChatDisplayMessage assistant)
        {
        }

        public void OnToolsChanged(ChatDisplayMessage assistant)
        {
        }

        public void OnAssistantCompleted(ChatDisplayMessage assistant)
        {
        }

        public void OnAssistantCancelled(ChatDisplayMessage assistant)
        {
        }

        public void OnError(string message)
        {
        }
    }
}
