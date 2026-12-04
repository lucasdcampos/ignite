using System.Numerics;
using Hexa.NET.ImGui;
using Ignite.App.Platform;
using Ignite.Core.Settings;

namespace Ignite.App.Ui;

internal enum SettingsSection
{
    Stream,
    Display,
    Account,
    Consoles,
    Controls,
    Advanced,
    About,
}

/// <summary>The settings, one section at a time, picked from a list on the left.</summary>
internal sealed class SettingsScreen
{
    private const int MaxCopiedLogChars = 256 * 1024;
    private const float NavWidth = 200;

    private static readonly (SettingsSection Section, string Icon, string Name)[] Sections =
    [
        (SettingsSection.Stream, Icons.Sliders, "Stream"),
        (SettingsSection.Display, Icons.Monitor, "Display"),
        (SettingsSection.Account, Icons.User, "Account"),
        (SettingsSection.Consoles, Icons.Gamepad, "Consoles"),
        (SettingsSection.Controls, Icons.Keyboard, "Controls"),
        (SettingsSection.Advanced, Icons.Wrench, "Advanced"),
        (SettingsSection.About, Icons.Info, "About"),
    ];

    // What each key presses on the virtual controller (Input/KeyboardInput).
    private static readonly (string[] Keys, string Action)[] KeyboardLayout =
    [
        (["↑", "↓", "←", "→"], "D-pad"),
        (["W", "A", "S", "D"], "Left stick"),
        (["I", "J", "K", "L"], "Right stick"),
        (["Enter"], "Cross"),
        (["Backspace"], "Circle"),
        (["Space"], "Square"),
        (["Tab"], "Triangle"),
        (["Q", "E"], "L1, R1"),
        (["1", "3"], "L2, R2"),
        (["O"], "Options"),
        (["T"], "Touchpad"),
        (["P"], "PS button"),
    ];

    private readonly AppServices _services;
    private readonly SignInPanel _signIn;
    private readonly ForgetConsoleDialog _forget;
    private bool _customQuality;
    private bool _logCopied;
    private float _maxLossPercent;
    private string _ffmpegPath = "";

    public SettingsScreen(AppServices services, SignInPanel signIn, ForgetConsoleDialog forget)
    {
        _services = services;
        _signIn = signIn;
        _forget = forget;
    }

    public event Action? BackRequested;

    public event Action? PairRequested;

    public event Action? SetupRequested;

    public SettingsSection Section { get; set; }

    public void Draw()
    {
        var available = ImGui.GetContentRegionAvail();
        var width = MathF.Min(available.X, Theme.Dp(1000));
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + ((available.X - width) / 2));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.BeginChild("settings", new Vector2(width, available.Y), ImGuiChildFlags.None, ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        ImGui.PopStyleVar();

        Widgets.Space(12);
        if (Widgets.IconButton(Icons.ArrowLeft, "back", "Back to your consoles (Esc)", 36))
            BackRequested?.Invoke();
        ImGui.SameLine(0, Theme.Dp(10));
        ImGui.SetCursorPosY(ImGui.GetCursorPosY() + Theme.Dp(1));
        Widgets.Title("Settings");
        Widgets.Space(14);

        ImGui.BeginChild("nav", new Vector2(Theme.Dp(NavWidth), 0), ImGuiChildFlags.None, ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoScrollbar);
        foreach (var (section, icon, name) in Sections)
        {
            if (NavItem(icon, name, section == Section))
                Section = section;
        }

        ImGui.EndChild();
        ImGui.SameLine(0, Theme.Dp(40));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(0, 0));
        ImGui.BeginChild("section", Vector2.Zero, ImGuiChildFlags.None, ImGuiWindowFlags.NoBackground);
        ImGui.PopStyleVar();
        // Narrower than the scrolling area, so the scroll bar never covers the controls.
        ImGui.BeginChild("content", new Vector2(ImGui.GetContentRegionAvail().X - Theme.Dp(16), 0), ImGuiChildFlags.AutoResizeY, ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        DrawSection();
        ImGui.EndChild();
        Widgets.Space(32);
        ImGui.EndChild();

        _forget.Draw();
        ImGui.EndChild();
    }

    private void DrawSection()
    {
        switch (Section)
        {
            case SettingsSection.Stream:
                DrawStream();
                break;
            case SettingsSection.Display:
                DrawDisplay();
                break;
            case SettingsSection.Account:
                DrawAccount();
                break;
            case SettingsSection.Consoles:
                DrawConsoles();
                break;
            case SettingsSection.Controls:
                DrawControls();
                break;
            case SettingsSection.Advanced:
                DrawAdvanced();
                break;
            default:
                DrawAbout();
                break;
        }
    }

    private static unsafe bool NavItem(string icon, string name, bool selected)
    {
        var size = new Vector2(ImGui.GetContentRegionAvail().X, Theme.Dp(38));
        var position = ImGui.GetCursorScreenPos();
        var clicked = ImGui.InvisibleButton(name, size);
        var hovered = ImGui.IsItemHovered();
        var drawList = ImGui.GetWindowDrawList();
        if (selected || hovered)
            drawList.AddRectFilled(position, position + size, Theme.U32(selected ? Theme.SurfaceRaised : Theme.Surface), Theme.Dp(8));
        var color = selected ? Theme.Text : hovered ? Theme.Text : Theme.TextMuted;
        Widgets.DrawCentered(drawList, Theme.Regular, 16, position + new Vector2(Theme.Dp(22), size.Y / 2), color, icon);
        ImGui.PushFont(Theme.SemiBold, Theme.SmallSize + 1);
        var textHeight = ImGui.CalcTextSize(name).Y;
        ImGui.PopFont();
        drawList.AddText(Theme.SemiBold.Handle, Theme.Dp(Theme.SmallSize + 1), position + new Vector2(Theme.Dp(42), (size.Y - textHeight) / 2), Theme.U32(color), name);
        Widgets.FocusRing(position, position + size, Theme.Dp(8));
        return clicked;
    }

    private static void SectionTitle(string title, string? description = null)
    {
        Widgets.Heading(title);
        if (description is not null)
            Widgets.Muted(description, Theme.SmallSize);
        Widgets.Space(8);
    }

    /// <summary>Starts a rounded group of rows; always pair with <see cref="Widgets.EndCard"/>.</summary>
    private static void BeginGroup(string id) => Widgets.BeginCard(id, padding: Theme.Dp(20, 14));

    private static void GroupLabel(string text)
    {
        Widgets.Space(10);
        Widgets.Label(text);
    }

    private void DrawStream()
    {
        var settings = _services.Settings.Current;
        SectionTitle("Stream", "Higher quality needs a faster network. If the picture stutters, pick a lower one.");
        BeginGroup("quality");
        if (QualityPicker.Draw(settings.Quality, ref _customQuality) is { } preset)
            Save(settings with { Quality = preset.ToQuality() });
        Widgets.EndCard();

        if (_customQuality)
        {
            GroupLabel("Custom quality");
            BeginGroup("custom");
            var quality = settings.Quality;
            if (QualityEditor.Draw(ref quality))
                Save(settings with { Quality = quality });
            Widgets.EndCard();
        }

        GroupLabel("Decoding");
        BeginGroup("decoding");
        var hardware = settings.HardwareDecoding;
        if (Widgets.Toggle("Hardware decoding", "Uses your graphics card to decode the video. Applies to the next stream.", ref hardware))
            Save(_services.Settings.Current with { HardwareDecoding = hardware });
        Widgets.EndCard();
    }

    private void DrawDisplay()
    {
        SectionTitle("Display");
        BeginGroup("display");
        var fullscreen = _services.Settings.Current.Fullscreen;
        if (Widgets.Toggle("Fullscreen while playing", "Switch any time with F11.", ref fullscreen))
            Save(_services.Settings.Current with { Fullscreen = fullscreen });
        Widgets.Divider();
        if (PictureEditor.Draw(_services.Settings.Current, compact: false) is { } picture)
            Save(picture);
        Widgets.EndCard();
    }

    private void DrawAccount()
    {
        SectionTitle("Account");
        BeginGroup("account");
        if (_services.Account.AccountId is not null)
        {
            const string signOut = "Sign out";
            if (Widgets.Row("PlayStation Network", "Signed in. The consoles on this account show up on the home screen.", Widgets.ButtonWidth(signOut, small: true), Widgets.ButtonHeight(small: true), () => Widgets.Button(signOut, small: true)))
                _services.Account.Clear();
        }
        else if (_signIn.Waiting)
        {
            Widgets.Text("Finish signing in", bold: true);
            Widgets.Space(6);
            _signIn.DrawWaiting();
            Widgets.Space(6);
            if (Widgets.Button("Cancel", ButtonKind.Ghost, small: true))
                _signIn.Cancel();
        }
        else
        {
            var signIn = $"Sign in  {Icons.ExternalLink}";
            if (Widgets.Row("PlayStation Network", "Sign in to see your consoles and to pair one. You sign in on PlayStation's website.", Widgets.ButtonWidth(signIn, small: true), Widgets.ButtonHeight(small: true), () => Widgets.Button(signIn, ButtonKind.Primary, small: true)))
                _signIn.Begin();
        }

        Widgets.EndCard();
    }

    private void DrawConsoles()
    {
        SectionTitle("Consoles", "Consoles paired on this network connect faster at home and turn on without PlayStation Network.");
        var consoles = _services.Consoles.Consoles;
        if (consoles.Count > 0)
        {
            BeginGroup("consoles");
            for (var i = 0; i < consoles.Count; i++)
            {
                var console = consoles[i];
                if (i > 0)
                    Widgets.Divider();
                ImGui.PushID(console.HostId);
                const string forget = "Forget";
                if (Widgets.Row(console.Nickname, console.LastAddress, Widgets.ButtonWidth(forget, small: true), Widgets.ButtonHeight(small: true), () => Widgets.Button(forget, ButtonKind.Danger, small: true)))
                    _forget.Request(console.HostId, console.Nickname);
                ImGui.PopID();
            }

            Widgets.EndCard();
            Widgets.Space(6);
        }
        else
        {
            Widgets.Muted("No paired consoles. The consoles on your PlayStation account play without pairing.", Theme.SmallSize);
            Widgets.Space(6);
        }

        if (Widgets.Button($"{Icons.Plus}  Pair a console", small: true))
            PairRequested?.Invoke();
    }

    private static void DrawControls()
    {
        SectionTitle("Controls", "Move the mouse while playing to show the stream controls.");
        BeginGroup("shortcuts");
        Shortcut(["F1"], "Stream settings");
        if (PictureEditor.FiltersAvailable)
        {
            Widgets.Divider();
            Shortcut(["F2"], "Toggle image adjustments while streaming");
        }
        Widgets.Divider();
        Shortcut(["F11"], "Fullscreen");
        Widgets.EndCard();

        GroupLabel("Keyboard as a controller");
        Widgets.Muted("Without a controller, the keyboard plays as one.", Theme.SmallSize);
        Widgets.Space(4);
        BeginGroup("keyboard");
        if (ImGui.BeginTable("keys", 2, ImGuiTableFlags.SizingStretchSame))
        {
            foreach (var (keys, action) in KeyboardLayout)
            {
                ImGui.TableNextColumn();
                Shortcut(keys, action);
                Widgets.Space(2);
            }

            ImGui.EndTable();
        }

        Widgets.EndCard();
    }

    private static void Shortcut(string[] keys, string action)
    {
        var y = ImGui.GetCursorPosY();
        for (var i = 0; i < keys.Length; i++)
        {
            if (i > 0)
                ImGui.SameLine(0, Theme.Dp(4));
            Widgets.Keycap(keys[i]);
        }

        var keycapHeight = ImGui.GetItemRectSize().Y;
        ImGui.SameLine(0, Theme.Dp(12));
        ImGui.PushFont(Theme.Regular, Theme.SmallSize);
        var textHeight = ImGui.GetTextLineHeight();
        ImGui.PopFont();
        ImGui.SetCursorPosY(y + ((keycapHeight - textHeight) / 2));
        Widgets.Text(action, Theme.SmallSize, Theme.TextMuted);
    }

    private void DrawAdvanced()
    {
        var settings = _services.Settings.Current;
        if (!ImGui.IsAnyItemActive())
        {
            _maxLossPercent = (float)settings.MaxReportedPacketLoss * 100;
            _ffmpegPath = settings.FfmpegPath ?? "";
        }

        SectionTitle("Advanced");
        BeginGroup("network");
        // Edits are kept here and saved when they end, not on every frame of a drag or every keystroke.
        Widgets.Text("Highest packet loss reported to the console", bold: true);
        Widgets.Text("Lower values keep the quality up on unstable networks; higher values let the console lower its bitrate sooner.", Theme.SmallSize, Theme.TextMuted);
        Widgets.Space(2);
        Widgets.Slider("##loss", ref _maxLossPercent, 0, 20, "%.0f", $"{_maxLossPercent:0} %");
        var changed = ImGui.IsItemDeactivatedAfterEdit();
        Widgets.Space(4);
        Widgets.Divider();
        Widgets.Space(4);
        Widgets.Text("FFmpeg folder", bold: true);
        Widgets.Text(_services.FfmpegVersion is { } version ? $"FFmpeg {version} is loaded. A new folder applies after a restart." : "FFmpeg is not loaded.", Theme.SmallSize, Theme.TextMuted);
        Widgets.Space(2);
        ImGui.SetNextItemWidth(Widgets.Fill);
        ImGui.InputTextWithHint("##ffmpeg", "Use the bundled FFmpeg", ref _ffmpegPath, 512);
        changed |= ImGui.IsItemDeactivatedAfterEdit();
        Widgets.EndCard();

        GroupLabel("Troubleshooting");
        BeginGroup("troubleshooting");
        var copy = _logCopied ? $"{Icons.Check}  Copied" : $"{Icons.Clipboard}  Copy";
        if (Widgets.Row("Log", "Each connection step, without passwords or keys. Attach it to a bug report.", Widgets.ButtonWidth(copy, small: true), Widgets.ButtonHeight(small: true), () => Widgets.Button(copy, small: true)))
        {
            SdlHost.SetClipboardText(_services.Log.ReadTail(MaxCopiedLogChars));
            _logCopied = true;
        }

        Widgets.Divider();
        const string open = "Open";
        if (Widgets.Row("Data folder", _services.Paths.DataDirectory, Widgets.ButtonWidth(open, small: true), Widgets.ButtonHeight(small: true), () => Widgets.Button(open, small: true)))
            SdlHost.OpenUrl(new Uri(_services.Paths.DataDirectory + Path.DirectorySeparatorChar).AbsoluteUri);
        Widgets.Divider();
        const string setup = "Run again";
        if (Widgets.Row("First-start setup", "Shows the welcome and the sign-in again.", Widgets.ButtonWidth(setup, small: true), Widgets.ButtonHeight(small: true), () => Widgets.Button(setup, small: true)))
            SetupRequested?.Invoke();
        Widgets.EndCard();

        if (changed)
        {
            Save(_services.Settings.Current with
            {
                MaxReportedPacketLoss = _maxLossPercent / 100,
                FfmpegPath = string.IsNullOrWhiteSpace(_ffmpegPath) ? null : _ffmpegPath.Trim(),
            });
        }
    }

    private void DrawAbout()
    {
        SectionTitle("About");
        BeginGroup("about");
        Logo.Draw(40);
        ImGui.SameLine(0, Theme.Dp(14));
        ImGui.BeginGroup();
        Widgets.Text("Ignite", bold: true);
        Widgets.Text(_services.Updater.CurrentVersion is { } current ? $"Version {current}" : "Development build, updates are off", Theme.SmallSize, Theme.TextMuted);
        ImGui.EndGroup();
        Widgets.Space(4);
        Widgets.Divider();
        Widgets.Space(4);
        Widgets.Text("Ignite is not affiliated with or endorsed by Sony Interactive Entertainment.", Theme.SmallSize, Theme.TextMuted);
        Widgets.EndCard();
    }

    private void Save(AppSettings settings) => _services.Settings.Save(settings);
}
