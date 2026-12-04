using System.Runtime.InteropServices;
using Hexa.NET.ImGui;
using Hexa.NET.SDL3;
using Ignite.App.Audio;
using Ignite.App.Input;
using Ignite.App.Platform;
using Ignite.App.Streaming;
using Ignite.App.Ui;
using Ignite.App.Video;
using Ignite.Core.Storage;
using Ignite.Core.Updates;
using Ignite.Protocol.Input;
using Microsoft.Extensions.Logging;
using Velopack;

namespace Ignite.App;

internal static class Program
{
    private const int ScreenshotFrame = 90;
    private const double PsButtonSeconds = 0.15;

    private static int Main()
    {
        // First thing: the installer and the updater start the app with their own arguments, and
        // an update downloaded during an earlier run is applied here. vpk pack checks for this call.
        VelopackApp.Build().Run();
        var services = new AppServices(AppPaths.Default(), new VelopackUpdateFeed());
        var log = services.Log.CreateLogger(nameof(Program));
        AppDomain.CurrentDomain.UnhandledException += (_, e) => log.Crashed(e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => log.UnobservedTask(e.Exception);
        log.Started(
            services.Updater.CurrentVersion ?? "dev",
            RuntimeInformation.OSDescription,
            RuntimeInformation.OSArchitecture,
            Environment.Version,
            services.FfmpegVersion ?? "not loaded");
        using var host = new SdlHost("Ignite", 1280, 800, services.Settings.Current.Window);
        log.Display(host.RendererName, host.RefreshRate, host.ContentScale);
        Theme.LoadFonts(ImGui.GetIO());
        Theme.Apply(host.ContentScale);
        Logo.Load(host.Renderer);
        ConsoleArt.Load(host.Renderer);
        services.Browser.Start();
        services.Updater.Start();
        using var presenter = new VideoPresenter(host.Renderer, host.D3D11Device);
        using var gamepad = new GamepadInput();
        using var haptics = new HapticsOutput();
        var streams = new StreamHost(services, presenter, gamepad, haptics);
        var shell = new Shell(services);
        var overlay = new StreamOverlay(services.Settings);
        var psButton = new ButtonPulse(ControllerButtons.PS, PsButtonSeconds);
        var fullscreen = false;

        // A new stream opens in the window mode chosen in Settings; F11 can change it while playing.
        void Began()
        {
            fullscreen = services.Settings.Current.Fullscreen;
            host.SetFullscreen(fullscreen);
        }

        shell.PlayRequested += (entry, console) =>
        {
            streams.Play(entry, console);
            Began();
        };
        shell.InternetPlayRequested += console =>
        {
            streams.PlayOverInternet(console);
            Began();
        };
        shell.WatchRequested += (session, consoleName) =>
        {
            streams.Watch(session, consoleName);
            Began();
        };
        overlay.RestartRequested += streams.Restart;
        overlay.FullscreenRequested += () => host.SetFullscreen(fullscreen = !fullscreen);
        overlay.PsButtonPressed += () => psButton.Press(ImGui.GetTime());

        gamepad.Refresh();
        var screenshotPath = Environment.GetEnvironmentVariable("IGNITE_SCREENSHOT");
        var frameCount = 0;
        var running = true;
        while (running && !services.Updater.InstallRequested)
        {
            frameCount++;
            SdlHost.PumpEvents(e =>
            {
                var type = (SDLEventType)e.Type;
                if (type == SDLEventType.Quit)
                    running = false;
                if (type == SDLEventType.WindowCloseRequested)
                {
                    // While streaming, closing the window ends the stream and returns to the launcher.
                    if (streams.Active)
                        streams.Stop();
                    else
                        running = false;
                }

                if (type == SDLEventType.GamepadAdded)
                    gamepad.Use(e.Gdevice.Which);
                if (type == SDLEventType.GamepadRemoved)
                    gamepad.Refresh();
                if (type is SDLEventType.AudioDeviceAdded or SDLEventType.AudioDeviceRemoved)
                    haptics.Refresh();
                if (type == SDLEventType.WindowDisplayScaleChanged)
                    Theme.Apply(host.ContentScale);
                overlay.HandleShortcut(e, streams.Active);
                if (type == SDLEventType.KeyDown && e.Key.Repeat == 0)
                {
                    if (e.Key.Scancode == SDLScancode.F1 && streams.Active)
                        overlay.ToggleSettings();
                    if (e.Key.Scancode == SDLScancode.F11)
                        host.SetFullscreen(fullscreen = !fullscreen);
                }
            });

            host.SetVSync(services.Settings.Current.VSync);
            host.BeginFrame();
            streams.Update();
            if (streams.Active)
            {
                // While the stream settings have keyboard or gamepad focus the console sees an idle controller, so nothing stays held.
                var input = ImGui.GetIO().WantCaptureKeyboard ? ControllerState.Idle : gamepad.Read(KeyboardInput.Read());
                streams.Render(host.OutputSize, host.RefreshRate, psButton.Apply(input, ImGui.GetTime()));
                overlay.Draw(streams.Current!, fullscreen);
            }
            else
            {
                if (fullscreen && streams.Current is not null)
                    host.SetFullscreen(fullscreen = false);
                shell.Draw(streams.Current);
            }

            var capture = screenshotPath is not null && frameCount == ScreenshotFrame;
            host.EndFrame(capture ? screenshotPath : null);
            if (capture)
                running = false;
        }

        streams.DisposeAsync().AsTask().GetAwaiter().GetResult();
        services.Settings.Save(services.Settings.Current with { Window = host.Bounds(services.Settings.Current.Window) });
        services.Updater.InstallIfRequested();
        services.DisposeAsync().AsTask().GetAwaiter().GetResult();
        return 0;
    }
}
