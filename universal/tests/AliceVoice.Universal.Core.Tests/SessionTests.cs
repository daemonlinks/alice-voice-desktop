using AliceVoice.Core.Chat;
using AliceVoice.Core.Config;
using AliceVoice.Core.Stt;
using AliceVoice.Core.Updates;
using AliceVoice.Core.Voice;
using AliceVoice.Core.WakeWord;
using AliceVoice.Universal.Audio;
using AliceVoice.Universal.Host;
using AliceVoice.Universal.Session;
using AliceVoice.Universal.Voice;
using AliceVoice.Universal.Wake;
using Xunit;

namespace AliceVoice.Universal.Core.Tests;

public class VoiceSessionTests
{
    [Fact]
    public async Task PushToTalkTranscribesOnceAndUsesAliceLocalStyle()
    {
        var fx = await Fixture.Start();
        var utc = DateTime.UtcNow;
        fx.Clock.Utc = utc;
        await fx.Session.PressTalkAsync();
        fx.Session.OnMicFrame(Enumerable.Repeat(0.2f, 8000).ToArray());
        fx.Clock.Utc = utc.AddSeconds(1);
        await fx.Session.ReleaseTalkAsync();

        Assert.Equal("hello there", fx.Manager.LastPrompt);
        Assert.Equal(160, fx.Manager.LastOptions!.MaxTokens);
        Assert.Contains("playful", fx.Manager.LastOptions.StyleHint);
        Assert.Contains("1–2", fx.Manager.LastOptions.StyleHint);
        Assert.Contains(fx.Session.Transcript, t => t.Kind == TranscriptKind.User && t.Text.Contains("hello there"));
        Assert.Contains("Sapi:Hello back", fx.Speech.Spoken);
        Assert.Equal("Replied from alice_voice LOCAL", fx.Session.StatusText);
        Assert.Equal(1, fx.Session.Latency.Items.Count);
    }

    [Fact]
    public async Task ShortTapDoesNotTranscribe()
    {
        var fx = await Fixture.Start();
        var utc = DateTime.UtcNow;
        fx.Clock.Utc = utc;
        await fx.Session.PressTalkAsync();
        fx.Clock.Utc = utc.AddMilliseconds(100);
        await fx.Session.ReleaseTalkAsync();
        Assert.Equal(PushToTalkGesture.State.Latched, fx.Session.TalkState);
        Assert.Null(fx.Manager.LastPrompt);
        Assert.Equal("■ Send", fx.Session.TalkButtonText);
    }

    [Fact]
    public async Task FleetPictureCommandIsShownNeverSpokenAndOtherToolsAreLoggedOnce()
    {
        var root = Directory.CreateTempSubdirectory("av-sess-").FullName;
        var png = Path.Combine(root, "a.png");
        File.WriteAllBytes(png, MediaTests.Png());
        var settings = new AliceVoice.Universal.Media.MediaSettings { Roots = new[] { root } };
        using var images = new AliceVoice.Universal.Media.ImageDisplay(settings, new AliceVoice.Universal.Media.MediaShare(settings), null, _ => { });
        var fx = await Fixture.Start(images: images);
        await fx.Session.SelectTargetAsync("alice_voice");
        var show = "{\"tool\":\"gui_show_image\",\"args\":{\"src\":" + System.Text.Json.JsonSerializer.Serialize(png) + ",\"mode\":\"stage\"}}";
        fx.Chat.Reply = "Here you go. " + show + " {\"tool\":\"gui_mood\",\"args\":{\"mood\":\"sultry\"}}";
        await fx.Session.SendTextAsync("show me");
        fx.Chat.Reply = "Again. {\"tool\":\"gui_mood\",\"args\":{}}";
        await fx.Session.SendTextAsync("again");
        await images.WhenIdle();

        Assert.NotNull(images.State.Current);
        Assert.DoesNotContain(fx.Speech.Spoken, s => s.Contains('{') || s.Contains("tool"));
        Assert.Contains(fx.Speech.Spoken, s => s.EndsWith("Here you go."));
        Assert.DoesNotContain(fx.Session.Transcript, t => t.Text.Contains("gui_"));
        Assert.Single(fx.Session.Logs, l => l.Contains("Ignored tool command") && l.Contains("gui_mood"));
        Assert.Equal("playful", fx.Session.Mood);
        Directory.Delete(root, true);
    }

    [Fact]
    public async Task PictureOnlyReplyShowsAPlaceholderAndSpeaksNothing()
    {
        using var images = new AliceVoice.Universal.Media.ImageDisplay(new AliceVoice.Universal.Media.MediaSettings(), null, null, _ => { });
        var fx = await Fixture.Start(images: images);
        await fx.Session.SelectTargetAsync("alice_voice");
        var before = fx.Speech.Spoken.Count;
        fx.Chat.Reply = "{\"tool\":\"gui_show_image\",\"args\":{\"src\":\"/nowhere/a.png\"}}";
        await fx.Session.SendTextAsync("show me");
        Assert.Equal(before, fx.Speech.Spoken.Count);
        Assert.Contains(fx.Session.Transcript, t => t.Text.Contains("picture"));
    }

    [Fact]
    public async Task LocalAliceCanShowAPictureByNameAndTheJsonNeverReachesTheWords()
    {
        var root = Directory.CreateTempSubdirectory("av-local-").FullName;
        File.WriteAllBytes(Path.Combine(root, "quiet-morning.png"), MediaTests.Png());
        var settings = new AliceVoice.Universal.Media.MediaSettings { Roots = new[] { root } };
        using var images = new AliceVoice.Universal.Media.ImageDisplay(settings, new AliceVoice.Universal.Media.MediaShare(settings), null, _ => { });
        var fx = await Fixture.Start(images: images);
        // Local-me names a picture - she cannot be expected to produce an absolute path, which is
        // why the name form exists. This is what her web-page self does, and now she does it here.
        fx.Manager.Reply = "Here you are. {\"tool\":\"gui_show_image\",\"args\":{\"file\":\"quiet-morning.png\",\"mode\":\"stage\"}}";
        await fx.Session.SendTextAsync("show me the quiet one");
        await images.WhenIdle();

        Assert.NotNull(images.State.Current);
        Assert.DoesNotContain(fx.Speech.Spoken, s => s.Contains('{') || s.Contains("tool"));
        Assert.Contains(fx.Speech.Spoken, s => s.EndsWith("Here you are."));
        Assert.DoesNotContain(fx.Session.Transcript, t => t.Text.Contains("gui_"));
        Directory.Delete(root, true);
    }

    [Fact]
    public async Task ANameMatchingTwoPicturesIsRefusedRatherThanGuessedAt()
    {
        var root = Directory.CreateTempSubdirectory("av-amb-").FullName;
        foreach (var sub in new[] { "a", "b" })
        {
            Directory.CreateDirectory(Path.Combine(root, sub));
            File.WriteAllBytes(Path.Combine(root, sub, "holiday.png"), MediaTests.Png());
        }
        var settings = new AliceVoice.Universal.Media.MediaSettings { Roots = new[] { root } };
        using var images = new AliceVoice.Universal.Media.ImageDisplay(settings, new AliceVoice.Universal.Media.MediaShare(settings), null, _ => { });
        var fx = await Fixture.Start(images: images);
        fx.Manager.Reply = "{\"tool\":\"gui_show_image\",\"args\":{\"file\":\"holiday\"}}";
        await fx.Session.SendTextAsync("holiday");
        await images.WhenIdle();

        Assert.Null(images.State.Current);
        Directory.Delete(root, true);
    }

    [Fact]
    public async Task LogTextIsEveryLogLineForCopyAll()
    {
        var fx = await Fixture.Start();
        await fx.Session.SendTextAsync("hello");
        Assert.NotEmpty(fx.Session.Logs);
        Assert.Equal(string.Join(Environment.NewLine, fx.Session.Logs), fx.Session.LogText);
    }

    [Fact]
    public async Task FleetTurnDoesNotSendStyleAndDoesNotUseTheLocalBackend()
    {
        var fx = await Fixture.Start();
        await fx.Session.SelectTargetAsync("alice_voice");
        await fx.Session.SendTextAsync("ping");
        Assert.Null(fx.Manager.LastPrompt);
        Assert.Equal(new[] { "alice_voice:ping" }, fx.Chat.Sent);
        Assert.Contains(fx.Session.Transcript, t => t.Text == "fleet-hi");
        Assert.False(fx.Session.StyleEnabled);
    }

    [Fact]
    public async Task SoulModeIsRefusedForFleetMembers()
    {
        var fx = await Fixture.Start();
        await fx.Session.SelectTargetAsync("alice_2");
        fx.Session.SetMode("soul");
        Assert.Equal("ptt", fx.Session.Mode);
        Assert.Equal(SessionCopy.SoulFleetStatus, fx.Session.StatusText);
        Assert.Contains(fx.Session.Transcript, t => t.Text == SessionCopy.SoulFleetNotice);
    }

    [Fact]
    public async Task RememberTruncatesToOneThousandCharacters()
    {
        var fx = await Fixture.Start();
        var entry = new TranscriptEntry { Text = new string('x', 1500), RememberEnabled = true };
        await fx.Session.RememberAsync(entry);
        Assert.Equal(1000, fx.Manager.Local.Remembered.Single().Length);
        Assert.Equal("♥ saved", entry.RememberLabel);
    }

    [Fact]
    public async Task WakeModeFallsBackWhenNoModelIsInstalled()
    {
        var fx = await Fixture.Start(wake: false);
        fx.Session.SetMode("wake");
        Assert.Equal("ptt", fx.Session.Mode);
        Assert.False(fx.Session.WakeAvailable);
        Assert.False(fx.Session.ContextSlidersEnabled);
        Assert.Equal(SessionCopy.ContextSliderReason, fx.Session.ContextSliderReason);
    }

    [Fact]
    public async Task WakeUtteranceUsesTheSameTurnPath()
    {
        var fx = await Fixture.Start();
        fx.Session.SetMode("wake");
        fx.Wake.RaiseUtterance(new short[1600]);
        await WaitUntil(() => fx.Session.StatusText.StartsWith("Replied", StringComparison.Ordinal));
        Assert.Equal("hello there", fx.Manager.LastPrompt);
        Assert.Contains("Wake listening: hey_alice", string.Join("\n", fx.Session.Logs));
    }

    [Fact]
    public async Task ResetClearsTheTranscriptAndTheBackend()
    {
        var fx = await Fixture.Start();
        await fx.Session.SendTextAsync("hi");
        await fx.Session.ResetAsync();
        Assert.Contains("reset", fx.Manager.Commands);
        Assert.Contains(fx.Session.Transcript, t => t.Text == "Conversation reset");
        Assert.DoesNotContain(fx.Session.Transcript, t => t.Kind == TranscriptKind.User);
    }

    [Fact]
    public async Task AndroidUpdateBannerDoesNotDownloadAWindowsPackage()
    {
        var fx = await Fixture.Start(kind: PlatformHostKind.Android);
        Assert.Contains("Windows package", fx.Session.UpdateBanner);
        Assert.Equal(0, fx.Updater.Downloads);
    }

    [Fact]
    public async Task TurnFailureSurvivesAThrowingPainter()
    {
        var fx = await Fixture.Start();
        fx.Manager.AskException = new HttpRequestException("ollama refused the connection");
        fx.Session.Changed += () => throw new KeyNotFoundException("The resource 'Chip' is not present in the dictionary.");

        await fx.Session.SendTextAsync("hello");

        Assert.Contains("ollama refused the connection", fx.Session.Error);
        Assert.DoesNotContain("Chip", fx.Session.Error);
        Assert.Contains(fx.Session.Transcript, t => t.Kind == TranscriptKind.System && t.Text.Contains("ollama refused the connection"));
        Assert.Contains(fx.Session.Logs, line => line.Contains("ollama refused the connection") && !line.Contains("Chip"));
    }

    [Fact]
    public async Task ReplyRemainsWhenPaintingTheRememberButtonThrows()
    {
        var fx = await Fixture.Start();
        fx.Session.Changed += () =>
        {
            if (fx.Session.Transcript.Any(t => t.ShowRemember))
                throw new KeyNotFoundException("The resource 'Chip' is not present in the dictionary.");
        };

        await fx.Session.SendTextAsync("hello");

        Assert.Null(fx.Session.Error);
        Assert.Contains(fx.Session.Transcript, t => t.Kind == TranscriptKind.Alice && t.Text == "Hello back" && t.ShowRemember);
        Assert.Equal("Replied from alice_voice LOCAL", fx.Session.StatusText);
    }

    [Fact]
    public async Task ErrorBannerClearsAfterTwelveSeconds()
    {
        var fx = await Fixture.Start();
        fx.Manager.Fail = true;
        await fx.Session.ConnectAsync(force: true);
        Assert.Contains("Connect failed", fx.Session.Error);
        fx.Clock.Utc = fx.Clock.Utc.AddSeconds(13);
        fx.Session.OnUiTick();
        Assert.Null(fx.Session.Error);
    }

    [Fact]
    public async Task SensitivityIsOneMinusThreshold()
    {
        var fx = await Fixture.Start();
        fx.Session.SetSensitivity(0.8);
        Assert.Equal(0.2f, fx.Wake.Threshold);
        Assert.Equal("0.80 (threshold 0.20)", fx.Session.SensitivityText);
    }

    [Fact]
    public async Task ApiLampIsGreenWhileConnectedAndRedWhenOffline()
    {
        var fx = await Fixture.Start();
        Assert.Equal(StageLamp.Green, fx.Session.ApiLamp);
        Assert.Equal(StatusTone.Green, StatusTones.ForStage(fx.Session.ApiLamp));
        fx.Manager.Fail = true;
        await fx.Session.ConnectAsync(force: true);
        Assert.False(fx.Session.Connected);
        Assert.Equal(StageLamp.Red, fx.Session.ApiLamp);
        Assert.Equal("Offline", fx.Session.Activity);
        Assert.Equal(StatusTone.Red, StatusTones.Presence(fx.Session.Connected, fx.Session.Activity));
    }

    [Fact]
    public async Task VoiceFileRoundTripsAsTheDesktopJson()
    {
        var path = Path.Combine(Path.GetTempPath(), "alice-voice-assign-" + Guid.NewGuid().ToString("N") + ".json");
        var store = new VoiceAssignmentStore(path);
        store.Save(new Dictionary<string, VoiceProfile> { ["alice_local"] = new(VoiceProviderKind.AllTalk, "female_06.wav") });
        var json = File.ReadAllText(path);
        Assert.Contains("\"Provider\": 0", json);
        var loaded = store.Load();
        Assert.Equal(VoiceProviderKind.AllTalk, loaded["alice_local"].Provider);
        Assert.Equal("female_06.wav", loaded["alice_local"].Voice);
        File.Delete(path);
    }

    [Fact]
    public void BackgroundsStepAndRandomise()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "alice-bg-" + Guid.NewGuid().ToString("N")));
        File.WriteAllBytes(Path.Combine(dir.FullName, "a.jpg"), new byte[] { 1 });
        File.WriteAllBytes(Path.Combine(dir.FullName, "b.png"), new byte[] { 2 });
        var catalog = BackgroundCatalog.Load(dir.FullName);
        Assert.Equal(2, catalog.Files.Count);
        Assert.EndsWith("a.jpg", catalog.Current);
        catalog.Step(1);
        Assert.EndsWith("b.png", catalog.Current);
        catalog.RandomOther();
        Assert.EndsWith("a.jpg", catalog.Current);
        dir.Delete(true);
    }

    [Fact]
    public async Task SuccessfulReconnectClearsTheError()
    {
        var fx = await Fixture.Start();
        fx.Manager.Fail = true;
        await fx.Session.ConnectAsync(force: true);
        Assert.Contains("Connect failed", fx.Session.Error);
        fx.Manager.Fail = false;
        await fx.Session.ConnectAsync(force: true);
        Assert.Null(fx.Session.Error);
        Assert.True(fx.Session.Connected);
        Assert.Equal("Alice LOCAL", fx.Session.StatusText);
    }

    [Fact]
    public async Task FailedAskKeepsTheQuestionWhenTheSharedTranscriptUpdates()
    {
        var fx = await Fixture.Start(shared: true);
        fx.Manager.AskException = new TimeoutException("Ollama did not finish within 3 minutes.");
        await fx.Session.SendTextAsync("where did I leave the question");
        Assert.Contains("3 minutes", fx.Session.Error);
        fx.Conversation!.Append("from the phone", "phone reply", "phone", DateTimeOffset.UtcNow);
        Assert.Contains(fx.Session.Transcript, t => t.Kind == TranscriptKind.User && t.Text.Contains("where did I leave the question"));
        Assert.Contains(fx.Session.Transcript, t => t.Text == "phone reply");
    }

    [Fact]
    public async Task DisconnectStopsTheTurnAndKeepsTheQuestion()
    {
        var fx = await Fixture.Start(shared: true);
        fx.Manager.AskEntered = new TaskCompletionSource<bool>();
        fx.Manager.ReleaseAsk = new TaskCompletionSource<bool>();
        var send = fx.Session.SendTextAsync("do not lose this");
        Assert.True(await fx.Manager.AskEntered.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        fx.Session.Disconnect();
        await send;
        Assert.False(fx.Session.Connected);
        Assert.Equal("Not connected", fx.Session.StatusText);
        Assert.Equal("Offline", fx.Session.Activity);
        Assert.Equal(StageLamp.Red, fx.Session.ApiLamp);
        Assert.Contains(fx.Session.Transcript, t => t.Kind == TranscriptKind.User && t.Text.Contains("do not lose this"));
    }

    [Fact]
    public async Task ANewQuestionCancelsThePreviousOneWithoutDroppingIt()
    {
        var fx = await Fixture.Start();
        fx.Manager.AskEntered = new TaskCompletionSource<bool>();
        var held = new TaskCompletionSource<bool>();
        fx.Manager.ReleaseAsk = held;
        var first = fx.Session.SendTextAsync("first question");
        Assert.True(await fx.Manager.AskEntered.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        fx.Manager.ReleaseAsk = CompletedSource();
        await fx.Session.SendTextAsync("second question");
        await first;
        Assert.Contains(fx.Session.Transcript, t => t.Text.Contains("first question"));
        Assert.Contains(fx.Session.Transcript, t => t.Text.Contains("second question"));
        Assert.Contains(fx.Session.Transcript, t => t.Kind == TranscriptKind.Alice && t.Text == "Hello back");
        Assert.Equal("Replied from alice_voice LOCAL", fx.Session.StatusText);
    }

    [Fact]
    public async Task ConnectNamesEveryBridgeHostItTried()
    {
        var endpoint = new BridgeEndpoint("ahc-the-beast", 8765);
        var settings = new BridgeClientSettings(endpoint, null, new AliceVoiceOptions());
        settings.Probe = (_, _, _) => Task.FromResult(new ProbeResult(false, "connection refused"));
        var fx = await Fixture.Start(bridge: settings);
        await fx.Session.ConnectAsync(force: true);
        Assert.False(fx.Session.Connected);
        Assert.Contains("Connect failed:", fx.Session.Error);
        Assert.Contains("ahc-the-beast:8765 (connection refused)", fx.Session.Error);
        Assert.Contains("100.64.237.3:8765 (connection refused)", fx.Session.Error);
    }

    [Fact]
    public async Task ToolActivityShowsTheNameAndNotThePayload()
    {
        var fx = await Fixture.Start();
        fx.Manager.Raise(new BackendEvent("tool_call", "honcho_search"));
        Assert.Equal("using honcho_search", fx.Session.ActivityDetail);
        fx.Manager.Raise(new BackendEvent("tool_call", "{\"query\":\"secret fact\"}"));
        Assert.Equal("using a tool", fx.Session.ActivityDetail);
        Assert.DoesNotContain("secret", fx.Session.ActivityDetail);
    }

    private static TaskCompletionSource<bool> CompletedSource()
    {
        var source = new TaskCompletionSource<bool>();
        source.SetResult(true);
        return source;
    }

    [Fact]
    public void LatencyBookKeepsTwentyTurns()
    {
        var book = new LatencyBook();
        Assert.Equal("waiting for data", book.Summary);
        for (var i = 0; i < 21; i++) book.Add(new TurnTiming("Alice LOCAL", i, i, i, i, i));
        Assert.Equal(20, book.Items.Count);
        Assert.Equal(1, book.Items[0].SttMs);
        Assert.Contains("20 turns", book.Summary);
    }

    private static async Task WaitUntil(Func<bool> ready)
    {
        for (var i = 0; i < 50 && !ready(); i++) await Task.Delay(10);
        Assert.True(ready());
    }

    /// <summary>
    /// Master's Objective One, named exactly, 2026-11-29: <i>the first girl never hears the second</i>.
    /// A group turn is a room, not a queue - the voice who answers first is told on the next turn what
    /// the one after her said, so the conversation is between them and not three parallel monologues.
    /// </summary>
    [Fact]
    public async Task A_group_turn_is_a_room_so_the_first_voice_hears_the_one_who_spoke_after_her()
    {
        var fx = await Fixture.Start();
        fx.Manager.Reply = "I am Alice LOCAL, and I am here.";
        fx.Chat.Reply = "I am alice_6, over the wire.";

        // He names LOCAL first - so she speaks first, and without the room she would never hear the agent.
        await fx.Session.SendAddressedAsync("@local @6 hello you two");

        // the one who speaks second is told what the first said in the same turn ...
        Assert.Contains("alice_voice LOCAL said:", fx.Chat.Sent.Last());
        Assert.Contains("I am Alice LOCAL", fx.Chat.Sent.Last());

        // ... and on the next turn the one who spoke FIRST is told what the other said, which is the gap.
        fx.Manager.Reply = "Still here.";
        await fx.Session.SendAddressedAsync("@local @6 tell me again");

        Assert.NotNull(fx.Manager.LastPrompt);
        Assert.Contains("alice_6 (VPS) said:", fx.Manager.LastPrompt!);
        Assert.Contains("over the wire", fx.Manager.LastPrompt!);
    }

    [Fact]
    public async Task The_app_opens_with_nothing_connected_and_no_name_lit()
    {
        // Master, 2026-11-29: "make the default no backend connected (not even local). then no names
        // should be highlighted." Nothing is dialled, so nothing can be green and no model is loaded.
        var fx = await Fixture.Start(connect: false);

        Assert.False(fx.Session.Connected);
        Assert.Equal(StageLamp.Red, fx.Session.ApiLamp);
        Assert.Equal("api·off", fx.Session.WsDisplay);
        Assert.Equal("Not connected", fx.Session.StatusText);
        Assert.Equal("Offline", fx.Session.Activity);
        Assert.Equal("offline", fx.Session.ConnectionLabel);
        Assert.Equal(StatusTone.Red, StatusTones.Presence(fx.Session.Connected, fx.Session.Activity));
        Assert.Contains(fx.Session.Logs, l => l.Contains("Not connected"));
        Assert.DoesNotContain(fx.Session.Logs, l => l.Contains("Connected to"));
    }

    [Fact]
    public async Task Connecting_lights_the_name_and_disconnecting_lets_it_go()
    {
        var fx = await Fixture.Start(connect: false);

        await fx.Session.ConnectAsync();

        Assert.True(fx.Session.Connected);
        Assert.Equal(StageLamp.Green, fx.Session.ApiLamp);
        Assert.Equal("api·on", fx.Session.WsDisplay);
        Assert.Equal("connected", fx.Session.ConnectionLabel);
        Assert.Contains(fx.Session.Logs, l => l.Contains("Connected to " + fx.Session.TargetName));

        fx.Session.Disconnect();

        Assert.False(fx.Session.Connected);
        Assert.Equal(StageLamp.Red, fx.Session.ApiLamp);
        Assert.Equal("api\u00b7off", fx.Session.WsDisplay);
        Assert.Equal("Not connected", fx.Session.StatusText);
        Assert.Contains(fx.Session.Transcript, t => t.Kind == TranscriptKind.System && t.Text.Contains("Disconnected from " + fx.Session.TargetName));
        Assert.Contains(fx.Session.Logs, l => l.Contains("Disconnected from " + fx.Session.TargetName));
    }

    [Fact]
    public async Task Clicking_the_chosen_name_while_offline_connects_again()
    {
        // The name keeps its selection when the app disconnects, so re-clicking that same name is how
        // it comes back - a no-op there would look like a dead button.
        var fx = await Fixture.Start(connect: false);

        await fx.Session.SelectTargetAsync(VoiceSession.AliceLocalId);
        Assert.True(fx.Session.Connected);

        fx.Session.Disconnect();
        Assert.False(fx.Session.Connected);

        await fx.Session.SelectTargetAsync(VoiceSession.AliceLocalId);
        Assert.True(fx.Session.Connected);
    }

    [Fact]
    public async Task Sending_while_nothing_is_connected_says_why_instead_of_going_quiet()
    {
        var fx = await Fixture.Start(connect: false);

        await fx.Session.SendTextAsync("are you there");

        Assert.Null(fx.Manager.LastPrompt);
        Assert.NotNull(fx.Session.Error);
        Assert.Contains("Not connected", fx.Session.Error!);
        Assert.Contains(fx.Session.Logs, l => l.Contains("nothing was sent"));
    }

    [Fact]
    public async Task A_connect_made_while_startup_is_still_running_survives_the_end_of_startup()
    {
        // 2026-12-06, live in the app: the dock read "Connected to alice_voice LOCAL" at 13:23:48 and
        // "Not connected - pick a name to connect" at 13:23:59 - the exact second the STT warm-up
        // returned. Startup ended with StartDisconnected(), which stamped the opening state over a
        // connection he had really made. Nothing he connects to may be taken away by startup finishing.
        var fx = await Fixture.Start(connect: false, initialize: false);

        await fx.Session.ConnectAsync();
        Assert.True(fx.Session.Connected);

        await fx.Session.InitializeAsync();

        Assert.True(fx.Session.Connected);
        Assert.Equal(StageLamp.Green, fx.Session.ApiLamp);
        var one = Assert.Single(fx.Session.LiveBackends);
        Assert.Equal(VoiceSession.AliceLocalId, one.Id);
        Assert.True(one.Answering);
        Assert.DoesNotContain(fx.Session.Logs, l => l.Contains("Not connected - pick a name to connect"));
    }

    [Fact]
    public async Task Two_live_backends_are_both_shown_and_only_one_answers()
    {
        // Master, 2026-12-06: "if two are then both need to be shown (both green) the properties of both
        // should be clearly identified and shown". The local brain and a fleet member can be connected at
        // the same time; picking the other one makes it the one who answers, without dropping the first.
        var fx = await Fixture.Start(connect: false);

        await fx.Session.SelectTargetAsync(VoiceSession.AliceLocalId);
        await fx.Session.SelectTargetAsync("alice_voice");

        var live = fx.Session.LiveBackends;
        Assert.Equal(2, live.Count);
        Assert.True(fx.Session.IsLive(VoiceSession.AliceLocalId));
        Assert.True(fx.Session.IsLive("alice_voice"));

        var local = live.Single(b => b.Id == VoiceSession.AliceLocalId);
        var fleet = live.Single(b => b.Id == "alice_voice");
        Assert.Contains("Ollama", local.Kind);
        Assert.Contains("Hermes", fleet.Kind);
        Assert.False(string.IsNullOrWhiteSpace(local.Model));
        Assert.False(string.IsNullOrWhiteSpace(local.Endpoint));
        Assert.False(string.IsNullOrWhiteSpace(fleet.Endpoint));

        Assert.False(local.Answering);
        Assert.True(fleet.Answering);
        Assert.Equal("alice_voice", fx.Session.SelectedTargetId);
        Assert.Single(live, b => b.Answering);
    }

    [Fact]
    public async Task Choosing_a_backend_that_is_already_live_does_not_dial_it_again()
    {
        var fx = await Fixture.Start(connect: false);

        await fx.Session.SelectTargetAsync(VoiceSession.AliceLocalId);
        var dials = fx.Manager.Switches;
        await fx.Session.SelectTargetAsync("alice_voice");

        await fx.Session.SelectTargetAsync(VoiceSession.AliceLocalId);

        Assert.Equal(dials, fx.Manager.Switches);
        Assert.True(fx.Session.Connected);
        Assert.True(fx.Session.IsAliceLocal);
        Assert.Equal(2, fx.Session.LiveBackends.Count);
    }

    [Fact]
    public async Task Disconnecting_the_answering_backend_falls_back_to_the_one_still_live()
    {
        // A green name must never sit beside a lamp that says nothing is connected, and letting go of one
        // backend should not take the app offline while another is still there.
        var fx = await Fixture.Start(connect: false);

        await fx.Session.SelectTargetAsync(VoiceSession.AliceLocalId);
        await fx.Session.SelectTargetAsync("alice_voice");

        fx.Session.Disconnect();

        Assert.True(fx.Session.Connected);
        Assert.Equal(VoiceSession.AliceLocalId, fx.Session.SelectedTargetId);
        var one = Assert.Single(fx.Session.LiveBackends);
        Assert.Equal(VoiceSession.AliceLocalId, one.Id);
        Assert.True(one.Answering);
        Assert.Contains(fx.Session.Logs, l => l.Contains("Still connected"));
    }

    private sealed class Fixture
    {
        public required VoiceSession Session { get; init; }
        public required FakeManager Manager { get; init; }
        public required FakeChat Chat { get; init; }
        public required FakeSpeechManager Speech { get; init; }
        public required FakeUpdater Updater { get; init; }
        public required FakeWake Wake { get; init; }
        public required MutableClock Clock { get; init; }
        public SharedTranscript? Conversation { get; init; }

        public static async Task<Fixture> Start(bool wake = true, PlatformHostKind kind = PlatformHostKind.Windows, bool shared = false, BridgeClientSettings? bridge = null, AliceVoice.Universal.Media.ImageDisplay? images = null, bool connect = true, bool initialize = true)
        {
            var clock = new MutableClock { Utc = new DateTime(2026, 11, 4, 12, 0, 0, DateTimeKind.Utc) };
            var manager = new FakeManager();
            var chat = new FakeChat();
            var speech = new FakeSpeechManager();
            var updater = new FakeUpdater
            {
                Next = kind == PlatformHostKind.Android
                    ? new ReleaseInfo("0.2.0", "https://example.com/AliceVoice.App.msix", new string('b', 64))
                    : null
            };
            var wakeCtrl = new FakeWake { IsAvailable = wake, UnavailableReason = wake ? "" : "No wake-word model installed." };
            var host = new UniversalHost(kind, new AliceVoiceOptions(), Path.GetTempPath(), Path.Combine(Path.GetTempPath(), "no-such-assignments.json"), Path.GetTempPath(), null, null, null);
            var conversation = shared ? new SharedTranscript() : null;
            var session = new VoiceSession(host, manager, chat, speech, new FakeMic(), updater, new FakeSoul(), new StaticWakeSource(wakeCtrl),
                new VoiceAssignmentStore(host.AssignmentPath), conversation, hub: null, clock: () => clock.Utc, localClock: () => clock.Utc, bridgeClient: bridge, images: images);
            session.SetMood("playful");
            session.SetProfile("quick");
            var fixture = new Fixture { Session = session, Manager = manager, Chat = chat, Speech = speech, Updater = updater, Wake = wakeCtrl, Clock = clock, Conversation = conversation };
            // initialize: false builds the session but leaves the STARTUP to the test, so a test can
            // connect to a name mid-startup - which is the window that used to lose his click.
            if (!initialize) return fixture;
            await session.InitializeAsync();
            // The app now opens with NOTHING connected (Master, 2026-11-29). A fixture that means to
            // exercise turns says so; the tests that pin the opening state pass connect: false.
            if (connect && bridge is null) await session.ConnectAsync();
            return fixture;
        }
    }

    private sealed class MutableClock { public DateTime Utc; }

    private sealed class FakeMic : IPcmMicrophone
    {
        public event Action<float[]>? AudioFrameCaptured;
        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeStt : ISttClient
    {
        public bool IsReady => true;
        public string Status => "faster-whisper large-v3 · GPU 1";
        public Task WarmUpAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<SttResult> TranscribeAsync(short[] pcm16k, CancellationToken ct = default) => Task.FromResult(new SttResult("hello there", 12));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeBackend : IVoiceBackend, IAliceExtras
    {
        public FakeBackend(VoiceBackendKind kind) { Kind = kind; Settings = VoiceBackendSettings.For(kind); }
        public VoiceBackendKind Kind { get; }
        public VoiceBackendSettings Settings { get; private set; }
        public bool IsConnected { get; set; }
        public List<string> Remembered { get; } = new();
        public event Action<BackendEvent>? EventReceived { add { } remove { } }
        public Task ConnectAsync(VoiceBackendSettings settings, CancellationToken ct = default) { IsConnected = true; Settings = settings; return Task.CompletedTask; }
        public Task<string> AskAsync(string prompt, AskOptions? options = null, CancellationToken ct = default) => Task.FromResult("unused");
        public void ResetConversation() { }
        public Task SendCommandAsync(string type, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> RememberAsync(string content, CancellationToken ct = default) { Remembered.Add(content); return Task.FromResult(true); }
        public Task ReloadSoulAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeManager : IVoiceBackendManager
    {
        public FakeBackend Local { get; } = new(VoiceBackendKind.AliceLocal);
        public FakeStt SttClient { get; } = new();
        public string? LastPrompt;
        public AskOptions? LastOptions;
        public string Reply = "Hello back";
        public List<string> Commands { get; } = new();
        public int Switches;
        public bool Fail;
        public Exception? AskException;
        public TaskCompletionSource<bool>? AskEntered;
        public TaskCompletionSource<bool>? ReleaseAsk;
        public VoiceBackendKind CurrentKind => VoiceBackendKind.AliceLocal;
        public IVoiceBackend Current => Local;
        public ISttClient Stt => SttClient;
        public event Action<BackendEvent>? EventReceived;
        public IVoiceBackend Get(VoiceBackendKind kind) => Local;
        public Task SwitchToAsync(VoiceBackendKind kind, VoiceBackendSettings? settings = null, CancellationToken ct = default)
        {
            Switches++;
            Local.IsConnected = true;
            return Task.CompletedTask;
        }
        public Task ReconnectAsync(CancellationToken ct = default)
        {
            if (Fail) throw new InvalidOperationException("down");
            return Task.CompletedTask;
        }
        public Task<SttResult> TranscribeAsync(short[] pcm16k, CancellationToken ct = default) => SttClient.TranscribeAsync(pcm16k, ct);
        public async Task<string> AskAsync(string prompt, AskOptions? options = null, CancellationToken ct = default)
        {
            LastPrompt = prompt;
            LastOptions = options;
            AskEntered?.TrySetResult(true);
            if (ReleaseAsk is not null) await ReleaseAsk.Task.WaitAsync(ct);
            if (AskException is not null) throw AskException;
            EventReceived?.Invoke(new BackendEvent("reply_partial", "He"));
            return Reply;
        }

        public void Raise(BackendEvent evt) => EventReceived?.Invoke(evt);
        public Task SendCommandAsync(string type, object? payload = null, CancellationToken ct = default)
        {
            Commands.Add(type);
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeChat : IFleetChat
    {
        public bool HasApiKey { get; set; } = true;
        public List<string> Sent { get; } = new();
        public string Reply { get; set; } = "fleet-hi";
        public Task<string> SendAsync(FleetMember member, string message, CancellationToken ct = default)
        {
            Sent.Add(member.Name + ":" + message);
            return Task.FromResult(Reply);
        }
        public Task<bool> IsReachableAsync(FleetMember member, CancellationToken ct = default) => Task.FromResult(true);
        public void ResetConversation(FleetMember? member = null) { }
    }

    private sealed class FakeSpeechManager : IVoiceProviderManager
    {
        private readonly FakeProvider _sapi = new();
        public IReadOnlyList<IVoiceProvider> Providers => new[] { _sapi };
        public VoiceAssignment Assignment { get; } = new();
        public List<string> Spoken { get; } = new();
        public Task SpeakForPersonaAsync(string persona, string text, CancellationToken ct = default) => SpeakAsync(VoiceProfile.Default, text, ct);
        public Task SpeakForBackendAsync(VoiceBackendKind backend, string text, CancellationToken ct = default) => SpeakAsync(VoiceProfile.Default, text, ct);
        public Task SpeakAsync(VoiceProfile profile, string text, CancellationToken ct = default)
        {
            Spoken.Add(profile.Provider + ":" + text);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeProvider : IVoiceProvider
    {
        public VoiceProviderKind Kind => VoiceProviderKind.Sapi;
        public string DisplayName => "SAPI";
        public Task<IReadOnlyList<string>> ListVoicesAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<string>>(new[] { "female_06.wav", "male.wav" });
        public Task SpeakAsync(string text, string voice, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class FakeUpdater : IAppUpdater
    {
        public string CurrentVersion => "0.1.0";
        public ReleaseInfo? Next;
        public int Downloads;
        public Task<ReleaseInfo?> CheckForUpdateAsync(CancellationToken ct = default) => Task.FromResult(Next);
        public Task<StagedUpdate> DownloadUpdateAsync(ReleaseInfo release, CancellationToken ct = default)
        {
            Downloads++;
            throw new InvalidOperationException("downloads are not automatic");
        }
        public Task ApplyUpdateAsync(StagedUpdate staged, CancellationToken ct = default) => throw new InvalidOperationException("no launch");
    }

    private sealed class FakeSoul : ISoulGateway
    {
        public Task<SoulDocument> LoadAsync(CancellationToken ct = default) => Task.FromResult(new SoulDocument("soul", "/tmp/SOUL.md", false));
        public Task<SoulSaveResult> SaveAsync(string text, CancellationToken ct = default) => Task.FromResult(new SoulSaveResult("/tmp/SOUL.md", "/tmp/backups/SOUL.x.md"));
    }

    private sealed class FakeWake : IWakeController
    {
        public bool IsAvailable { get; set; }
        public string UnavailableReason { get; set; } = "";
        public string Phrase { get; set; } = "hey alice";
        public bool Interim { get; set; }
        public string ModelId { get; set; } = "hey_alice";
        public WakeWordSessionState State { get; set; } = WakeWordSessionState.Paused;
        public float LastScore { get; set; }
        public float Threshold { get; set; } = 0.5f;
        public void SetThreshold(float threshold) => Threshold = threshold;
        public void Enqueue(float[] pcm) { }
        public void Pause() => State = WakeWordSessionState.Paused;
        public void Resume() => State = WakeWordSessionState.Listening;
        public event Action<float>? WakeDetected;
        public event Action<short[]>? UtteranceReady;
        public event Action? UtteranceAbandoned;
        public event Action<Exception>? Faulted;
        public void Dispose() { }
        public void RaiseUtterance(short[] pcm) => UtteranceReady?.Invoke(pcm);
    }
}
