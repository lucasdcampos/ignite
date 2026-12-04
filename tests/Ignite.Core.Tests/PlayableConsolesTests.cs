using System.Net;
using Ignite.Core.Consoles;
using Ignite.Core.Internet;
using Ignite.Protocol.Discovery;
using Ignite.Psn;
using Ignite.Psn.RemotePlay;

namespace Ignite.Core.Tests;

public sealed class PlayableConsolesTests
{
    [Fact]
    public void Merge_MatchesPsnConsolesToPairedOnesByName()
    {
        var paired = Entry("C0151BA1C179", "PS5-838", registered: true);
        var online = new PsnConsole("aa", "ps5-838", true);

        var consoles = PlayableConsoles.Merge([paired], [online]);

        var console = Assert.Single(consoles);
        Assert.Same(paired, console.Local);
        Assert.Equal(online, console.Online);
        Assert.True(console.Paired);
        Assert.Equal("C0151BA1C179", console.Id);
    }

    [Fact]
    public void Merge_ListsUnpairedConsolesOnlyWhenPsnListsThem()
    {
        var seen = Entry("111111111111", "Bedroom", registered: false);
        var stranger = Entry("222222222222", "Neighbour", registered: false);
        var away = new PsnConsole("bb", "Cabin", true);

        var consoles = PlayableConsoles.Merge([seen, stranger], [new PsnConsole("aa", "Bedroom", true), away]);

        Assert.Equal(["Bedroom", "Cabin"], consoles.Select(c => c.Name));
        Assert.Same(seen, consoles[0].Local);
        Assert.False(consoles[0].Paired);
        Assert.Null(consoles[1].Local);
        Assert.Equal("bb", consoles[1].Id);
    }

    [Fact]
    public void Merge_PrefersThePairedConsoleAndNamesUnnamedOnes()
    {
        var paired = Entry("111111111111", "PS5", registered: true);
        var unpaired = Entry("222222222222", "PS5", registered: false);

        var consoles = PlayableConsoles.Merge([unpaired, paired], [new PsnConsole("aa", "", true), new PsnConsole("bb", "PS5", true)]);

        Assert.Equal(2, consoles.Count);
        Assert.Contains(consoles, c => ReferenceEquals(c.Local, paired) && c.Online!.Duid == "aa");
        Assert.Contains(consoles, c => ReferenceEquals(c.Local, unpaired) && c.Online!.Duid == "bb");
    }

    [Fact]
    public async Task OnlineConsoles_FetchesWhenSignedInAndRefreshesWhenStale()
    {
        var time = new ManualTime();
        var fetches = 0;
        string? signIn = null;
        var online = new OnlineConsoles(_ => Task.FromResult<IReadOnlyList<PsnConsole>>([new PsnConsole($"{++fetches}", "PS5", true)]), () => signIn, time);

        online.Update();
        Assert.Equal(0, fetches);

        signIn = "account";
        online.Update();
        await WaitUntil(() => online.Consoles.Count == 1);
        online.Update();
        time.Advance(OnlineConsoles.RefreshInterval - TimeSpan.FromSeconds(1));
        online.Update();
        Assert.Equal(1, fetches);

        time.Advance(TimeSpan.FromSeconds(2));
        online.Update();
        await WaitUntil(() => online.Consoles[0].Duid == "2");

        signIn = null;
        online.Update();
        Assert.Empty(online.Consoles);
    }

    [Fact]
    public async Task OnlineConsoles_ReportsFailuresAndRetriesLater()
    {
        var time = new ManualTime();
        var fail = true;
        var online = new OnlineConsoles(
            _ => fail ? throw new PsnException("PSN is down") : Task.FromResult<IReadOnlyList<PsnConsole>>([new PsnConsole("aa", "PS5", true)]),
            () => "account",
            time);

        online.Update();
        await WaitUntil(() => online.Error is not null);
        fail = false;
        online.Update();
        Assert.NotNull(online.Error);

        time.Advance(OnlineConsoles.RetryInterval);
        online.Update();
        await WaitUntil(() => online.Consoles.Count == 1);
        Assert.Null(online.Error);
    }

    private static ConsoleEntry Entry(string hostId, string name, bool registered) =>
        new(hostId, name, IPAddress.Loopback, ConsoleState.Ready, registered, null);

    private static async Task WaitUntil(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
