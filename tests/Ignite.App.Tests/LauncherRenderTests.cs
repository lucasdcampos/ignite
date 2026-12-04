using System.Numerics;
using Hexa.NET.ImGui;
using Hexa.NET.SDL3;
using Ignite.App.Streaming;
using Ignite.App.Ui;
using Ignite.App.Video;
using Ignite.Core.Consoles;
using Ignite.Core.Settings;
using Ignite.Core.Storage;
using Ignite.Core.Updates;
using Ignite.Protocol;
using Ignite.Protocol.Discovery;

namespace Ignite.App.Tests;

/// <summary>Draws every launcher page with a real (headless) Dear ImGui context to catch layout and id-stack errors.</summary>
public sealed unsafe class LauncherRenderTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "ignite-ui-tests-" + Guid.NewGuid().ToString("N"));
    private readonly ImGuiContextPtr _context;
    private readonly FakeUpdateFeed _updates = new();
    private readonly AppServices _services;

    public LauncherRenderTests()
    {
        _context = ImGui.CreateContext();
        ImGui.SetCurrentContext(_context);
        var io = ImGui.GetIO();
        io.IniFilename = null;
        io.DisplaySize = new Vector2(1280, 800);
        io.DeltaTime = 1 / 60f;
        // Textures are never uploaded here; the flag just lets the atlas grow on demand.
        io.BackendFlags |= ImGuiBackendFlags.RendererHasTextures;
        Theme.LoadFonts(io);
        Theme.Apply(1.5f);
        _services = new AppServices(new AppPaths(_directory), _updates);
    }

    public void Dispose()
    {
        _services.DisposeAsync().AsTask().GetAwaiter().GetResult();
        ImGui.DestroyContext(_context);
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public void FirstRunStartsWithTheSetup()
    {
        var shell = new Shell(_services);

        Assert.Equal(Page.Setup, shell.Page);
        Render(() => shell.Draw(null));
    }

    [Theory]
    [InlineData(false, 1f)]
    [InlineData(false, 1.5f)]
    [InlineData(true, 1f)]
    [InlineData(true, 2f)]
    public void PictureEditorSelectsAndSavesEverySmoothMotionMode(bool compact, float scale)
    {
        if (!OperatingSystem.IsWindows())
            return;
        Theme.Apply(scale);
        uint off = 0, twice = 0, fourTimes = 0;
        void Draw() => InWindow(() =>
        {
            ImGui.PushID("Smooth motion");
            off = ImGui.GetID("Off");
            twice = ImGui.GetID("2×");
            fourTimes = ImGui.GetID("4×");
            ImGui.PopID();
            if (PictureEditor.Draw(_services.Settings.Current, compact) is { } changed)
                _services.Settings.Save(changed);
        });

        Render(Draw);
        foreach (var (id, expected) in new[]
        {
            (fourTimes, SmoothMotionMode.Fps120),
            (twice, SmoothMotionMode.Fps60),
            (off, SmoothMotionMode.Off),
        })
        {
            ImGuiP.ActivateItemByID(id);
            Frame(Draw);
            Assert.Equal(expected, _services.Settings.Current.SmoothMotion);
            Assert.Equal(expected, new SettingsStore(_services.Paths).Current.SmoothMotion);
        }
    }

    [Theory]
    [InlineData(false, 1f)]
    [InlineData(false, 1.5f)]
    [InlineData(true, 1f)]
    [InlineData(true, 2f)]
    public void ImageAdjustmentsTogglePreservesValuesAndDisablesOnlyItsControls(bool compact, float scale)
    {
        if (!PictureEditor.FiltersAvailable)
            return;
        Theme.Apply(scale);
        var original = new AppSettings { SmoothMotion = SmoothMotionMode.Fps120, Sharpness = Sharpness.High, SaturationPercent = 150, VSync = false };
        _services.Settings.Save(original);
        uint toggle = 0, vsync = 0;
        var choices = new uint[3];
        void Draw() => InWindow(() =>
        {
            toggle = ImGui.GetID("Image adjustments");
            vsync = ImGui.GetID("VSync");
            foreach (var (index, label, value) in new[] { (0, "Smooth motion", "Off"), (1, "Sharpness", "Off"), (2, "Color saturation", "Normal") })
            {
                ImGui.PushID(label);
                choices[index] = ImGui.GetID(value);
                ImGui.PopID();
            }
            if (PictureEditor.Draw(_services.Settings.Current, compact) is { } changed)
                _services.Settings.Save(changed);
        });

        Render(Draw);
        ImGuiP.ActivateItemByID(toggle);
        Frame(Draw);
        var disabled = original with { ImageAdjustmentsEnabled = false };
        Assert.Equal(disabled, _services.Settings.Current);
        foreach (var choice in choices)
        {
            ImGuiP.ActivateItemByID(choice);
            Frame(Draw);
            Assert.Equal(disabled, _services.Settings.Current);
        }

        ImGuiP.ActivateItemByID(vsync);
        Frame(Draw);
        Assert.Equal(disabled with { VSync = true }, _services.Settings.Current);

        ImGuiP.ActivateItemByID(toggle);
        Frame(Draw);
        Assert.Equal(original with { VSync = true }, _services.Settings.Current);
        Assert.Equal(_services.Settings.Current, new SettingsStore(_services.Paths).Current);
        foreach (var choice in choices)
        {
            ImGuiP.ActivateItemByID(choice);
            Frame(Draw);
        }
        Assert.Equal(SmoothMotionMode.Off, _services.Settings.Current.SmoothMotion);
        Assert.Equal(Sharpness.Off, _services.Settings.Current.Sharpness);
        Assert.Equal(100, _services.Settings.Current.SaturationPercent);
    }

    [Theory]
    [InlineData(SDLScancode.F2, SDLEventType.KeyDown, 0, true, true)]
    [InlineData(SDLScancode.F2, SDLEventType.KeyDown, 1, true, false)]
    [InlineData(SDLScancode.F2, SDLEventType.KeyUp, 0, true, false)]
    [InlineData(SDLScancode.F1, SDLEventType.KeyDown, 0, true, false)]
    [InlineData(SDLScancode.F2, SDLEventType.KeyDown, 0, false, false)]
    public void F2TogglesImageAdjustmentsOncePerPressDuringAStream(SDLScancode key, SDLEventType type, byte repeat, bool active, bool toggles)
    {
        var original = new AppSettings { SmoothMotion = SmoothMotionMode.Fps120, Sharpness = Sharpness.High, SaturationPercent = 150 };
        _services.Settings.Save(original);
        var overlay = new StreamOverlay(_services.Settings);
        var e = new SDLEvent { Key = new SDLKeyboardEvent { Type = type, Scancode = key, Repeat = repeat } };
        overlay.HandleShortcut(e, active);
        var expected = original with { ImageAdjustmentsEnabled = !(toggles && PictureEditor.FiltersAvailable) };
        Assert.Equal(expected, _services.Settings.Current);
        Assert.Equal(expected, new SettingsStore(_services.Paths).Current);

        overlay.HandleShortcut(e, active);
        Assert.Equal(original, _services.Settings.Current);
    }

    [Theory]
    [InlineData(ImGuiCol.ChildBg)]
    [InlineData(ImGuiCol.PopupBg)]
    [InlineData(ImGuiCol.FrameBg)]
    [InlineData(ImGuiCol.FrameBgHovered)]
    [InlineData(ImGuiCol.FrameBgActive)]
    [InlineData(ImGuiCol.Button)]
    [InlineData(ImGuiCol.ButtonHovered)]
    [InlineData(ImGuiCol.ButtonActive)]
    [InlineData(ImGuiCol.Header)]
    public void NavySettingsSurfacesKeepTextReadable(ImGuiCol background)
    {
        var color = ImGui.GetStyle().Colors[(int)background];
        Assert.True(color.Z > color.Y && color.Y > color.X, "Settings surfaces should share the launcher's navy tint.");
        Assert.True(Contrast(Theme.Text, color) >= 4.5, "Enabled control labels must remain readable in every state.");
        if (background is ImGuiCol.ChildBg or ImGuiCol.PopupBg or ImGuiCol.FrameBg)
            Assert.True(Contrast(Theme.TextMuted, color) >= 4.5, "Secondary labels must remain readable on settings groups and fields.");
    }

    [Fact]
    public void ConfiguredInstallationOpensTheHomeScreenWithItsConsoles()
    {
        _services.Account.Save(PsnAccountId.FromUserId(1));
        _services.Consoles.Save(new StoredConsole("PS5", "Living Room", "192.168.0.10", "00", "", "", 0));
        var shell = new Shell(_services);

        Assert.Equal(Page.Home, shell.Page);
        var drawn = Render(() => shell.Draw(null));
        Assert.True(drawn > 0);

        _services.Sharing.Share(new ConsoleEntry("PS5", "Living Room", null, ConsoleState.Unknown, true, null));
        Assert.NotNull(_services.Sharing.Error);
        Render(() => shell.Draw(null));
    }

    [Theory]
    [InlineData(null, "dev", 960, 1f)]
    [InlineData(null, "dev", 1586, 1f)]
    [InlineData("1.2.3", "v1.2.3", 960, 1f)]
    [InlineData("1.2.3", "v1.2.3", 1586, 1.5f)]
    public void SidebarShowsTheInstalledVersionOrDevOnHomeAndSettings(string? installed, string expected, float width, float scale)
    {
        ImGui.GetIO().DisplaySize = new Vector2(width, 900);
        Theme.Apply(scale);
        _updates.CurrentVersion = installed;
        _updates.Newer = installed is null ? "9.0.0" : null;
        _services.Settings.Save(_services.Settings.Current with { SetupCompleted = true });
        _services.Updater.Start();
        var shell = new Shell(_services);

        var home = LogDrawnText(() => shell.Draw(null));
        Assert.Contains(expected, home, StringComparison.Ordinal);
        Assert.DoesNotContain("is available", home, StringComparison.Ordinal);

        var sidebar = FindChild("sidebar");
        Click(sidebar.Pos + Theme.Dp(40, 257), () => { shell.Draw(null); return shell.Page; });
        Assert.Equal(Page.Settings, shell.Page);
        Assert.Contains(expected, LogDrawnText(() => shell.Draw(null)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(960, 600, 1f)]
    [InlineData(1100, 800, 1f)]
    [InlineData(1280, 800, 1f)]
    [InlineData(1280, 800, 1.5f)]
    [InlineData(1586, 992, 1f)]
    [InlineData(1920, 1080, 2f)]
    public void HomeCardsFitBesideTheSidebarAndWrapAtDifferentScales(float width, float height, float scale)
    {
        ImGui.GetIO().DisplaySize = new Vector2(width, height);
        Theme.Apply(scale);
        _services.Settings.Save(_services.Settings.Current with { SetupCompleted = true });
        for (var i = 0; i < 4; i++)
            _services.Consoles.Save(new StoredConsole($"console-{i}", $"Living Room {i}", null, "00", "", "", 0));
        var shell = new Shell(_services);
        Render(() => shell.Draw(null));

        var sidebar = FindChild("sidebar");
        var column = FindChild("home");
        Assert.Equal(Theme.Dp(width < Theme.Dp(1100) ? 80 : 272), sidebar.Size.X, 1);
        Assert.True(column.Pos.X >= sidebar.Pos.X + sidebar.Size.X);
        Assert.True(column.Pos.X + column.Size.X <= width);
        Assert.InRange(column.Pos.X - sidebar.Pos.X - sidebar.Size.X, Theme.Dp(24) - 1, Theme.Dp(32) + 1);
        var first = FindChild("console-0");
        for (var i = 0; i < 4; i++)
        {
            var card = FindChild($"console-{i}");
            Assert.True(card.Pos.X >= column.Pos.X);
            Assert.True(card.Pos.X + card.Size.X <= column.Pos.X + column.Size.X + 1);
            Assert.InRange(card.Size.Y, Theme.Dp(240) - 1, Theme.Dp(240) + 1);
            Assert.True(card.Size.X <= Theme.Dp(440) + 1);
        }
        Assert.True(FindChild("console-3").Pos.Y > first.Pos.Y, "The fourth card wraps to a new row.");
    }

    [Theory]
    [InlineData(960)]
    [InlineData(1586)]
    public void SidebarNavigatesToConsolesSettingsHomeAndAccount(float width)
    {
        ImGui.GetIO().DisplaySize = new Vector2(width, 900);
        Theme.Apply(1);
        _services.Settings.Save(_services.Settings.Current with { SetupCompleted = true });
        var shell = new Shell(_services);
        Render(() => shell.Draw(null));
        var sidebar = FindChild("sidebar");
        Page Draw() { shell.Draw(null); return shell.Page; }

        Assert.Equal(Page.Consoles, Click(sidebar.Pos + Theme.Dp(40, 197), Draw));
        Assert.Equal(Page.Settings, Click(sidebar.Pos + Theme.Dp(40, 257), Draw));
        Assert.Equal(Page.Home, Click(sidebar.Pos + Theme.Dp(40, 137), Draw));
        Assert.Equal(Page.Settings, Click(sidebar.Pos + new Vector2(Theme.Dp(36), sidebar.Size.Y - Theme.Dp(55)), Draw));
    }

    [Theory]
    [InlineData(960, 1f)]
    [InlineData(1280, 1.5f)]
    [InlineData(1586, 1f)]
    [InlineData(2560, 1f)]
    public void ASingleConsoleUsesARegularGridCellRatherThanFillingThePage(float width, float scale)
    {
        ImGui.GetIO().DisplaySize = new Vector2(width, 992);
        Theme.Apply(scale);
        _services.Settings.Save(_services.Settings.Current with { SetupCompleted = true });
        _services.Consoles.Save(new StoredConsole("console-0", "Living Room", null, "00", "", "", 0));
        var shell = new Shell(_services);
        Render(() => shell.Draw(null));
        var single = FindChild("console-0");
        var singleWidth = single.Size.X;
        Assert.InRange(singleWidth, Theme.Dp(300), Theme.Dp(440) + 1);
        Assert.Equal(FindChild("home").Pos.X, single.Pos.X, 1);

        for (var i = 1; i < 3; i++)
            _services.Consoles.Save(new StoredConsole($"console-{i}", $"Console {i}", null, "00", "", "", 0));
        Render(() => shell.Draw(null));

        // Extra rows may introduce the page scrollbar, slightly reducing the grid's available width.
        Assert.InRange(FindChild("console-0").Size.X, singleWidth - Theme.Dp(10), singleWidth + 1);
    }

    [Theory]
    [InlineData(960, 600, 1f)]
    [InlineData(1586, 992, 1.5f)]
    public void LargerPairButtonStillOpensPairing(float width, float height, float scale)
    {
        ImGui.GetIO().DisplaySize = new Vector2(width, height);
        Theme.Apply(scale);
        _services.Settings.Save(_services.Settings.Current with { SetupCompleted = true });
        _services.Consoles.Save(new StoredConsole("console", "Living Room", null, "00", "", "", 0));
        var shell = new Shell(_services);
        Render(() => shell.Draw(null));
        var column = FindChild("home");
        var welcomeHeight = Theme.Dp(Math.Clamp(height / scale * 0.42f, 260, 376));
        var buttonCenter = column.Pos + new Vector2(column.Size.X - Theme.Dp(60), welcomeHeight + Theme.Dp(10 + 26));

        var page = Click(buttonCenter, () => { shell.Draw(null); return shell.Page; });

        Assert.Equal(Page.Pair, page);
    }

    [Fact]
    public void BannerImageFadesItsOwnAlphaBeforeItsClippingEdge()
    {
        var checkedVertices = false;
        Render(() => InWindow(() =>
        {
            var draw = ImGui.GetWindowDrawList();
            var first = draw.VtxBuffer.Size;
            var origin = ImGui.GetCursorScreenPos();
            var size = new Vector2(320, 480);
            ConsoleArt.DrawImage(draw, new ImTextureRef(null, new ImTextureID((nint)1)), origin, size,
                new Vector4(1, 1, 1, 0.8f), fadeStart: 0.44f, fadeEnd: 0.72f);
            var bottom = origin.Y + size.Y * 0.72f;
            var hasIntermediateAlpha = false;
            var hasTransparentEdge = false;
            for (var i = first; i < draw.VtxBuffer.Size; i++)
            {
                var vertex = draw.VtxBuffer[i];
                var alpha = vertex.Col >> 24;
                Assert.InRange(vertex.Pos.Y, origin.Y, bottom + 0.01f);
                if (MathF.Abs(vertex.Pos.Y - bottom) < 0.01f)
                {
                    Assert.Equal(0u, alpha);
                    hasTransparentEdge = true;
                }
                hasIntermediateAlpha |= alpha is > 0 and < 200;
            }
            Assert.True(hasIntermediateAlpha);
            Assert.True(hasTransparentEdge);
            checkedVertices = true;
        }));
        Assert.True(checkedVertices);
    }

    [Fact]
    public void HomeUpdateNoticeDownloadsRetriesAndRequestsRestart()
    {
        _updates.CurrentVersion = "1.0.0";
        _updates.Newer = "1.1.0";
        var download = new TaskCompletionSource();
        _updates.Download = download.Task;
        _services.Settings.Save(_services.Settings.Current with { SetupCompleted = true });
        var shell = new Shell(_services);
        var updater = _services.Updater;

        updater.Start();
        Assert.Equal(UpdateState.Available, updater.State);
        Assert.Contains("Ignite 1.1.0 is available.", LogDrawnText(() => shell.Draw(null)), StringComparison.Ordinal);

        ClickUpdateAction("Download", shell);
        Assert.Equal(UpdateState.Downloading, updater.State);
        Assert.Contains("Downloading Ignite 1.1.0... 50%", LogDrawnText(() => shell.Draw(null)), StringComparison.Ordinal);

        download.SetException(new IOException("disk full"));
        Assert.Equal(UpdateState.Failed, updater.State);
        Assert.Contains("disk full", LogDrawnText(() => shell.Draw(null)), StringComparison.Ordinal);

        _updates.Download = Task.CompletedTask;
        ClickUpdateAction("Try again", shell);
        Assert.Equal(UpdateState.Ready, updater.State);
        Assert.Contains("Ignite 1.1.0 is ready.", LogDrawnText(() => shell.Draw(null)), StringComparison.Ordinal);
        ClickUpdateAction("Restart now", shell);
        Assert.True(updater.InstallRequested);
    }

    [Fact]
    public void EveryPanelAndScreenDraws()
    {
        var signIn = new SignInPanel(_services);
        var pairing = new PairingPanel(_services);
        var forget = new ForgetConsoleDialog(_services);
        var settings = new SettingsScreen(_services, signIn, forget);
        var pair = new PairScreen(_services, signIn, pairing);
        var setup = new SetupScreen(_services, signIn);
        var custom = false;

        foreach (var section in Enum.GetValues<SettingsSection>())
        {
            settings.Section = section;
            Assert.True(Render(() => InWindow(settings.Draw)) > 0, section.ToString());
        }

        Render(() => InWindow(pair.Draw));
        Render(() => InWindow(setup.Draw));
        Render(() => InWindow(() => QualityPicker.Draw(_services.Settings.Current.Quality, ref custom)));
        Assert.False(custom);
        Render(() => InWindow(() => QualityPicker.Draw(_services.Settings.Current.Quality with { Fps = 30 }, ref custom)));
        Assert.True(custom);
        _services.Account.Save(PsnAccountId.FromUserId(1));
        settings.Section = SettingsSection.Account;
        Render(() => InWindow(settings.Draw));
        Render(() => InWindow(setup.Draw));
        forget.Request("PS5", "Living Room");
        Render(() => InWindow(forget.Draw));
    }

    [Fact]
    public void StreamControlsAndSettingsDraw()
    {
        var panel = new StreamPanel(_services.Settings);
        var toolbar = new StreamToolbar();
        var running = _services.Settings.Current;
        var statistics = new StreamStatistics(29.9, 14.2, 3, "d3d11va (zero-copy)", 1920, 1080, 4, SmoothMotionState.Active, 59.8);
        var playing = new ToolbarState(Fullscreen: false, Playing: true, SettingsOpen: false, statistics, 0, 1280);

        Assert.True(Render(() => toolbar.Draw(playing, 1)) > 0);
        Assert.True(Render(() => toolbar.Draw(playing with { Fullscreen = true, Playing = false, Statistics = null }, 0.5f)) > 0);
        panel.Open(running);
        Render(() => panel.Draw(null, running, "Living Room"));
        var drawn = Render(() => panel.Draw(statistics, running with { Quality = running.Quality with { BitrateKbps = 40000 } }, "Living Room"));

        foreach (var tab in new[] { StreamPanel.QualityTab, StreamPanel.DetailsTab })
        {
            panel.Tab = tab;
            Assert.True(Render(() => panel.Draw(statistics, running, "Living Room")) > 0);
            Assert.True(Render(() => panel.Draw(null, running, "Living Room", watching: true)) > 0);
        }

        panel.Tab = StreamPanel.PictureTab;
        var alone = Render(() => panel.Draw(statistics, running, "Living Room"));
        var watched = Render(() => panel.Draw(statistics, running, "Living Room", watched: true));
        var watching = Render(() => panel.Draw(statistics with { RttMs = null }, running, "Living Room", watching: true));
        var together = Render(() =>
        {
            panel.Draw(statistics, running, "Living Room");
            toolbar.Draw(playing with { SettingsOpen = true, Right = StreamPanel.Left }, 1);
        });

        Assert.True(drawn > 0);
        Assert.True(watched > alone);
        Assert.True(watching > 0);
        Assert.True(together > alone);
        Assert.True(panel.Visible);
        panel.Close();
        Assert.Equal(0, Render(() => panel.Draw(statistics, running, "Living Room")));
    }

    [Fact]
    public void ToolbarVolumeFollowsTheSliderTheWheelAndTheMuteButton()
    {
        var toolbar = new StreamToolbar { Volume = 40 };
        var state = new ToolbarState(Fullscreen: false, Playing: true, SettingsOpen: false, Statistics: null, 0, 1280);
        Render(() => toolbar.Draw(state, 1));
        var window = ImGuiP.FindWindowByName("stream-toolbar");
        var middle = window.Pos.Y + (window.Size.Y / 2);
        // The mute button comes first, after the bar's padding; the slider follows it.
        var mute = new Vector2(window.Pos.X + Theme.Dp(8 + 18), middle);
        var sliderLeft = window.Pos.X + Theme.Dp(8 + 36 + 8);
        var sliderRight = window.Pos.X + Theme.Dp(8 + 36 + 104 - 10);

        Click(mute, () => toolbar.Draw(state, 1));
        Assert.True(toolbar.Muted);
        Assert.True(toolbar.VolumeCommitted);
        Click(mute, () => toolbar.Draw(state, 1));
        Assert.False(toolbar.Muted);
        Assert.Equal(40, toolbar.Volume);

        Click(new Vector2(sliderLeft + ((sliderRight - sliderLeft) * 0.75f), middle), () => toolbar.Draw(state, 1));
        Assert.InRange(toolbar.Volume, 74, 76);
        Assert.True(toolbar.VolumeCommitted);
        Frame(() => toolbar.Draw(state, 1));
        Assert.False(toolbar.VolumeCommitted);

        var volume = toolbar.Volume;
        ImGui.GetIO().AddMouseWheelEvent(0, -1);
        Frame(() => toolbar.Draw(state, 1));
        Assert.Equal(volume - 5, toolbar.Volume);
        Assert.True(toolbar.VolumeCommitted);
    }

    [Fact]
    public void ConnectionTooltipFitsItsSummaryWithoutWrapping()
    {
        var toolbar = new StreamToolbar();
        var statistics = new StreamStatistics(60, 15, 0, null, 1920, 1080, 4, PacketLossPercent: 0.5);
        var state = new ToolbarState(Fullscreen: false, Playing: true, SettingsOpen: false, statistics, 0, 1280);
        Render(() => toolbar.Draw(state, 1));
        var window = ImGuiP.FindWindowByName("stream-toolbar");
        var connection = new Vector2(window.Pos.X + Theme.Dp(8 + 36 + 104 + 13 + 36 + 13 + 20), window.Pos.Y + (window.Size.Y / 2));

        Hover(connection, () => toolbar.Draw(state, 1));
        AssertToolbarTooltip(window, 4);

        Hover(connection, () => toolbar.Draw(state with { Statistics = null }, 1));
        AssertToolbarTooltip(window, 1);
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(1.5f)]
    [InlineData(2f)]
    public void SettingsTooltipFitsOneLineAboveTheToolbar(float scale)
    {
        Theme.Apply(scale);
        var toolbar = new StreamToolbar();
        var state = new ToolbarState(Fullscreen: false, Playing: true, SettingsOpen: false, Statistics: null, 0, 1280);
        Render(() => toolbar.Draw(state, 1));
        var window = ImGuiP.FindWindowByName("stream-toolbar");
        var settings = new Vector2(window.Pos.X + window.Size.X - Theme.Dp(8 + 36 + 13 + 36 + 18), window.Pos.Y + (window.Size.Y / 2));

        Hover(settings, () => toolbar.Draw(state, 1));
        var tooltip = AssertToolbarTooltip(window, 1);
        ImGui.PushFont(Theme.Regular, Theme.SmallSize);
        var textWidth = ImGui.CalcTextSize("Stream settings (F1)").X;
        ImGui.PopFont();

        Assert.InRange(tooltip.ContentSize.X, textWidth - 1, textWidth + 1);
        Assert.InRange(tooltip.Pos.X + (tooltip.Size.X / 2), settings.X - 1, settings.X + 1);
    }

    [Fact]
    public void ToolbarDisconnectsAWatchedStreamAtOnceAndAsksWhenPlaying()
    {
        var toolbar = new StreamToolbar();
        var watching = new ToolbarState(Fullscreen: false, Playing: false, SettingsOpen: false, Statistics: null, 0, 1280);
        var playing = watching with { Playing = true };
        Render(() => toolbar.Draw(watching, 1));
        var window = ImGuiP.FindWindowByName("stream-toolbar");
        // Disconnect is the last button, before the bar's padding.
        var disconnect = new Vector2(window.Pos.X + window.Size.X - Theme.Dp(8 + 18), window.Pos.Y + (window.Size.Y / 2));

        Assert.Equal(ToolbarAction.Disconnect, Click(disconnect, () => toolbar.Draw(watching, 1)));

        Render(() => toolbar.Draw(playing, 1));
        window = ImGuiP.FindWindowByName("stream-toolbar");
        disconnect = new Vector2(window.Pos.X + window.Size.X - Theme.Dp(8 + 18), window.Pos.Y + (window.Size.Y / 2));
        Assert.Equal(ToolbarAction.None, Click(disconnect, () => toolbar.Draw(playing, 1)));
        ImGui.GetIO().AddMousePosEvent(0, 0);
        Frame(() => toolbar.Draw(playing, 1));
        Assert.True(toolbar.Engaged, "The menu is open, so the toolbar stays.");
    }

    [Theory]
    [InlineData(600, 1000)]
    [InlineData(1280, 720)]
    [InlineData(2560, 1440)]
    public void ScreenHiddenNoticeIsAWideCenteredLineInAnyOrientation(float width, float height)
    {
        ImGui.GetIO().DisplaySize = new Vector2(width, height);
        Render(StreamOverlay.DrawScreenHidden);
        var window = ImGuiP.FindWindowByName("screen-hidden");
        var lineHeight = ImGui.GetFontSize();

        // Wide and a few lines tall, never the full height of a narrow window.
        Assert.True(window.Size.X >= Math.Min(width - Theme.Dp(32), Theme.Dp(300)), $"width {window.Size.X}");
        Assert.True(window.Size.X <= width - Theme.Dp(32) + 1, $"width {window.Size.X}");
        Assert.True(window.Size.Y < height / 4, $"height {window.Size.Y}");
        Assert.True(window.Size.Y >= lineHeight, $"height {window.Size.Y}");
        Assert.Equal(width / 2, window.Pos.X + (window.Size.X / 2), 1);
        Assert.True(window.Pos.Y + window.Size.Y < height - Theme.Dp(StreamToolbar.Clearance), "The notice stays above the controls.");
    }

    [Fact]
    public void QualitySummaryNamesEveryValue()
    {
        var quality = new Ignite.Core.Settings.StreamQuality(Ignite.Core.Settings.Resolution.P720, 30, Ignite.Protocol.Session.VideoCodec.HevcHdr, 25000);

        Assert.Equal("720p  ·  30 fps  ·  HEVC HDR  ·  25 Mbps", QualityEditor.Describe(quality));
    }

    /// <summary>Moves the mouse to <paramref name="at"/> and clicks; returns what the last frame drew returned.</summary>
    private static T Click<T>(Vector2 at, Func<T> draw)
    {
        var io = ImGui.GetIO();
        io.AddMousePosEvent(at.X, at.Y);
        Frame(() => draw());
        io.AddMouseButtonEvent(0, true);
        Frame(() => draw());
        io.AddMouseButtonEvent(0, false);
        var result = default(T)!;
        Frame(() => result = draw());
        return result;
    }

    private static ImGuiWindowPtr AssertToolbarTooltip(ImGuiWindowPtr toolbar, int lines)
    {
        var tooltip = ImGuiP.FindWindowByName("##Tooltip_00");
        Assert.False(tooltip.IsNull);
        Assert.True(tooltip.Active);
        Assert.False(tooltip.Hidden);
        var expectedHeight = (Theme.Dp(Theme.SmallSize) * lines) + (ImGui.GetStyle().ItemSpacing.Y * (lines - 1));
        Assert.InRange(tooltip.ContentSize.Y, expectedHeight - 1, expectedHeight + 1);
        Assert.True(tooltip.Pos.Y + tooltip.Size.Y <= toolbar.Pos.Y - Theme.Dp(10) + 1);
        return tooltip;
    }

    private static void Hover(Vector2 at, Action draw)
    {
        ImGui.GetIO().AddMousePosEvent(at.X, at.Y);
        for (var frame = 0; frame < 60; frame++)
            Frame(draw);
    }

    private static void Frame(Action draw)
    {
        ImGui.NewFrame();
        draw();
        ImGui.Render();
    }

    private string LogDrawnText(Action draw)
    {
        Render(draw);
        var path = Path.Combine(_directory, $"ui-{Guid.NewGuid():N}.log");
        Frame(() =>
        {
            ImGui.LogToFile(10, path);
            draw();
            ImGui.LogFinish();
        });
        return File.ReadAllText(path);
    }

    private void ClickUpdateAction(string label, Shell shell)
    {
        var notice = FindChild("update");
        var center = notice.Pos + new Vector2(
            notice.Size.X - Theme.Dp(16) - Widgets.ButtonWidth(label, small: true) / 2,
            Theme.Dp(12) + Widgets.ButtonHeight(small: true) / 2);
        Click(center, () => { shell.Draw(null); return 0; });
    }

    private static double Contrast(Vector4 foreground, Vector4 background)
    {
        static double Linear(float value) => value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        static double Luminance(Vector4 color) => 0.2126 * Linear(color.X) + 0.7152 * Linear(color.Y) + 0.0722 * Linear(color.Z);
        var a = Luminance(foreground);
        var b = Luminance(background);
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    private ImGuiWindowPtr FindChild(string name)
    {
        for (var i = 0; i < _context.Windows.Size; i++)
        {
            var window = _context.Windows[i];
            var title = System.Runtime.InteropServices.Marshal.PtrToStringUTF8((nint)window.Name);
            if (window.Active && title is not null && title.Contains($"/{name}_", StringComparison.Ordinal))
                return window;
        }
        throw new InvalidOperationException($"Child window '{name}' was not drawn.");
    }

    private static void InWindow(Action draw)
    {
        ImGui.SetNextWindowPos(Vector2.Zero);
        ImGui.SetNextWindowSize(ImGui.GetIO().DisplaySize);
        ImGui.Begin("test", ImGuiWindowFlags.NoDecoration);
        draw();
        ImGui.End();
    }

    /// <summary>Renders a few frames and returns the number of vertices of the last one.</summary>
    private static int Render(Action draw)
    {
        var vertices = 0;
        for (var frame = 0; frame < 3; frame++)
        {
            ImGui.NewFrame();
            draw();
            ImGui.Render();
            vertices = ImGui.GetDrawData().TotalVtxCount;
        }

        return vertices;
    }
}
