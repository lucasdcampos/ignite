using System.Net;
using Ignite.App.Ui;
using Ignite.Core.Consoles;
using Ignite.Core.Settings;
using Ignite.Core.Storage;
using Ignite.Protocol;
using Ignite.Protocol.Discovery;
using Ignite.Psn.RemotePlay;

namespace Ignite.App.Tests;

public sealed class LauncherLogicTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "ignite-app-tests-" + Guid.NewGuid().ToString("N"));
    private readonly ManualTime _time = new();

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public void WakeAndPlay_WakesThenLaunchesWhenTheConsoleIsReady()
    {
        var wake = new WakeAndPlay(_time);
        wake.Begin("PS5");

        Assert.Equal(WakeStep.SendWakeup, wake.Update(Entry(ConsoleState.Standby)));
        _time.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(WakeStep.Wait, wake.Update(Entry(ConsoleState.Standby)));
        _time.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(WakeStep.Launch, wake.Update(Entry(ConsoleState.Ready)));
        Assert.Null(wake.HostId);
        Assert.Equal(WakeStep.Wait, wake.Update(Entry(ConsoleState.Ready)));
    }

    [Fact]
    public void WakeAndPlay_ResendsTheWakeupAndGivesUpAfterTheTimeout()
    {
        var wake = new WakeAndPlay(_time);
        wake.Begin("PS5");
        var sent = 0;

        var step = WakeStep.Wait;
        while (step != WakeStep.TimedOut)
        {
            step = wake.Update(Entry(ConsoleState.Standby));
            if (step == WakeStep.SendWakeup)
                sent++;
            _time.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.Equal((int)(WakeAndPlay.Timeout / WakeAndPlay.ResendInterval), sent);
        Assert.Null(wake.HostId);
    }

    [Fact]
    public void WakeAndPlay_WaitsWithoutAnAddressAndStopsWhenCancelled()
    {
        var wake = new WakeAndPlay(_time);
        wake.Begin("PS5");

        Assert.Equal(WakeStep.Wait, wake.Update(null));
        wake.Cancel();
        Assert.Equal(WakeStep.Wait, wake.Update(Entry(ConsoleState.Ready)));
    }

    [Theory]
    [InlineData(ConsoleState.Ready, true, false, "Ready", "Play")]
    [InlineData(ConsoleState.Standby, true, false, "Resting", "WakeAndPlay")]
    [InlineData(ConsoleState.Standby, true, true, "Working", "Waking")]
    [InlineData(ConsoleState.Unknown, true, false, "Offline", "Unavailable")]
    [InlineData(ConsoleState.Ready, false, false, "Offline", "Unavailable")]
    public void ConsoleStatus_PicksTheMainActionOfAPairedConsole(ConsoleState state, bool hasAddress, bool waking, string tone, string action)
    {
        var entry = Entry(state) with { Address = hasAddress ? IPAddress.Loopback : null };
        var status = ConsoleStatus.For(new PlayableConsole(entry.Name, entry, null), waking);

        Assert.Equal(Enum.Parse<StatusTone>(tone), status.Tone);
        Assert.Equal(Enum.Parse<ConsoleAction>(action), status.Action);
    }

    [Theory]
    [InlineData(true, ConsoleState.Ready, "Ready", "Play")]
    [InlineData(true, ConsoleState.Standby, "Resting", "WakeAndPlay")]
    [InlineData(true, ConsoleState.Unknown, "Remote", "PlayOverInternet")]
    [InlineData(false, ConsoleState.Ready, "Ready", "PlayOverInternet")]
    [InlineData(false, ConsoleState.Standby, "Resting", "PlayOverInternet")]
    public void ConsoleStatus_PlaysThroughPsnWhenThePairedPathIsNotThere(bool paired, ConsoleState state, string tone, string action)
    {
        var entry = Entry(state) with { Registered = paired };
        var status = ConsoleStatus.For(new PlayableConsole(entry.Name, entry, new PsnConsole("aa", entry.Name, true)), waking: false);

        Assert.Equal(Enum.Parse<StatusTone>(tone), status.Tone);
        Assert.Equal(Enum.Parse<ConsoleAction>(action), status.Action);
    }

    [Fact]
    public void ConsoleStatus_PlaysAConsoleOnlyPsnListsOverTheInternet()
    {
        var away = ConsoleStatus.For(new PlayableConsole("PS5", null, new PsnConsole("aa", "PS5", true)), waking: false);
        var disabled = ConsoleStatus.For(new PlayableConsole("PS5", null, new PsnConsole("aa", "PS5", false)), waking: false);

        Assert.Equal((StatusTone.Remote, ConsoleAction.PlayOverInternet), (away.Tone, away.Action));
        Assert.Equal((StatusTone.Offline, ConsoleAction.Unavailable), (disabled.Tone, disabled.Action));
        Assert.Equal("Remote Play is off", disabled.Label);
    }

    [Fact]
    public void ConsoleStatus_ShowsTheRunningGame()
    {
        var entry = Entry(ConsoleState.Ready) with { RunningApp = "Astro Bot" };
        Assert.Equal("Astro Bot", ConsoleStatus.For(new PlayableConsole(entry.Name, entry, null), waking: false).Detail);
    }

    [Fact]
    public void SetupFlow_MovesOnFromTheSignInByItselfOnceSignedIn()
    {
        var flow = new SetupFlow();
        // The welcome waits for its button, even for an account that is already signed in.
        flow.Update(signedIn: true);
        flow.Back();
        Assert.Equal(SetupStep.Welcome, flow.Step);

        flow.Next();
        flow.Update(signedIn: false);
        Assert.Equal(SetupStep.SignIn, flow.Step);
        flow.Back();
        Assert.Equal(SetupStep.Welcome, flow.Step);

        flow.Next();
        flow.Update(signedIn: true);
        Assert.Equal(SetupStep.Done, flow.Step);
        flow.Next();
        flow.Back();
        Assert.Equal(SetupStep.Done, flow.Step);
    }

    [Theory]
    [InlineData(new[] { "PS5-838" }, "Found PS5-838 on your PlayStation account.")]
    [InlineData(new[] { "Living Room", "Bedroom" }, "Found Living Room and Bedroom on your PlayStation account.")]
    [InlineData(new[] { "A", "B", "C" }, "Found 3 consoles on your PlayStation account.")]
    public void Setup_NamesTheConsolesPsnFound(string[] names, string expected) =>
        Assert.Equal(expected, SetupScreen.DescribeFound(names));

    [Fact]
    public async Task AppServices_NeedsSetupUntilCompletedOrAlreadyConfigured()
    {
        var paths = new AppPaths(_directory);
        await using (var fresh = new AppServices(paths, new FakeUpdateFeed()))
        {
            Assert.True(fresh.NeedsSetup);
            fresh.Account.Save(PsnAccountId.FromUserId(1));
            Assert.True(fresh.NeedsSetup);
            fresh.Consoles.Save(new StoredConsole("PS5", "PS5", null, "00", "", "", 0));
            Assert.False(fresh.NeedsSetup);
            fresh.Consoles.Remove("PS5");
            fresh.Account.Save(PsnAccountId.FromUserId(1), refreshToken: "refresh");
            Assert.False(fresh.NeedsSetup);
            fresh.Settings.Save(fresh.Settings.Current with { SetupCompleted = true });
        }

        await using var reloaded = new AppServices(paths, new FakeUpdateFeed());
        Assert.False(reloaded.NeedsSetup);
        Assert.Equal(QualityPreset.Balanced, QualityPresets.Match(reloaded.Settings.Current.Quality));
    }

    [Fact]
    public void ManualSearch_ReportsWhatAnsweredAtTheAddress()
    {
        var search = new ManualSearch(_time);
        var relay = IPAddress.Parse("26.50.127.143");
        var found = new ConsoleEntry("PS5", "PS5-838", relay, ConsoleState.Ready, false, null);

        Assert.Equal(ManualSearchState.Idle, search.Update([]).State);
        search.Begin(relay);
        Assert.Equal(ManualSearchState.Searching, search.Update([Entry(ConsoleState.Ready)]).State);
        Assert.Equal((ManualSearchState.Found, found), search.Update([found]));
        Assert.Equal(ManualSearchState.AlreadyPaired, search.Update([found with { Registered = true }]).State);
        Assert.Equal(ManualSearchState.Searching, search.Update([found with { State = ConsoleState.Unknown, Registered = true }]).State);
    }

    [Fact]
    public void ManualSearch_GivesUpWhenNothingAnswers()
    {
        var search = new ManualSearch(_time);
        search.Begin(IPAddress.Parse("26.50.127.143"));

        _time.Advance(ManualSearch.Timeout - TimeSpan.FromSeconds(1));
        Assert.Equal(ManualSearchState.Searching, search.Update([]).State);
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(ManualSearchState.NoAnswer, search.Update([]).State);
    }

    [Fact]
    public void SharingMessage_TellsTheFriendWhichAddressToEnter()
    {
        var message = HomeScreen.SharingMessage("Living Room", [IPAddress.Parse("26.50.127.143"), IPAddress.Parse("100.109.163.35")], 1);

        Assert.Contains("\n26.50.127.143  or  100.109.163.35\n", message);
        Assert.StartsWith("Sharing Living Room. 1 computer is connected.\n", message);
    }

    [Fact]
    public void SharingMessage_AsksForAVpnWhenThisComputerIsOnlyOnTheHomeNetwork()
    {
        var message = HomeScreen.SharingMessage("Living Room", [], 0);

        Assert.Contains("VPN", message);
        Assert.EndsWith("No one is connected yet.", message);
    }

    private static ConsoleEntry Entry(ConsoleState state) =>
        new("PS5", "Living Room", IPAddress.Loopback, state, true, null);

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }
}
