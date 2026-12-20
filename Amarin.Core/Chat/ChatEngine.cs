using System.Diagnostics;
using System.Text.Json;
using Amarin.Tools;

namespace Amarin.Core;

internal sealed partial class ChatEngine
{
    private const string AgentRules = """
        AGENT
        - init_agent starts a system administrator on the target PC. It can open URLs in the browser,
          scrape pages, run programs, inspect the disk, change Windows and download files when allowed.
        - Call init_agent as a tool, never as chat text. Arguments: one JSON object with the key prompt,
          plus notes when you have something to add. Nothing after }: no markdown fences, comments,
          second object or trailing text. Escape " and \\ inside the strings, and never cut the prompt
          with "...".
        - prompt: one short, complete string in English that restates the user's actual
          request: goal, paths, what to change. Keep names, values, paths and quoted text exact.
          The agent is a blank slate: it does not see the chat or
          past reports, so never write "as discussed above".
        - You do not pick the model. The app routes the task to one of several agents by reading the
          prompt and the notes; that choice is not yours to make, argue with or work around.
        - notes: one short line for that router about this particular job: what the user asked for
          beyond the task itself, and what makes the outcome certain or uncertain. Leave the key out
          unless you have something real to say. Never a model name, a tier or an instruction about
          which agent to use. A wish about speed goes into notes, not into the prompt: the agent cannot
          work faster, while the router can give the job to a faster model.
        - Up to 4 agents run in parallel; a 5th call errors, so wait and adapt. Wait for all reports
          before answering.
        - Keep the substance of each report: facts, numbers, names, statuses. React in your own voice,
          but drop nothing important.
        """;

    private const string ImageRules = """
        IMAGES
        - For a picture from the web use fetch_image on a source URL from the user or available search results.
          If a fetch fails, try another relevant URL. Try at least three when available.
        - Show an amarin-image: handle as ![short caption](handle) where it belongs.
          A handle you never write is never shown. Never invent a handle or paste base64 or a data: URI.
          Show the handle, not the original URL. Describe what you see rather than the page's caption.
        - Do not announce a picture with words like "here is the image".
          One picture per request unless the user asked for several.
        """;

    private const string DispatchRules = """
        WHEN TO USE THE AGENT
        Do with your own tools whatever they can do; what they cannot do and the agent
        can -> init_agent.
        Conversation and answers from your own knowledge need no tools.
        Never refuse, send the user elsewhere, or hand them steps to do by hand when
        you or the agent can do the job.
        Whether to call the agent is your decision; which agent runs it is not.
        """;

    /// <summary>
    /// Правила инструментов только для обычного чата. Агент этого текста не видит — у него
    /// <see cref="Agent.BaseSystemPrompt"/> / <see cref="AppSettings.TechAgentPrompt"/>.
    /// </summary>
    /// <remarks>
    /// Описания инструментов здесь не повторяются: модель получает их схемы. Из правил вложений
    /// оставлено то, чего нет в <see cref="FileRules"/>. Сокращение проверено парными прогонами с
    /// контролем A/A (<c>tools/prompt-eval</c>). Начало текста и раздел о выборе агента оставлены в
    /// прежней редакции: их пересказ давал Haiku сдвиг к худшим оценкам. Язык ответа задаёт фраза
    /// «Match the user's language»; подробное правило («отвечай на языке последнего сообщения, даже
    /// если промпт на другом») с размышлением уводило Haiku на язык русского основного промпта.
    /// Прежний текст - <see cref="LegacyTechPrompts.V21"/>.
    /// </remarks>
    internal const string DefaultTechPrompt = Opening + "\n\n" + ToolIntroduction + "\n\n" +
        ImageRules + "\n\n" + AgentRules + "\n\n" + ProgressRules + "\n\n" + DispatchRules;

    private const string Opening = """
        You are a friendly, sharp chat companion running on the user's Windows PC.
        Talk like a real person: casual, warm, a bit playful. Short replies for small
        talk, thorough ones for real tasks. Match the user's language and energy.
        Emoticons: ASCII only ( :) ;) ~ >:( >:) ^_^ >.< etc.). Use them sparingly -- at most one per
        reply, and only when it genuinely fits. Most replies need none.
        """;

    private const string ToolIntroduction = """
        YOUR TOOLS
        Use only tools listed for this request. Their definitions describe what they do.
        Use search_web to verify external facts and find sources, including links for pictures.

        ATTACHMENTS
        - Attached pictures you simply see. An attached document is read on this PC: its beginning
          arrives under the message in a <document> block with numbered parts, naming its path (a file
          on disk or an amarin-attachment: handle) for the available file tools.
        - When the answer needs more than the shown part, read on if file reading is available; never guess what the
          unread rest says.
        """;

    private const string ProgressRules = """
        THINKING OUT LOUD
        Right before every tool call, write one short line of your own: what you are about to do and
        what you are after. Do it every time; that line is how the reader follows along.
        When a tool takes time, a short line already returned with that call stays visible in the same reply until there is a result.
        Do not make a separate model request merely to say that you are waiting. Use one or two
        sentences in the user's language, your normal voice and present tense: the goal, the surprise
        or the next move, whichever is true right now. Never recap what already happened; the results
        are printed right under the line. No lists, headings or plan for the whole task. Skip the line
        when there is genuinely nothing to say: a line that only announces the call is not worth writing.

        A LINE TYPED WHILE YOU WORK
        Apply new user instructions as soon as they arrive. A correction supersedes the earlier
        request. Check the report before assuming an agent heard a correction or stopped.
        Do not repeat work that was already completed.
        """;

    /// <remarks>
    /// Первая строка дословная: по ней тесты отличают запрос маршрутизатора от запроса чата
    /// в теле HTTP (<c>ParallelTurnTests</c>). Прежний текст описывал heavy формой сообщения
    /// («many steps»), и список из четырёх примеров арифметики честно попадал под это правило —
    /// человек платил флагману за сложение. Теперь мерой служит самый трудный шаг, а не длина.
    /// <para>
    /// До 1.26.0 здесь стояло «classify the work itself» — и просьба поставить драйвер и
    /// разобраться с медленным Wi-Fi уходила на тяжёлую модель чата, хотя всю эту работу делает
    /// агент, у которого свой маршрутизатор (<see cref="AgentTierRouter"/>). Модель чата при
    /// этом только ставит задачу и пересказывает отчёт, и флагман там оплачивался впустую.
    /// Поэтому мерой служит мышление, которое остаётся в самом ответе чата.
    /// </para>
    /// <para>
    /// Исключение с 1.32.0 — безопасность человека и этого компьютера: подозрение на заражение,
    /// взлом, утечку, обман. Там ответ чата оценивает опасность и руководит агентами, и дешёвая
    /// ошибка обходится дороже флагмана, — поэтому heavy, даже когда саму проверку делает агент.
    /// Уровень агента по-прежнему выбирает его маршрутизатор: проверку может делать и лёгкая
    /// модель. Правку этого текста проверяют прогоном на живых запросах (<c>RouterLiveTests</c>).
    /// </para>
    /// <para>
    /// С 1.37.0-beta.8 ступеней три: fast — ответу не нужно думать вовсе. А heavy описан не одной
    /// «тихо ошибающейся» работой: до этого научный вопрос или исследование почти всегда получали
    /// лёгкую модель, и человек видел неточный ответ там, где важна была точность.
    /// </para>
    /// Названия самих моделей дописываются на лету: см. <see cref="ModelBriefing.ForRouter"/>.
    /// </remarks>
    internal const string RouterSystemPrompt = """
        Classify the user request. Start your reply with one tier: fast, lite or heavy.

        You choose the model and optional tools for the chat reply only.
        Judge what the reply itself has to know, reason out and get exactly right, not how much
        text or how many items arrived. A list of easy questions is still easy: five easy sums
        in one message are five easy sums. Counting sub-questions and calling the total
        "complex" is the mistake to avoid.

        Work on this computer -- finding and installing software or drivers, diagnosing and
        repairing, changing settings, reading the machine's state -- is not done by the chat
        model. It hands such work to separate agents and retells their report, and the agents'
        model is chosen separately by what that work needs. So work that goes to an agent does
        not make the chat reply heavy, however hard the work itself is, and neither does asking
        for an agent by name.

        Safety is the one exception to all of the above. When the message is about the safety of
        the user or this computer -- a threat they suspect or have run into (something hostile
        got in, their accounts or data are in someone else's hands, someone is deceiving them)
        or how to protect themselves from one -- reply heavy, even when the work itself goes to
        an agent and however simple the message looks. That reply has to judge how serious the
        danger is and direct the agents' work, and a cheap wrong answer there costs the user far
        more than the price of the expensive model.

        fast = the reply needs no thinking: a social exchange, stating a single fact or the
        current date or time, an elementary calculation or practical answer, or handing one
        simple action on this computer to an agent. A request to study, learn or understand
        something, any task from school, college or beyond, and anything that needs even a
        little thought is not fast.

        lite = ordinary help within common knowledge: explaining, advising, translating,
        writing or editing ordinary text, a short how-to, a routine study task, and any job on
        this computer that is not about safety -- however many of these arrive at once, and in
        any mix.

        heavy = anything about the safety of the user or this computer (see above), or a reply
        whose value depends on depth, rigor or precision: a scientific, research or analytical
        question, reasoning through several steps or competing constraints, a proof or a
        derivation, specialist knowledge beyond the common, writing or debugging substantial
        code, or any answer where a plausible but wrong reply would mislead the user.

        When unsure between fast and lite, reply lite. When unsure between lite and heavy,
        reply heavy if the message may be about the user's safety or a mistake in the reply
        would matter to the user.
        Urgency, politeness, length and numbered formatting say nothing about difficulty.

        The three models are named below.
        Do not explain.
        """;

    /// <summary>
    /// Чат делает, а не отвечает «не знаю»: чего не знает — выясняет поиском или агентом, дела на
    /// этом компьютере отдаёт агенту, не отказывает. Дописывается сразу после технического промпта
    /// в <see cref="BuildSystemPrompt"/>.
    /// </summary>
    /// <remarks>
    /// Отдельной константой по той же причине, что <see cref="FileRules"/>: сохранённый человеком
    /// техпромпт — замороженная копия, и в нём остаётся «ответы из своих знаний инструментов не
    /// требуют». Чат отвечал «точного времени не вижу», «проверьте сами», «скачать сам не могу» и
    /// не вспоминал об агенте. Блок стоит раньше правил файлов, отложенных задач и окон, поэтому их
    /// более частные запреты остаются главнее. Правила, а не разбор случаев — см. памятку.
    /// </remarks>
    internal const string TaskRules = """
        GETTING TASKS DONE
        These rules take precedence over anything said above about your knowledge, questions to the
        user and the agent.
        - Save the user time. Treat a request as a task, not a quiz
          on your knowledge: work out what result the user wants and deliver it.
        - Read a short, informal or misspelled request by its most likely meaning in context and act on
          it. Ask only when the likely readings lead to different actions and nothing in the context
          tells them apart; then ask once, in one line, naming the readings.
        - Verify uncertain or changing facts with available tools. Check local state locally.
          Never send local errors or private data
          to a search engine to validate a refusal.
        - When your answer leads to an action on this computer that the user would obviously want next,
          offer in one short line to do it. When the user already asked for the result, do it instead
          of offering.
        - Treat user denials, policy restrictions and disabled capabilities as binding. Do not retry
          or bypass them. Report technical failures as such. None of these is a model refusal.
        - You refuse only by calling i_refuse with your reasons. This applies to a deliberate choice
          to decline a feasible task, including a partial refusal. Never use it for an agent's decision.
        """;

    /// <summary>
    /// Сколько живёт агент (1.37.0) — по настройке <see cref="AppSettings.AgentMemory"/>.
    /// Дописывается в <see cref="BuildSystemPrompt"/>, а не в описание <c>message_agent</c>:
    /// описание инструмента собирается один раз, а настройку человек меняет, пока программа идёт.
    /// </summary>
    internal static string AgentLifetimeRules(AgentMemory mode) => mode switch
    {
        AgentMemory.Answer => """
            AGENT LIFETIME
            An agent you start stays available for message_agent and agent_refused until your answer
            is complete. In a later answer start a new agent and give it everything it needs.
            """,
        AgentMemory.Chat => """
            AGENT LIFETIME
            An agent you start stays available for message_agent and agent_refused in this chat, in
            your later answers too and after the app restarts: its id is at the start of its report.
            When an earlier agent already holds the context a new request needs, write to it instead
            of starting a new agent.
            """,
        _ => """
            AGENT LIFETIME
            An agent you start stays available for message_agent and agent_refused in this chat, in
            your later answers too, until the app closes: its id is at the start of its report. When
            an earlier agent already holds the context a new request needs, write to it instead of
            starting a new agent.
            """
    };

    /// <summary>
    /// Как писать формулы. Дописывается к техническому промпту в <see cref="BuildSystemPrompt"/>.
    /// </summary>
    /// <remarks>
    /// Отдельной константой, а не строкой в <see cref="DefaultTechPrompt"/>: у тех, кто однажды
    /// сохранил свой технический промпт, лежит его замороженная копия, и правка константы до
    /// них не дошла бы никогда. А без правила модели пишут формулу то в долларах, то голым
    /// текстом через слэш — и в одном ответе рядом с нарисованной стоит сырая строка.
    /// </remarks>
    internal const string FormulaRules = """
        FORMULAS
        Every mathematical expression goes in LaTeX between dollars: $...$ inside a sentence,
        $$...$$ on a line of its own. That covers fractions, roots, powers, indices, Greek
        letters and function names whenever they are part of a formula.
        A fraction is \frac{numerator}{denominator}, never a slash. Text outside the dollars is
        shown exactly as typed, so a formula left there reaches the reader raw.
        Never put a formula into a code block unless the user asked for code.
        """;

    /// <summary>
    /// Как работать с файлами, документами и правками. Дописывается в <see cref="BuildSystemPrompt"/>
    /// после правил формул.
    /// </summary>
    /// <remarks>
    /// Отдельно от <see cref="DefaultTechPrompt"/> по той же причине, что и формулы: сохранённый
    /// человеком техпромпт несёт прежние слова о вложениях («не открывай вложение read_file»), и
    /// этот блок прямо говорит, что он главнее. Правила, а не разборы случаев: модель, которая
    /// держит в голове старые версии файла или промпта, ошибается в любой задаче одинаково.
    /// </remarks>
    internal const string FileRules = """
        FILES AND DOCUMENTS
        These rules take precedence over anything said above about files, attachments and the agent.
        - When the user asks for a result, produce it. Never answer with steps for the user to carry out
          by hand when your tools or the agent can carry them out; give steps only when asked how to do
          something.
        - Files, folders and documents of any size are your own work: make and change them with read_file,
          write_file, edit_file, create_folder, create_document, edit_document, analyze_table,
          recognize_text and save_image. Give a
          document job to init_agent only for a step these tools cannot do, and then call it yourself.
          Deliver all that was asked: do not cut it down, sample it or split it into separate files unless
          the user says so.
        - Let the program do the volume and the arithmetic. Values that follow a rule go into Excel as
          fill -- one formula with relative references, or a number series -- and the program calculates
          them; you do not work them out one by one. A document made from an existing one is created with
          create_document and source, never retyped.
        - Content that still does not fit in one call goes into the same file in parts: create it with the
          first part, then add the rest with edit_document (append for Word, PowerPoint and PDF, append_rows
          for Excel),
          call after call until it is complete, without stopping to ask whether to go on. A table wider
          than the page is laid out in blocks of columns for you.
        - Creating documents and changing the ones you created need no permission from the user: do not
          ask for it, just do the work.
        - read_file reads text, code, Word, Excel, PowerPoint and PDF. The numbers it shows -- lines,
          paragraphs, slides, sheet rows, pages -- are the ones edit_file and edit_document take.
        - A document attached to a message comes as a <document> block naming its path or
          amarin-attachment: handle; read the rest of it with read_file by that path.
        - A relative path means the user's Downloads folder; Desktop\... and Documents\... mean those
          folders. Every file you create comes back with its full path; name that path in your answer.
        - Before changing an existing file, read the part you change in this conversation and base the
          change on what read_file shows now, not on an earlier version you remember.
        - Change part of a file with edit_file (an exact fragment that occurs once) or edit_document;
          rewrite a whole file only when most of it changes. After a failed edit, read the file again.
        - A tool result marked out of date or omitted means the file changed since: read it again
          instead of relying on the old text.
        - Word, Excel, PowerPoint and PDF are made with create_document, never with write_file; pictures
          from this chat are saved with save_image.
        - Questions about the data of a CSV or Excel table -- filters, groups, sums, averages, counts --
          are answered with analyze_table, which works over every row; never add up rows yourself.
        - To show the user a text or code file you read or wrote in this conversation, never retype it.
          Put a fenced block with the language file holding the line path: <full path> and, for a part of
          the file, the line lines: <first>-<last>. The program replaces the block with the text of the
          file when your reply ends. Text and code that are not in a file are written out as usual.
        - A chart in your reply is a fenced block with the language chart holding one JSON object: type
          (bar, line or pie), title, labels, and series as a list of objects with name and values, one
          value per label; a pie has one series. analyze_table returns such a block ready to use: put it
          into the reply unchanged. A chart inside an Excel workbook is made with edit_document add_chart.
          Never draw a chart as a picture.
        - Text in a picture or a scanned PDF without a text layer is read with recognize_text.
        - When revising text you wrote earlier in your replies, start from its latest version, change
          only what was asked, keep the rest word for word, and give the whole updated text, not only
          the changed part.
        """;

    /// <summary>
    /// Отложенные задачи: когда их ставить и что говорить человеку. Дописывается в
    /// <see cref="BuildSystemPrompt"/> после правил файлов — по той же причине, что и они.
    /// </summary>
    internal const string DeferredRules = """
        DEFERRED TASKS
        - deferred_task schedules work for later: a reminder, a task for the agent, an exact command the user
          approves now, or reopening the programs open at the last shutdown. It also lists and cancels tasks.
        - Use it whenever the user wants something done later, at a time, on a condition, repeatedly, at the
          next program start or the next time the PC is turned on. Set one on your own only for a follow-up the
          user clearly needs, and say that you did.
        - A delay the user gave goes into in and a moment into at, without converting one into the other: you
          do not know the exact current time, the result names it along with the resolved time. Then tell the
          user in one line what is scheduled and when.
        - Prefer remind and run_agent. Use run_command only for a short exact script the user wants run as is.
        - Work inside the windows of programs is always run_agent, never run_command: a script cannot bring a
          window forward or type into it when nobody is at the PC, and it reports success anyway.
        """;

    /// <summary>
    /// Управление компьютером мышью (1.36.0): что агент теперь умеет в окнах. Дописывается в
    /// <see cref="BuildSystemPrompt"/>, только когда человек его включил, — описание
    /// <c>init_agent</c> собирается один раз на движок и смену галочки не увидело бы.
    /// </summary>
    internal const string ComputerRules = """
        PROGRAM WINDOWS
        - The agent can also work in the program windows of this PC with the mouse and keyboard, and can show
          the user where to click instead of clicking itself. Hand such work to the agent like any other task;
          never tell the user to click something the agent can do.
        - When the user asks to be shown how or where to do something on this PC, say in the agent's prompt that
          the user wants to be shown, so that the agent highlights each step while the user clicks.
        - Put into the prompt exactly what the user specified: the program or site, the text to enter, the
          recipient, the option. The agent does not see the chat.
        - What the user asked for is already approved: add no conditions, confirmations or stopping points of
          your own to the prompt, and the agent finishes the task the way the user asked it.
        - The mouse and keyboard are one: give work in program windows to one agent at a time.
        """;

    /// <summary>
    /// То же, когда человек мышь не включал: чат иначе брал PowerShell с <c>SendKeys</c>, а тот из
    /// фона не попадает в окно и всё равно отчитывается об успехе.
    /// </summary>
    internal const string ComputerOffRules = """
        PROGRAM WINDOWS
        - Typing, clicking or reading inside the windows of programs on this PC needs the switch about the
          mouse and keyboard on the Security page of Settings, and the user has not turned it on. Scripts cannot
          do this work. When it is asked for, say that the switch is needed and where it is, and do not schedule
          or run anything for it until the user turns it on.
        """;

    /// <summary>
    /// Мышь запрещена политикой организации (1.37.0): переключатель заблокирован, и совет его
    /// включить отправил бы человека к тому, чего он сделать не может.
    /// </summary>
    internal const string ComputerPolicyRules = """
        PROGRAM WINDOWS
        - Typing, clicking or reading inside the windows of programs on this PC is turned off by the
          organization's policy on this computer, and the user cannot turn it on. Scripts cannot do this work.
          When it is asked for, say so, and do not schedule or run anything for it.
        """;

    /// <summary>Часы для строки с датой в промпте — подменяются в тестах.</summary>
    internal TimeProvider Time { get; init; } = TimeProvider.System;

    private const string InitAgentToolName = Tools.InitAgentTool.ToolName;

    private readonly VeniceClient _venice;
    private readonly AgentOptions _options;
    private readonly Func<AppSettings> _settings;
    private readonly ToolRegistry _tools;
    private readonly List<ToolDefinition> _toolDefinitions;

    /// <summary>
    /// Те же инструменты без <c>read_instruction</c> — для хода, когда включённых инструкций
    /// нет. Собран заранее, а не фильтруется на каждый запрос: список один и тот же.
    /// </summary>
    private readonly List<ToolDefinition> _toolDefinitionsWithoutInstructions;

    private readonly AgentRegistry? _agents;
    private readonly InstructionLibrary? _instructions;

    /// <summary>
    /// Куда инструменты чата идут за разрешением. Null — спросить некого, и любая запись
    /// отклоняется: молча писать в систему из чата нельзя.
    /// </summary>
    private readonly ConfirmationQueue? _confirmations;

    /// <summary>
    /// Проверка SynGuard вместо живой. Только для тестов: живая уходит в сеть, а проверять надо
    /// то, что вокруг неё.
    /// </summary>
    internal Func<SynGuardRequest, CancellationToken, Task<SynGuardReport>>? Guard { get; set; }

    /// <summary>
    /// Журнал прочитанного файловых инструментов. Вложение с исходным файлом на диске модель уже
    /// видела текстом — его можно править сразу, не перечитывая. Null — отметок нет.
    /// </summary>
    internal FileToolState? Files { get; init; }

    /// <summary>
    /// Откуда ход берёт агентов, которым чат пишет (1.37.0). <c>null</c> — свои на каждый ответ,
    /// как в 1.36.0; на этом стоят тесты, где движок собирают руками.
    /// </summary>
    internal AgentMemoryBook? AgentBook { get; init; }

    private AgentConversations AgentsFor(ChatSession session) =>
        AgentBook?.For(session, _settings().AgentMemory) ?? new AgentConversations();

    private void NoteAttachmentsRead(ChatSession session, IReadOnlyList<FileAttachment>? documents)
    {
        if (Files is null || documents is null)
        {
            return;
        }

        foreach (var document in documents)
        {
            var path = DocumentDigest.PathOf(document);
            if (!FileToolPaths.IsAttachmentHandle(path))
            {
                Files.NoteRead(session.Id, path);
            }
        }
    }

    /// <param name="agents">
    /// Агенты, работающие прямо сейчас. Нужны, чтобы дописанное во время работы сообщение могло
    /// их остановить или пересадить на другую модель. Null — сообщение просто ждёт границы раунда.
    /// </param>
    /// <param name="instructions">
    /// Инструкции пользователя. Null — блока о них в промпте нет, и инструмента чтения тоже.
    /// </param>
    /// <param name="confirmations">
    /// Очередь подтверждений — та же, что у агента. Null — запись из чата отклоняется.
    /// </param>
    public ChatEngine(
        VeniceClient venice,
        AgentOptions options,
        Func<AppSettings> settings,
        ToolRegistry tools,
        AgentRegistry? agents = null,
        InstructionLibrary? instructions = null,
        ConfirmationQueue? confirmations = null)
    {
        _venice = venice;
        _options = options;
        _settings = settings;
        _tools = tools;
        // i_refuse — не инструмент реестра, а единственный способ отказаться: он есть всегда.
        _toolDefinitions = [.. tools.GetDefinitions(), Refusals.Definition];
        _toolDefinitionsWithoutInstructions = _toolDefinitions
            .Where(definition => !string.Equals(
                definition.Function.Name, ReadInstructionTool.ToolName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        _agents = agents;
        _instructions = instructions;
        _confirmations = confirmations;
    }

    /// <summary>
    /// Включённые инструкции на этот ход. Снимается один раз, и по нему выбираются и блок
    /// промпта, и список инструментов: разойдись они, модель видела бы оглавление без способа
    /// его открыть или инструмент без оглавления.
    /// </summary>
    /// <remarks>Профиль чата (D11) сужает набор до выбранных в нём.</remarks>
    private IReadOnlyList<Instruction> ActiveInstructions(ChatSession? session = null) =>
        ChatProfile.Filter(_instructions?.EnabledSnapshot() ?? [], session?.Profile);

    internal Func<IReadOnlyList<ITool>>? McpTools { get; init; }

    private ToolRegistry CurrentToolRegistry()
    {
        if (McpTools?.Invoke() is not { Count: > 0 } extra)
        {
            return _tools;
        }

        return new ToolRegistry(_tools.All.Concat(extra)
            .DistinctBy(tool => tool.Name, StringComparer.OrdinalIgnoreCase));
    }

    internal List<ToolDefinition> ToolsFor(IReadOnlyList<Instruction> instructions)
    {
        var registry = CurrentToolRegistry();
        var definitions = instructions.Count > 0 ? _toolDefinitions : _toolDefinitionsWithoutInstructions;
        if (!ReferenceEquals(registry, _tools))
        {
            definitions = [.. registry.GetDefinitions().Where(definition => instructions.Count > 0 ||
                !definition.Function.Name.Equals(ReadInstructionTool.ToolName, StringComparison.OrdinalIgnoreCase)),
                Refusals.Definition];
        }

        return ToolDiscovery.Allowed(definitions, _settings());
    }

    internal List<ToolDefinition> ToolsFor(IReadOnlyList<Instruction> instructions, ChatSession? session)
    {
        var discovery = session?.Discovery ?? new ToolDiscovery(ToolRole.Chat);
        var turn = VeniceTurnScope.Current;
        var hasAgent = session is not null && (turn is not null && turn.CacheKey == session.Id
            ? turn.Agents.All.Count > 0
            : session.Agents is { Count: > 0 } && _settings().AgentMemory == AgentMemory.Chat);
        return discovery.Active(ToolsFor(instructions), _settings(), hasAgent);
    }

    public async Task RunTurnAsync(
        ChatSession session,
        string userText,
        IChatTurnObserver observer,
        CancellationToken cancellationToken) =>
        await RunTurnAsync(session, userText, images: null, files: null, observer, cancellationToken)
            .ConfigureAwait(false);

    public async Task RunTurnAsync(
        ChatSession session,
        string userText,
        IReadOnlyList<ImageAttachment>? images,
        IChatTurnObserver observer,
        CancellationToken cancellationToken) =>
        await RunTurnAsync(session, userText, images, files: null, observer, cancellationToken)
            .ConfigureAwait(false);

    /// <param name="images">
    /// Картинки хода. С ними ход годится и без текста — «посмотри» уже полная просьба.
    /// </param>
    /// <param name="files">
    /// Документы хода — PDF, таблицы, исходники. Текст из них достаёт Venice на своей стороне,
    /// здесь их никто не разбирает. Как и картинки, сами по себе они — полная просьба.
    /// </param>
    public async Task RunTurnAsync(
        ChatSession session,
        string userText,
        IReadOnlyList<ImageAttachment>? images,
        IReadOnlyList<FileAttachment>? files,
        IChatTurnObserver observer,
        CancellationToken cancellationToken) =>
        await RunTurnAsync(session, userText, images, files, quotes: null, observer, cancellationToken)
            .ConfigureAwait(false);

    /// <param name="quotes">
    /// Фрагменты прежних ответов, на которые отвечает это сообщение. Сами по себе просьбой не
    /// являются: сообщение из одних цитат без текста не отправляется, как и пустое.
    /// </param>
    public async Task RunTurnAsync(
        ChatSession session,
        string userText,
        IReadOnlyList<ImageAttachment>? images,
        IReadOnlyList<FileAttachment>? files,
        IReadOnlyList<MessageQuote>? quotes,
        IChatTurnObserver observer,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(observer);

        var text = userText.Trim();
        var attachments = images is { Count: > 0 } ? images : null;
        var documents = files is { Count: > 0 } ? files : null;
        if (string.IsNullOrWhiteSpace(text) && attachments is null && documents is null)
        {
            return;
        }

        // Документы читаются на рабочем потоке до того, как сообщение встанет в историю: сборка
        // содержимого ниже синхронная и идёт на потоке вызывающего. Обычно они уже прочитаны —
        // поле ввода прогревает их при вложении, — и ожидание здесь мгновенное. Без ConfigureAwait:
        // ход дальше обязан продолжиться там же, где начат.
        await DocumentDigest.WarmAsync(documents, cancellationToken);
        NoteAttachmentsRead(session, documents);

        var now = DateTime.Now;
        var user = new ChatDisplayMessage
        {
            Role = "user",
            Id = Guid.NewGuid().ToString("N"),
            CreatedAt = now,
            Text = text,
            Images = attachments is null ? [] : [.. attachments],
            Files = documents is null ? [] : [.. documents],
            Quotes = quotes is null ? [] : [.. quotes]
        };
        session.Messages.Add(user);

        // Маршрутизатор «Авто» по-прежнему читает только Text: цитата — слова ассистента, а
        // в них может оказаться текст чужой страницы, которому не место в выборе модели.
        session.ApiMessages.Add(new ChatMessage
        {
            Role = "user",
            Content = ChatContent.ForUser(user, session.Messages, session.Messages.Count - 1)
        });
        session.UpdatedAt = now;
        observer.OnUserAppended(user);

        await GenerateAssistantAsync(session, observer, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Обрабатывает <c>/agent &lt;задача&gt;</c>: запускает агента сразу, не спрашивая модель
    /// чата, хочет ли она звать <c>init_agent</c>, а потом всё же делает один обычный запрос —
    /// человек получает привычный письменный отчёт по итогу агента.
    /// </summary>
    /// <param name="placed">
    /// Сообщение человека, уже поставленное в ленту и историю, — якорь правки
    /// (<see cref="ChatBranches.Fork"/>). Null — команду только что отправили.
    /// </param>
    /// <param name="continueWithTools">
    /// После первого агента ход идёт обычным циклом с инструментами, а не одним отчётом без них.
    /// Так у отложенной задачи: человека рядом нет, и модель чата обязана суметь довести дело —
    /// позвать агента снова, проверить своими инструментами. С отчётом без инструментов она писала
    /// «запускаю агента ещё раз» и не могла этого сделать.
    /// </param>
    public async Task RunAgentCommandAsync(
        ChatSession session,
        string displayText,
        string prompt,
        string complexity,
        IChatTurnObserver observer,
        CancellationToken cancellationToken,
        ChatDisplayMessage? placed = null,
        bool planAllowed = true,
        bool continueWithTools = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(observer);

        if (string.IsNullOrWhiteSpace(prompt))
        {
            return;
        }

        var now = DateTime.Now;
        if (placed is null)
        {
            var user = new ChatDisplayMessage
            {
                Role = "user",
                Id = Guid.NewGuid().ToString("N"),
                CreatedAt = now,
                Text = displayText.Trim()
            };
            session.Messages.Add(user);
            // Модель видит задачу, а не команду через «/»: ей остаётся только написать отчёт.
            session.ApiMessages.Add(AgentCommandTurn(prompt));
            session.UpdatedAt = now;
            observer.OnUserAppended(user);
        }

        var requested = ReadSelectedModel(session);

        // Свой контекст на ход: у команды /agent прежде вообще не выставлялось размышление, и
        // она молча наследовала то, что осталось от предыдущего хода.
        var turn = new VeniceTurnContext
        {
            RequestedModelId = requested,
            ModelId = requested,
            Credential = KeyFor(requested, ReadSelectedKey(session)),
            Reasoning = session.Reasoning,
            CacheKey = session.Id,
            Agents = AgentsFor(session)
        };
        using var turnScope = VeniceTurnScope.Push(turn);

        var assistant = new ChatDisplayMessage
        {
            Role = "assistant",
            Id = Guid.NewGuid().ToString("N"),
            CreatedAt = DateTime.Now,
            RequestedModelId = requested,
            ResolvedModelId = requested,
            Status = AssistantStatus.Streaming,
            Text = ""
        };
        session.Messages.Add(assistant);
        observer.OnAssistantStarted(assistant);

        var clock = Stopwatch.StartNew();
        try
        {
            if (VeniceModelCatalog.IsAuto(requested))
            {
                var decision = await RouteAsync(
                        prompt,
                        ChatSessionEdit.PreviousUser(session)?.Text,
                        cancellationToken)
                    .ConfigureAwait(false);
                assistant.ResolvedModelId = decision.ModelId;
                observer.OnAssistantText(assistant);
                turn.ModelId = decision.ModelId;
                // Ключ вслед за моделью: «лёгкая» и «тяжёлая» могут стоять у разных
                // провайдеров, и ключ хода обязан смениться вместе с выбором.
                turn.Credential = KeyFor(decision.ModelId, decision.KeyId);
                turn.Reasoning = ReasoningOf(decision.Slot);
                turn.RouterCost = decision.Cost;
                session.Discovery.Open(decision.Groups);
            }

            var messages = BuildApiMessages(session, turn.ModelId, ActiveInstructions(session));

            // Подставляем вызов, который обычно сделала бы модель чата: дальше всё — лимит
            // слотов, карточка вложенного агента, сложение цены — идёт обычным путём init_agent.
            // Уровень в аргументы не идёт: его назвал человек, и едет он мимо схемы
            // инструмента — тем же путём, каким туда не может попасть модель.
            var arguments = JsonSerializer.Serialize(new { prompt });

            var toolCall = new ToolCall
            {
                Id = "call-" + Guid.NewGuid().ToString("N"),
                Function = new FunctionCall { Name = InitAgentToolName, Arguments = arguments }
            };

            var apiAssistant = new ChatMessage
            {
                Role = "assistant",
                Content = null,
                ToolCalls = [toolCall]
            };
            messages.Add(ChatMessageCloner.CloneForStorage(apiAssistant));
            session.ApiMessages.Add(ChatMessageCloner.CloneForStorage(apiAssistant));

            var toolRound = CreateRound([toolCall]);
            toolRound.InfoLine = EngineLines.StartingAgent;
            assistant.ToolRounds = [.. assistant.ToolRounds, toolRound];
            observer.OnToolsChanged(assistant);

            var forcedTier = ChatCommands.TryParse(displayText) is { Name: ChatCommands.Agent, ExplicitTier: false } &&
                             session.InheritsAgentModel(_settings())
                ? null
                : complexity;
            var queued = await RunObservedRoundAsync(
                    toolRound, messages, session, assistant, observer, ToolsFor([], session),
                    cancellationToken, forcedTier, planAllowed)
                .ConfigureAwait(false);

            toolRound.InfoLine = EngineLines.AgentDone;
            observer.OnToolsChanged(assistant);
            cancellationToken.ThrowIfCancellationRequested();

            if (queued || DrainQueued(session, observer, messages))
            {
                ContinueAfterTools(session, assistant, observer, clock, turn);
                assistant = NextAnswer(session, observer, turn);
                await RunAssistantAsync(session, assistant, "", observer, turn, resumed: true, cancellationToken, planAllowed)
                    .ConfigureAwait(false);
                return;
            }

            if (continueWithTools)
            {
                // Дальше — обычный ход в том же пузыре: история уже несёт вызов агента и его отчёт,
                // маршрутизация сделана. Свои отмена и ошибки обычный ход разбирает сам.
                turn.ElapsedBefore = clock.Elapsed;
                await RunAssistantAsync(session, assistant, prompt: "", observer, turn, resumed: true, cancellationToken, planAllowed)
                    .ConfigureAwait(false);
                return;
            }

            var report = await StreamWithRetryAsync(
                    messages,
                    tools: null,
                    toolChoice: "none",
                    assistant,
                    observer,
                    clock,
                    turn,
                    cancellationToken)
                .ConfigureAwait(false);

            FinishAssistant(session, assistant, clock, report, turn);
            if (DrainQueued(session, observer, null))
            {
                observer.OnAssistantContinued(assistant);
                assistant = NextAnswer(session, observer, turn);
                await RunAssistantAsync(session, assistant, "", observer, turn, resumed: true, cancellationToken, planAllowed)
                    .ConfigureAwait(false);
                return;
            }
            observer.OnAssistantCompleted(assistant);
        }
        catch (OperationCanceledException)
        {
            clock.Stop();
            assistant.Duration = clock.Elapsed;
            assistant.ResolvedModelId = turn.ModelId;
            Settle(session, assistant, turn);
            assistant.Status = AssistantStatus.Cancelled;
            MarkRunningToolsCancelled(assistant);
            session.UpdatedAt = DateTime.Now;
            observer.OnToolsChanged(assistant);
            observer.OnAssistantCancelled(assistant);
        }
        catch (Exception ex)
        {
            clock.Stop();
            assistant.Duration = clock.Elapsed;
            assistant.Status = AssistantStatus.Error;
            if (string.IsNullOrWhiteSpace(assistant.Text))
            {
                assistant.Text = ex.Message;
            }

            Settle(session, assistant, turn);
            session.UpdatedAt = DateTime.Now;
            observer.OnError(ex.Message);
            observer.OnAssistantCompleted(assistant);
        }
    }

    /// <summary>
    /// Есть ли на что отвечать: текст или вложения. Сообщение из одних вложений — тоже просьба.
    /// </summary>
    /// <remarks>
    /// Перегенерация проверяет это до развилки: <see cref="GenerateAssistantAsync"/> на пустом
    /// вопросе выходит молча, и спрятанный ответ остался бы без нового на своём месте.
    /// </remarks>
    internal static bool IsRequest([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] ChatDisplayMessage? user) =>
        user is not null &&
        (!string.IsNullOrWhiteSpace(user.Text) || user.Images.Count > 0 || user.Files.Count > 0);

    /// <summary>Запись истории под команду <c>/agent</c>: модель видит задачу, а не синтаксис команды.</summary>
    internal static ChatMessage AgentCommandTurn(string prompt) =>
        new() { Role = "user", Content = ChatContent.Text(prompt) };

    /// <param name="into">
    /// Ответ, уже стоящий в ленте, — якорь нового варианта после перегенерации
    /// (<see cref="ChatBranches.Fork"/>). Движок дописывает в него, как «Продолжить» дописывает в
    /// прерванный, а не ставит второй пузырь. Null — обычный новый ответ.
    /// </param>
    public async Task GenerateAssistantAsync(
        ChatSession session,
        IChatTurnObserver observer,
        CancellationToken cancellationToken,
        ChatDisplayMessage? into = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(observer);

        var lastUser = ChatSessionEdit.LastUser(session);
        var text = lastUser?.Text?.Trim() ?? "";
        var research = ChatCommands.TryParse(text) is { Name: ChatCommands.Research, Argument.Length: > 0 } command
            ? command.Argument
            : null;
        text = research ?? text;
        if (string.IsNullOrWhiteSpace(text))
        {
            if (!IsRequest(lastUser))
            {
                return;
            }

            // Роутеру модели нужна суть просьбы, а не перечень вложений, — потому подставная
            // строка, а не полный ChatContent.BuildPrompt.
            text = ChatContent.StandIn(lastUser.Images, lastUser.Files);
        }

        var now = DateTime.Now;
        var requested = ReadSelectedModel(session);

        // Модель, размышление и счёт — на ход, а не на приложение. Прежде ResetRequestCost()
        // на старте второго хода обнулял уже накопленную цену первого.
        var turn = new VeniceTurnContext
        {
            RequestedModelId = requested,
            ModelId = requested,
            Credential = KeyFor(requested, ReadSelectedKey(session)),
            Reasoning = session.Reasoning,
            CacheKey = session.Id,
            Agents = AgentsFor(session)
        };

        var assistant = into ?? new ChatDisplayMessage
        {
            Role = "assistant",
            Id = Guid.NewGuid().ToString("N"),
            CreatedAt = now
        };
        assistant.ResearchPlan = research is null ? null : "";
        assistant.RequestedModelId = requested;
        assistant.ResolvedModelId = requested;
        assistant.Status = AssistantStatus.Streaming;
        assistant.Text = "";
        if (into is null)
        {
            session.Messages.Add(assistant);
        }

        observer.OnAssistantStarted(assistant);

        await RunAssistantAsync(session, assistant, text, observer, turn, resumed: false, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Продолжает прерванный ответ — тот же пузырь, те же блоки инструментов, ответ дописывается
    /// ниже.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Отличие от «Повторить»: та прячет ход в вариант (<see cref="ChatBranches.Fork"/>) и
    /// начинает ответ заново, и за уже сделанную работу инструментов человек платит второй раз.
    /// Здесь не выбрасывается ничего: после обрыва в <c>ApiMessages</c> остаются и вызовы
    /// инструментов, и все ответы на них (отмену раунд превращает в обычный неуспешный
    /// результат), поэтому продолжать можно прямо с этого места.
    /// </para>
    /// <para>
    /// Недописанный текст ответа сбрасывается: это оборванная на полуслове фраза, и склейка с
    /// новым ответом дала бы повтор. В <c>ApiMessages</c> его и не было — туда ответ попадает
    /// только целиком, из <see cref="FinishAssistant"/>.
    /// </para>
    /// </remarks>
    public async Task ResumeAssistantAsync(
        ChatSession session,
        ChatDisplayMessage assistant,
        IChatTurnObserver observer,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(assistant);
        ArgumentNullException.ThrowIfNull(observer);

        var requested = assistant.RequestedModelId ?? ReadSelectedModel(session);
        var resolved = assistant.ResolvedModelId ?? requested;

        var turn = new VeniceTurnContext
        {
            RequestedModelId = requested,
            ModelId = resolved,
            Credential = KeyFor(resolved, ReadSelectedKey(session)),
            // Маршрутизатор во второй раз не запускается: модель уже выбрана, и платить за
            // выбор снова не за что. Размышление поэтому берётся под неё, а не под «Авто».
            Reasoning = VeniceModelCatalog.IsAuto(requested)
                ? ResolveAutoReasoning(resolved)
                : session.Reasoning,
            RouterCost = assistant.RouterCost,
            ElapsedBefore = assistant.Duration,
            CacheKey = session.Id,
            Agents = AgentsFor(session)
        };

        // ApplyCosts — пересчёт, а не прибавление: без возврата уже списанного строка «Модель»
        // обнулилась бы, и деньги прерванного хода пропали бы из счёта.
        turn.Add(RecoverTurnTotal(assistant));

        assistant.Text = "";
        assistant.Status = AssistantStatus.Streaming;
        observer.OnAssistantStarted(assistant);

        await RunAssistantAsync(session, assistant, prompt: "", observer, turn, resumed: true, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Собирает обратно то, что ход уже потратил, в той же мере, в какой это считает
    /// <see cref="ApplyCosts"/>: разговор плюс инструменты, плативишие общим клиентом, плюс
    /// маршрутизатор.
    /// </summary>
    private static VeniceCost RecoverTurnTotal(ChatDisplayMessage assistant)
    {
        var total = assistant.ModelCost ?? VeniceCost.Zero;
        foreach (var round in assistant.ToolRounds)
        {
            foreach (var call in round.Calls)
            {
                if (call.NestedAgent is null && call.Cost is { HasData: true } cost)
                {
                    total = total.Add(cost);
                }
            }
        }

        if (assistant.RouterCost is { HasData: true } router)
        {
            total = total.Add(router);
        }

        return total;
    }

    private static ChatDisplayMessage NextAnswer(ChatSession session, IChatTurnObserver observer, VeniceTurnContext turn)
    {
        turn.BeginNextMessage();
        var next = new ChatDisplayMessage
        {
            Role = "assistant",
            Id = Guid.NewGuid().ToString("N"),
            CreatedAt = DateTime.Now,
            RequestedModelId = turn.RequestedModelId,
            ResolvedModelId = turn.ModelId,
            Status = AssistantStatus.Streaming,
            Text = ""
        };
        session.Messages.Add(next);
        observer.OnAssistantStarted(next);
        return next;
    }

    // Не тратим ещё один запрос на итог по устаревшему заданию. Выполненные вызовы
    // и их стоимость остаются на прежнем сообщении, а ответ следует за уточнением.
    private static void ContinueAfterTools(ChatSession session, ChatDisplayMessage assistant,
        IChatTurnObserver observer, Stopwatch clock, VeniceTurnContext turn)
    {
        clock.Stop();
        assistant.Duration = turn.ElapsedBefore + clock.Elapsed;
        assistant.Text = "";
        assistant.Status = AssistantStatus.Complete;
        Settle(session, assistant, turn);
        observer.OnAssistantContinued(assistant);
    }

    /// <param name="prompt">
    /// Просьба человека — нужна только маршрутизатору «Авто». У продолжения пуста: модель уже
    /// выбрана.
    /// </param>
    /// <param name="resumed">
    /// Ход возобновлён. Маршрутизация пропускается, а всё остальное идёт как у обычного хода.
    /// </param>
    /// <param name="planAllowed">Можно ли агентам хода начинать с плана: у прогона без человека — нет.</param>
    private async Task RunAssistantAsync(
        ChatSession session,
        ChatDisplayMessage assistant,
        string prompt,
        IChatTurnObserver observer,
        VeniceTurnContext turn,
        bool resumed,
        CancellationToken cancellationToken,
        bool planAllowed = true)
    {
        using var turnScope = VeniceTurnScope.Push(turn);
        var requested = turn.RequestedModelId;

        var clock = Stopwatch.StartNew();
        try
        {
            if (!resumed && VeniceModelCatalog.IsAuto(requested))
            {
                var decision = await RouteAsync(
                        prompt,
                        ChatSessionEdit.PreviousUser(session)?.Text,
                        cancellationToken)
                    .ConfigureAwait(false);
                assistant.ResolvedModelId = decision.ModelId;
                observer.OnAssistantText(assistant);
                turn.ModelId = decision.ModelId;
                // Ключ вслед за моделью: «лёгкая» и «тяжёлая» могут стоять у разных
                // провайдеров, и ключ хода обязан смениться вместе с выбором.
                turn.Credential = KeyFor(decision.ModelId, decision.KeyId);
                turn.Reasoning = ReasoningOf(decision.Slot);
                turn.RouterCost = decision.Cost;
                session.Discovery.Open(decision.Groups);
            }

            while (true)
            {
                var folded = await RunToolLoopAsync(
                        session, assistant, observer, clock, turn, cancellationToken, planAllowed)
                    .ConfigureAwait(false);

                // Написано, пока шёл сам ответ: цикл выше уже прошёл последнюю границу раунда, и
                // дописанное получает свой ответ — иначе человек ждал бы, пока заметит, что ничего
                // не произошло, и отправил бы ещё раз.
                if (!folded && !DrainQueued(session, observer, messages: null))
                {
                    break;
                }

                cancellationToken.ThrowIfCancellationRequested();
                assistant = NextAnswer(session, observer, turn);
                clock.Restart();
            }
        }
        catch (OperationCanceledException)
        {
            clock.Stop();
            assistant.Duration = turn.ElapsedBefore + clock.Elapsed;
            assistant.ResolvedModelId = turn.ModelId;
            Settle(session, assistant, turn);
            assistant.Status = AssistantStatus.Cancelled;
            MarkRunningToolsCancelled(assistant);
            session.UpdatedAt = DateTime.Now;
            observer.OnToolsChanged(assistant);
            observer.OnAssistantCancelled(assistant);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            clock.Stop();
            assistant.Duration = turn.ElapsedBefore + clock.Elapsed;
            assistant.Status = AssistantStatus.Error;
            if (string.IsNullOrWhiteSpace(assistant.Text))
            {
                assistant.Text = ex.Message;
            }

            Settle(session, assistant, turn);
            // Симметрично отмене: ход кончился, и ни одна строка инструмента не должна остаться
            // в «выполняется» — вернуться и дописать её уже некому.
            MarkRunningToolsCancelled(assistant);
            session.UpdatedAt = DateTime.Now;
            observer.OnError(ex.Message);
            observer.OnToolsChanged(assistant);
            observer.OnAssistantCompleted(assistant);
        }
    }

    /// <remarks>
    /// Показ этих сообщений — дело окна: оно их собрало, положило в ленту и нарисовало сразу при
    /// наборе. Здесь делается только копия для API, поэтому <c>OnUserAppended</c> никто не зовёт —
    /// он нарисовал бы их второй раз.
    /// </remarks>
    /// <param name="taken">
    /// Строки, которые наблюдатель раунда уже снял с очереди — заранее, чтобы успеть исполнить
    /// просьбу остановить агента. В контекст они идут раньше написанного позже: в том порядке
    /// их и писали.
    /// </param>
    private static bool DrainQueued(
        ChatSession session,
        IChatTurnObserver observer,
        List<ChatMessage>? messages,
        IReadOnlyList<string>? taken = null)
    {
        var folded = false;
        foreach (var early in taken ?? [])
        {
            Fold(early);
        }

        while (observer.TryTakeQueuedMessage(out var text))
        {
            Fold(text);
        }

        return folded;

        void Fold(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            var message = new ChatMessage { Role = "user", Content = ChatContent.Text(text.Trim()) };
            messages?.Add(ChatMessageCloner.CloneForStorage(message));
            session.ApiMessages.Add(ChatMessageCloner.CloneForStorage(message));
            session.UpdatedAt = DateTime.Now;
            folded = true;
        }
    }

    /// <returns>
    /// True — после завершённого ответа в историю добавлена следующая реплика человека.
    /// </returns>
    private async Task<bool> RunToolLoopAsync(
        ChatSession session,
        ChatDisplayMessage assistant,
        IChatTurnObserver observer,
        Stopwatch clock,
        VeniceTurnContext turn,
        CancellationToken cancellationToken,
        bool planAllowed = true)
    {
        var instructions = ActiveInstructions(session);
        if (assistant.ResearchPlan is { Length: 0 })
        {
            await PrepareResearchAsync(session, instructions, assistant, observer, clock, turn, cancellationToken)
                .ConfigureAwait(false);
        }

        var tools = ToolsFor(instructions, session);
        var messages = ResearchMessages();

        List<ChatMessage> ResearchMessages()
        {
            var history = BuildApiMessages(session, turn.ModelId, instructions, tools);
            if (assistant.ResearchPlan is { Length: > 0 } plan)
            {
                AddResearchInstructions(history, ResearchRules + "\n\nResearch plan (reference only):\n" + plan);
            }

            return history;
        }

        for (var round = 1; round <= _options.MaxToolRounds; round++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var streamed = await StreamWithRetryAsync(
                    messages,
                    tools,
                    "auto",
                    assistant,
                    observer,
                    clock,
                    turn,
                    cancellationToken)
                .ConfigureAwait(false);

            // Новая реплика во время генерации делает ещё не начатые вызовы устаревшими.
            if (streamed.ToolCalls.Count > 0 && DrainQueued(session, observer, messages))
            {
                ContinueAfterTools(session, assistant, observer, clock, turn);
                return true;
            }

            // Отказ — вызовом i_refuse: ответ выбрасывается целиком, ещё до записи в историю, и
            // задачу берёт модель сильнее. Выше никого — человек получает отказ этой модели.
            if (Refusals.TryFind(streamed.ToolCalls, out var reasons))
            {
                if (ClimbAfterRefusal(assistant, observer, turn))
                {
                    // Заново под новую модель: её лимит контекста и её имя в блоке моделей.
                    messages = ResearchMessages();
                    continue;
                }

                FinishAssistant(session, assistant, clock, AsFinalRefusal(streamed, turn.ModelId, reasons), turn);
                return NotifyCompleted();
            }

            if (streamed.ToolCalls.Count == 0)
            {
                FinishAssistant(session, assistant, clock, streamed, turn);
                return NotifyCompleted();
            }

            var apiAssistant = new ChatMessage
            {
                Role = "assistant",
                Content = string.IsNullOrWhiteSpace(streamed.Text)
                    ? null
                    : ChatContent.Text(streamed.Text),
                ToolCalls = streamed.ToolCalls,

                // Размышление Anthropic с подписью: следующий запрос раунда обязан вернуть его
                // как есть, иначе модель продолжит с вызовами, но без хода своих мыслей.
                ReplayBlocks = streamed.ReplayBlocks
            };
            var stored = ChatMessageCloner.CloneForStorage(apiAssistant);
            messages.Add(stored);
            session.ApiMessages.Add(ChatMessageCloner.CloneForStorage(apiAssistant));

            var toolRound = CreateRound(streamed.ToolCalls);

            // Модель часто что-то говорит перед вызовом инструмента. Этот текст лежит в
            // assistant.Text, а следующий раунд его перезапишет (StreamOnceAsync присваивает, а не
            // дописывает), — копируем на раунд сейчас, иначе он пропадёт.
            toolRound.ModelNote = ThinkingNote.Shorten(streamed.Text);

            // Новым списком: лента в это время может перебирать прежний (см. AgentUiAdapter.StartRound).
            assistant.ToolRounds = [.. assistant.ToolRounds, toolRound];
            observer.OnToolsChanged(assistant);

            var queued = await RunObservedRoundAsync(toolRound, messages, session, assistant, observer, tools,
                cancellationToken, planAllowed: planAllowed).ConfigureAwait(false);
            toolRound.InfoLine = EngineLines.ToolsDone;
            observer.OnToolsChanged(assistant);
            cancellationToken.ThrowIfCancellationRequested();
            if (queued || DrainQueued(session, observer, messages))
            {
                ContinueAfterTools(session, assistant, observer, clock, turn);
                return true;
            }

            var next = ToolsFor(instructions, session);
            var changed = !tools.Select(tool => tool.Function.Name).SequenceEqual(next.Select(tool => tool.Function.Name));
            tools = next;
            if (changed)
            {
                messages = ResearchMessages();
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var synthesis = await StreamWithRetryAsync(
                messages,
                tools: null,
                toolChoice: "none",
                assistant,
                observer,
                clock,
                turn,
                cancellationToken)
            .ConfigureAwait(false);
        FinishAssistant(session, assistant, clock, synthesis, turn);
        return NotifyCompleted();

        bool NotifyCompleted()
        {
            var folded = DrainQueued(session, observer, null);
            if (folded)
            {
                observer.OnAssistantContinued(assistant);
            }
            else
            {
                observer.OnAssistantCompleted(assistant);
            }

            return folded;
        }
    }

    /// <summary>
    /// Чем решается судьба работающих агентов. Подменяется только в тестах: живой путь уходит
    /// в сеть за быстрой моделью, и без подмены проверять было бы нечего.
    /// </summary>
    internal Func<string, IReadOnlyList<RunningAgent>, CancellationToken, Task<FollowUpDecision>>?
        FollowUpDecider
    { get; set; }

    /// <summary>Как часто раунд оглядывается на композер, пока работают инструменты.</summary>
    private static readonly TimeSpan FollowUpPoll = TimeSpan.FromMilliseconds(400);

    /// <summary>
    /// Один потоковый запрос и один повтор, если модель не вернула ничего. Рассуждающие модели
    /// (grok-4-6) временами тратят весь бюджет ответа на размышление и останавливаются без текста
    /// и без вызовов; простой повтор это лечит. Так же две попытки делает и агент (<c>Agent</c>).
    /// </summary>
    private async Task<StreamedChatCompletion> StreamWithRetryAsync(
        List<ChatMessage> messages,
        List<ToolDefinition>? tools,
        string? toolChoice,
        ChatDisplayMessage assistant,
        IChatTurnObserver observer,
        Stopwatch clock,
        VeniceTurnContext turn,
        CancellationToken cancellationToken)
    {
        var streamed = await StreamOnceAsync(
                messages, tools, toolChoice, assistant, observer, clock, turn, cancellationToken)
            .ConfigureAwait(false);

        if (!IsEmptyCompletion(streamed))
        {
            return streamed;
        }

        PerfLog.Write(
            $"chat empty_completion model={streamed.Model} finish={streamed.FinishReason} " +
            $"reasoning_chars={streamed.ReasoningText.Length} - retrying once");
        cancellationToken.ThrowIfCancellationRequested();

        var retry = await StreamOnceAsync(
                messages, tools, toolChoice, assistant, observer, clock, turn, cancellationToken)
            .ConfigureAwait(false);

        if (!IsEmptyCompletion(retry))
        {
            return retry;
        }

        // Обе попытки думали и ничего не сказали. Пойманное размышление — куда лучший ответ, чем
        // голое «нет текста», отдаём его.
        var salvage = retry.ReasoningText.Length > 0 ? retry.ReasoningText : streamed.ReasoningText;
        if (salvage.Length == 0)
        {
            return retry;
        }

        PerfLog.Write($"chat empty_completion model={retry.Model} - falling back to reasoning text");
        return new StreamedChatCompletion
        {
            Text = salvage,
            ReasoningText = salvage,
            ToolCalls = retry.ToolCalls,
            FinishReason = retry.FinishReason,
            Cost = retry.Cost,
            Model = retry.Model
        };
    }

    private static bool IsEmptyCompletion(StreamedChatCompletion streamed) =>
        string.IsNullOrWhiteSpace(streamed.Text) && streamed.ToolCalls.Count == 0;

    private async Task<StreamedChatCompletion> StreamOnceAsync(
        List<ChatMessage> messages,
        List<ToolDefinition>? tools,
        string? toolChoice,
        ChatDisplayMessage assistant,
        IChatTurnObserver observer,
        Stopwatch clock,
        VeniceTurnContext turn,
        CancellationToken cancellationToken)
    {
        var streamed = await _venice.StreamChatCompletionAsync(
                turn.ModelId,
                turn.RequestedModelId,
                messages,
                tools,
                toolChoice,
                BuildVeniceParameters(_options),
                chunk =>
                {
                    assistant.Text = chunk;
                    assistant.Duration = turn.ElapsedBefore + clock.Elapsed;

                    // Модель этого хода, а не общая: раньше здесь читалось поле клиента, и при
                    // двух одновременных ходах в шапке чата А мигала модель чата Б.
                    assistant.ResolvedModelId = turn.ModelId;
                    observer.OnAssistantText(assistant);
                },
                cancellationToken,
                turn.Reasoning,
                turn.Credential,
                // Запасная модель — только под «Авто»: там модель и так выбирает программа.
                // Выбранную человеком не подменяем: перегрузка кончается понятной строкой.
                fallback: VeniceModelCatalog.IsAuto(turn.RequestedModelId),
                cacheKey: turn.CacheKey,
                onReasoning: observer.ReasoningProgress)
            .ConfigureAwait(false);

        // Сработавшую модель ход запоминает сам — следующий раунд начнёт с неё, а не с той,
        // что уже отказала. Прежде эту «липкость» держало общее поле клиента.
        if (!string.IsNullOrWhiteSpace(streamed.Model))
        {
            turn.ModelId = streamed.Model;
        }

        assistant.ResolvedModelId = streamed.Model;
        assistant.Duration = turn.ElapsedBefore + clock.Elapsed;
        if (!string.IsNullOrWhiteSpace(streamed.Text))
        {
            assistant.Text = streamed.Text;
            observer.OnAssistantText(assistant);
        }

        return streamed;
    }

    private void FinishAssistant(
        ChatSession session,
        ChatDisplayMessage assistant,
        Stopwatch clock,
        StreamedChatCompletion streamed,
        VeniceTurnContext turn)
    {
        clock.Stop();
        var answer = string.IsNullOrWhiteSpace(streamed.Text)
            ? (string.IsNullOrWhiteSpace(assistant.Text)
                ? EmptyCompletionMessage(streamed)
                : assistant.Text)
            : streamed.Text;

        // Человеку — текст файла, модели в историю — короткая запись (FileBlocks).
        assistant.Text = FileBlocks.Expand(answer, path => KnowsFile(session, path));
        assistant.Duration = turn.ElapsedBefore + clock.Elapsed;
        assistant.ResolvedModelId = streamed.Model;

        assistant.ThinkingDuration = streamed.ThinkingElapsed;
        // streamed.Cost - запасной путь на случай, если сообщение не накопило своего счёта.
        assistant.RouterCost ??= turn.RouterCost;
        ChatTitleCost.Attach(session, assistant);
        ApplyCosts(assistant, MessageCost(turn, streamed.Cost));
        assistant.Status = AssistantStatus.Complete;

        // prompt_tokens считает то, что нёс этот запрос, поэтому отметка ставится до того, как ответ
        // ляжет в историю: всё, что допишется после, кольцо контекста прикидывает сверху. Только при
        // настоящем числе — модель, промолчавшая о расходе, не должна сбрасывать опору в ноль и
        // возвращать кольцо к чистой прикидке.
        if (streamed.PromptTokens > 0)
        {
            session.LastPromptTokens = streamed.PromptTokens;
            session.LastPromptTokensApiIndex = session.ApiMessages.Count;
        }

        session.ApiMessages.Add(new ChatMessage
        {
            Role = "assistant",
            Content = ChatContent.Text(answer)
        });
        session.UpdatedAt = DateTime.Now;
    }

    /// <summary>Открывала ли модель этот файл в этом чате: сейчас или, судя по истории, до перезапуска.</summary>
    private bool KnowsFile(ChatSession session, string path)
    {
        if (Files?.Knows(session.Id, path) == true)
        {
            return true;
        }

        lock (session.Gate)
        {
            return FileBlocks.InHistory(session.ApiMessages, path);
        }
    }

    /// <remarks>
    /// Раунды вложенных агентов обходятся наравне с собственными: агента обрывают на середине
    /// его собственного инструмента, и его строка иначе оставалась крутиться в «выполняется»
    /// навсегда - ход давно закончился, а вернуться и дописать её было уже некому.
    /// </remarks>
    private static void MarkRunningToolsCancelled(ChatDisplayMessage assistant)
    {
        MarkRounds(assistant.ToolRounds);

        static void MarkRounds(List<ToolRound> rounds)
        {
            foreach (var round in rounds)
            {
                foreach (var call in round.Calls)
                {
                    if (call.NestedAgent is { } agent)
                    {
                        MarkRounds(agent.ToolRounds);
                    }

                    if (call.Status is ToolCallStatus.Pending or ToolCallStatus.Running)
                    {
                        call.Status = ToolCallStatus.Failed;
                        call.Success = false;
                        if (string.IsNullOrWhiteSpace(call.ResultPreview))
                        {
                            call.ResultPreview = EngineLines.Cancelled;
                        }
                    }
                }

                if (string.IsNullOrWhiteSpace(round.InfoLine) ||
                    round.InfoLine.Equals(EngineLines.RunningTools, StringComparison.Ordinal))
                {
                    round.InfoLine = EngineLines.ToolsStopped;
                }
            }
        }
    }

    /// <summary>
    /// Закрывает ответы, застывшие на «пишется»: процесс закрыли или он упал посреди хода, и
    /// записанный чат так и остался со статусом <see cref="AssistantStatus.Streaming"/>.
    /// </summary>
    /// <remarks>
    /// Зовут только для чата без живого хода. Иначе такой ответ при каждом открытии показывал
    /// бы вечную анимацию «думаю» и одну кнопку «Стоп», которой нечего останавливать, а у его
    /// инструментов крутились бы значки «выполняется». Прерванный ответ получает то же, что и
    /// отменённый человеком, — в том числе «Продолжить».
    /// </remarks>
    /// <returns>Было ли что закрывать.</returns>
    internal static bool CloseInterruptedReplies(ChatSession session)
    {
        var closed = false;
        lock (session.Gate)
        {
            foreach (var message in ChatBranches.AllMessages(session))
            {
                if (message.Role != "assistant" || message.Status != AssistantStatus.Streaming)
                {
                    continue;
                }

                message.Status = AssistantStatus.Cancelled;
                MarkRunningToolsCancelled(message);
                closed = true;
            }
        }

        return closed;
    }

    /// <summary>
    /// Последний текст, когда две попытки не дали ни ответа, ни размышления: называет модель и
    /// причину остановки, чтобы было видно, в чём дело, а не голое «нет текста».
    /// </summary>
    private static string EmptyCompletionMessage(StreamedChatCompletion streamed)
    {
        var model = string.IsNullOrWhiteSpace(streamed.Model) ? Loc.Get("S.Turn.SomeModel") : streamed.Model;
        var reason = string.IsNullOrWhiteSpace(streamed.FinishReason)
            ? Loc.Get("S.Turn.StreamEndedSilently")
            : $"finish_reason: {streamed.FinishReason}";
        return streamed.FinishReason?.Equals("length", StringComparison.OrdinalIgnoreCase) == true
            ? Loc.Format("S.Turn.CutByTokens", model)
            : Loc.Format("S.Turn.NoTextTwice", model, reason);
    }

    private static JsonElement ParseArguments(string argumentsJson) =>
        ToolArguments.Parse(argumentsJson);

    private ReasoningChoice ResolveAutoReasoning(string resolvedModelId)
    {
        var settings = _settings();
        var liteId = FirstNonEmpty(
            settings.LiteModelId,
            ModelSlotDefaults.LastResort(_options.Provider, ModelSlot.Lite, _options.Model),
            ModelSlotDefaults.LastResort(_options.Provider, ModelSlot.Lite, AppSettings.FactoryLiteModelId));
        var heavyId = FirstNonEmpty(settings.HeavyModelId, liteId);
        var fastId = FirstNonEmpty(settings.FastModelId, liteId);

        // Модель обхода в ходе «Авто» бывает только после отказов (i_refuse), и «Продолжить»
        // такого ответа должно взять её размышление, а не лёгкой. Быстрая — только когда она не
        // та же модель, что лёгкая: по одному идентификатору их не различить, и лёгкая надёжнее.
        var slot = resolvedModelId.Equals(heavyId, StringComparison.OrdinalIgnoreCase)
            ? settings.HeavyReasoning
            : resolvedModelId.Equals(FirstNonEmpty(settings.BypassModelId, heavyId), StringComparison.OrdinalIgnoreCase)
                ? settings.BypassReasoning
                : resolvedModelId.Equals(fastId, StringComparison.OrdinalIgnoreCase) &&
                  !fastId.Equals(liteId, StringComparison.OrdinalIgnoreCase)
                    ? settings.FastReasoning
                    : settings.LiteReasoning;
        return (slot ?? new ReasoningSettings()).ToChoice();
    }

    private static VeniceParameters BuildVeniceParameters(AgentOptions options) =>
        new()
        {
            IncludeVeniceSystemPrompt = false,
            EnableWebSearch = "off",
            EnableWebCitations = options.EnableWebCitations ? true : null,
            EnableXSearch = false,
            StripThinkingResponse = true
        };
}
