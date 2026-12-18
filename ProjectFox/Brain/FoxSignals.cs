namespace Amarin.Fox;

internal enum FoxSignalKind
{
    /// <summary>Роза пришёл в окно: начало сеанса, после побега или после «спрятать».</summary>
    Appeared,

    Restored,

    /// <summary>Сняли блокировку экраном пароля.</summary>
    Unlocked,

    /// <summary>Прошло время (<see cref="FoxSignal.Value"/> — секунд) при открытом окне.</summary>
    Tick,

    Boop,
    Pet,
    Scratch,
    TailPull,
    EarTouch,
    DoubleClick,
    TripleClick,
    HoverStart,

    HoverLong,

    Grab,

    Shake,

    /// <summary>Бросили; <see cref="FoxSignal.Value"/> — скорость, точек за миллисекунду.</summary>
    Thrown,

    Landed,

    Treat,
    PlayBall,
    PlayLaser,

    Talk,

    /// <summary>Человек хочет поговорить: открывает поле над головой или переписку. Обиженный может отказать.</summary>
    TalkAsked,

    /// <summary>Спрятать: <see cref="FoxSignal.Value"/> — часов, 0 — до завтра.</summary>
    Hide,

    /// <summary>Позвали обратно по следу лапки после побега.</summary>
    Call,

    UserSent,
    AssistantStarted,

    AssistantCompleted,
    AssistantFailed,
    AssistantCancelled,

    LongWait,
    AgentWorking,
    SpendWarning,
    NewChat,

    ChatsDeleted,
    ThemeChanged,

    /// <summary>Открыли настройки; <see cref="FoxSignal.Text"/> — страница (<c>keys</c> — ключи).</summary>
    SettingsOpened,
    SettingsClosed,

    /// <summary>Вопрос об опасном действии.</summary>
    DangerAsked,

    MindReaction,

    MindEscape,

    MindAct,

    Teased,

    Found,

    Caught,

    /// <summary>Роза принёс мячик и звал играть, а мячик не бросили.</summary>
    GameIgnored,

    /// <summary>Открыли журнал действий или «Состояние ПК»: выглядывает из-за верха карточки.</summary>
    ViewerOpened,
    ViewerClosed,

    ChatOpened,

    /// <summary>Человек начал говорить голосом: уши торчком.</summary>
    RecordingStarted,

    SearchTyping,

    AttachmentAdded
}

/// <summary>Сигнал мозгу: вид и необязательные текст, имя и число.</summary>
internal sealed record FoxSignal(FoxSignalKind Kind, string Text = "", double Value = 0, string Name = "")
{
    public static implicit operator FoxSignal(FoxSignalKind kind) => new(kind);
}

internal enum FoxActionKind
{
    Anim,

    /// <summary>Мордочка из faces.fox на <see cref="FoxAction.Ms"/>.</summary>
    Face,

    Say,

    /// <summary>Реплика своей модели: <see cref="FoxAction.Text"/>.</summary>
    Line,

    /// <summary>Частицы: <see cref="FoxAction.Name"/>, <see cref="FoxAction.Ms"/> — сколько штук.</summary>
    Particle,

    /// <summary>Предмет в лапах или во рту на <see cref="FoxAction.Ms"/>.</summary>
    Item,

    /// <summary>Дрожит <see cref="FoxAction.Ms"/>.</summary>
    Shake,

    /// <summary>Сменить глаза: <see cref="FoxAction.Name"/> — <c>cold</c> или <c>warm</c>, с морганием.</summary>
    Eyes,

    /// <summary>Перейти в место из <see cref="FoxSpot"/>: домой, на карточку, в середину поля ввода, за поле ввода.</summary>
    Go,

    TurnAway,

    /// <summary>Убежать за край окна на <see cref="FoxAction.Ms"/>.</summary>
    Escape,

    /// <summary>Спрятаться до времени из <see cref="FoxState.HiddenUntil"/>.</summary>
    Hide,

    /// <summary>Шалость из <see cref="FoxMischief"/>.</summary>
    Mischief,

    /// <summary>Спросить свою модель: <see cref="FoxAction.Name"/> — <c>react</c> или <c>talk</c>, <see cref="FoxAction.Text"/> — что прочитать.</summary>
    AskMind,

    /// <summary>Написать дневник за дни из <see cref="FoxState.Unwritten"/>.</summary>
    Diary,

    Emote,

    /// <summary>
    /// Эффект вокруг Розы: <c>tremble</c> — дрожь и волны по бокам, <c>chomp</c> — зубы смыкаются над
    /// курсором, <c>shove</c> — укус сбивает курсор в сторону; <see cref="FoxAction.Ms"/> — сколько.
    /// </summary>
    Effect,

    Do,

    /// <summary>Фраза из-за края окна, у следа «Позвать»: Роза убежал и отказывается прийти.</summary>
    Shout,

    /// <summary>Не дался: разговор не открывается, а из рук он вырывается.</summary>
    Refuse
}

/// <param name="Acts">
/// У <see cref="FoxActionKind.AskMind"/> — что из желаний (<see cref="FoxActs"/>) мозг сейчас исполнит:
/// только их модель и получает.
/// </param>
internal sealed record FoxAction(FoxActionKind Kind, string Name = "", int Ms = 0, string Text = "", IReadOnlyList<string>? Acts = null)
{
    public static FoxAction Anim(string name) => new(FoxActionKind.Anim, name);

    public static FoxAction Face(string name, int ms = 1600) => new(FoxActionKind.Face, name, ms);

    public static FoxAction Say(string key, int ms = 2000) => new(FoxActionKind.Say, key, ms);

    public static FoxAction Line(string text, int ms = 3200) => new(FoxActionKind.Line, "", ms, text);

    public static FoxAction Particle(string name, int count = 1) => new(FoxActionKind.Particle, name, count);

    public static FoxAction Item(string name, int ms = 2800) => new(FoxActionKind.Item, name, ms);

    public static FoxAction Shake(int ms) => new(FoxActionKind.Shake, "", ms);

    public static FoxAction Eyes(bool cold) => new(FoxActionKind.Eyes, cold ? "cold" : "warm");

    public static FoxAction Go(string spot) => new(FoxActionKind.Go, spot);

    public static FoxAction TurnAway() => new(FoxActionKind.TurnAway);

    public static FoxAction Escape(TimeSpan duration) => new(FoxActionKind.Escape, "", (int)duration.TotalMilliseconds);

    public static FoxAction Hide() => new(FoxActionKind.Hide);

    public static FoxAction Mischief(string kind) => new(FoxActionKind.Mischief, kind);

    public static FoxAction AskMind(string kind, string text, IReadOnlyList<string> acts) => new(FoxActionKind.AskMind, kind, 0, text, acts);

    public static FoxAction Diary() => new(FoxActionKind.Diary);

    public static FoxAction Emote(string name, int ms = 2000) => new(FoxActionKind.Emote, name, ms);

    public static FoxAction Effect(string name, int ms = 0) => new(FoxActionKind.Effect, name, ms);

    public static FoxAction Do(string activity) => new(FoxActionKind.Do, activity);

    public static FoxAction Shout(string key) => new(FoxActionKind.Shout, key, 2200);

    public static FoxAction Refuse() => new(FoxActionKind.Refuse);
}

/// <remarks>Строками, как занятия и шалости: мозг передаёт место сцене именем в действии.</remarks>
internal static class FoxSpot
{
    public const string Home = "home";

    public const string Settings = "settings";

    public const string Viewer = "viewer";

    public const string Column = "column";

    public const string Floor = "floor";

    public const string Send = "send";

    public const string Chip = "chip";

    /// <summary>Только цель: середина поля ввода, где забытый требует внимания.</summary>
    public const string Center = "center";

    /// <summary>Только цель: спрятаться за поле ввода и выглядывать.</summary>
    public const string Peek = "peek";
}

/// <summary>
/// Обстановка в окне в миг сигнала: от неё зависит, можно ли шалить и что видно.
/// </summary>
/// <remarks>Собирает сцена; мозг окна не знает и читает только это.</remarks>
internal sealed record FoxSituation
{
    public bool WindowActive { get; init; } = true;

    /// <summary>Поверх ленты лежит вопрос, уведомление, журнал или любой другой слой.</summary>
    public bool Covered { get; init; }

    /// <summary>Поле ввода пустое и без вложений.</summary>
    public bool InputEmpty { get; init; } = true;

    public TimeSpan SinceTyping { get; init; } = TimeSpan.MaxValue;

    public bool TurnRunning { get; init; }

    /// <summary>Человек что-то делает в колонке или ленте: выбор чатов, рамка, лупа, запись голоса, поиск.</summary>
    public bool UiBusy { get; init; }

    public bool MischiefEnabled { get; init; } = true;

    /// <summary>Можно читать сообщения своей моделью.</summary>
    public bool ReadChat { get; init; } = true;

    /// <summary>Сколько раз Розу тыкнули в нос за последние секунды.</summary>
    public int RecentBoops { get; init; }

    public bool Away { get; init; }

    /// <summary>Двигаться плавно можно: без анимаций воля выбирает только смену позы.</summary>
    public bool Motion { get; init; } = true;

    /// <summary>Свои мысли модели включены в настройках Розы. В обстановке по умолчанию — нет: мысль стоит денег.</summary>
    public bool Thoughts { get; init; }

    public bool Holding { get; init; }

    /// <summary>
    /// Открыта переписка. Это не занятость: в ней он слушает и на месте может прилечь или вздремнуть,
    /// а вот с места не уходит и своего не затевает — панель ехала бы под рукой человека.
    /// </summary>
    public bool Chatting { get; init; }

    /// <summary>Сидит на поле ввода или на карточке журнала: только оттуда можно спрятаться и выглядывать.</summary>
    public bool CanPeek { get; init; } = true;

    public bool Asleep { get; init; }

    /// <summary>
    /// Роза договаривает фразу или ещё показывает реакцию: своё (занятие, шалость, требование,
    /// фразу от скуки) он начнёт следующим тиком, а не оборвёт недосказанное.
    /// </summary>
    public bool Busy { get; init; }
}
