using System.Text.Json;
using System.Text.Json.Nodes;
using Amarin.Tools;

namespace Amarin.Core;

/// <summary>Что шлюз узнал о вызове до того, как кого-либо спрашивать.</summary>
/// <param name="Arguments">
/// Аргументы, с которыми вызов исполнится: служебные поля от модели сняты, а у молчаливой
/// записи нового файла стоит <see cref="SafeZone.CreateNewFlag"/>.
/// </param>
/// <param name="Refusal">Отказ без вопроса — текст для модели. Null — вызов не запрещён.</param>
/// <param name="Question">Что показать человеку. Null — спрашивать не нужно.</param>
/// <param name="Quiet">
/// Запись без вопроса по правилу человека: новый файл в «Загрузках» или на «Рабочем столе», новый
/// документ, правка документа, созданного ИИ. Обзор обычного режима её в вопрос не превращает.
/// </param>
internal sealed record GateCheck(
    string ToolName,
    JsonElement Arguments,
    ToolEffect Effect,
    string? Refusal,
    DangerousActionInfo? Question,
    bool NeedsSnapshot,
    bool Quiet = false);

internal sealed record GateDecision(
    bool Allowed,
    string? Refusal,
    ApprovalSource Approval,
    JsonElement Arguments,
    ToolEffect Effect,
    bool NeedsSnapshot)
{
    /// <summary>
    /// Вызов пометил SynGuard: человек решал по его вопросу или Decisions запретил сам. Для
    /// журнала аудита — отметка «помечен», а не вывод по тексту отказа.
    /// </summary>
    public bool GuardFlagged { get; init; }

    public static GateDecision Refuse(string refusal, ApprovalSource source, JsonElement arguments, ToolEffect effect) =>
        new(false, refusal, source, arguments, effect, NeedsSnapshot: false);
}

/// <summary>
/// Одна точка решения для инструментов чата и агента: выключен ли инструмент, пускает ли режим,
/// нет ли жёсткого запрета, надо ли спросить человека и снимать ли снимок.
/// </summary>
/// <remarks>
/// <para>
/// Прежде инструменты чата не проходили ничего: <c>write_file</c> из чата переписывал любой файл
/// без вопроса, мимо режима подтверждений и мимо SynGuard, — вся защита жила в агенте.
/// </para>
/// <para>
/// Решение разделено на две части. <see cref="Check"/> ничего не ждёт и никого не спрашивает —
/// его зовут для всего раунда сразу, до первого вопроса. <see cref="DecideAsync"/> спрашивает
/// тем способом, который дал вызывающий: агент — через свой интерфейс, чат — через очередь
/// подтверждений. Шлюз не бросает: любой исход — решение по этому вызову, и пара
/// «вызов — ответ» в истории модели не рвётся.
/// </para>
/// </remarks>
internal static class ToolGate
{
    public const string DeniedReply = "Действие отменено пользователем.";

    private static readonly AsyncLocal<bool> ReadOnlyForced = new();

    /// <summary>Инструмент, которому «только чтение» этого прогона писать не мешает; null — никакому.</summary>
    private static readonly AsyncLocal<string?> ReadOnlyExcept = new();

    /// <summary>
    /// Отметки «только чтение» у инструментов MCP. Ставится один раз при запуске (<see cref="McpHost"/>);
    /// null — все инструменты MCP пишущие. Статическое состояние: тест, который его меняет,
    /// возвращает прежнее.
    /// </summary>
    internal static Func<string, bool>? McpReadOnly { get; set; }

    /// <summary>
    /// Режим «только чтение» для всего, что выполнится в этом асинхронном потоке, — какой бы
    /// режим ни стоял в настройках. Так идут прогоны по расписанию: человека рядом нет, и
    /// спросить его о записи некому.
    /// </summary>
    /// <param name="except">
    /// Инструмент, которому писать можно (1.36.0): задача расписания с галочкой «может управлять
    /// компьютером» нажимает мышью, а PowerShell и всё прочее по-прежнему только читают. Режим
    /// «Только чтение» в настройках это исключение не снимает.
    /// </param>
    public static IDisposable ForceReadOnly(string? except = null)
    {
        var previous = ReadOnlyForced.Value;
        var previousExcept = ReadOnlyExcept.Value;
        ReadOnlyForced.Value = true;
        ReadOnlyExcept.Value = except;
        return new ReadOnlyRestore(previous, previousExcept);
    }

    /// <summary>
    /// Действует ли сейчас «только чтение» — из настроек, из <see cref="ForceReadOnly"/> или из
    /// политики организации (1.37.0).
    /// </summary>
    public static bool IsReadOnly(AppSettings settings) =>
        settings.ApprovalMode == ApprovalMode.ReadOnly || ReadOnlyForced.Value || OrganizationPolicy.Current.ReadOnly;

    /// <summary>То же, но для этого инструмента: исключение прогона (<see cref="ForceReadOnly"/>) учитывается.</summary>
    /// <remarks>Политика организации исключений прогона не знает, как и режим в настройках.</remarks>
    public static bool IsReadOnlyFor(AppSettings settings, string tool) =>
        settings.ApprovalMode == ApprovalMode.ReadOnly ||
        OrganizationPolicy.Current.ReadOnly ||
        (ReadOnlyForced.Value && !string.Equals(ReadOnlyExcept.Value, tool, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// «Только чтение» этого прогона (<see cref="ForceReadOnly"/>), без настроек: отложенная задача,
    /// поставленная из такого прогона, так и выполнится — только на чтение.
    /// </summary>
    public static bool ScopedReadOnly => ReadOnlyForced.Value;

    /// <summary>
    /// Обычный режим: нужен ли вопрос, решает модель SynGuard (<paramref name="withoutApproval"/>).
    /// «Можно без вопроса» снимает вопрос правил, «нужно подтверждение» ставит обязательный.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Тихую запись (<see cref="GateCheck.Quiet"/>) модель в вопрос не превращает: что документ,
    /// созданный ИИ, и новый файл в «Загрузках» разрешения не требуют, решил человек (1.33.0).
    /// </para>
    /// <para>
    /// И не снимает вопрос, который правила задают всегда. Отложенную команду выполнят без
    /// человека, и печать на неё ставится по этому согласию — его не минует даже «подтверждать всё
    /// автоматически». Что делает инструмент MCP, знает только его сервер, а не модель защиты.
    /// </para>
    /// </remarks>
    internal static GateCheck ApplyNormalReview(GateCheck check, AppSettings settings, bool? withoutApproval)
    {
        if (settings.ApprovalMode != ApprovalMode.Normal || withoutApproval is null ||
            check.Refusal is not null || check.Effect == ToolEffect.Read || check.Quiet)
        {
            return check;
        }

        if (withoutApproval.Value && check.Question is { } asked && (asked.Standing || McpNames.IsMcp(check.ToolName)))
        {
            return check;
        }

        // Мышь вопроса от модели защиты не получает: согласие человек дал самой просьбой, а от
        // вреда её держат «небезопасно» SynGuard (запрет без вопроса) и правила ComputerSafety.
        // С «если не уверен — спроси» осторожная модель спрашивала про Enter после «отправь».
        if (!withoutApproval.Value && IsHands(check.ToolName))
        {
            return check;
        }

        return check with
        {
            Question = withoutApproval.Value ? null :
                (check.Question ?? DangerousActionGuard.DescribeDetailed(check.ToolName, check.Arguments))
                with { AlwaysAsk = true, Target = check.Question?.Target ?? ExecutionTarget.Current?.Name }
        };
    }

    private sealed class ReadOnlyRestore(bool previous, string? previousExcept) : IDisposable
    {
        public void Dispose()
        {
            ReadOnlyForced.Value = previous;
            ReadOnlyExcept.Value = previousExcept;
        }
    }

    public static GateCheck Check(string? toolName, JsonElement arguments, AppSettings? settings)
    {
        settings ??= new AppSettings();
        var tool = (toolName ?? "").Trim();

        // Путь — тот, по которому запишет инструмент, а не сырая строка модели: иначе проверки ниже
        // смотрели бы в одно место, а запись шла бы в другое.
        var args = FileToolPaths.CanonicalArguments(tool, WithoutInternalFields(arguments));
        var effect = ToolEffects.Classify(tool, args);

        // Инструмент MCP читает, только если так его отметил человек: сервер о себе может сказать
        // что угодно, и верить его описанию значило бы пропускать запись без вопроса.
        if (effect == ToolEffect.Write && McpNames.IsMcp(tool) && McpReadOnly?.Invoke(tool) == true)
        {
            effect = ToolEffect.Read;
        }

        if (IsDisabled(settings, tool))
        {
            // Свой текст: совет «включите инструмент в настройках» организации не перебить.
            return Refused(Loc.Format(
                DisabledByPolicy(OrganizationPolicy.Current, tool) ? "S.Gate.DisabledPolicy" : "S.Gate.Disabled",
                tool));
        }

        // Удалённая цель — только то, что само уходит туда через PowerShell. Остальное выполнилось
        // бы на этом ПК, и модель не отличила бы ответ отсюда от ответа оттуда.
        var remote = ExecutionTarget.Current;
        if (remote is not null && !RemoteSupport.Allows(tool))
        {
            return Refused(Loc.Format("S.Remote.Unsupported", tool, remote.Name));
        }

        // Секреты, ядро Windows, загрузки мимо белого списка, последний администратор — запрет
        // до всякого вопроса, в том числе в скрипте, который только читает.
        if (tool.Equals("run_powershell", StringComparison.OrdinalIgnoreCase) &&
            PowerShellAnalysis.Analyze(args).Refusal is { } scriptRefusal)
        {
            return Refused(scriptRefusal);
        }

        // Отложенная команда — тот же скрипт, только позже и без человека: её жёсткие запреты те же
        // и проверяются сейчас, до вопроса, а не в момент запуска, когда спросить уже некого.
        if (tool.Equals(DeferredTaskTool.ToolName, StringComparison.OrdinalIgnoreCase) &&
            DangerousActionGuard.ActionOf(args) == "run_command" &&
            PowerShellAnalysis.Analyze(args).Refusal is { } deferredRefusal)
        {
            return Refused(deferredRefusal);
        }

        if (effect == ToolEffect.Write && IsReadOnlyFor(settings, tool))
        {
            return Refused(ReadOnlyRefusal(tool, args, settings));
        }

        if (tool.Equals("local_users", StringComparison.OrdinalIgnoreCase) &&
            LocalUsersSafety.TryGetHardBlockReason(args, out var localUsersBlock))
        {
            return Refused(localUsersBlock);
        }

        // Инструменты 1.37.0: системные места для прав, системные переменные, Store и его
        // установщик, ядро Windows и сама программа — отказ до вопроса, а не после «Да».
        if (HardBlock(tool, args) is { } windowsToolBlock)
        {
            return Refused(windowsToolBlock);
        }

        if (effect == ToolEffect.Write && ProgramDataTarget(tool, args) is { } target)
        {
            return Refused(SensitivePaths.ProgramDataRefusal(target));
        }

        // Снимок читает реестр и службы этого ПК — для удалённой машины он снял бы не то.
        var needsSnapshot = remote is null && DangerousActionGuard.RequiresUndoSnapshot(tool, args);
        if (effect == ToolEffect.Read)
        {
            return new GateCheck(tool, args, effect, null, null, needsSnapshot);
        }

        var quiet = settings.ApprovalMode == ApprovalMode.AskAll ? QuietWrite.No : Quiet(tool, args);
        var ask = settings.ApprovalMode == ApprovalMode.AskAll ||
                  (quiet == QuietWrite.No && RequiresConfirmation(tool, args));

        if (quiet == QuietWrite.NewFile)
        {
            args = WithCreateNew(args);
        }

        return new GateCheck(
            tool,
            args,
            effect,
            null,
            ask ? DangerousActionGuard.DescribeDetailed(tool, args) with { Target = remote?.Name } : null,
            needsSnapshot,
            Quiet: quiet != QuietWrite.No);

        GateCheck Refused(string reason) => new(tool, args, effect, reason, null, false);
    }

    /// <summary>Жёсткий запрет новых инструментов Windows или null. Те же проверки повторяют сами инструменты.</summary>
    private static string? HardBlock(string tool, JsonElement args)
    {
        var refusal = "";
        var blocked = tool.ToLowerInvariant() switch
        {
            PermissionsTool.ToolName => PermissionTargets.TryGetHardBlockReason(args, out refusal),
            EnvironmentTool.ToolName => EnvironmentTool.TryGetHardBlockReason(args, out refusal),
            StoreAppsTool.ToolName => StoreAppsTool.TryGetHardBlockReason(args, out refusal),
            FileLocksTool.ToolName => FileLocksTool.TryGetHardBlockReason(args, out refusal),
            BrowserTool.ToolName => BrowserSafety.TryGetHardBlockReason(args, out refusal),
            _ => false
        };
        return blocked ? refusal : null;
    }

    /// <summary>Спрашивает, если нужно, и выносит решение. Отмена хода — исключение, как и прежде.</summary>
    /// <param name="guardApproved">
    /// Человек уже разрешил этот вызов в вопросе SynGuard: второй, более слабый вопрос про то же
    /// самое не задаётся.
    /// </param>
    public static async Task<GateDecision> DecideAsync(
        GateCheck check,
        Func<DangerousActionInfo, CancellationToken, Task<ConfirmationAnswer>> ask,
        bool guardApproved,
        CancellationToken cancellationToken)
    {
        if (check.Refusal is { } refusal)
        {
            return GateDecision.Refuse(refusal, ApprovalSource.NotRequired, check.Arguments, check.Effect);
        }

        if (guardApproved)
        {
            return new GateDecision(true, null, ApprovalSource.SynGuardHuman, check.Arguments, check.Effect,
                check.NeedsSnapshot);
        }

        if (check.Question is not { } question)
        {
            return new GateDecision(true, null, ApprovalSource.NotRequired, check.Arguments, check.Effect,
                check.NeedsSnapshot);
        }

        var answer = await ask(question, cancellationToken).ConfigureAwait(false);
        return answer.Approved
            ? new GateDecision(true, null, answer.Source, check.Arguments, check.Effect, check.NeedsSnapshot)
            : GateDecision.Refuse(DeniedReply, answer.Source, check.Arguments, check.Effect);
    }

    /// <summary>Описания инструментов без выключенных человеком или организацией.</summary>
    public static List<ToolDefinition> WithoutDisabled(List<ToolDefinition> definitions, AppSettings? settings)
    {
        if (settings?.DisabledTools is not { Count: > 0 } && OrganizationPolicy.Current.DisabledTools.Count == 0 &&
            (settings?.ContentSearchEnabled == true || !definitions.Exists(tool =>
                tool.Function.Name.Equals("search_content", StringComparison.OrdinalIgnoreCase))))
        {
            return definitions;
        }

        return definitions
            .Where(definition => !IsDisabled(settings, definition.Function.Name))
            .ToList();
    }

    public static bool IsDisabled(AppSettings? settings, string toolName) =>
        IsDisabledSwitch(settings, ToolCatalog.SwitchName(toolName)) ||
        (toolName.Trim().Equals("search_content", StringComparison.OrdinalIgnoreCase) &&
         (settings?.ContentSearchEnabled != true || IsDisabledSwitch(settings, "filesystem")));

    internal static bool DisabledByPolicy(OrganizationPolicy policy, string toolName) =>
        policy.DisablesTool(ToolCatalog.SwitchName(toolName)) ||
        (toolName.Equals("search_content", StringComparison.OrdinalIgnoreCase) && policy.DisablesTool("filesystem"));

    /// <summary>Выключен ли переключатель — в настройках или политикой организации (1.37.0).</summary>
    private static bool IsDisabledSwitch(AppSettings? settings, string switchName) =>
        (settings?.DisabledTools is { Count: > 0 } disabled &&
         disabled.Contains(switchName, StringComparer.OrdinalIgnoreCase)) ||
        OrganizationPolicy.Current.DisablesTool(switchName);

    private static string ReadOnlyRefusal(string tool, JsonElement args, AppSettings settings)
    {
        var action = DangerousActionGuard.ActionOf(args);
        var call = action.Length == 0 ? tool : $"{tool} ({action})";

        // Совет «смените режим в настройках» верен только для режима из настроек: режим прогона
        // и режим организации человек там не снимет.
        var key = OrganizationPolicy.Current.ReadOnly ? "S.Gate.ReadOnlyPolicy"
            : settings.ApprovalMode == ApprovalMode.ReadOnly ? "S.Gate.ReadOnly"
            : "S.Gate.ReadOnlyRun";
        return Loc.Format(key, call);
    }

    /// <summary>
    /// Нужен ли вопрос в обычном режиме. Сверх прежних правил: копирование и перенос тоже
    /// спрашиваются, если кладут файл вне «Загрузок» и «Рабочего стола» или поверх
    /// существующего, — раньше они молча перезаписывали цель.
    /// </summary>
    private static bool RequiresConfirmation(string tool, JsonElement args)
    {
        // Инструмент сервера MCP: что он делает, знает только сервер, — спрашиваем всегда.
        if (McpNames.IsMcp(tool))
        {
            return true;
        }

        if (tool.Equals("filesystem", StringComparison.OrdinalIgnoreCase) &&
            DangerousActionGuard.ActionOf(args) is "copy" or "move")
        {
            return true;
        }

        // Мышь в обычном режиме делает то, о чём человек попросил, без вопросов (так решил человек в
        // 1.36.0). Таблица DangerousActionGuard по-прежнему считает нажатие требующим вопроса: по ней
        // агент не пускает нажатия параллельной пачкой. «Спрашивать всё» спрашивает и про мышь.
        if (IsHands(tool))
        {
            return false;
        }

        return DangerousActionGuard.RequiresConfirmation(tool, args);
    }

    /// <summary>
    /// Мышь агента и его браузер (1.37.0): нажимают по просьбе человека, без вопроса в обычном
    /// режиме — так решил человек; держат их «небезопасно» SynGuard и свои правила безопасности.
    /// </summary>
    private static bool IsHands(string tool) =>
        tool.Equals(ComputerTool.ToolName, StringComparison.OrdinalIgnoreCase) ||
        tool.Equals(BrowserTool.ToolName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Создал ли этот документ сам ИИ (<see cref="AiDocumentBook.Owns"/>). Ставит один раз
    /// <c>AppComposition.ApplyProcessWide</c>; null — таких документов нет. Статическое состояние:
    /// тест, который его меняет, возвращает прежнее.
    /// </summary>
    internal static Func<string, bool>? AiDocument { get; set; }

    /// <summary>Почему запись идёт без вопроса.</summary>
    private enum QuietWrite
    {
        No,

        /// <summary>Новый файл: запись получает условие «только если файла нет».</summary>
        NewFile,

        /// <summary>Документ, который ИИ сам создал, — его правка и перезапись.</summary>
        OwnDocument
    }

    /// <summary>
    /// Запись без вопроса. Документ, созданный нейросетью, разрешения не требует — так попросил
    /// человек: новый документ создаётся молча везде, кроме системных, чужих и сетевых мест
    /// (<see cref="DocumentZone"/>), а созданный ИИ правится молча. Прочий новый файл, копия или
    /// перенос — молча только внутри «Загрузок» и «Рабочего стола» (<see cref="SafeZone"/>).
    /// Что файла нет, проверит сама запись, — шлюз лишь ставит ей это условие.
    /// </summary>
    private static QuietWrite Quiet(string tool, JsonElement args)
    {
        var action = DangerousActionGuard.ActionOf(args);
        var name = tool.ToLowerInvariant();
        var target = name switch
        {
            "write_file" or "create_document" or "save_image" or "create_folder" or "edit_file" => StringArg(args, "path"),
            "edit_document" => StringArg(args, "save_as") is { Length: > 0 } saveAs ? saveAs : StringArg(args, "path"),
            "filesystem" when action == "write" => StringArg(args, "path"),
            "filesystem" when action is "copy" or "move" => StringArg(args, "destination"),
            _ => null
        };

        if (string.IsNullOrWhiteSpace(target))
        {
            return QuietWrite.No;
        }

        var documentTool = name is not "filesystem";
        if (File.Exists(target) || Directory.Exists(target))
        {
            // Уже есть — это правка или перезапись: молча только документа, который создал сам ИИ.
            // Без этой проверки повтор вызова после отказа «файл уже существует» снова шёл бы
            // молча — и снова упирался бы в отказ.
            return documentTool && name != "create_folder" && File.Exists(target) &&
                   DocumentZone.IsDocumentFile(target) && AiDocument?.Invoke(target) == true
                ? QuietWrite.OwnDocument
                : QuietWrite.No;
        }

        // Правка на месте того, чего нет, — не создание: путь ошибочный, и инструмент откажет сам.
        if (name == "edit_file" || (name == "edit_document" && StringArg(args, "save_as") is not { Length: > 0 }))
        {
            return QuietWrite.No;
        }

        if (documentTool && (name == "create_folder" || DocumentZone.IsDocumentFile(target)) && DocumentZone.Allows(target))
        {
            return QuietWrite.NewFile;
        }

        // Перенос уносит исходный файл: без вопроса — только если и исходный в зоне.
        if (name == "filesystem" && action == "move" && !SafeZone.Contains(StringArg(args, "path")))
        {
            return QuietWrite.No;
        }

        return SafeZone.Contains(target) ? QuietWrite.NewFile : QuietWrite.No;
    }

    /// <summary>Куда пишет вызов, если это папка данных самой программы. Иначе null.</summary>
    private static string? ProgramDataTarget(string tool, JsonElement args)
    {
        var action = DangerousActionGuard.ActionOf(args);
        string?[] targets = tool.ToLowerInvariant() switch
        {
            "write_file" or "edit_file" or "create_folder" or "create_document" or "save_image" => [StringArg(args, "path")],
            "edit_document" => [StringArg(args, "path"), StringArg(args, "save_as")],
            "filesystem" when action is "write" or "mkdir" => [StringArg(args, "path")],
            "filesystem" when action == "copy" => [StringArg(args, "destination")],
            "filesystem" when action == "move" => [StringArg(args, "path"), StringArg(args, "destination")],
            "download_file" => [StringArg(args, "destination")],
            _ => []
        };

        return targets.FirstOrDefault(path => !string.IsNullOrWhiteSpace(path) && SensitivePaths.IsProgramData(path));
    }

    private static JsonElement WithoutInternalFields(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty(SafeZone.CreateNewFlag, out _))
        {
            return arguments;
        }

        var node = JsonNode.Parse(arguments.GetRawText())!.AsObject();
        node.Remove(SafeZone.CreateNewFlag);
        return JsonSerializer.SerializeToElement(node);
    }

    private static JsonElement WithCreateNew(JsonElement arguments)
    {
        var node = JsonNode.Parse(arguments.GetRawText())!.AsObject();
        node[SafeZone.CreateNewFlag] = true;
        return JsonSerializer.SerializeToElement(node);
    }

    private static string? StringArg(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object &&
        args.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
