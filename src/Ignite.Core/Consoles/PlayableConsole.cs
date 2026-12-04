using Ignite.Psn.RemotePlay;

namespace Ignite.Core.Consoles;

/// <summary>
/// One console the user can play: seen or paired on this network, listed by PSN for the
/// signed-in account, or both (docs/architecture.md#one-list-of-consoles).
/// </summary>
/// <param name="Local">The console on this network; a paired console is listed even when it is not found.</param>
/// <param name="Online">The console as PSN lists it, playable over the internet without pairing.</param>
public sealed record PlayableConsole(string Name, ConsoleEntry? Local, PsnConsole? Online)
{
    public string Id => Local?.HostId ?? Online!.Duid;

    public bool Paired => Local is { Registered: true };
}

public static class PlayableConsoles
{
    private const string UnnamedConsole = "PS5";

    /// <summary>
    /// Joins the consoles of the local network with those PSN lists. PSN and discovery have no
    /// identifier in common, so a PSN console is matched by name, a paired console first.
    /// Unpaired consoles of the network are listed only when PSN lists them too: without
    /// pairing, they can only be played through PSN.
    /// </summary>
    public static IReadOnlyList<PlayableConsole> Merge(IReadOnlyList<ConsoleEntry> local, IReadOnlyList<PsnConsole> online)
    {
        var consoles = local.Where(e => e.Registered).Select(e => new PlayableConsole(e.Name, e, null)).ToList();
        var unpaired = local.Where(e => !e.Registered).ToList();
        foreach (var psn in online)
        {
            var name = psn.Name.Length > 0 ? psn.Name : UnnamedConsole;
            var paired = consoles.FindIndex(c => c.Online is null && SameName(c.Name, name));
            if (paired >= 0)
            {
                consoles[paired] = consoles[paired] with { Online = psn };
                continue;
            }

            var seen = unpaired.FindIndex(e => SameName(e.Name, name));
            consoles.Add(new PlayableConsole(name, seen >= 0 ? unpaired[seen] : null, psn));
            if (seen >= 0)
                unpaired.RemoveAt(seen);
        }

        return [.. consoles.OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    private static bool SameName(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
