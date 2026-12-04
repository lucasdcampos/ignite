using Ignite.Core.Consoles;
using Ignite.Protocol.Discovery;

namespace Ignite.App.Ui;

internal enum ConsoleAction
{
    Play,
    WakeAndPlay,
    Waking,
    PlayOverInternet,
    Unavailable,
}

internal enum StatusTone
{
    Ready,
    Resting,
    Working,
    Remote,
    Offline,
}

/// <summary>
/// How a console is described on its card and what its main button does. A paired console found
/// on this network is played directly; any other console PSN lists is played through PSN, which
/// also turns it on (docs/architecture.md#one-list-of-consoles).
/// </summary>
internal sealed record ConsoleStatus(string Label, string? Detail, StatusTone Tone, ConsoleAction Action)
{
    public static ConsoleStatus For(PlayableConsole console, bool waking)
    {
        if (waking)
            return new ConsoleStatus("Turning on...", "This can take up to a minute.", StatusTone.Working, ConsoleAction.Waking);

        var local = console.Local;
        if (console.Paired && local!.Address is not null)
        {
            switch (local.State)
            {
                case ConsoleState.Ready:
                    return new ConsoleStatus("Ready to play", local.RunningApp, StatusTone.Ready, ConsoleAction.Play);
                case ConsoleState.Standby:
                    return new ConsoleStatus("In rest mode", "Ignite will turn it on for you.", StatusTone.Resting, ConsoleAction.WakeAndPlay);
            }
        }

        if (console.Online is not { } online)
            return Offline;
        if (!online.RemotePlayEnabled)
            return new ConsoleStatus("Remote Play is off", "Turn it on in the PS5's Settings > System > Remote Play.", StatusTone.Offline, ConsoleAction.Unavailable);
        return local?.Address is null ? Away : local.State switch
        {
            ConsoleState.Ready => new ConsoleStatus("Ready to play", local.RunningApp ?? "Connects through PlayStation Network.", StatusTone.Ready, ConsoleAction.PlayOverInternet),
            ConsoleState.Standby => new ConsoleStatus("In rest mode", "Ignite will turn it on through PlayStation Network.", StatusTone.Resting, ConsoleAction.PlayOverInternet),
            _ => Away,
        };
    }

    private static ConsoleStatus Offline { get; } =
        new("Not found", "Make sure it is plugged in and on the same network.", StatusTone.Offline, ConsoleAction.Unavailable);

    private static ConsoleStatus Away { get; } =
        new("Over the internet", "Not on this network. Ignite connects through PlayStation Network and turns it on if needed.", StatusTone.Remote, ConsoleAction.PlayOverInternet);
}
