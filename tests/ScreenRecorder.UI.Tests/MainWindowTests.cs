using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using ScreenRecorder.Core.Mouse;
using ScreenRecorder.Core.Overlay;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Core.Timing;
using ScreenRecorder.Core.Transcription;
using ScreenRecorder.Core.Video;
using ScreenRecorder.Recording;
using ScreenRecorder.UI.Backend;
using ScreenRecorder.UI.ViewModels;
using ScreenRecorder.UI.Views;

namespace ScreenRecorder.UI.Tests;

public class MainWindowTests : UiTest
{
    [Fact]
    public Task WindowsHaveTheAppIcon() => Run(async w =>
    {
        Assert.NotNull(w.Icon);
        w.ViewModel.PreviewCommand.Execute(null);
        await Until(() => Viewer is not null && w.ViewModel.PreviewCommand.CanExecute(null));
        Assert.NotNull(Viewer!.Icon);
    });

    [Fact]
    public async Task SettingsSurviveOpeningEveryPageAndClosing()
    {
        Backend.Ffmpeg = "/ffmpeg";
        var s = new RecordingSettings
        {
            OutputFolder = "/somewhere", Project = "Demo", FfmpegPath = "/ffmpeg", WriteOtioTimeline = false, PreviewLayout = "presenter", PreviewMirrored = true, ExcludeRecorderWindowFromCapture = false,
            CameraOverlay = new CameraOverlaySettings { Style = CameraOverlayStyle.FullFrame, SizePercent = 35, MarginPercent = 6 },
            Screen = new ScreenSettings
            {
                Source = CaptureSourceKind.Region, MonitorDevice = @"\\.\DISPLAY2", RegionX = -10, RegionY = 20, RegionWidth = 640, RegionHeight = 480,
                FrameRate = "23.976", EncoderPreset = "prores-4444", CaptureCursor = true, HideCaptureBorder = false, ExtraFfmpegArgs = "-crf 12",
            },
            Cameras = [new() { DeviceName = "Logitech BRIO", SymbolicLink = "cam1", Width = 800, Height = 600, FrameRate = "15", EncoderPreset = "png", ModeKey = "NV12:1280x720@30/1" }],
            Audio = new AudioSettings { Devices = [new() { DeviceId = "in2", Name = "Line In (Realtek Audio)" }], KeepAliveLoopback = false, LatencyCompensationMs = -12.5 },
            Mouse = new MouseSettings { SampleRateHz = 240, RecordRawMoves = true, RenderOverlay = false, OverlayScale = 1.25, OverlayClicks = false, OverlayCodec = OverlayCodec.QtAnimation },
            Transcription = new TranscriptionSettings { Enabled = true, Sources = TranscriptionSources.All, Model = "medium", CustomModelPath = "/m.bin", Language = "de", UseGpu = true },
            Timecode = new TimecodeSettings { Mode = TimecodeMode.Custom, CustomStart = "10:00:00:00", DropFrame = true, AlignStartToWholeSecond = false },
        };
        await Run(async w =>
        {
            await Until(() => w.ViewModel.Cameras.Cameras[0].Modes.Count == 3);
            foreach (var p in w.ViewModel.Pages)
            {
                w.ViewModel.Page = p;
                await Until(() => true);
            }
        }, s);
        Assert.Equal(s.ToJson(), SavedSettings().ToJson());
    }

    [Fact]
    public async Task ClosingBeforeDevicesAreListedKeepsThem()
    {
        var s = new RecordingSettings { Cameras = [new() { DeviceName = "X", SymbolicLink = "x" }] };
        s.Audio.Devices = [new() { DeviceId = "in1", Name = "Mic" }];
        await Run(_ => Task.CompletedTask, s, waitForDevices: false);
        Assert.Equal("x", Assert.Single(SavedSettings().Cameras).SymbolicLink);
        Assert.Equal("in1", Assert.Single(SavedSettings().Audio.Devices).DeviceId);
    }

    [Fact]
    public Task TheOverviewDescribesTheSetupAndLinksToEachPage() => Run(async w =>
    {
        var vm = w.ViewModel;
        Assert.Same(vm.Overview, vm.Page);
        await Until(() => vm.Overview.TrackCount == 2); // screen and mouse
        Assert.False(vm.Overview.HasProblems);

        vm.Cameras.Cameras[0].IsEnabled = true;
        vm.Audio.Inputs[0].IsEnabled = true;
        await Until(() => vm.Overview.TrackCount == 4);
        Assert.StartsWith("Logitech BRIO: 1280 × 720", Assert.Single(vm.Cameras.Details));
        var shown = w.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.Contains("Microphone (Shure MV7)", shown);

        foreach (var page in vm.Overview.Pages)
        {
            vm.Page = vm.Overview;
            await Until(() => true);
            var link = w.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("link") && b.CommandParameter == page);
            link.Focus();
            w.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            w.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            await Until(() => vm.Page == page);
        }
    });

    [Fact]
    public Task TheOverviewWarnsAboutWhatWouldStopARecording() => Run(async w =>
    {
        var vm = w.ViewModel;
        vm.Screen.IsEnabled = false;
        vm.Output.Folder = "";
        await Until(() => vm.Overview.Problems.Count == 2);
        Assert.Equal("Needs attention", vm.Overview.Summary);
        vm.Screen.IsEnabled = true;
        vm.Output.Folder = "/out";
        await Until(() => !vm.Overview.HasProblems);
    });

    [Fact]
    public Task TheLogShowsTheStartOfLongLinesAndTheNewestLine() => Run(async w =>
    {
        var vm = w.ViewModel;
        vm.StartStopCommand.Execute(null);
        await Until(() => vm.IsRecording);
        Assert.DoesNotContain(w.GetVisualDescendants().OfType<LogView>(), l => l.IsEffectivelyVisible);
        vm.ToggleLogCommand.Execute(null);
        await Until(() => w.GetVisualDescendants().OfType<LogView>().Any(l => l.IsEffectivelyVisible));
        for (var i = 0; i < 60; i++) vm.Activity.Log($"ffmpeg {i} " + string.Join(" ", Enumerable.Repeat("-option value", 40)));
        var scroll = w.GetVisualDescendants().OfType<LogView>().Single(l => l.IsEffectivelyVisible).GetVisualDescendants().OfType<ScrollViewer>().First();
        await Until(() => scroll.Offset.Y > 0 && scroll.Offset.Y >= scroll.Extent.Height - scroll.Viewport.Height - 1);
        Assert.Equal(0, scroll.Offset.X);
        vm.StartStopCommand.Execute(null);
        await Until(() => vm.IsIdle);
    });

    [Fact]
    public Task FinishingShowsABarPerFile() => Run(async w =>
    {
        var (vm, session) = (w.ViewModel, Backend.Session);
        session.StopGate = new TaskCompletionSource();
        session.Finish["screen"] = FinishStatus.Encoding(1000, 1050, 1200);
        session.Finish["camera-1"] = FinishStatus.Saving;
        vm.StartStopCommand.Execute(null);
        await Until(() => vm.IsRecording);
        vm.StartStopCommand.Execute(null);
        Assert.Equal(["screen", "camera-1", "audio-1", "audio-2", "mouse", "cursor"], vm.FinishItems.Select(i => i.Id));
        var (screen, camera) = (vm.FinishItems[0], vm.FinishItems[1]);
        Assert.Equal((25, "Encoding, 150 frames left", false), (screen.Percent, screen.Text, screen.IsIndeterminate));
        Assert.Equal(("Saving", true), (camera.Text, camera.IsIndeterminate));
        Assert.Equal("Saved", vm.FinishItems[2].Text);
        Assert.Equal("Finishing… 3 of 5 files done", vm.LiveHeading);
        await Until(() => w.GetVisualDescendants().OfType<ProgressBar>().Count(b => b.IsEffectivelyVisible) == 6);
        Assert.False(vm.IsLogOpen);

        session.Finish["screen"] = FinishStatus.Encoding(1000, 1150, 1200);
        await Until(() => screen.Percent == 75); // through the window's timer
        Assert.Same(screen, vm.FinishItems[0]);

        session.Finish.Clear();
        session.StopGate.SetResult();
        await Until(() => vm.IsIdle);
        Assert.Equal(("Saved", 100), (screen.Text, screen.Percent));
    });

    [Fact]
    public Task TheLogOpensOnceWhenATrackFails() => Run(async w =>
    {
        var (vm, session) = (w.ViewModel, Backend.Session);
        session.StopGate = new TaskCompletionSource();
        vm.StartStopCommand.Execute(null);
        await Until(() => vm.IsRecording);
        Assert.False(vm.IsLogOpen);
        vm.StartStopCommand.Execute(null);
        session.Errors["screen"] = "Encoder failed.";
        await Until(() => vm.IsLogOpen);
        Assert.Equal(("Finished with a problem", "Encoder failed."), (vm.FinishItems[0].Text, vm.FinishItems[0].Error));
        vm.ToggleLogCommand.Execute(null);
        vm.UpdateLive();
        Assert.False(vm.IsLogOpen);
        session.StopGate.SetResult();
        await Until(() => vm.IsIdle);
    });

    [Fact]
    public Task HotkeyStartsAndStops() => Run(async w =>
    {
        var vm = w.ViewModel;
        Backend.Hotkey!();
        await Until(() => vm.IsRecording);
        Assert.Equal("00:12:34", vm.Clock);
        Assert.Equal(5, vm.Tracks.Count);
        Assert.Equal(@"\\.\DISPLAY1", Backend.Target!.Monitor!.DeviceName);
        Backend.Hotkey!();
        await Until(() => vm.IsIdle);
        Assert.Equal(1, Backend.Session.Stops);
        Assert.True(Backend.Session.Disposed);
        vm.OpenLastFolderCommand.Execute(null);
        Assert.Equal(Backend.Session.Folder, Backend.OpenedFolder);
    });

    [Fact]
    public Task ATranscriptNeedsAMicrophoneAndADownloadedModel() => Run(async w =>
    {
        var vm = w.ViewModel;
        Assert.Equal("Off", vm.Transcript.Summary);
        vm.Transcript.IsEnabled = true;
        Assert.Contains("under Audio", vm.Transcript.Note);
        vm.Audio.Inputs[0].IsEnabled = true;
        Assert.Null(vm.Transcript.Note);
        vm.Transcript.Model = vm.Transcript.Models[^1]; // a file of one's own
        Assert.True(vm.Transcript.IsCustom);
        Assert.False(vm.Transcript.CanDownload);
        await Until(() => vm.Overview.HasProblems);
        Assert.Contains("model file", Assert.Single(vm.Overview.Problems));
        vm.Transcript.CustomPath = SettingsPath; // any file that exists
        await Until(() => !vm.Overview.HasProblems);
        vm.Transcript.Model = vm.Transcript.Models.Single(m => m.Id == "base.en");
        Assert.False(vm.Transcript.CanChooseLanguage);
    });

    [Fact]
    public Task TheTranscriptIsShownLiveAndItsRestCanBeSkipped() => Run(async w =>
    {
        var vm = w.ViewModel;
        Backend.Session.Caption = "Hello and welcome.";
        Backend.Session.Finish["transcript-audio-2"] = FinishStatus.Transcribing(120, 90);
        Backend.Session.TranscriptGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.StartStopCommand.Execute(null);
        await Until(() => vm.IsRecording);
        Assert.Equal("Hello and welcome.", vm.Caption);
        vm.StartStopCommand.Execute(null);
        await Until(() => vm.CanSkipTranscript);
        Assert.Equal("Skip the rest of the transcript", vm.RecordButtonText);
        var item = vm.FinishItems.Single(i => i.Id == "transcript-audio-2");
        Assert.Equal(("Transcribing, 0:01:30 of speech left", 25), (item.Text, item.Percent));
        Assert.Equal("Finishing the transcript…", vm.LiveHeading);
        Backend.Hotkey!(); // too easily pressed by mistake here
        await Until(() => true);
        Assert.True(vm.CanSkipTranscript);
        vm.StartStopCommand.Execute(null);
        await Until(() => vm.IsIdle);
        Assert.Null(vm.Dialog);
        Assert.False(vm.CanSkipTranscript);
        Assert.Equal(1, Backend.Session.Stops);
    });

    [Fact]
    public Task StartCanBeCancelledWhileASystemPickerIsOpen() => Run(async w =>
    {
        var vm = w.ViewModel;
        Backend.Session.StartGate = new TaskCompletionSource();
        Backend.Session.Phase = RecordingPhase.Arming;
        vm.StartStopCommand.Execute(null);
        await Until(() => Backend.Started is not null);
        Assert.Equal("Cancel", vm.RecordButtonText);
        vm.StartStopCommand.Execute(null);
        await Until(() => vm.IsIdle);
        Assert.Null(vm.Dialog);
        Assert.True(Backend.Session.Disposed);
    });

    [Fact]
    public Task ProblemsAreShownAndDismissedWithEscape() => Run(async w =>
    {
        var vm = w.ViewModel;
        vm.Screen.IsEnabled = false;
        vm.StartStopCommand.Execute(null);
        await Until(() => vm.Dialog is not null);
        Assert.Contains("Nothing selected to record.", vm.Dialog!.Message);
        Backend.Hotkey!(); // ignored behind a dialog
        await Until(() => true);
        Assert.True(vm.IsIdle);
        w.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        await Until(() => vm.Dialog is null);
        Assert.Null(Backend.Started);
    });

    [Fact]
    public Task FailedStartShowsTheError() => Run(async w =>
    {
        Backend.Session.StartError = new InvalidOperationException("No encoder.");
        w.ViewModel.StartStopCommand.Execute(null);
        await Until(() => w.ViewModel.Dialog is not null);
        Assert.Equal("No encoder.", w.ViewModel.Dialog!.Message);
        Assert.True(w.ViewModel.IsIdle);
        w.ViewModel.Dialog.AcceptCommand.Execute(null);
        await Until(() => w.ViewModel.Dialog is null);
    });

    [Fact]
    public Task FailedStopReturnsToIdle() => Run(async w =>
    {
        Backend.Session.StopError = new IOException("Disk full.");
        w.ViewModel.StartStopCommand.Execute(null);
        await Until(() => w.ViewModel.IsRecording);
        w.ViewModel.StartStopCommand.Execute(null);
        await Until(() => w.ViewModel.Dialog is not null);
        Assert.True(w.ViewModel.IsIdle);
        Assert.True(Backend.Session.Disposed);
        w.ViewModel.Dialog!.AcceptCommand.Execute(null);
        await Until(() => w.ViewModel.Dialog is null);
    });

    [Fact]
    public Task MissingPermissionsAskFirst() => Run(async w =>
    {
        Backend.Permissions.Add("Allow screen recording.");
        w.ViewModel.StartStopCommand.Execute(null);
        await Until(() => w.ViewModel.Dialog is not null);
        Assert.Null(Backend.Started);
        w.ViewModel.Dialog!.CancelCommand.Execute(null);
        await Until(() => w.ViewModel.IsIdle);
        Assert.Null(Backend.Started);
    });

    [Fact]
    public Task ClosingWhileRecordingStopsAndSavesFirst() => Run(async w =>
    {
        var closed = false;
        w.Closed += (_, _) => closed = true;
        w.ViewModel.StartStopCommand.Execute(null);
        await Until(() => w.ViewModel.IsRecording);
        w.Close();
        await Until(() => w.ViewModel.Dialog is not null);
        Assert.False(closed);
        w.ViewModel.Dialog!.AcceptCommand.Execute(null);
        await Until(() => closed);
        Assert.Equal(1, Backend.Session.Stops);
    });

    [Fact]
    public async Task WithoutFfmpegItsEncodersAreReplaced()
    {
        var s = new RecordingSettings { Cameras = [new() { DeviceName = "Logitech BRIO", SymbolicLink = "cam1", EncoderPreset = "x264" }] };
        s.Screen.EncoderPreset = "prores-hq";
        s.Mouse.OverlayCodec = OverlayCodec.ProRes4444;
        await Run(async w =>
        {
            await Until(() => w.ViewModel.Screen.Encoder!.Preset.IsBuiltIn && w.ViewModel.Cameras.Cameras[0].Encoder!.Preset.IsBuiltIn);
            Assert.Equal(OverlayCodec.PngBuiltin, w.ViewModel.Mouse.OverlayCodec!.Codec);
        }, s);
    }

    [Fact]
    public Task PickingACameraModeSetsSizeAndRate() => Run(async w =>
    {
        var cam = w.ViewModel.Cameras.Cameras[1];
        cam.IsEnabled = true;
        await Until(() => cam.Modes.Count == 3);
        cam.Mode = cam.Modes[1];
        Assert.Equal((1920, 1080, "60"), (cam.Width, cam.Height, cam.FrameRate));
    });

    [Fact]
    public Task RefreshingKeepsWhatWasUnticked() => Run(async w =>
    {
        var audio = w.ViewModel.Audio;
        audio.Inputs[0].IsEnabled = false;
        var old = audio.Inputs;
        await audio.RefreshAsync();
        Assert.NotSame(old, audio.Inputs);
        Assert.False(audio.Inputs[0].IsEnabled);
    }, new RecordingSettings { Audio = new AudioSettings { Devices = [new() { DeviceId = "in1" }] } });

    [Fact]
    public Task AFrameRateCanBeTypedOrPicked() => Run(async w =>
    {
        var vm = w.ViewModel.Screen;
        w.ViewModel.Page = vm;
        await Until(() => true);
        var box = w.GetVisualDescendants().OfType<ComboBox>().First(c => c.IsEditable);
        Assert.Equal("60", box.Text);
        var input = box.GetVisualDescendants().OfType<TextBox>().First();
        input.Focus();
        input.SelectAll();
        w.KeyTextInput("72");
        await Until(() => vm.FrameRate == "72");
        box.SelectedItem = "29.97";
        await Until(() => vm.FrameRate == "29.97");
    });

    [Fact]
    public Task ARegionCanBeDrawn() => Run(async w =>
    {
        RegionSelectorWindow? overlay = null;
        using var opened = Window.WindowOpenedEvent.AddClassHandler<RegionSelectorWindow>((o, _) => overlay = o);
        var vm = w.ViewModel.Screen;
        vm.Source = CaptureSourceKind.Region;

        vm.SelectRegionCommand.Execute(null);
        Assert.False(w.IsVisible);
        await Until(() => overlay is not null);
        overlay!.MouseDown(new Point(400, 300), Avalonia.Input.MouseButton.Left);
        overlay!.MouseMove(new Point(200, 250));
        overlay!.MouseUp(new Point(100, 150), Avalonia.Input.MouseButton.Left);
        await Until(() => w.IsVisible);
        Assert.Equal((100, 150, 300, 150), (vm.RegionX, vm.RegionY, vm.RegionWidth, vm.RegionHeight));

        overlay = null;
        vm.SelectRegionCommand.Execute(null);
        await Until(() => overlay is not null);
        overlay!.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        await Until(() => w.IsVisible);
        Assert.Equal(300, vm.RegionWidth); // unchanged
    });

    [Fact]
    public Task NumbersCanBeTyped() => Run(async w =>
    {
        var vm = w.ViewModel.Screen;
        w.ViewModel.Page = vm;
        vm.Source = CaptureSourceKind.Region;
        await Until(() => true);
        var box = w.GetVisualDescendants().OfType<NumericUpDown>().First(n => n.Value == 1280);
        box.Value = 1920;
        Assert.Equal(1920, vm.RegionWidth);
        box.Value = null; // emptied while typing: keeps the last number
        Assert.Equal(1920, vm.RegionWidth);
    });

    [Fact]
    public Task TheWindowIsOnlyHiddenWhileItsScreenIsCaptured() => Run(async w =>
    {
        var vm = w.ViewModel;
        bool Hidden() => vm.Output.CapturingScreen; // headless windows have no handle to hide
        async Task Toggle(Func<bool> until) { vm.StartStopCommand.Execute(null); await Until(until); }

        Assert.False(Hidden());

        Backend.Session.StartGate = new TaskCompletionSource();
        vm.StartStopCommand.Execute(null);
        await Until(Hidden); // before the capture opens
        Backend.Session.StartGate.SetResult();
        await Until(() => vm.IsRecording);
        Assert.True(Hidden());
        await Toggle(() => vm.IsIdle);
        Assert.False(Hidden());

        Backend.Session.StartError = new InvalidOperationException("No.");
        await Toggle(() => vm.Dialog is not null);
        Assert.False(Hidden());
        vm.Dialog!.CancelCommand.Execute(null);
        await Until(() => vm.Dialog is null);
        Backend.Session.StartError = null;

        vm.PreviewCommand.Execute(null);
        await Until(() => Viewer is not null && !vm.IsOpeningPreview);
        Assert.True(Hidden());
        Viewer!.Close();
        await Until(() => !Hidden());

        vm.Screen.Source = CaptureSourceKind.Window;
        await Toggle(() => vm.IsRecording);
        Assert.False(Hidden());
        await Toggle(() => vm.IsIdle);

        vm.Screen.Source = CaptureSourceKind.Monitor;
        Backend.Session.StopError = new IOException("Disk full.");
        await Toggle(() => vm.IsRecording);
        Assert.True(Hidden());
        await Toggle(() => vm.Dialog is not null);
        Assert.False(Hidden());
        vm.Dialog!.CancelCommand.Execute(null);
        await Until(() => vm.Dialog is null);
    });

    [Fact]
    public Task AnOpenViewerAndALateTranscriptHideTheWindowOnlyAsNeeded() => Run(async w =>
    {
        var vm = w.ViewModel;
        vm.PreviewCommand.Execute(null);
        await Until(() => Viewer is not null && !vm.IsOpeningPreview);
        Assert.True(vm.Output.CapturingScreen);

        // The viewer now shows the recording, which is of a single window, and goes on with that window.
        vm.Screen.Source = CaptureSourceKind.Window;
        vm.StartStopCommand.Execute(null);
        await Until(() => vm.IsRecording);
        Assert.NotNull(Viewer);
        Assert.False(vm.Output.CapturingScreen);
        vm.StartStopCommand.Execute(null);
        await Until(() => vm.IsIdle);
        Assert.False(vm.Output.CapturingScreen);

        vm.Screen.Source = CaptureSourceKind.Monitor;
        vm.StartStopCommand.Execute(null);
        await Until(() => vm.IsRecording);
        vm.StartStopCommand.Execute(null);
        await Until(() => vm.IsIdle);
        Assert.True(vm.Output.CapturingScreen); // the viewer captures the monitor itself again
        Viewer!.Close();
        await Until(() => !vm.Output.CapturingScreen);

        Backend.Session.TranscriptGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.StartStopCommand.Execute(null);
        await Until(() => vm.IsRecording);
        Assert.True(vm.Output.CapturingScreen);
        vm.StartStopCommand.Execute(null);
        await Until(() => vm.IsFinishing && !vm.Output.CapturingScreen); // only the transcript is left
        Backend.Session.SkipTranscript();
        await Until(() => vm.IsIdle);
        Assert.False(vm.Output.CapturingScreen);
    });

    [Fact]
    public void HidingTheWindowNeedsBothTheSettingAndACapture()
    {
        var output = new OutputViewModel(Backend, new Shell(), new FfmpegViewModel(Backend, new Shell(), new EncoderCatalog(Backend.EncoderPresets), _ => { }), new UpdateViewModel(new NoUpdater(), new Shell(), _ => { }, () => true));
        output.Load(new RecordingSettings { OutputFolder = "/out" });
        Assert.True(output.ExcludeWindow);
        Assert.NotEqual(true, Backend.Excluded);
        output.CapturingScreen = true;
        Assert.True(Backend.Excluded);
        output.ExcludeWindow = false; // also works during a recording
        Assert.False(Backend.Excluded);
        output.ExcludeWindow = true;
        Assert.True(Backend.Excluded);
        output.CapturingScreen = false;
        Assert.False(Backend.Excluded);
    }

    private sealed class Shell : IShell
    {
        public nint WindowHandle => 1;
        public Task<string?> PickFolderAsync(string title, string? start) => Task.FromResult<string?>(null);
        public Task<string?> PickFileAsync(string title) => Task.FromResult<string?>(null);
        public Task<RectI?> SelectRegionAsync() => Task.FromResult<RectI?>(null);
        public void ShowPreview(LayoutPreviewViewModel preview) { }
        public void Activate() { }
        public void OpenUri(Uri uri) { }
        public void Close() { }
    }
}
