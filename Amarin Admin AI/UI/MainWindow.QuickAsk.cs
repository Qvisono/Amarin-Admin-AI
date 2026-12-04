using System.Windows;
using Amarin.Core;
using Amarin.Tools;

namespace Amarin.UI
{
    /// <summary>
    /// Быстрый вопрос (1.37.0): глобальная клавиша, маленькое окно поверх всех, ответ и «Открыть в
    /// чате».
    /// </summary>
    /// <remarks>
    /// Вопрос идёт обычным ходом чата (<see cref="TurnKind.QuickAsk"/>) во временной сессии: та
    /// же инструменты и шлюз, что у чата, но своя модель и ни файла, ни строки в
    /// списке, пока человек не нажмёт «Открыть в чате». Тогда сессия становится обычным чатом,
    /// записывается и открывается тем же объектом: движок, если ещё отвечает, пишет в него же.
    /// </remarks>
    public partial class MainWindow
    {
        private QuickAskWindow? _quickAsk;

        /// <summary>Сессия текущего быстрого вопроса; null — вопроса нет или его открыли в чате.</summary>
        private ChatSession? _quickSession;

        /// <summary>Окно быстрого вопроса, если его уже создавали, — для тестов.</summary>
        internal QuickAskWindow? QuickAsk => _quickAsk;

        /// <summary>
        /// Глобальная клавиша: показать окно, а если оно уже впереди — спрятать. Под блокировкой
        /// профиля окно не открывается: вопрос обошёл бы пароль — вместо него встаёт главное окно.
        /// </summary>
        internal void OpenQuickAsk()
        {
            if (_services is null)
            {
                return;
            }

            if (IsLocked)
            {
                ShowFromTray();
                return;
            }

            var window = EnsureQuickAsk();
            if (window.IsVisible && window.IsActive)
            {
                HideQuickAsk();
                return;
            }

            // Монитор — того окна, что сейчас впереди: вопрос задают поверх своей работы.
            window.Present(_services.Settings.UiScalePercent, ToastScreen.ForegroundWorkArea());
        }

        private QuickAskWindow EnsureQuickAsk()
        {
            if (_quickAsk is not null)
            {
                return _quickAsk;
            }

            var window = new QuickAskWindow
            {
                PendingText = () => _quickSession is { } session ? FindTurn(session.Id)?.PendingText : null,
                PendingReasoning = () => _quickSession is { } session ? FindTurn(session.Id)?.PendingReasoning : null,
                ImageModelWarning = QuickAskImageWarning,
                WaitingForApproval = () => _quickSession is { } session && _services is { } services &&
                                           services.Confirmations.TryPeek(out var request) &&
                                           string.Equals(request.SessionId, session.Id, StringComparison.Ordinal)
            };
            window.Asked += (text, images, files) => Detached.Run(AskQuickAsync(text, images, files), "quick_ask");
            window.OpenInChatRequested += OpenQuickInChat;
            window.HideByUser += HideQuickAsk;
            Closed += (_, _) => window.Shutdown();
            _quickAsk = window;
            return window;
        }

        /// <summary>
        /// Задаёт вопрос. Прежний, не открытый в чате, уходит насовсем — как в строке поиска,
        /// новый вопрос заменяет старый.
        /// </summary>
        internal async Task AskQuickAsync(string text, IReadOnlyList<ImageAttachment>? images = null,
            IReadOnlyList<FileAttachment>? files = null)
        {
            if (_services is not { } services ||
                (string.IsNullOrWhiteSpace(text) && images is not { Count: > 0 } && files is not { Count: > 0 }))
            {
                return;
            }

            DiscardQuickSession();
            var window = EnsureQuickAsk();
            var binding = QuickAskBinding(services);
            if (services.Keys.CredentialFor(binding).IsEmpty)
            {
                window.ShowStatus(Loc.Get("S.QuickAsk.NoKey"), danger: true);
                return;
            }

            var session = services.ChatStore.CreateNew(binding.ModelId);
            session.SelectedKeyId = binding.KeyId;
            session.IsTemporary = true;
            var reasoning = SlotReasoning(services.Settings, ModelSlot.QuickAsk);
            session.DisableThinking = reasoning.DisableThinking;
            session.ReasoningEffort = reasoning.ReasoningEffort;
            session.ModelSpeed = reasoning.Speed;
            _quickSession = session;

            await TryRunTurnAsync(
                session,
                TurnKind.QuickAsk,
                (chat, observer, token) =>
                {
                    window.ClearQuickAttachments();
                    window.ShowWaiting();
                    return services.Chat.RunTurnAsync(chat, text, images, files, observer, token);
                },
                () => window.ShowStatus(Loc.Get("S.QuickAsk.Busy"), danger: true));
        }

        private string? QuickAskImageWarning()
        {
            if (_services is not { } services)
            {
                return null;
            }

            var modelId = QuickAskBinding(services).ModelId;
            return services.Models.Find(modelId) is { } info && !VeniceModelCatalog.HasVision(info)
                ? Loc.Format("S.Attach.NoVision", VeniceModelCatalog.GetDisplayName(modelId))
                : null;
        }

        private static ModelBinding QuickAskBinding(AppServices services)
        {
            var binding = ModelSlots.Binding(services.Settings, ModelSlot.QuickAsk);
            var provider = services.Keys.CurrentProvider;
            if (!ModelSlotDefaults.IsShipped(ModelSlot.QuickAsk, binding.ModelId) || binding.KeyId is not null ||
                services.Keys.HasKeyFor(LlmProvider.OpenRouter) || !services.Keys.HasKeyFor(provider))
            {
                return binding;
            }

            // Горячая клавиша может сработать раньше, чем каталог перенесёт заводской слот.
            var model = ModelSlotDefaults.Resolve(provider, ModelSlot.QuickAsk, services.Models.CachedFor(provider));
            return model.Length == 0 ? binding : new ModelBinding(model, null);
        }

        /// <summary>Ответ быстрого вопроса закрыт — окно показывает его набело.</summary>
        private void QuickAskCompleted(RunningTurn turn, ChatDisplayMessage assistant)
        {
            if (_quickAsk is null || _quickSession?.Id != turn.SessionId)
            {
                return;
            }

            var model = VeniceModelCatalog.GetDisplayName(assistant.ResolvedModelId ?? assistant.RequestedModelId ?? "");
            var cost = ChatFormat.Cost(assistant.Cost);
            var meta = string.Join(" · ", new[] { model, cost }.Where(part => !string.IsNullOrWhiteSpace(part)));
            _quickAsk.ShowFinal(assistant.Text, meta);
        }

        /// <summary>Ошибка хода быстрого вопроса — строкой в его окне, а не модалкой главного.</summary>
        private bool QuickAskFailed(RunningTurn turn, string message)
        {
            if (_quickAsk is null || _quickSession?.Id != turn.SessionId)
            {
                return false;
            }

            _quickAsk.ShowStatus(message, danger: true);
            return true;
        }

        /// <summary>
        /// «Открыть в чате»: временная сессия становится обычным чатом, записывается и открывается
        /// в главном окне тем же объектом.
        /// </summary>
        internal void OpenQuickInChat()
        {
            if (_services is null || _quickSession is not { } session)
            {
                return;
            }

            _quickSession = null;
            session.IsTemporary = false;
            _services.ChatStore.Save(session);
            _quickAsk?.Reset();
            ShowFromTray();
            ShowChat(session);

            // Заголовок быстрому вопросу не заказывали, пока он был временным.
            if (session.Messages.FirstOrDefault(message => message.Role == "user") is { } first)
            {
                MaybeStartTitle(session, first);
            }
        }

        /// <summary>Прячет окно; вопрос, не открытый в чате, уходит вместе с ходом.</summary>
        internal void HideQuickAsk()
        {
            DiscardQuickSession();
            _quickAsk?.Reset();
        }

        private void DiscardQuickSession()
        {
            if (_quickSession is not { } session)
            {
                return;
            }

            _quickSession = null;
            DiscardTemporary(session.Id);
        }
    }
}
