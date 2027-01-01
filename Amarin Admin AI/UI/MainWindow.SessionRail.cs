using System.Text.Json;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Amarin.Core;
using Amarin.Tools;

namespace Amarin.UI;

/// <summary>Панель сеанса открывается по кольцу контекста при любой ширине окна.</summary>
public partial class MainWindow
{
    private SessionRailSettings? _railSettings;

    private void InitializeSessionRail()
    {
        SessionRail.Visibility = Visibility.Collapsed;
        ContextBadge.Visibility = Visibility.Collapsed;
        SessionRail.CompactionRequested += (_, e) => Detached.Run(
            CompactContextAsync(new CompactionOptions(e.Options.KeepMessages, e.Options.CompactFirst), e.ModelId, e.KeyId, e.Instructions),
            "compact_rail");
        SessionRail.CompactionUndoRequested += (_, _) => UndoCompaction();
        SessionRail.FileOpenRequested += (_, e) => RevealRailFile(e.Path);
        SessionRail.CompactModelField.AddKeyRequested += SettingsPickerAddKeyRequested;
        SessionRail.CompactModelField.ProviderShown += SettingsPickerProviderShown;
        SessionRail.CompactModelField.FavoriteToggled += Picker_FavoriteToggled;
        SessionRail.SettingsChanged += (_, e) => ChangeRailSettings(e.Settings);
        SessionRail.CloseRequested += (_, _) => DismissRail();
        SessionRail.InspectRequested += OpenContextInspector;
        SessionRail.ExportRequested += ExportContext;
        ChatArea.SizeChanged += (_, _) => ArrangeRail();
        _railRefresh.Tick += (_, _) =>
        {
            _railRefresh.Stop();
            RefreshContextRing();
        };
        Closed += (_, _) => _railRefresh.Stop();
    }

    private void ChangeRailSettings(SessionRailSettings settings)
    {
        if (_services is null || _railSettings is null)
        {
            return;
        }

        if (settings.ComputerEnabled != _railSettings.ComputerEnabled)
        {
            _session.ComputerControlOverride = settings.ComputerEnabled;
        }

        if (settings.BrowserEnabled != _railSettings.BrowserEnabled)
        {
            _session.AgentBrowserOverride = settings.BrowserEnabled;
        }

        if (settings.InheritAgentEnabled != _railSettings.InheritAgentEnabled)
        {
            _session.InheritAgentModelOverride = settings.InheritAgentEnabled;
        }

        Persist(_session);
        RefreshContextRing();
    }

    private void RevealRailFile(string path)
    {
        if (!AttachmentOpener.RevealInExplorer(path))
        {
            Inform(this, Loc.Get("S.Links.OpenFailed"), Loc.Format("S.Attach.RevealFailed", System.IO.Path.GetFileName(path)));
        }
    }

    private readonly DispatcherTimer _railRefresh = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromMilliseconds(350)
    };

    private void PresentRail(ContextInspection inspection)
    {
        if (_services is null)
        {
            return;
        }

        var usage = inspection.Usage;
        var parts = inspection.Items.GroupBy(item => item.Bucket)
            .Select(group => new SessionRailContextPart(SessionRailPanel.Category(group.Key), group.Sum(item => item.Tokens)))
            .OrderByDescending(part => part.Tokens).ToList();
        var context = new SessionRailContext(usage.Used, usage.Max, parts, usage.IsEstimate, inspection.HasAttachments)
        {
            Inspection = inspection
        };
        var allowed = ChatSessionAccess.For(null, _services.Settings);
        var access = _session.Access(_services.Settings);
        _railSettings = new SessionRailSettings(access.CanControlComputer, access.CanUseAgentBrowser,
            allowed.CanControlComputer, allowed.CanUseAgentBrowser,
            _session.InheritsAgentModel(_services.Settings));

        var agents = new List<SessionRailAgent>();
        var files = new List<SessionRailFile>();
        lock (_session.Gate)
        {
            foreach (var message in _session.Messages.ToArray())
            {
                var rounds = message.ToolRounds.ToArray();
                for (var i = 0; i < rounds.Length; i++)
                {
                    CollectRailCalls(rounds[i], message.Id + ":" + i, agents, files);
                }
            }
        }

        var session = _session;
        var compacting = _compacting.Contains(session.Id);
        var idle = !compacting && !IsBusy(session.Id);
        var compaction = new SessionRailCompaction(
            ChatSummary.ResolveModel(_services.Settings, _services.Options.Model),
            ModelSlots.ReadKey(_services.Settings, ModelSlot.Summary),
            options => ContextGauge.PreviewCompaction(
                    session, new CompactionOptions(options.KeepMessages, options.CompactFirst), usage.Used) is { } preview
                ? new SessionRailCompactPreview(preview.UsedAfter, preview.CompactedMessages, preview.TotalMessages, preview.TokensToCompact)
                : null);
        SessionRail.ShowSession(new SessionRailSnapshot(context, agents, files, _railSettings,
            idle, idle && ContextCompaction.IsActive(session), compaction, session.Id, compacting));
    }

    internal static void CollectRailCalls(
        ToolRound round, string prefix, List<SessionRailAgent> agents, List<SessionRailFile> files)
    {
        var calls = round.Calls.ToArray();
        for (var i = 0; i < calls.Length; i++)
        {
            var call = calls[i];
            var id = prefix + ":" + i;
            if (call.NestedAgent is { } agent)
            {
                var name = string.IsNullOrWhiteSpace(agent.DisplayName) ? call.Name : agent.DisplayName;
                agents.Add(new SessionRailAgent(string.IsNullOrWhiteSpace(agent.AgentId) ? id : agent.AgentId, name, agent.ModelId,
                    agent.Status == AgentRunStatus.Running, agent.Status == AgentRunStatus.Complete));
                var rounds = agent.ToolRounds.ToArray();
                for (var nested = 0; nested < rounds.Length; nested++)
                {
                    CollectRailCalls(rounds[nested], id + ":" + nested, agents, files);
                }
            }

            if (!call.Success)
            {
                continue;
            }

            if (call.Name is not "create_folder")
            {
                files.AddRange(call.SavedFiles.Select(file => new SessionRailFile(file.Path)));
            }

            if (call.Name is not ("write_file" or "edit_file" or "edit_document" or "create_document" or "save_image"))
            {
                continue;
            }

            try
            {
                var args = ToolArguments.Parse(call.ArgumentsJson);
                if (args.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var key = args.TryGetProperty("save_as", out var saveAs) && saveAs.ValueKind == JsonValueKind.String &&
                          !string.IsNullOrWhiteSpace(saveAs.GetString()) ? "save_as" : "path";
                if (args.TryGetProperty(key, out var path) && path.ValueKind == JsonValueKind.String &&
                    path.GetString() is { Length: > 0 } value && !FileToolPaths.IsAttachmentHandle(value) &&
                    FileToolPaths.TryResolve(value, out var resolved, out _))
                {
                    files.Add(new SessionRailFile(resolved));
                }
            }
            catch (JsonException)
            {
                // Старая или неполная запись вызова не подтверждает путь файла.
            }
        }
    }

    private string? _railSessionId;
    private double? _railWidth;
    private bool _draggingRail;

    private void UpdateSessionRail()
    {
        var hasMessages = _session.Messages.Count > 0;
        ContextBadge.Visibility = hasMessages ? Visibility.Visible : Visibility.Collapsed;
        if (_railSessionId is not null && (!hasMessages || _session.Id != _railSessionId))
        {
            SetRailOpen(false);
        }
    }

    private void ContextButton_Click(object sender, RoutedEventArgs e)
    {
        if (!ChatBlocked && !ChatCoveredByOverlay() && _session.Messages.Count > 0)
        {
            if (_railSessionId is null || _railClosing) { SetRailOpen(true); }
            else { DismissRail(); }
        }
    }

    private void RailShade_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        DismissRail();
    }

    private bool _railClosing;

    // При смене чата прежний снимок убираем сразу. Плавно закрываем только по жесту пользователя.
    private void DismissRail()
    {
        if (!UiMotion.Enabled || !SessionRail.IsVisible || SessionRail.RenderTransform is not TranslateTransform slide)
        {
            SetRailOpen(false);
            return;
        }
        if (_railClosing) { return; }
        _railClosing = true;
        SessionRail.IsHitTestVisible = RailGrip.IsHitTestVisible = false;
        var motion = new DoubleAnimation(slide.X, SessionRail.Width + 8, TimeSpan.FromMilliseconds(175))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseInOut }
        };
        motion.Completed += (_, _) =>
        {
            if (_railClosing && ReferenceEquals(SessionRail.RenderTransform, slide))
            {
                SetRailOpen(false);
            }
        };
        slide.BeginAnimation(TranslateTransform.XProperty, motion);
        RailShade.BeginAnimation(OpacityProperty, new DoubleAnimation(RailShade.Opacity, 0, motion.Duration));
    }

    private void SetRailOpen(bool open)
    {
        var from = _railClosing && SessionRail.RenderTransform is TranslateTransform previous ? previous.X : (double?)null;
        _railClosing = false;
        SessionRail.IsHitTestVisible = RailGrip.IsHitTestVisible = !ChatBlocked;
        RailShade.BeginAnimation(OpacityProperty, null);
        _railSessionId = open ? _session.Id : null;
        SessionRail.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        ArrangeRail();
        var slide = new TranslateTransform();
        SessionRail.RenderTransform = slide;
        if (!open)
        {
            CloseContextInspector();
            SessionRail.ShowSession(SessionRailSnapshot.Empty);
            UpdateCompactHint();
            return;
        }

        RefreshContextRing();
        if (UiMotion.Enabled)
        {
            slide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(
                from ?? SessionRail.Width + 8, 0, TimeSpan.FromMilliseconds(250))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            });
            if (from is null) { UiMotion.Enter(RailShade, milliseconds: 200); }
        }
    }

    private void ArrangeRail()
    {
        var available = ChatArea.ActualWidth;
        var open = _railSessionId is not null;
        var overlay = open && available < 990;
        if (open)
        {
            SessionRail.Width = overlay ? Math.Min(Math.Max(0, available - 16), 390)
                : Math.Clamp(_railWidth ?? Math.Min(670, Math.Round(available * .375)), 360, available - 625);
        }

        RailShade.Visibility = overlay ? Visibility.Visible : Visibility.Collapsed;
        RailGrip.Visibility = open && !overlay ? Visibility.Visible : Visibility.Collapsed;
        RailGrip.Margin = new Thickness(0, 0, SessionRail.Width + 8, 0);
        // На узком окне оставляем композеру всю ширину. На широком меняем раскладку
        // один раз, не заставляя историю перемеряться на каждом кадре выезда.
        var margin = new Thickness(0, 0, open && !overlay ? SessionRail.Width + 12 : 0, 0);
        if (_draggingRail)
        {
            Chat.Margin = margin;
        }
        else if (Chat.Margin != margin)
        {
            ReflowTranscriptOnce(() => Chat.Margin = margin);
        }
    }

    private void RailGrip_DragStarted(object sender, DragStartedEventArgs e)
    {
        BeginTranscriptReflow(MaterializeLead);
        _draggingRail = true;
    }

    private void RailGrip_DragDelta(object sender, DragDeltaEventArgs e)
    {
        _railWidth = SessionRail.Width - e.HorizontalChange;
        ArrangeRail();
        _railWidth = SessionRail.Width;
    }

    private void RailGrip_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (_draggingRail)
        {
            _draggingRail = false;
            EndTranscriptReflowLater();
        }
    }

    private void OpenContextInspector(ContextBucket? bucket)
    {
        if (SessionRail.Inspection is not { } inspection || ChatBlocked || ChatCoveredByOverlay())
        {
            return;
        }

        var view = new ContextInspector(inspection, bucket);
        view.CloseRequested += CloseContextInspector;
        ContextOverlay.Content = view;
        ContextOverlay.Visibility = Visibility.Visible;
        view.FocusFirst();
    }

    private void ExportContext()
    {
        if (SessionRail.Inspection is not { } snapshot || ChatBlocked || ChatCoveredByOverlay())
        {
            return;
        }

        var sessionId = _railSessionId;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = Loc.Get("S.Inspect.Export"),
            Filter = "JSON|*.json",
            DefaultExt = ".json",
            FileName = SafeFileName(DisplayTitle(_session.Title)) + ".context.json"
        };
        if (dialog.ShowDialog(this) != true || IsLocked || _railSessionId != sessionId)
        {
            return;
        }

        try
        {
            File.WriteAllText(dialog.FileName, snapshot.ExportJson());
            Inform(Loc.Get("S.Export.SavedTitle"), dialog.FileName, NoticeTone.Info);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Inform(Loc.Get("S.Export.FailedTitle"), Loc.Format("S.Export.Failed", ex.Message));
        }
    }

    private void CloseContextInspector()
    {
        if (ContextOverlay.Content is null)
        {
            return;
        }

        ContextOverlay.Visibility = Visibility.Collapsed;
        ContextOverlay.Content = null;
        ContextButton.Focus();
    }
}
