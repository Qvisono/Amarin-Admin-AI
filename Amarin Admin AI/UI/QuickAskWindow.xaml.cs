using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Amarin.Core;
using Amarin.Tools;

namespace Amarin.UI;

/// <summary>
/// Быстрый вопрос (1.37.0): маленькое окно поверх всех по глобальной клавише — строка вопроса,
/// под ней ответ и «Открыть в чате».
/// </summary>
/// <remarks>
/// Окно только показывает: ход ведёт главное окно (<c>MainWindow.QuickAsk.cs</c>) обычным
/// ходом чата во временной сессии, а сюда отдаёт текст. Своё окно, а не слой главного: главное
/// может быть свёрнуто или спрятано в трей, а вопрос задают поверх той программы, где работают.
/// Закрытие только прячет окно — второй вызов клавишей показывает его мгновенно.
/// </remarks>
public partial class QuickAskWindow : Window
{
    private const double AnswerFontSize = 17.5;
    private const double AnswerLineHeight = 27;
    private const int FadingAnswerCharacters = 160;
    private static readonly TimeSpan PollStep = TimeSpan.FromMilliseconds(62);

    private readonly DispatcherTimer _poll = new(DispatcherPriority.Background) { Interval = PollStep };
    private readonly double _widthAtDefaultScale;
    private double _scale = 1;
    private string _shown = "";
    private int _shownMarkdownLength;
    private bool _final;
    private bool _approval;

    public QuickAskWindow()
    {
        InitializeComponent();
        InitializeAnswerScrolling();
        _widthAtDefaultScale = Width;
        _poll.Tick += (_, _) => RefreshStream();

        // Alt+F4 и закрытие из панели задач только прячут: окно живёт до конца программы.
        Closing += (_, e) =>
        {
            if (!_disposing)
            {
                e.Cancel = true;
                HideByUser?.Invoke();
            }
        };
    }

    private bool _disposing;

    /// <summary>Человек задал вопрос (Enter).</summary>
    internal event Action<string, IReadOnlyList<ImageAttachment>, IReadOnlyList<FileAttachment>>? Asked;

    /// <summary>«Открыть в чате».</summary>
    internal event Action? OpenInChatRequested;

    /// <summary>Esc, крестик или Alt+F4.</summary>
    internal event Action? HideByUser;

    /// <summary>Текст идущего ответа; null — ответа нет.</summary>
    internal Func<string?>? PendingText { get; set; }

    /// <summary>Открытое размышление, которое провайдер уже прислал для этого хода.</summary>
    internal Func<ReasoningPreview?>? PendingReasoning { get; set; }

    /// <summary>Ждёт ли ход разрешения человека в главном окне.</summary>
    internal Func<bool>? WaitingForApproval { get; set; }

    /// <summary>Показывает окно на мониторе, где человек работает, на трети его высоты.</summary>
    /// <param name="workArea">Рабочая область монитора в пикселях устройства; null — основной.</param>
    internal void Present(int uiScalePercent, Rect? workArea)
    {
        _scale = Math.Clamp(uiScalePercent, 50, 300) / 100.0;
        Root.LayoutTransform = _scale == 1 ? Transform.Identity : new ScaleTransform(_scale, _scale);

        _ = new WindowInteropHelper(this).EnsureHandle();
        var area = ToastScreen.InDips(this, workArea);
        Width = Math.Min(_widthAtDefaultScale * _scale, area.Width);
        Left = area.Left + ((area.Width - Width) / 2);
        Top = area.Top + (area.Height * 0.22);
        Answer.MaxHeight = Math.Clamp((area.Bottom - Top) / _scale - 175, 60, 360);

        Show();
        _ = Activate();
        Input.Focus();
        Input.SelectAll();
    }

    /// <summary>Вопрос ушёл — ждём первых слов.</summary>
    internal void ShowWaiting()
    {
        ResetAnswerScrolling();
        ResetResultMotion();
        ClearReasoning();
        _final = false;
        _approval = false;
        _shown = "";
        _shownMarkdownLength = 0;
        Answer.Document = new FlowDocument();
        Answer.Visibility = Visibility.Collapsed;
        Footer.Visibility = Visibility.Collapsed;
        StatusText.Visibility = Visibility.Collapsed;
        AnswerArea.Visibility = Visibility.Visible;
        SetPendingDots(true);
        _poll.Interval = PollStep;
        _poll.Start();
    }

    /// <summary>Строка вместо ответа: отказ или ошибка — ход кончился, подбирать больше нечего.</summary>
    internal void ShowStatus(string text, bool danger)
    {
        _poll.Stop();
        ClearReasoning();
        if (_final)
        {
            ResetAnswerScrolling();
            _final = false;
            _shown = "";
            Answer.Visibility = Visibility.Collapsed;
            Footer.Visibility = Visibility.Collapsed;
        }

        AnswerArea.Visibility = Visibility.Visible;
        SetStatus(text, danger);
        UiMotion.Enter(StatusText, dy: 3, milliseconds: 105);
    }

    /// <summary>Ответ закрыт: весь текст набело, подвал с моделью и ценой.</summary>
    internal void ShowFinal(string text, string meta)
    {
        _poll.Stop();
        _final = true;
        _shown = text;
        DismissReasoning(replacedByAnswer: text.Length > 0);
        if (text.Length > 0)
        {
            var first = Answer.Visibility != Visibility.Visible;
            var position = CaptureAnswerScroll();
            ChatMarkdown.Write(Answer, this, text, AnswerFontSize, AnswerLineHeight, fillAvailableWidth: false);
            Answer.Visibility = Visibility.Visible;
            RestoreAnswerScroll(position, first, streaming: false);
            StatusText.Visibility = Visibility.Collapsed;
            AnswerArea.Visibility = Visibility.Visible;
            if (first)
            {
                RevealAnswer();
            }
        }

        MetaText.Text = meta;
        AnswerArea.Visibility = Visibility.Visible;
        Footer.Visibility = Visibility.Visible;
        CopyButton.IsEnabled = text.Length > 0;
        RevealFooter();
    }

    /// <summary>Прячет окно и забывает показанный ответ.</summary>
    internal void Reset()
    {
        _poll.Stop();
        ResetAnswerScrolling();
        ClearReasoning();
        _final = false;
        _shown = "";
        Input.Clear();
        ClearQuickAttachments();
        Answer.Document = new FlowDocument();
        AnswerArea.Visibility = Visibility.Collapsed;
        Footer.Visibility = Visibility.Collapsed;
        Hide();
    }

    /// <summary>Закрывает окно насовсем — программа выходит.</summary>
    internal void Shutdown()
    {
        _poll.Stop();
        ClearReasoning();
        ResetAnswerScrolling();
        _disposing = true;
        Close();
    }

    /// <summary>Текст ответа, как его показывает окно, — для «Копировать» и тестов.</summary>
    internal string ShownText => _shown;

    internal void RefreshStream()
    {
        var text = PendingText?.Invoke();
        if (_final || text is null)
        {
            _poll.Stop();
            DismissReasoning();
            if (_approval)
            {
                _approval = false;
                StatusText.Visibility = Visibility.Collapsed;
            }

            return;
        }

        var approval = WaitingForApproval?.Invoke() == true;
        if (approval != _approval)
        {
            _approval = approval;
            if (approval)
            {
                SetStatus(Loc.Get("S.QuickAsk.NeedsApproval"), danger: false);
            }
            else
            {
                StatusText.Visibility = Visibility.Collapsed;
            }
        }

        var replacingReasoning = _shown.Length > 0 || !string.IsNullOrWhiteSpace(text);
        if (approval || replacingReasoning)
        {
            DismissReasoning(replacedByAnswer: replacingReasoning);
        }
        else
        {
            RefreshReasoning(PendingReasoning?.Invoke());
        }

        if (!string.IsNullOrWhiteSpace(text) && !string.Equals(text, _shown, StringComparison.Ordinal))
        {
            RenderStreamAnswer(text);
        }
    }

    private void RenderStreamAnswer(string text)
    {
        var clock = Stopwatch.StartNew();
        var first = Answer.Visibility != Visibility.Visible;
        var parsed = ChatMarkdown.Parse(text);
        // При смене текста инструментом общий префикс неизвестен; подсвечиваем только хвост.
        var oldLength = text.StartsWith(_shown, StringComparison.Ordinal) ? _shownMarkdownLength : 0;
        int? fadeFrom = UiMotion.Enabled && !first && Answer.IsVisible
            ? Math.Max(oldLength, parsed.NormalizedLength - FadingAnswerCharacters)
            : null;
        var position = CaptureAnswerScroll();
        ChatMarkdown.Write(Answer, this, parsed, AnswerFontSize, AnswerLineHeight,
            fillAvailableWidth: false, streaming: true, fadeFrom: fadeFrom);
        _shown = text;
        _shownMarkdownLength = parsed.NormalizedLength;
        Answer.Visibility = Visibility.Visible;
        if (first)
        {
            RevealAnswer();
        }

        RestoreAnswerScroll(position, first, streaming: true);

        // Длинный Markdown может дорого строиться. Оставляем диспетчеру время на ввод и кадры.
        var next = TimeSpan.FromMilliseconds(Math.Clamp(clock.Elapsed.TotalMilliseconds * 3, PollStep.TotalMilliseconds, 300));
        if (next != _poll.Interval)
        {
            _poll.Interval = next;
        }
    }

    private void SetStatus(string text, bool danger)
    {
        StatusText.Text = text;
        StatusText.SetResourceReference(TextBlock.ForegroundProperty, danger ? "Status.Danger" : "Text.Muted");
        StatusText.Visibility = Visibility.Visible;
    }

    private void Input_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.V && Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && TryPasteQuickAttachment())
        {
            e.Handled = true;
            return;
        }

        if (e.Key != Key.Enter || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            return;
        }

        e.Handled = true;
        Submit();
    }

    private void Submit()
    {
        var text = Input.Text.Trim();
        if (text.Length > 0 || _quickImages.Count > 0 || _quickFiles.Count > 0)
        {
            Asked?.Invoke(text, _quickImages.ToArray(), _quickFiles.ToArray());
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            HideByUser?.Invoke();
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => HideByUser?.Invoke();

    private void OpenInChat_Click(object sender, RoutedEventArgs e) => OpenInChatRequested?.Invoke();

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (_shown.Length == 0)
        {
            return;
        }

        try
        {
            Clipboard.SetText(_shown);
        }
        catch (ExternalException)
        {
            // Буфер держит другая программа — копирование просто не случилось.
        }
    }

    // Окно без рамки двигают за карточку. Поле, ответ и кнопки нажатие забирают сами, сюда
    // доходит только пустое место карточки.
    private void Card_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try
            {
                DragMove();
            }
            catch (InvalidOperationException)
            {
                // Кнопку отпустили раньше, чем окно начало движение.
            }
        }
    }
}
