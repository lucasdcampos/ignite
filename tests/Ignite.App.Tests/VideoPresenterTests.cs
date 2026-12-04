using Hexa.NET.SDL3;
using Ignite.App.Video;
using Ignite.Core.Settings;
using Ignite.Media;
using Ignite.Media.Tests;
using Xunit.Abstractions;

namespace Ignite.App.Tests;

[CollectionDefinition("SDL video", DisableParallelization = true)]
public sealed class SdlVideoTestsGroup;

/// <summary>Decodes real clips and presents every scheduled step on SDL's Direct3D 11 device.</summary>
[Collection("SDL video")]
public sealed unsafe class VideoPresenterTests(ITestOutputHelper output)
{
    private static readonly bool[] ImageAdjustmentStates = [true, false, true];

    [FfmpegTheory]
    [InlineData("testsrc-320x240.hevc", VideoCodecKind.Hevc)]
    [InlineData("testsrc-320x240-pq.hevc", VideoCodecKind.Hevc)]
    [InlineData("testsrc-320x240.h264", VideoCodecKind.H264)]
    public void ModesApplyDuringPlaybackAndPresentAllIntermediatePictures(string fixture, VideoCodecKind codec)
    {
        WithRenderer((renderer, pointer) =>
        {
            var clock = new PresentationClock();
            using var presenter = new VideoPresenter(renderer, pointer, clock) { RefreshRate = 120 };
            var units = FfmpegTestEnvironment.SplitAccessUnits(
                File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture)), codec);
            var refresh = 0;
            foreach (var mode in new[] { SmoothMotionMode.Off, SmoothMotionMode.Fps120, SmoothMotionMode.Fps60, SmoothMotionMode.Off })
            {
                var generatedAtSwitch = presenter.FramesInterpolated;
                presenter.SmoothMotion = mode;
                presenter.Draw(320, 240);
                Assert.Equal(generatedAtSwitch, presenter.FramesInterpolated);
                Assert.Equal(mode == SmoothMotionMode.Off ? SmoothMotionState.Off : SmoothMotionState.StandingBy, presenter.SmoothMotionState);

                using var decoder = new VideoDecoder(codec, new VideoDecoderOptions(SharedD3D11Device: pointer));
                var activeIntervals = 0;
                var picturesBefore = presenter.FramesPresented;
                foreach (var unit in units)
                {
                    clock.SetRefresh(refresh);
                    var before = presenter.FramesInterpolated;
                    decoder.Decode(unit, presenter);
                    Draw(renderer, presenter);
                    var active = presenter.SmoothMotionState == SmoothMotionState.Active;
                    for (var step = 1; step < 4; step++)
                    {
                        clock.SetRefresh(refresh + step);
                        Draw(renderer, presenter);
                    }

                    var expected = !active ? 0 : mode == SmoothMotionMode.Fps120 ? 3 : 1;
                    Assert.Equal(expected, presenter.FramesInterpolated - before);
                    if (active)
                        activeIntervals++;
                    refresh += 4;
                }

                Assert.InRange(presenter.FramesPresented - picturesBefore, 9, 10);
                Assert.Equal((320, 240), presenter.VideoSize);
                if (mode != SmoothMotionMode.Off)
                    Assert.True(activeIntervals >= 5, "The decoded clip never reached a stable interpolation cadence.");
                output.WriteLine($"{fixture}, {mode}: {activeIntervals} active pairs, {presenter.FramesInterpolated - generatedAtSwitch} generated pictures; decoder {decoder.HardwareDevice ?? "software"}.");
            }

            presenter.Clear();
            Draw(renderer, presenter);
            Assert.Equal(SmoothMotionState.Off, presenter.SmoothMotionState);
        });
    }

    [FfmpegTheory]
    [InlineData("testsrc-320x240.hevc", VideoCodecKind.Hevc)]
    [InlineData("testsrc-320x240-pq.hevc", VideoCodecKind.Hevc)]
    [InlineData("testsrc-320x240.h264", VideoCodecKind.H264)]
    public void ImageAdjustmentsBypassMatchesUnfilteredPicturesAndResumesTheSavedFilters(string fixture, VideoCodecKind codec)
    {
        WithRenderer((renderer, pointer) =>
        {
            var clock = new PresentationClock();
            var enhancement = Enhancement.From(new AppSettings { Sharpness = Sharpness.High, SaturationPercent = 150 });
            using var presenter = new VideoPresenter(renderer, pointer, clock)
            {
                RefreshRate = 120,
                SmoothMotion = SmoothMotionMode.Fps120,
                Enhancement = enhancement,
            };
            using var reference = new VideoPresenter(renderer, pointer, clock);
            var units = FfmpegTestEnvironment.SplitAccessUnits(
                File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture)), codec);
            var refresh = 0;
            foreach (var enabled in ImageAdjustmentStates)
            {
                presenter.ImageAdjustmentsEnabled = enabled;
                var generated = presenter.FramesInterpolated;
                // A mode change must discard the old pair's pending steps even without new input.
                Draw(renderer, presenter);
                Assert.Equal(generated, presenter.FramesInterpolated);
                Assert.Equal(enabled ? SmoothMotionState.StandingBy : SmoothMotionState.Off, presenter.SmoothMotionState);
                using var decoder = new VideoDecoder(codec, new VideoDecoderOptions(SharedD3D11Device: pointer));
                using var referenceDecoder = new VideoDecoder(codec, new VideoDecoderOptions(SharedD3D11Device: pointer));
                var changedPictures = 0;
                foreach (var unit in units)
                {
                    clock.SetRefresh(refresh);
                    decoder.Decode(unit, presenter);
                    referenceDecoder.Decode(unit, reference);
                    var expected = Draw(renderer, reference);
                    var actual = Draw(renderer, presenter);
                    if (!enabled)
                        Assert.Equal(expected, actual);
                    else if (!expected.AsSpan().SequenceEqual(actual))
                        changedPictures++;
                    for (var step = 1; step < 4; step++)
                    {
                        clock.SetRefresh(refresh + step);
                        Draw(renderer, presenter);
                    }
                    refresh += 4;
                }

                Assert.Equal(SmoothMotionMode.Fps120, presenter.SmoothMotion);
                Assert.Equal(enhancement, presenter.Enhancement);
                if (enabled)
                {
                    Assert.True(changedPictures >= 5, "Saved sharpness and saturation were not applied.");
                    Assert.True(presenter.FramesInterpolated - generated >= 15, "Saved interpolation did not resume.");
                    // Leave pending quarter steps for the following bypass to cancel.
                    clock.SetRefresh(refresh);
                    decoder.Decode(units[0], presenter);
                    Draw(renderer, presenter);
                    refresh++;
                }
                else
                {
                    Assert.Equal(generated, presenter.FramesInterpolated);
                    Assert.Equal(SmoothMotionState.Off, presenter.SmoothMotionState);
                }
                output.WriteLine($"{fixture}, image adjustments {enabled}: {changedPictures} adjusted pictures; bypass compared pixel for pixel with unfiltered output.");
            }
        });
    }

    private void WithRenderer(Action<SDLRendererPtr, nint> exercise)
    {
        if (!OperatingSystem.IsWindows())
        {
            output.WriteLine("Direct3D 11 presentation needs Windows; not exercised.");
            return;
        }
        if (string.Equals(Environment.GetEnvironmentVariable("SDL_VIDEO_DRIVER"), "dummy", StringComparison.OrdinalIgnoreCase))
        {
            output.WriteLine("The SDL dummy video driver has no Direct3D 11 renderer; presentation not exercised.");
            return;
        }

        Assert.True(SDL.InitSubSystem(SDL.SDL_INIT_VIDEO));
        var window = SDL.CreateWindow("Ignite presentation test", 320, 240, (ulong)SDLWindowFlags.Hidden);
        Assert.False(window.IsNull);
        try
        {
            var renderer = SDL.CreateRenderer(window, "direct3d11");
            Assert.False(renderer.IsNull);
            try
            {
                var pointer = (nint)SDL.GetPointerProperty(SDL.GetRendererProperties(renderer), "SDL.renderer.d3d11.device", null);
                Assert.NotEqual(0, pointer);
                exercise(renderer, pointer);
            }
            finally
            {
                SDL.DestroyRenderer(renderer);
            }
        }
        finally
        {
            SDL.DestroyWindow(window);
            SDL.QuitSubSystem(SDL.SDL_INIT_VIDEO);
        }
    }

    private static byte[] Draw(SDLRendererPtr renderer, VideoPresenter presenter)
    {
        Assert.True(SDL.RenderClear(renderer));
        presenter.Draw(320, 240);
        var surface = SDL.RenderReadPixels(renderer, null);
        Assert.False(surface.IsNull);
        var pixels = new ReadOnlySpan<byte>(surface.Pixels, surface.Pitch * surface.H).ToArray();
        SDL.DestroySurface(surface);
        Assert.True(SDL.RenderPresent(renderer));
        return pixels;
    }

    private sealed class PresentationClock : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void SetRefresh(int refresh) => _ticks = (long)Math.Round(refresh * (TimeSpan.TicksPerSecond / 120.0));
    }
}
