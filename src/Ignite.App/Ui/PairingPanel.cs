using System.Net;
using System.Net.Sockets;
using Hexa.NET.ImGui;
using Ignite.Core.Consoles;
using Ignite.Protocol.Discovery;
using Ignite.Protocol.Registration;

namespace Ignite.App.Ui;

/// <summary>Pairs a console found on the network using the PIN it shows (docs/protocol/04-registration.md).</summary>
internal sealed class PairingPanel
{
    private const int PinLength = 8;

    private readonly AppServices _services;
    private readonly BackgroundJob _job = new();
    private readonly ManualSearch _manualSearch = new();
    private string? _selectedHostId;
    private string _pin = "";
    private string _manualAddress = "";
    private bool _showManualAddress;
    private bool _invalidAddress;
    private volatile string? _pairedName;

    public PairingPanel(AppServices services) => _services = services;

    /// <summary>The name of the console paired by this panel, until <see cref="Reset"/>.</summary>
    public string? PairedName => _pairedName;

    public void Reset()
    {
        _pairedName = null;
        _selectedHostId = null;
        _pin = "";
        _job.ClearError();
    }

    public void Draw()
    {
        if (_pairedName is { } name)
        {
            Widgets.Text($"{Icons.CircleCheck}  {name} is paired", Theme.HeadingSize - 2, Theme.Success, bold: true);
            Widgets.Muted("You can play it from the home screen.", Theme.SmallSize);
            Widgets.Space(6);
            if (Widgets.Button($"{Icons.Plus}  Pair another console", ButtonKind.Ghost, small: true))
                Reset();
            return;
        }

        Widgets.NumberedStep(1, "On your PS5, go to Settings › System › Remote Play and turn on Remote Play.");
        Widgets.NumberedStep(2, "Select Pair Device. A code appears on your TV.");
        Widgets.NumberedStep(3, "Pick your console below and type the code.");
        Widgets.Space(14);

        Widgets.Label("Consoles on your network");
        var entries = _services.Browser.Snapshot();
        var candidates = entries.Where(e => !e.Registered && e.Address is not null).ToList();
        DrawCandidates(candidates);
        DrawManualAddress(entries);

        var selected = candidates.FirstOrDefault(e => e.HostId == _selectedHostId && e.State == ConsoleState.Ready);
        if (selected is not null)
            DrawPin(selected);
    }

    private void DrawCandidates(List<ConsoleEntry> candidates)
    {
        if (candidates.Count == 0)
        {
            Widgets.Progress("Looking for your PS5...", Theme.SmallSize);
            Widgets.Text("Make sure it is on (not in rest mode) and on the same network as this computer.", Theme.SmallSize, Theme.TextFaint);
            return;
        }

        var ready = candidates.Where(e => e.State == ConsoleState.Ready).ToList();
        if (_selectedHostId is null && ready.Count == 1)
            _selectedHostId = ready[0].HostId;

        foreach (var entry in candidates)
        {
            var isReady = entry.State == ConsoleState.Ready;
            var detail = isReady ? "Ready to pair" : "In rest mode. Press the PS button on its controller to turn it on.";
            if (Widgets.ListRow(entry.HostId, Icons.Gamepad, entry.Name, detail, entry.HostId == _selectedHostId, isReady))
                _selectedHostId = entry.HostId;
        }
    }

    private void DrawManualAddress(IReadOnlyList<ConsoleEntry> entries)
    {
        Widgets.Space(2);
        if (Widgets.Button(_showManualAddress ? "Hide" : "Can't find your console?", ButtonKind.Ghost, small: true))
            _showManualAddress = !_showManualAddress;
        if (!_showManualAddress)
            return;

        Widgets.Text("Enter its IP address. The PS5 shows it in Settings › Network › Connection Status.", Theme.SmallSize, Theme.TextMuted);
        ImGui.SetNextItemWidth(Theme.Dp(220));
        var submitted = ImGui.InputTextWithHint("##address", "192.168.0.10", ref _manualAddress, 64, ImGuiInputTextFlags.EnterReturnsTrue);
        ImGui.SameLine();
        ImGui.SetCursorPosY(ImGui.GetCursorPosY() + ((ImGui.GetFrameHeight() - Widgets.ButtonHeight()) / 2));
        if (Widgets.Button($"{Icons.Search}  Search") || submitted)
        {
            _invalidAddress = !IPAddress.TryParse(_manualAddress.Trim(), out var address) || address.AddressFamily != AddressFamily.InterNetwork;
            if (!_invalidAddress)
            {
                _services.Browser.AddManualAddress(address!);
                _manualSearch.Begin(address!);
            }
        }

        if (_invalidAddress)
            Widgets.Text($"{Icons.CircleAlert}  Enter an IPv4 address such as 192.168.0.10.", Theme.SmallSize, Theme.Warning);
        else
            DrawManualSearchStatus(entries);
    }

    private void DrawManualSearchStatus(IReadOnlyList<ConsoleEntry> entries)
    {
        var (state, console) = _manualSearch.Update(entries);
        var address = _manualSearch.Address;
        switch (state)
        {
            case ManualSearchState.Searching:
                Widgets.Progress($"Looking for a console at {address}...");
                break;
            case ManualSearchState.Found:
                Widgets.Text($"{Icons.CircleCheck}  Found {console!.Name} at {address}. It is in the list above.", Theme.SmallSize, Theme.Success);
                break;
            case ManualSearchState.AlreadyPaired:
                Widgets.Text($"{Icons.CircleCheck}  {console!.Name} at {address} is already paired. Play on it from the home screen.", Theme.SmallSize, Theme.Success);
                break;
            case ManualSearchState.NoAnswer:
                Widgets.Text($"{Icons.CircleAlert}  No console answered at {address}.", Theme.SmallSize, Theme.Warning);
                Widgets.Muted(
                    "Check the address and that the console is on. If a friend shares it, their computer must be sharing it and both computers "
                    + "must be on the same VPN. Sharing does not work from the computer that shares the console.",
                    Theme.SmallSize);
                break;
        }
    }

    private void DrawPin(ConsoleEntry console)
    {
        Widgets.Space(12);
        Widgets.Label($"Code shown on the TV by {console.Name}");
        ImGui.PushFont(Theme.SemiBold, 26);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, Theme.Dp(16, 10));
        ImGui.SetNextItemWidth(Theme.Dp(230));
        var submitted = ImGui.InputTextWithHint("##pin", "00000000", ref _pin, PinLength + 1, ImGuiInputTextFlags.CharsDecimal | ImGuiInputTextFlags.EnterReturnsTrue);
        ImGui.PopStyleVar();
        ImGui.PopFont();

        var accountId = _services.Account.AccountId;
        var canPair = accountId is not null && _pin.Length == PinLength && !_job.Busy;
        ImGui.SameLine();
        ImGui.SetCursorPosY(ImGui.GetCursorPosY() + Theme.Dp(4));
        if ((Widgets.Button("Pair", ButtonKind.Primary, Theme.Dp(120), canPair) || (submitted && canPair)) && uint.TryParse(_pin, out var pin))
            Pair(console, accountId!.Value, pin);

        if (accountId is null)
            Widgets.Text($"{Icons.CircleAlert}  Sign in to PlayStation Network first.", Theme.SmallSize, Theme.Warning);
        if (_job.Busy)
            Widgets.Progress("Pairing...");
        if (_job.Error is { } error)
        {
            Widgets.Text($"{Icons.CircleAlert}  Pairing failed. Check the code on your TV and try again.", Theme.SmallSize, Theme.Danger);
            Widgets.Text(error, Theme.SmallSize, Theme.TextFaint);
        }
    }

    private void Pair(ConsoleEntry console, Ignite.Protocol.PsnAccountId accountId, uint pin)
    {
        var tables = _services.Tables;
        var address = console.Address!;
        _job.Run(async () =>
        {
            var registered = await new RegistrationClient(tables).RegisterAsync(address, accountId, pin);
            _services.Consoles.Save(StoredConsole.From(console.HostId, address.ToString(), registered, console.Name));
            _pin = "";
            _selectedHostId = null;
            _pairedName = registered.Nickname ?? console.Name;
        });
    }
}
