using Hexa.NET.ImGui;
using Ignite.Core.Internet;
using Ignite.Psn.RemotePlay;

namespace Ignite.App.Ui;

/// <summary>
/// The consoles the PSN account can play over the internet, from any network
/// (docs/architecture.md#internet-connection).
/// </summary>
internal sealed class InternetPanel(InternetConnector connector)
{
    private readonly BackgroundJob _job = new();
    private volatile IReadOnlyList<PsnConsole>? _consoles;

    public event Action<PsnConsole>? PlayRequested;

    public void Draw()
    {
        Widgets.Space(28);
        Widgets.Heading("Over the internet");
        if (!connector.Available)
        {
            Widgets.Muted("Sign in with PSN in Settings to play on your console from another network.");
            return;
        }

        Widgets.Muted("Play from any network on a console where your PSN account is a user. No VPN or open router ports needed.");
        Widgets.Space(6);
        if (_job.Error is { } error && Widgets.Banner("internet-error", Icons.CircleAlert, $"Could not list your consoles: {error}", Theme.Danger, "Dismiss"))
            _job.ClearError();

        if (_job.Busy)
        {
            Widgets.Progress("Looking for your consoles on PSN...");
            return;
        }

        if (_consoles is not { } consoles)
        {
            if (Widgets.Button($"{Icons.Search}  Find my consoles"))
                Refresh();
            return;
        }

        if (consoles.Count == 0)
            Widgets.Muted("PSN lists no PS5 for this account.");
        foreach (var console in consoles)
            DrawRow(console);
        Widgets.Space(6);
        if (Widgets.Button($"{Icons.RotateCw}  Refresh"))
            Refresh();
    }

    private void DrawRow(PsnConsole console)
    {
        ImGui.PushID(console.Duid);
        Widgets.Text(console.Name.Length > 0 ? console.Name : "PS5", Theme.BodySize, bold: true);
        if (console.RemotePlayEnabled)
        {
            ImGui.SameLine();
            if (Widgets.Button($"{Icons.Play}  Play over the internet", ButtonKind.Primary))
                PlayRequested?.Invoke(console);
        }
        else
        {
            Widgets.Muted("Remote Play is off on this console. Turn it on in Settings > System > Remote Play.", Theme.SmallSize);
        }

        ImGui.PopID();
    }

    private void Refresh() => _job.Run(async () => _consoles = await connector.GetConsolesAsync());
}
