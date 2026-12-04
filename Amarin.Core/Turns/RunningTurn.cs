using System.Collections.Concurrent;

namespace Amarin.Core;

/// <summary>Откуда взялся ход. Нужно там, где обращение к нему зависит от происхождения.</summary>
internal enum TurnKind
{
    /// <summary>Обычная отправка из композера.</summary>
    Send,

    /// <summary>Команда <c>/agent</c>.</summary>
    AgentCommand,

    /// <summary>Регенерация или продолжение после правки сообщения.</summary>
    Continue,

    /// <summary>«Create infographic» по видео.</summary>
    Infographic,

    /// <summary>Отложенная задача: агент, команда или возврат программ в чате, где её поставили.</summary>
    Deferred,

    /// <summary>
    /// Быстрый вопрос из окна поверх всех (1.37.0): ответ ждут в его окне, поэтому ни карточки
    /// «ответ готов», ни метки в списке.
    /// </summary>
    QuickAsk,

    /// <summary>Локальная команда из блока PowerShell, без обращения к агенту.</summary>
    CodeBlock
}

/// <summary>Ограниченный хвост потока и его позиция в размышлении хода.</summary>
internal sealed record ReasoningPreview(string Text, int Start);

/// <summary>
/// Один идущий ход чата: чья сессия, чем его отменить и что уже нарисовано.
/// </summary>
/// <remarks>
/// Прежде всё это лежало полями главного окна — по одному набору на программу, — и потому ход
/// был ровно один: переключение чата его убивало. <see cref="Session"/> здесь обязана быть тем
/// же объектом, с которым работает движок: если открыть чат заново с диска, получится копия, и
/// ход продолжит писать в «сироту», пока на экране показывают другой объект.
/// </remarks>
internal sealed class RunningTurn
{
    private const int ReasoningPreviewLength = 1600;
    private ReasoningPreview? _reasoningPreview;

    /// <summary>
    /// Что человек написал, пока ход ещё шёл. Движок забирает это на границе раунда, поэтому здесь
    /// очередь, а не одно место: три быстрые строки подряд должны дойти до модели в том же порядке.
    /// </summary>
    /// <remarks>
    /// Потокобезопасная: поле ввода наполняет её на потоке интерфейса, а движок опустошает на том
    /// потоке, где кончился раунд инструментов.
    /// </remarks>
    private readonly ConcurrentQueue<string> _queued = new();

    public required ChatSession Session { get; init; }

    public required CancellationTokenSource Cancellation { get; init; }

    public required TurnKind Kind { get; init; }

    /// <summary>
    /// Когда ход начался. Часы «думает N с» считаются отсюда, а не от момента возврата в чат:
    /// иначе при каждом переключении они обнулялись бы.
    /// </summary>
    public required DateTime StartedAt { get; init; }

    public string SessionId => Session.Id;

    /// <summary>Живое сообщение ассистента. Появляется в момент старта ответа.</summary>
    public ChatDisplayMessage? Assistant { get; set; }

    /// <summary>Его идентификатор — по нему вьюшка находится заново при возврате в чат.</summary>
    public string? AssistantId { get; set; }

    /// <summary>
    /// Накопленный текст ответа и то, что из него уже нарисовано. На ходе, а не на окне:
    /// у двух ходов буферы перемешались бы.
    /// </summary>
    public string PendingText { get; set; } = "";

    /// <summary>Недавнее размышление только для быстрого вопроса, без записи в историю.</summary>
    public ReasoningPreview? PendingReasoning => Volatile.Read(ref _reasoningPreview);

    public void AppendReasoning(string text)
    {
        var previous = _reasoningPreview;
        var preview = previous?.Text + text;
        var offset = previous?.Start ?? 0;
        if (preview.Length > ReasoningPreviewLength)
        {
            var start = preview.Length - ReasoningPreviewLength;
            var newline = preview.IndexOf('\n', start, Math.Min(100, ReasoningPreviewLength));
            if (newline >= 0)
            {
                start = newline + 1;
            }

            if (char.IsLowSurrogate(preview[start]))
            {
                start++;
            }

            offset += start;
            preview = preview[start..];
        }

        Volatile.Write(ref _reasoningPreview, new ReasoningPreview(preview, offset));
    }

    public string RenderedText { get; set; } = "";

    public bool Finished { get; set; }

    public bool HasQueued => !_queued.IsEmpty;

    public void Enqueue(string text)
    {
        if (!string.IsNullOrWhiteSpace(text))
        {
            _queued.Enqueue(text.Trim());
        }
    }

    /// <summary>Взять дописанное по ходу; нечего — пустая строка, как у <see cref="IChatTurnObserver"/>.</summary>
    public bool TryTakeQueued(out string text)
    {
        if (_queued.TryDequeue(out var queued))
        {
            text = queued;
            return true;
        }

        text = "";
        return false;
    }
}
