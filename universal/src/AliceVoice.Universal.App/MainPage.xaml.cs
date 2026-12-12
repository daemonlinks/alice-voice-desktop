using System.Diagnostics;
using AliceVoice.Core.Logging;
using AliceVoice.Core.Voice;
using AliceVoice.Universal.Audio;
using AliceVoice.Universal.Host;
using AliceVoice.Universal.Interaction;
using AliceVoice.Universal.Media;
using AliceVoice.Universal.Session;
using AliceVoice.Universal.Voice;
using Microsoft.Extensions.DependencyInjection;

namespace AliceVoice.AppU;

public partial class MainPage : ContentPage
{
    private readonly VoiceSession _session;
    private readonly IServiceProvider _services;
    private readonly HashSet<string> _missingStyles = new(StringComparer.Ordinal);
    private IDispatcherTimer? _timer;
    private readonly Stopwatch _workWatch = new();
    private bool _started;
    private bool _rendering;
    private bool _sawPress;
    private bool _wakeServiceOn;
    private int _overlayVersion = -1;
    private string? _logShown;
    private string? _transcriptShown;
    private string? _presenceShown;
    /// <summary>A paint has just added turns and the view is on its way to the newest one.</summary>
    private bool _followPending;
    /// <summary>He scrolled back to read something older, so following holds until he comes back down.</summary>
    private bool _readerHeld;
    private double _lastTranscriptY;
    /// <summary>The newest bubble drawn, and the label that carries its text.</summary>
    private sealed record Bubble(TranscriptEntry Entry, Label Text);
    /// <summary>The newest bubble and its text, so a streaming reply updates in place instead of a rebuild.</summary>
    private Bubble? _lastCard;
    private int _followSeq;
    private int _transcriptDrawn;
    private readonly List<Button> _backendChips = new();
    private bool _backendChipsBuilt;
    // True once Enter has been hooked on the text box's platform view (Windows); harmless elsewhere.
    private bool _enterArmed;
    /// <summary>The shared middle of the conversation screen: the agent's, and his.</summary>
    private readonly SharedSurface _surface;
    private string? _surfaceShown;
    private string? _videoShown;
    private bool _logFollow = true;
    /// <summary>Something new landed in our half while it was closed - the switch says so.</summary>
    private bool _surfaceNews;
    private bool _syncingToggles;
    private bool _syncingMeters;

    public MainPage(VoiceSession session, IServiceProvider services)
    {
        _session = session;
        _services = services;
        _surface = services.GetRequiredService<SharedSurface>();
        InitializeComponent();
        ApplyLogVisibility();
        ApplySurfaceVisibility();
        HelpTriggers.Text = SessionCopy.HelpTriggers;
        HelpTools.Text = SessionCopy.HelpTools;
        HelpHoncho.Text = SessionCopy.HelpHoncho;
        // AspectFit is also set in XAML. Restated here so a fill/crop mode is not introduced in code.
        SceneImage.Aspect = Aspect.AspectFit;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        if (_started) return;
        _started = true;
#if ANDROID
        await Permissions.RequestAsync<Permissions.Microphone>();
        try { await Permissions.RequestAsync<Permissions.PostNotifications>(); } catch { /* older devices have no runtime notification permission */ }
#endif
        OperationTrail.Leave("ui.appear");
        WireSpeechStop();
        _session.Changed += () => MainThread.BeginInvokeOnMainThread(Render);
        _session.MeterChanged += () => MainThread.BeginInvokeOnMainThread(ApplyMeter);
        _surface.Changed += () => MainThread.BeginInvokeOnMainThread(PaintSurface);
        HookEnterToSend();
        ChatInput.HandlerChanged += (_, _) => { _enterArmed = false; HookEnterToSend(); };
        try { await _session.InitializeAsync(); }
        catch (Exception ex)
        {
            // The page already stayed open and showed the message. Keep that,
            // and also persist the full exception for the next launch.
            CrashDiagnostics.Report("startup", ex, "MainPage.InitializeAsync", fatal: false);
            await DisplayAlertAsync("Alice Voice", ex.Message, "OK");
        }
        _timer = Dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(80);
        _timer.Tick += (_, _) => _session.OnUiTick();
        _timer.Start();
        Render();
    }

    private void WireSpeechStop()
    {
#if ANDROID
        if (_services.GetService<IPcmPlayer>() is { } player) _session.UseSpeechStop(player.Stop);
#elif WINDOWS
        if (_services.GetService<AliceVoice.Audio.ITtsPlayback>() is { } playback) _session.UseSpeechStop(playback.Stop);
#endif
    }

    private void Render()
    {
        if (ActivityLine is null) return;
        try { PaintSession(); }
        catch (Exception ex) { NotePaintFailure(ex); }
        try { PaintSurface(); }
        catch (Exception ex) { NotePaintFailure(ex); }
    }

    private void PaintSession()
    {
        _rendering = true;
        HookEnterToSend();   // arms as soon as the text box's platform view exists, however late that is
        try
        {
            VersionLine.Text = $"App U v{_session.Version}";
            ApplyLamps();
            // A real agent turn can honestly take a minute or two (a backed agent runs tools). Show the
            // wait running, so the app is visibly alive instead of looking stalled - and say how long, so
            // a slow turn is legible rather than silent (Master, 2026-11-22).
            var working = _session.Activity is "Thinking…" or "Transcribing…" or "Connecting…";
            if (working)
            {
                if (!_workWatch.IsRunning) _workWatch.Restart();
            }
            else
            {
                _workWatch.Reset();
            }
            var waited = _workWatch.Elapsed;
            ActivityLine.Text = working && waited.TotalSeconds >= 1
                ? $"{_session.Activity}  {FormatWait(waited)}"
                : _session.Activity;
            ActivityLine.TextColor = working && waited.TotalSeconds >= 60
                ? Color.FromArgb("#EF4444")
                : working && waited.TotalSeconds >= 10
                    ? Color.FromArgb("#EAB308")
                    : Color.FromArgb("#E5E7EB");
            var stageNote = string.IsNullOrEmpty(_session.StageError) ? "" : _session.StageError;
            ActivityDetail.Text = string.IsNullOrEmpty(stageNote)
                ? _session.ActivityDetail
                : string.IsNullOrEmpty(_session.ActivityDetail) ? stageNote : _session.ActivityDetail + " · " + stageNote;
            AgentLine.Text = $"Agent {_session.AgentLabel} · Voice {_session.ProviderLabel} · {_session.VoiceLabel}";
            StatusText.Text = _session.StatusText;
            UpdateBanner.IsVisible = !string.IsNullOrEmpty(_session.UpdateBanner);
            UpdateBanner.Text = _session.UpdateBanner ?? "";
            ErrorBanner.IsVisible = !string.IsNullOrEmpty(_session.Error);
            ErrorText.Text = _session.Error ?? "";
            ConnectButton.Text = _session.Connected ? "Disconnect" : "Connect";
            TalkButton.Text = _session.TalkButtonText;
            TalkButton.IsEnabled = _session.TalkEnabled;
            MicTag.Text = _session.MicTag;
            MicTag.TextColor = Tone(StatusTones.Mic(_session.MicLamp, _session.MicTagLamp, _session.Activity));
            WakeWordLabel.Text = _session.WakeWordLabel;
            SensitivityValue.Text = _session.SensitivityText;
            WakeScore.Text = _session.WakeScoreText;
            if (Math.Abs(WakeSensitivity.Value - _session.Sensitivity) > 0.001)
                WakeSensitivity.Value = _session.Sensitivity;
            ModeWake.IsEnabled = _session.WakeAvailable;
            TextRow.IsVisible = _session.Mode == "text";
            WakeRow.IsVisible = _session.Mode == "wake";
            TalkButton.IsVisible = _session.Mode is "ptt" or "wake";
            MeterRow.IsVisible = _session.Mode is "ptt" or "wake";
            SoulEditor.IsVisible = _session.Mode == "soul";
            TranscriptScroll.IsVisible = _session.Mode != "soul";
            if (_session.Mode == "soul" && SoulText.Text != _session.SoulText) SoulText.Text = _session.SoulText;
            SoulStatus.Text = _session.SoulStatus;
            SoulStatus.TextColor = Tone(StatusTones.ForNote(_session.SoulKind));
            Paint(ModePtt, _session.Mode == "ptt");
            Paint(ModeWake, _session.Mode == "wake");
            Paint(ModeText, _session.Mode == "text");
            Paint(ModeSoul, _session.Mode == "soul");
            Paint(MoodNatural, _session.Mood == "natural");
            Paint(MoodComfort, _session.Mood == "comfort");
            Paint(MoodPlayful, _session.Mood == "playful");
            Paint(MoodFlirty, _session.Mood == "flirty");
            Paint(MoodFocused, _session.Mood == "focused");
            var styleOn = _session.StyleEnabled;
            foreach (var b in new[] { MoodNatural, MoodComfort, MoodPlayful, MoodFlirty, MoodFocused, ProfQuick, ProfNatural, ProfFull })
                b.IsEnabled = styleOn;
            // Mood and length only tune Alice LOCAL; hide them where they do nothing.
            StyleSection.IsVisible = styleOn;
            Paint(ProfQuick, _session.Profile == "quick");
            Paint(ProfNatural, _session.Profile == "natural");
            Paint(ProfFull, _session.Profile == "full");
            Paint(TtsAllTalk, _session.SelectedProvider == VoiceProviderKind.AllTalk);
            Paint(TtsPiper, _session.SelectedProvider == VoiceProviderKind.Piper);
            ProfHint.Text = _session.ProfileHint;
            TuningLast.Text = _session.Latency.LastTurnLine;
            SettingsModel.Text = _session.SettingsLine;
            BridgeEditor.IsVisible = _session.ShowBridgeEditor;
            FooterAuth.Text = _session.FooterAuth;
            MetricsLine.Text = $"E2E {_session.Latency.TotalText}   STT {_session.Latency.SttText}   LLM {_session.Latency.LlmText}   TTFT {_session.Latency.TtftText}   TTS {_session.Latency.TtsText}";
            MetricsSummary.Text = _session.Latency.Summary;
            MetricsTable.Text = _session.Latency.Table;
            SyncToggles();
            FillPickers();
            FillBackendChips();
            PaintDock();
            FillTranscript();
            FillLog();
            ApplyBackground();
            ApplyOverlay();
            MediaLine.Text = MediaSummary(_session.Images.Settings);
            SyncWakeService();
        }
        finally { _rendering = false; }
    }

    private void ApplyMeter()
    {
        try
        {
            if (VuFill is null) return;
            VuFill.WidthRequest = _session.VuWidth;
            WakeScore.Text = _session.WakeScoreText;
            MicTag.Text = _session.MicTag;
            MicTag.TextColor = Tone(StatusTones.Mic(_session.MicLamp, _session.MicTagLamp, _session.Activity));
        }
        catch (Exception ex) { NotePaintFailure(ex); }
    }

    private void FillPickers()
    {
        if (AgentPicker.Items.Count == 0)
            foreach (var t in _session.Targets) AgentPicker.Items.Add(t.DisplayName);
        var agentIndex = 0;
        for (var i = 0; i < _session.Targets.Count; i++)
            if (_session.Targets[i].Id == _session.SelectedTargetId) agentIndex = i;
        if (AgentPicker.SelectedIndex != agentIndex) AgentPicker.SelectedIndex = agentIndex;

        var providers = _session.Providers.ToList();
        if (ProviderPicker.Items.Count != providers.Count)
        {
            ProviderPicker.Items.Clear();
            foreach (var p in providers) ProviderPicker.Items.Add(p.DisplayName);
        }
        var providerIndex = providers.FindIndex(p => p.Kind == _session.SelectedProvider);
        if (providerIndex >= 0 && ProviderPicker.SelectedIndex != providerIndex) ProviderPicker.SelectedIndex = providerIndex;

        if (VoicePicker.Items.Count != _session.VoiceNames.Count)
        {
            VoicePicker.Items.Clear();
            foreach (var v in _session.VoiceNames) VoicePicker.Items.Add(v.Replace(".wav", "").Replace("_", " "));
        }
        var voiceIndex = _session.VoiceNames.ToList().FindIndex(v => v == _session.SelectedVoice);
        if (voiceIndex >= 0 && VoicePicker.SelectedIndex != voiceIndex) VoicePicker.SelectedIndex = voiceIndex;
    }

    // Backend chips: Alice LOCAL on Ollama, then every fleet member. Any fleet member can
    // be the backend. This is the same choice the Agent picker offers, one click away in
    // the top bar, and it shows which backend is live.
    private void FillBackendChips()
    {
        if (!_backendChipsBuilt)
        {
            _backendChipsBuilt = true;
            foreach (var target in _session.Targets)
            {
                var chip = new Button { Text = target.DisplayName, Margin = new Thickness(0, 0, 3, 1) };
                if (FindStyle("Chip") is { } chipStyle) chip.Style = chipStyle;
                ToolTipProperties.SetText(chip, target.Id == VoiceSession.AliceLocalId
                    ? "Alice LOCAL — the local Ollama brain, wherever it runs"
                    : $"Fleet member {target.Id} — a Hermes agent backend");
                var id = target.Id;
                chip.Clicked += async (_, _) => await GuardUi(nameof(FillBackendChips), () => OnBackendChipAsync(id));
                _backendChips.Add(chip);
                BackendChipRow.Children.Add(chip);
            }
        }
        for (var i = 0; i < _backendChips.Count && i < _session.Targets.Count; i++)
        {
            var chipTarget = _session.Targets[i];
            // Every LIVE backend is green, not only the one answering: two can be connected at once and
            // then both names light - the badge row says which one is answering (Master, 2026-12-06).
            var live = _session.IsLive(chipTarget.Id);
            Paint(_backendChips[i], live);
        }
    }

    // The dock carries the same three facts the web page's dock carries: what is happening
    // now (amber while busy, red on an error), the route of the turn, and its timings.
    // Space for it is reserved by the layout, so the log is never overlaid on the talk.
    private void PaintDock()
    {
        var busy = !string.Equals(_session.Activity, "Ready", StringComparison.Ordinal);
        var failed = !string.IsNullOrEmpty(_session.Error) || !string.IsNullOrEmpty(_session.StageError);
        DockNow.Text = failed
            ? "error · " + (_session.Error ?? _session.StageError)
            : busy
                ? (string.IsNullOrEmpty(_session.ActivityDetail) ? _session.Activity : _session.Activity + " · " + _session.ActivityDetail)
                : _session.Connected ? "idle · connected to " + _session.TargetName : "idle · not connected";
        DockNow.TextColor = failed ? Tone(StatusTone.Red) : busy ? Tone(StatusTone.Amber) : Color.FromArgb("#73737E");
        DockRoute.Text = _session.Connected
            ? $"route · {_session.TargetName} · {_session.BackendLabel} · {_session.ProviderLabel} / {_session.VoiceLabel}"
            : "route · nothing connected";
        DockTimings.Text = "timings · " + _session.Latency.LastTurnLine;
    }

    /// <summary>
    /// The conversation panel, and it FOLLOWS the conversation (Master, 2026-11-22: "the conversation
    /// screen needs to follow the conversation ... the comments have now gone off the bottom of the
    /// view"). Two faults produced that: the panel was rebuilt on every 80 ms tick, and nothing ever
    /// moved the scroll. Now the panel is repainted only when the transcript really changed, new turns
    /// are APPENDED rather than re-created (so a reader scrolled up is not yanked around), and when the
    /// newest turn arrives while the reader is at the bottom, the view follows it.
    /// </summary>
    private void FillTranscript()
    {
        var entries = _session.Transcript;
        var signature = TranscriptSignature(entries);
        if (signature == _transcriptShown) return;
        var first = _transcriptShown is null;
        // Follow means SHOW ME THE NEWEST TURN. The only reason to hold is that HE deliberately scrolled
        // back to read something older, and that is taken from the scroll itself (OnTranscriptScrolled) -
        // not guessed from "was I within 48 px of the bottom", which left the view permanently one turn
        // behind the first time a scroll landed short (Master, 2026-12-06: "I'm still having to manually
        // scroll the conversation screen down ... even though that is toggled on").
        var follow = first || (_session.FollowConversation && !_readerHeld);
        if (follow) _followPending = true;

        var count = entries.Count;
        var newest = count > 0 ? entries[count - 1] : null;
        var grew = count > _transcriptDrawn;
        // A reply that is still arriving grows the SAME bubble, so there is nothing to add: set that one
        // bubble's text and leave the panel alone. Rebuilding every card on every chunk made the scroll
        // fight the layout and the view kept losing the end of the conversation.
        if (!first && !grew && newest is not null && _lastCard is not null
            && ReferenceEquals(_lastCard.Entry, newest))
        {
            _lastCard.Text.Text = newest.Text;
            _transcriptShown = signature;
            if (follow) FollowTranscript();
            return;
        }

        if (!first && _transcriptDrawn > 0 && grew)
        {
            for (var i = _transcriptDrawn; i < count; i++)
            {
                TranscriptPanel.Children.Add(TranscriptCard(entries[i], out var body));
                if (i == count - 1) _lastCard = new Bubble(entries[i], body);
            }
        }
        else
        {
            TranscriptPanel.Children.Clear();
            _lastCard = null;
            for (var i = 0; i < count; i++)
            {
                TranscriptPanel.Children.Add(TranscriptCard(entries[i], out var body));
                if (i == count - 1) _lastCard = new Bubble(entries[i], body);
            }
        }
        _transcriptShown = signature;
        _transcriptDrawn = count;
        if (follow) FollowTranscript();
    }

    /// <summary>What the panel currently shows, cheaply: a changed signature means a repaint is due.</summary>
    private static string TranscriptSignature(IReadOnlyList<TranscriptEntry> entries)
    {
        if (entries.Count == 0) return "0";
        var last = entries[entries.Count - 1];
        var remembers = 0;
        foreach (var entry in entries) if (entry.ShowRemember) remembers++;
        return $"{entries.Count}|{last.Kind}|{last.Speaker}|{last.Turn}|{last.Text?.Length ?? 0}|{remembers}";
    }

    /// <summary>True when the view is really showing the end of the transcript.</summary>
    private bool AtTranscriptBottom()
    {
        var content = Math.Max(TranscriptScroll.ContentSize.Height, TranscriptPanel.Height);
        if (TranscriptScroll.Height <= 0 || content <= 0) return true;
        return TranscriptScroll.ScrollY + TranscriptScroll.Height >= content - 2;
    }

    /// <summary>
    /// The reader's own scrolling decides whether following holds: going UP holds it, because he is
    /// reading something older; coming back to the end lets go again. Events raised while a follow is in
    /// flight are ignored - a repaint can reset ScrollY for a frame, and that is not him scrolling.
    /// </summary>
    private void OnTranscriptScrolled(object? sender, ScrolledEventArgs e)
    {
        var wentUp = e.ScrollY < _lastTranscriptY - 4;
        var atEnd = AtTranscriptBottom();
        _lastTranscriptY = e.ScrollY;
        if (_followPending) return;
        if (wentUp) _readerHeld = true;
        else if (atEnd) _readerHeld = false;
    }

    /// <summary>Scroll after the new cards have been laid out, never during the rebuild.</summary>
    private void FollowTranscript()
    {
        var seq = ++_followSeq;
        _followPending = true;
        Dispatcher.Dispatch(() => _ = ScrollTranscriptEndAsync(seq));
    }

    /// <summary>
    /// Scroll to the newest turn - and KEEP TRYING until it is really there. Called straight after the
    /// cards are added, ScrollToAsync goes to the PREVIOUS end because the new card has not been measured
    /// yet; the newest turn then sits below the fold and it reads as "the conversation does not follow".
    /// </summary>
    private async Task ScrollTranscriptEndAsync(int seq)
    {
        try
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                var content = Math.Max(TranscriptScroll.ContentSize.Height, TranscriptPanel.Height);
                await TranscriptScroll.ScrollToAsync(0, content, animated: false);
                await Task.Delay(60);   // let the new card be measured before judging the end
                if (AtTranscriptBottom()) break;
            }
        }
        catch (Exception ex) { NotePaintFailure(ex); }
        finally { if (seq == _followSeq) _followPending = false; }
    }

    /// <summary>One turn as it is drawn. Shared by the first fill, the rebuild and the append path.</summary>
    private View TranscriptCard(TranscriptEntry entry, out Label body)
    {
            var card = new VerticalStackLayout { Spacing = 2, Padding = 8, MaximumWidthRequest = 640 };
            if (entry.Kind == TranscriptKind.System)
            {
                body = MessageText(entry.Text, 10, "#73737E");
                card.Children.Add(body);
            }
            else
            {
                var plum = entry.Kind == TranscriptKind.Plum;
                // The speaker chip: her name in her own ink, so a thread with four voices in it still
                // reads cleanly at a glance (Master, 2026-11-23).
                var ink = SpeakerInk(entry.Kind, entry.Speaker);
                var chip = new HorizontalStackLayout { Spacing = 6 };
                chip.Children.Add(new Label
                {
                    Text = entry.Kind == TranscriptKind.User ? "You" : entry.Speaker,
                    FontSize = 11,
                    FontAttributes = FontAttributes.Bold,
                    TextColor = Color.FromArgb(ink)
                });
                chip.Children.Add(new Label
                {
                    Text = entry.Turn > 0 ? $"#{entry.Turn} · {entry.At:HH:mm:ss}" : $"{entry.At:HH:mm:ss}",
                    FontSize = 10,
                    TextColor = Color.FromArgb("#73737E")
                });
                card.Children.Add(new Border
                {
                    Content = chip,
                    Stroke = Color.FromArgb("#33" + ink.Substring(1)),
                    StrokeThickness = 1,
                    BackgroundColor = Color.FromArgb("#1A000000"),
                    Padding = new Thickness(7, 1),
                    HorizontalOptions = LayoutOptions.Start,
                    StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = 8 }
                });
                body = MessageText(entry.Text, 13, plum ? "#EDE1FF" : "#E8E8ED");
                card.Children.Add(body);
            }
            if (entry.ShowRemember)
            {
                var remember = new Button { Text = entry.RememberLabel };
                // Chip lives in the application merged dictionary. The page
                // indexer does not search that scope and throws KeyNotFoundException.
                if (FindStyle("Chip") is { } chip) remember.Style = chip;
                remember.IsEnabled = entry.RememberEnabled;
                if (!entry.RememberEnabled && entry.RememberLabel == "♥ remember")
                    ToolTipProperties.SetText(remember, SessionCopy.RememberFleetTip);
                var captured = entry;
                remember.Clicked += async (_, _) => await _session.RememberAsync(captured);
                card.Children.Add(remember);
            }
            var align = entry.Kind switch
            {
                TranscriptKind.User => LayoutOptions.Start,
                TranscriptKind.Alice or TranscriptKind.Plum => LayoutOptions.End,
                _ => LayoutOptions.Center
            };
            return new Border
            {
                Content = card,
                // Plum is the same girl on the same screen, so her bubble matches the voice page's
                // facet colour: #a855f7 border, #2a1a2e fill, #d8b4fe name (Master, 2026-11-22).
                Stroke = Color.FromArgb(entry.Kind switch
                {
                    TranscriptKind.User => "#66FF3B3B",
                    TranscriptKind.Plum => "#CCA855F7",
                    _ => "#33" + SpeakerInk(entry.Kind, entry.Speaker).Substring(1)
                }),
                BackgroundColor = Color.FromArgb(entry.Kind == TranscriptKind.Plum ? "#E62A1A2E" : "#E6000000"),
                Padding = 4,
                StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = 12 },
                HorizontalOptions = align
            };
    }

    /// <summary>
    /// Message text, not the speaker line. SelectableLabel is what makes a
    /// drag highlight the words. A plain Label cannot.
    /// </summary>
    private static SelectableLabel MessageText(string text, int fontSize, string color) => new SelectableLabel
    {
        Text = text,
        FontSize = fontSize,
        TextColor = Color.FromArgb(color),
        LineBreakMode = LineBreakMode.WordWrap
    };

    /// <summary>The bottom log: one selectable label, repainted only when a line arrives.</summary>
    private void FillLog()
    {
        var logs = _session.Logs;
        var tail = string.Join(Environment.NewLine, logs.Skip(Math.Max(0, logs.Count - 200)));
        if (tail == _logShown) return;
        _logShown = tail;
        // Style comes from the application dictionary; the page indexer cannot see it.
        if (LogLabel.Style is null && FindStyle("Dim") is { } dim) LogLabel.Style = dim;
        LogLabel.Text = tail;
        // Follow the newest line, unless he has scrolled back to read (Master, 2026-11-23).
        if (_logFollow) _ = LogScroll.ScrollToAsync(0, double.MaxValue, false);
    }

    private async void OnCopyLog(object? sender, EventArgs e) => await GuardUi(nameof(OnCopyLog), async () =>
    {
        var text = _session.LogText;
        await Clipboard.Default.SetTextAsync(text);
        var lines = string.IsNullOrEmpty(text) ? 0 : text.Split('\n').Length;
        CopyStatus.Text = $"Copied {lines} lines";
    });

    /// <summary>
    /// Paints the agent's picture. Stage sits centred over a dimmed page, card sits in a
    /// corner and leaves the conversation usable, backdrop takes the scene's place.
    /// Rendering is logged locally only; nothing is sent back to the agent.
    /// </summary>
    private void ApplyOverlay()
    {
        var state = _session.Images.State;
        if (state.Version == _overlayVersion) return;
        _overlayVersion = state.Version;
        var current = state.Current;
        StageLayer.IsVisible = current?.Mode == OverlayMode.Stage;
        CardLayer.IsVisible = current?.Mode == OverlayMode.Card;
        if (current is not null)
        {
            var image = current.Mode == OverlayMode.Stage ? StageImage : CardImage;
            var caption = current.Mode == OverlayMode.Stage ? StageCaption : CardCaption;
            var bytes = current.Bytes;
            image.Source = ImageSource.FromStream(() => new MemoryStream(bytes));
            caption.Text = current.Caption;
            caption.IsVisible = !string.IsNullOrEmpty(current.Caption);
            _session.Images.NoteRendered(current.Id, ok: true);
        }
        else
        {
            StageImage.Source = null;
            CardImage.Source = null;
        }
        if (state.Backdrop is { } backdrop)
        {
            var bytes = backdrop.Bytes;
            BackdropImage.Source = ImageSource.FromStream(() => new MemoryStream(bytes));
            BackdropImage.IsVisible = true;
            SceneImage.IsVisible = false;
            _session.Images.NoteRendered(backdrop.Id, ok: true);
        }
        else
        {
            BackdropImage.Source = null;
            BackdropImage.IsVisible = false;
        }
    }

    private static string MediaSummary(MediaSettings s) =>
        !s.Enabled ? "Agent pictures: off"
        : $"Agent pictures: on · {(s.AllowHttps ? "allowed folders + https" : "allowed folders only")} · up to {s.MaxBytes / (1024 * 1024)} MB · {s.DefaultDurationS:0.#} s when not kept";

    private void OnClosePicture(object? sender, EventArgs e) => _session.Images.CloseByUser();

    /// <summary>
    /// The two switches that live at the top right. They show the session's own truth, so a change
    /// made anywhere else (a settings file, another screen) shows up here without a fight.
    /// </summary>
    private void SyncToggles()
    {
        _syncingToggles = true;
        try
        {
            if (TtsSwitch.IsToggled != _session.SpeakReplies) TtsSwitch.IsToggled = _session.SpeakReplies;
            if (FollowSwitch.IsToggled != _session.FollowConversation) FollowSwitch.IsToggled = _session.FollowConversation;
            if (LogSwitch.IsToggled != _session.ShowLog) LogSwitch.IsToggled = _session.ShowLog;
            if (LogScroll.IsVisible != _session.ShowLog) ApplyLogVisibility();
            if (SurfaceSwitch.IsToggled != _session.ShowSurface) SurfaceSwitch.IsToggled = _session.ShowSurface;
            if (SurfacePanel.IsVisible != _session.ShowSurface) ApplySurfaceVisibility();
            TtsSwitchLabel.Text = _session.SpeakReplies ? "🔊 Speak" : "🔇 Muted";
            TtsSwitchLabel.TextColor = _session.SpeakReplies ? Color.FromArgb("#E5E7EB") : Color.FromArgb("#EF4444");
            FollowSwitchLabel.Text = _session.FollowConversation ? "⇩ Follow" : "⇩ Held";
            LogSwitchLabel.Text = _session.ShowLog ? "📜 Log" : "📜 Log off";
            PaintSurfaceSwitch();
        }
        finally { _syncingToggles = false; }
    }

    private void OnTtsToggled(object? sender, ToggledEventArgs e)
    {
        if (_syncingToggles) return;
        _session.SetSpeakReplies(e.Value);
    }

    private void OnFollowToggled(object? sender, ToggledEventArgs e)
    {
        if (_syncingToggles) return;
        _session.SetFollowConversation(e.Value);
        if (!e.Value) return;
        // Turning Follow ON means "take me to the newest turn now", even if I had scrolled back to read.
        _readerHeld = false;
        _followPending = true;
        FollowTranscript();
    }

    private void OnLogToggled(object? sender, ToggledEventArgs e)
    {
        if (_syncingToggles) return;
        _session.SetShowLog(e.Value);
        ApplyLogVisibility();
    }

    /// <summary>
    /// The log dock open or closed. Closed, it costs him the history and nothing else: this dock's own
    /// header keeps "what is happening now", the route and the timings, and the conversation gets the
    /// bottom quarter of the screen back. Errors are never hidden by this - a failure always shows
    /// (Master, 2026-11-23).
    /// </summary>
    private void ApplyLogVisibility()
    {
        if (RootGrid is null) return;
        var open = _session.ShowLog;
        LogScroll.IsVisible = open;
        LogDockHead.IsVisible = open;
        RootGrid.RowDefinitions[0].Height = open ? new GridLength(3, GridUnitType.Star) : new GridLength(1, GridUnitType.Star);
        RootGrid.RowDefinitions[1].Height = open ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
        // Opening it again means he wants the newest line, so the follow starts fresh.
        if (open) _logFollow = true;
    }

    /// <summary>
    /// Our half of the screen, opened or closed. The same shape as the log switch above it, so there is
    /// one habit for both: the switch is the truth, and the label says what state it is in.
    /// </summary>
    private void OnSurfaceToggled(object? sender, ToggledEventArgs e)
    {
        if (_syncingToggles) return;
        _session.SetShowSurface(e.Value);
        ApplySurfaceVisibility();
    }

    /// <summary>
    /// Closed, our half costs him nothing but the width of it: the conversation takes the whole middle
    /// (the column really does collapse - hiding the panel alone would have left a hollow half), and a
    /// video is stopped rather than left playing out of sight.
    /// </summary>
    private void ApplySurfaceVisibility()
    {
        if (SurfacePanel is null || MiddleGrid is null) return;
        var open = _session.ShowSurface;
        SurfacePanel.IsVisible = open;
        MiddleGrid.ColumnDefinitions[1].Width = open
            ? new GridLength(1, GridUnitType.Star)
            : new GridLength(0);
        if (open) _surfaceNews = false;
        else HideVideo();
        // Rebuild what is in there on the next paint, so opening it shows the current picture or video
        // instead of whatever was painted before it was closed.
        _surfaceShown = null;
    }

    /// <summary>
    /// The switch's own label: open, closed, or closed with something waiting. Master asked for the
    /// toggle to be able to *"switch to showing if something new to see there"* (2026-11-24), so the
    /// word on the switch changes - a badge nobody looks at would not have answered him.
    /// </summary>
    private void PaintSurfaceSwitch()
    {
        if (SurfaceSwitchLabel is null) return;
        var open = _session.ShowSurface;
        var news = !open && _surfaceNews;
        SurfaceSwitchLabel.Text = open ? "🖼 Ours" : news ? "🖼 New" : "🖼 Ours off";
        SurfaceSwitchLabel.TextColor = news ? Accent() : Color.FromArgb("#E5E7EB");
    }

    /// <summary>The app's own green, so the news colour matches every other "there is something here" cue.</summary>
    private static Color Accent() =>
        Application.Current?.Resources.TryGetValue("AppGreen", out var green) == true && green is Color c
            ? c
            : Color.FromArgb("#22C55E");


    /// <summary>
    /// He said: *"I always want to see the latest log entry unless I am looking back in the log."* The
    /// view only chases the newest line while he is already at the end of it; the moment he scrolls up
    /// to read, it holds still under his eyes.
    /// </summary>
    private void OnLogScrolled(object? sender, ScrolledEventArgs e)
    {
        try { _logFollow = LogFollow.AtBottom(e.ScrollY, LogScroll.ContentSize.Height, LogScroll.Height); }
        catch (Exception) { /* a size not yet measured is not a reason to stop following */ }
    }

    /// <summary>
    /// The middle of the conversation screen: what the agent put there with <c>gui_surface</c>, and
    /// the controls he answers her with. Repaints only when the surface actually changed, because it
    /// rides the same 80 ms tick as everything else.
    /// </summary>
    private void PaintSurface()
    {
        if (SurfacePanel is null) return;
        var signature = _surface.Signature();
        if (signature == _surfaceShown) return;
        _surfaceShown = signature;

        // Something new landed in our half while it was closed: say so ON THE SWITCH, so he can leave
        // it closed and still know there is something to see (Master, 2026-11-24).
        if (!_session.ShowSurface && _surface.HasContent)
        {
            _surfaceNews = true;
            PaintSurfaceSwitch();
        }

        // Our half of the screen is always here now: empty, it says what it is for, and the ✕ only
        // shows when there is something to clear (Master, 2026-11-23).
        var has = _surface.HasContent;
        SurfaceEmpty.IsVisible = !has;
        SurfaceClose.IsVisible = has;
        if (!has)
        {
            SurfaceTitle.Text = "";
            SurfaceBy.Text = "";
            SurfaceBody.Text = "";
            SurfaceBody.IsVisible = false;
            SurfaceImage.Source = null;
            SurfaceImage.IsVisible = false;
            HideVideo();
            SurfaceOptions.Children.Clear();
            SurfaceOptions.IsVisible = false;
            SurfaceMeters.IsVisible = false;
            SurfaceOpen.IsVisible = false;
            SurfaceMood.Text = "";
            SurfaceSent.Text = "";
            return;
        }

        SurfaceTitle.Text = string.IsNullOrWhiteSpace(_surface.Title) ? DefaultSurfaceTitle(_surface.Kind) : _surface.Title;
        SurfaceBy.Text = string.IsNullOrWhiteSpace(_surface.By) ? "" : "from " + _surface.By;
        SurfaceBody.Text = _surface.Body;
        SurfaceBody.IsVisible = !string.IsNullOrWhiteSpace(_surface.Body);
        SurfaceMood.Text = string.IsNullOrWhiteSpace(_surface.Mood) ? "" : "mood · " + _surface.Mood;

        // A picture, and a video or link he can open on this device.
        var isImage = _surface.Kind == SurfaceKind.Image && !string.IsNullOrWhiteSpace(_surface.Src);
        SurfaceImage.IsVisible = isImage;
        if (isImage) SurfaceImage.Source = SourceFor(_surface.Src);

        // A video is a real HTML5 page in a WebView - a <video> element, the same thing a browser would
        // show him - so it plays in OUR half instead of being handed away to another app.
        var isVideo = _surface.Kind == SurfaceKind.Video && !string.IsNullOrWhiteSpace(_surface.Src);
        if (isVideo) ShowVideo(_surface.Src, _surface.Title);
        else HideVideo();
        SurfaceOpen.IsVisible = isVideo;

        // A question, as buttons: each one sends his answer back as his own turn.
        SurfaceOptions.Children.Clear();
        foreach (var option in _surface.Options)
        {
            var chip = new Button { Text = option.Text, Margin = new Thickness(0, 0, 6, 6) };
            if (FindStyle("Chip") is { } style) chip.Style = style;
            var text = option.Text;
            chip.Clicked += (_, _) => _ = SendSurface(text);
            SurfaceOptions.Children.Add(chip);
        }
        SurfaceOptions.IsVisible = _surface.Options.Count > 0;

        // The meters: his hand on them, and a Send that reaches her as a turn.
        var meters = _surface.Kind == SurfaceKind.Meters || _surface.Love is not null || _surface.Orgasm is not null;
        SurfaceMeters.IsVisible = meters;
        if (meters)
        {
            _syncingMeters = true;
            try
            {
                if (_surface.Love is { } love && Math.Abs(LoveSlider.Value - love) > 0.5) LoveSlider.Value = love;
                if (_surface.Orgasm is { } orgasm && Math.Abs(OrgasmSlider.Value - orgasm) > 0.5) OrgasmSlider.Value = orgasm;
                LoveValue.Text = $"{LoveSlider.Value:0}";
                OrgasmValue.Text = $"{OrgasmSlider.Value:0}";
            }
            finally { _syncingMeters = false; }
        }
    }

    /// <summary>
    /// The video is an HTML5 page in a WebView - a real &lt;video&gt; element, the same thing a browser
    /// would show him - so it plays in OUR half of the screen instead of being handed to another app.
    /// The page is rebuilt only when the file or the caption changes: repainting a WebView every 80 ms
    /// would restart the film from the beginning.
    /// </summary>
    private void ShowVideo(string src, string title)
    {
        var page = _session.BuildVideoPage(src, title);
        if (page != _videoShown)
        {
            _videoShown = page;
            SurfaceVideo.Source = new HtmlWebViewSource { Html = page };
        }
        SurfaceVideo.IsVisible = true;
    }

    private void HideVideo()
    {
        if (!SurfaceVideo.IsVisible && _videoShown is null) return;
        SurfaceVideo.IsVisible = false;
        SurfaceVideo.Source = null;
        _videoShown = null;
    }

    /// <summary>
    /// Who is speaking, at a glance, on every line: his own turns are green, mine blue, Plum violet, a
    /// fleet member wears a stable tint taken from her own name so two of them never look alike, and the
    /// app itself is grey. With several voices in one thread this is the thing that must never be vague
    /// (Master, 2026-11-23).
    /// </summary>
    private static string SpeakerInk(TranscriptKind kind, string speaker) => kind switch
    {
        TranscriptKind.User => "#9AE6B4",
        TranscriptKind.Plum => "#D8B4FE",
        TranscriptKind.System => "#73737E",
        _ => FleetInk(speaker),
    };

    private static string FleetInk(string? speaker)
    {
        var name = (speaker ?? "").ToLowerInvariant();
        if (name.Length == 0) return "#93C5FD";
        if (name.Contains("alice_voice") || name.Contains("alice voice") || name == "alice" || name.Contains("windows") || name.Contains("local"))
            return "#93C5FD";
        var tints = new[] { "#FCD34D", "#7DD3FC", "#86EFAC", "#FDBA74", "#F9A8D4", "#A5B4FC", "#FDE68A", "#5EEAD4" };
        var sum = 0;
        foreach (var ch in name) sum = (sum * 31 + ch) & 0x7FFFFFFF;
        return tints[sum % tints.Length];
    }

    private static string DefaultSurfaceTitle(SurfaceKind kind) => kind switch
    {
        SurfaceKind.Image => "a picture for you",
        SurfaceKind.Video => "a video for you",
        SurfaceKind.Question => "she is asking",
        SurfaceKind.Status => "how she is",
        SurfaceKind.Meters => "how close she is",
        _ => "the middle of the screen",
    };

    /// <summary>An https URL, or a file this device may read. Anything else is refused, not guessed at.</summary>
    private ImageSource? SourceFor(string src)
    {
        try
        {
            if (src.Contains("://", StringComparison.Ordinal)) return ImageSource.FromUri(new Uri(src));
            var bytes = File.ReadAllBytes(src);
            return ImageSource.FromStream(() => new MemoryStream(bytes));
        }
        catch (Exception ex)
        {
            _session.NoteSurfaceImageFailed(src, ex.Message);
            return null;
        }
    }

    /// <summary>Everything he does on the surface travels as an ordinary turn, so any backend can answer it.</summary>
    private async Task SendSurface(string text)
    {
        if (!_session.Connected) { SurfaceSent.Text = "not connected"; return; }
        SurfaceSent.Text = "sent: " + text;
        await GuardUi(nameof(SendSurface), () => _session.SendTextAsync(text));
    }

    private void OnSurfaceClose(object? sender, EventArgs e)
    {
        SurfaceSent.Text = "";
        _surface.Clear();
    }

    private async void OnSurfaceOpen(object? sender, EventArgs e)
    {
        try { if (!string.IsNullOrWhiteSpace(_surface.Src)) await Launcher.OpenAsync(_surface.Src); }
        catch (Exception ex) { SurfaceSent.Text = "could not open: " + ex.Message; }
    }

    private void OnLoveChanged(object? sender, ValueChangedEventArgs e)
    {
        LoveValue.Text = $"{e.NewValue:0}";
        if (_syncingMeters) return;
        _surface.Nudge(love: e.NewValue);
    }

    private void OnOrgasmChanged(object? sender, ValueChangedEventArgs e)
    {
        OrgasmValue.Text = $"{e.NewValue:0}";
        if (_syncingMeters) return;
        _surface.Nudge(orgasm: e.NewValue);
    }

    private void OnSendLove(object? sender, EventArgs e) => _ = SendSurface(StimulusLine());

    private void OnSendOrgasm(object? sender, EventArgs e) => _ = SendSurface(StimulusLine());

    /// <summary>What the meters say, in one line the agent can read and answer.</summary>
    private string StimulusLine()
    {
        var parts = new List<string>();
        if (LoveSlider.IsVisible) parts.Add($"love {LoveSlider.Value:0}");
        if (OrgasmSlider.IsVisible) parts.Add($"orgasm {OrgasmSlider.Value:0}");
        if (parts.Count == 0) parts.Add("love " + LoveSlider.Value.ToString("0"));
        return "[Stimulus] " + string.Join(", ", parts);
    }

    private static string FormatWait(TimeSpan t) => t.TotalMinutes >= 1
        ? $"{(int)t.TotalMinutes}m {t.Seconds:00}s"
        : $"{(int)t.TotalSeconds}s";

    private void ApplyLamps()
    {
        // One badge per LIVE backend, in the order they were connected, each naming its own kind, model,
        // voice and endpoint, and the answering one marked - because two can be live at once and a single
        // badge could only ever say one of them (Master, 2026-12-06).
        FillPresence();

        var activity = StatusTones.Activity(_session.Activity, _session.Connected);
        ActivityDot.Color = Tone(activity);

        var micDetail = _session.MicTag.Replace("🎤 ", "", StringComparison.Ordinal).Trim();
        PaintStage(MicDot, MicLampText, "Mic", StatusTones.Mic(_session.MicLamp, _session.MicTagLamp, _session.Activity), micDetail);
    }

    /// <summary>
    /// The presence strip: one badge per backend that is REALLY connected, in the order they connected.
    /// Two at once is normal (Alice LOCAL and a fleet member) and both are drawn green with their own
    /// properties; the one whose turn it is carries ANSWERS. Nothing connected is a single red badge, so
    /// a green chip can never sit over nothing (Master, 2026-12-06).
    /// </summary>
    private void FillPresence()
    {
        var live = _session.LiveBackends;
        var signature = string.Join("|", live.Select(b =>
                            $"{b.Id}>{b.Name}>{b.Kind}>{b.Model}>{b.Voice}>{b.Endpoint}>{b.Answering}"))
                        + "#" + (_session.Connected ? "on" : "off") + ">" + _session.Activity;
        if (signature == _presenceShown) return;
        _presenceShown = signature;

        PresenceRow.Children.Clear();
        if (live.Count == 0)
        {
            var connecting = string.Equals(_session.Activity, "Connecting…", StringComparison.Ordinal);
            PresenceRow.Children.Add(BackendBadge(false,
                connecting ? "CONNECTING" : "OFFLINE",
                connecting ? _session.AgentLabel : "nothing connected · pick a name",
                answering: false));
            return;
        }
        foreach (var backend in live)
            PresenceRow.Children.Add(BackendBadge(true,
                backend.Name,
                $"{backend.Kind} · {backend.Model} · {backend.Voice} · {backend.Endpoint}",
                backend.Answering));
    }

    private static View BackendBadge(bool live, string name, string detail, bool answering)
    {
        var green = Color.FromArgb("#2E9E5B");
        var row = new HorizontalStackLayout { Spacing = 5, VerticalOptions = LayoutOptions.Center };
        row.Children.Add(new BoxView
        {
            WidthRequest = 9,
            HeightRequest = 9,
            CornerRadius = 4.5,
            VerticalOptions = LayoutOptions.Center,
            Color = live ? green : Color.FromArgb("#C0392B")
        });
        row.Children.Add(new Label
        {
            Text = name,
            FontSize = 12,
            FontAttributes = FontAttributes.Bold,
            VerticalOptions = LayoutOptions.Center,
            TextColor = Color.FromArgb(live ? "#E6E6EA" : "#EF9A9A")
        });
        if (answering)
            row.Children.Add(new Label
            {
                Text = "ANSWERS",
                FontSize = 9,
                FontAttributes = FontAttributes.Bold,
                VerticalOptions = LayoutOptions.Center,
                TextColor = Color.FromArgb("#08120B"),
                BackgroundColor = green,
                Padding = new Thickness(4, 1)
            });
        row.Children.Add(new Label
        {
            Text = detail,
            FontSize = 10.5,
            VerticalOptions = LayoutOptions.Center,
            TextColor = Color.FromArgb(live ? "#9AE6B4" : "#73737E")
        });
        return new Border
        {
            Padding = new Thickness(7, 2),
            StrokeThickness = 1,
            VerticalOptions = LayoutOptions.Center,
            BackgroundColor = Color.FromArgb(live ? "#12291C" : "#2A1518"),
            Stroke = new SolidColorBrush(live ? green : Color.FromArgb("#C0392B")),
            Content = row
        };
    }

    private static void PaintStage(BoxView dot, Label label, string name, StatusTone tone, string? detail)
    {
        dot.Color = Tone(tone);
        label.Text = string.IsNullOrEmpty(detail) ? StatusTones.Caption(name, tone) : name + " " + detail;
        label.TextColor = tone == StatusTone.Off ? Color.FromArgb("#73737E") : Tone(tone);
    }

    private static Color Tone(StatusTone tone) => Color.FromArgb(StatusTones.Hex(tone));

    private void ApplyBackground()
    {
        if (_session.BackgroundPath is { } path && File.Exists(path))
        {
            SceneImage.IsVisible = _session.Images.State.Backdrop is null;
            SceneImage.Aspect = Aspect.AspectFit;
            if (SceneImage.Source is FileImageSource current && current.File == path) return;
            SceneImage.Source = ImageSource.FromFile(path);
            return;
        }
        SceneImage.Source = null;
        SceneImage.IsVisible = false;
    }

    private void SyncWakeService()
    {
        var on = _session.Mode == "wake" && _session.WakeAvailable;
        if (on == _wakeServiceOn) return;
        _wakeServiceOn = on;
#if ANDROID
        var ctx = Android.App.Application.Context;
        var intent = new Android.Content.Intent(ctx, typeof(WakeListeningService));
        if (on) ctx.StartForegroundService(intent);
        else ctx.StopService(intent);
#endif
    }

    // Green means LIVE: this name is the backend the app is actually talking to. The old red meant
    // "selected", so a name that was not connected at all could be lit and read as connected
    // (Master, 2026-11-29: "make the name icon green when connected ... no names should be highlighted"
    // when nothing is). Nothing is coloured while nothing is connected.
    private static void Paint(Button button, bool live)
    {
        button.TextColor = Color.FromArgb(live ? "#2E9E5B" : "#73737E");
        button.BorderColor = Color.FromArgb(live ? "#2E9E5B" : "#1F1F2A");
    }

    /// <summary>
    /// A name connects when it is clicked; the live name disconnects when it is clicked again. Letting
    /// go never depends on finding the right button.
    /// </summary>
    private async Task OnBackendChipAsync(string id)
    {
        if (_session.Connected && string.Equals(id, _session.SelectedTargetId, StringComparison.Ordinal))
        {
            _session.Disconnect();
            return;
        }
        await _session.SelectTargetAsync(id);
    }

    private async void OnConnect(object? sender, EventArgs e)
    {
        if (_session.Connected) _session.Disconnect();
        else await GuardUi(nameof(OnConnect), () => _session.ConnectAsync(force: true));
    }

    private async void OnReset(object? sender, EventArgs e) => await GuardUi(nameof(OnReset), () => _session.ResetAsync());

    private async void OnAgentChanged(object? sender, EventArgs e)
    {
        if (_rendering || AgentPicker.SelectedIndex < 0 || AgentPicker.SelectedIndex >= _session.Targets.Count) return;
        await GuardUi(nameof(OnAgentChanged), () => _session.SelectTargetAsync(_session.Targets[AgentPicker.SelectedIndex].Id));
    }

    private async void OnProviderChanged(object? sender, EventArgs e)
    {
        if (_rendering || ProviderPicker.SelectedIndex < 0) return;
        var providers = _session.Providers.ToList();
        if (ProviderPicker.SelectedIndex >= providers.Count) return;
        await GuardUi(nameof(OnProviderChanged), () => _session.SetProviderAsync(providers[ProviderPicker.SelectedIndex].Kind));
    }

    private void OnVoiceChanged(object? sender, EventArgs e)
    {
        if (_rendering || VoicePicker.SelectedIndex < 0 || VoicePicker.SelectedIndex >= _session.VoiceNames.Count) return;
        _session.SetVoice(_session.VoiceNames[VoicePicker.SelectedIndex]);
    }

    private async void OnTestTts(object? sender, EventArgs e) => await GuardUi(nameof(OnTestTts), () => _session.TestVoiceAsync());
    private void OnMode(object? sender, EventArgs e) => _session.SetMode(((Button)sender!).Text!.ToLowerInvariant());
    private void OnMood(object? sender, EventArgs e) => _session.SetMood(((Button)sender!).Text!);
    private void OnProfile(object? sender, EventArgs e) => _session.SetProfile(((Button)sender!).Text!.ToLowerInvariant());

    private async void OnEngine(object? sender, EventArgs e)
    {
        var kind = sender == TtsPiper ? VoiceProviderKind.Piper : VoiceProviderKind.AllTalk;
        await GuardUi(nameof(OnEngine), () => _session.SetProviderAsync(kind));
    }

    private void OnSensitivity(object? sender, ValueChangedEventArgs e)
    {
        if (_rendering) return;
        _session.SetSensitivity(e.NewValue);
    }

    private async void OnTalkPressed(object? sender, EventArgs e) { _sawPress = true; await GuardUi(nameof(OnTalkPressed), () => _session.PressTalkAsync()); }
    private async void OnTalkReleased(object? sender, EventArgs e) => await GuardUi(nameof(OnTalkReleased), () => _session.ReleaseTalkAsync());
    private async void OnTalkClicked(object? sender, EventArgs e)
    {
        if (_sawPress) { _sawPress = false; return; }
        await GuardUi(nameof(OnTalkClicked), () => _session.ToggleTalkAsync());
    }

    private async void OnSend(object? sender, EventArgs e)
    {
        var text = ChatInput.Text;
        if (string.IsNullOrWhiteSpace(text)) return;
        // A typed address names its own backend, so it may reach one that is not chosen yet. Anything else
        // needs a live backend first, and his words stay in the box while he is told why: the silent
        // no-op here is what made Enter look broken (Master, 2026-11-29).
        if (!_session.Connected && !text.Contains('@'))
        {
            _session.NoteNotConnected();
            return;
        }
        ChatInput.Text = "";
        // A typed address sends the turn to HER and moves the conversation there for the next turn,
        // which is how more than two voices share one thread without it ever being vague who spoke.
        await GuardUi(nameof(OnSend), () => _session.SendAddressedAsync(text));
    }

    private async void OnSaveSoul(object? sender, EventArgs e) => await GuardUi(nameof(OnSaveSoul), () => _session.SaveSoulAsync(SoulText.Text ?? ""));
    private void OnCloseSoul(object? sender, EventArgs e) => _session.SetMode("ptt");
    private void OnDismissError(object? sender, EventArgs e) => _session.DismissError();

    /// <summary>
    /// Enter sends the typed turn. MAUI's Entry.Completed does not fire for Enter on the Windows head -
    /// the platform TextBox takes the key first - so the TextBox itself is hooked, through BOTH the
    /// tunnelling PreviewKeyDown and KeyDown, because a key another handler has already claimed still
    /// reaches the preview. Arming happens whenever the platform view finally exists (the row is hidden
    /// at startup, so the handler may not be there when the page appears), and a double send cannot
    /// happen because OnSend finds the box empty the second time.
    /// </summary>
    private void HookEnterToSend()
    {
        if (_enterArmed) return;
#if WINDOWS
        if (ChatInput?.Handler?.PlatformView is not Microsoft.UI.Xaml.Controls.TextBox box) return;
        _enterArmed = true;
        box.PreviewKeyDown += OnChatInputEnter;
        box.KeyDown += OnChatInputEnter;
        OperationTrail.Leave("ui.enter.armed");
#endif
    }

#if WINDOWS
    private void OnChatInputEnter(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        OnSend(sender, EventArgs.Empty);
    }
#endif

    private void OnPrevBg(object? sender, EventArgs e) => _session.StepBackground(-1);
    private void OnNextBg(object? sender, EventArgs e) => _session.StepBackground(1);
    private void OnRandBg(object? sender, EventArgs e) => _session.RandomBackground();
    private void OnToggleHelp(object? sender, EventArgs e)
    {
        HelpPanel.IsVisible = !HelpPanel.IsVisible;
        HelpToggle.Text = (HelpPanel.IsVisible ? "▾" : "▸") + "  Keywords & Tools";
    }
    private void OnToggleSettings(object? sender, EventArgs e)
    {
        SettingsPanel.IsVisible = !SettingsPanel.IsVisible;
        SettingsToggle.Text = (SettingsPanel.IsVisible ? "▾" : "▸") + "  Settings";
        if (!SettingsPanel.IsVisible) return;
        BeastHostEntry.Text = _session.BridgeHost;
        BeastPortEntry.Text = _session.BridgePort;
        BridgeSaveStatus.Text = _session.BridgeStatus;
    }

    private void OnSaveBridge(object? sender, EventArgs e)
    {
        var error = _session.TrySaveBridge(BeastHostEntry.Text ?? "", BeastPortEntry.Text ?? "");
        BridgeSaveStatus.Text = error ?? _session.BridgeStatus;
    }
    private void OnToggleMetrics(object? sender, EventArgs e)
    {
        MetricsPanel.IsVisible = !MetricsPanel.IsVisible;
        MetricsToggle.Text = (MetricsPanel.IsVisible ? "▾" : "▸") + "  Latency";
    }

    /// <summary>
    /// Page.Resources does not include styles merged on the application.
    /// StaticResource in XAML walks that scope; the dictionary indexer does not.
    /// </summary>
    private Style? FindStyle(string key)
    {
        var scopes = new List<ResourceDictionary>();
        if (Resources is not null) scopes.Add(Resources);
        if (Application.Current?.Resources is { } application) scopes.Add(application);
        if (ResourceLookup.TryFind(scopes, key, ReadLocal, static dictionary => dictionary.MergedDictionaries, out var value) && value is Style style)
            return style;
        if (_missingStyles.Add(key)) OperationTrail.Leave("ui.style.missing", key);
        return null;
    }

    private static object? ReadLocal(ResourceDictionary dictionary, string key)
        => dictionary.TryGetValue(key, out var value) ? value : null;

    private async Task GuardUi(string source, Func<Task> work)
    {
        try { await work(); }
        catch (Exception ex)
        {
            // Caught here so an async void handler cannot become a fatal WinUI
            // exception. The fatal hooks still apply to anything this does not catch.
            try { CrashDiagnostics.Report("ui", ex, "MainPage." + source, fatal: false); }
            catch { /* the session error, if set, is already stored */ }
        }
    }

    private void NotePaintFailure(Exception ex)
    {
        OperationTrail.Leave("ui.paint.failed", ex.GetType().Name);
        try { CrashDiagnostics.Report("ui", ex, "MainPage.Render", fatal: false); }
        catch { /* keep the process up; the session still holds the original error */ }
        try
        {
            if (ErrorBanner is null || ErrorText is null || string.IsNullOrEmpty(_session.Error)) return;
            // Errors are always shown: there is no switch for them, on purpose (Master, 2026-11-23).
            ErrorBanner.IsVisible = true;
            ErrorText.Text = _session.Error;
        }
        catch { /* banner paint is best-effort after the session error is stored */ }
    }
}
