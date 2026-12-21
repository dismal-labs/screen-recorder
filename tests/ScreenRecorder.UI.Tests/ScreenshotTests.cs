using Avalonia;
using Avalonia.Headless;
using Avalonia.Styling;
using Avalonia.Threading;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Core.Video;
using ScreenRecorder.Recording;
using ScreenRecorder.UI.ViewModels;
using ScreenRecorder.UI.Views;

namespace ScreenRecorder.UI.Tests;

public class ScreenshotTests : UiTest
{
    /// <summary>Set SCREENSHOT_DIR to keep the pictures.</summary>
    private static readonly string? Dir = Environment.GetEnvironmentVariable("SCREENSHOT_DIR");

    private static async Task Shoot(Avalonia.Controls.Window w, string name)
    {
        for (var i = 0; i < 25; i++) // let transitions finish
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            await Task.Delay(10);
        }
        using var frame = w.CaptureRenderedFrame();
        Assert.NotNull(frame);
        if (Dir is null) return;
        Directory.CreateDirectory(Dir);
        frame.Save(Path.Combine(Dir, name + ".png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
    }

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public async Task EveryPageRendersWithoutBindingErrors(string theme)
    {
        BindingErrors.Messages.Clear();
        Backend.EncoderPresets = EncoderPreset.For(DesktopPlatform.Windows); // the same pictures on every OS
        var settings = new RecordingSettings { OutputFolder = @"C:\Users\demo\Videos\ScreenRecorder", Project = "Demo" };
        settings.Screen.EncoderPreset = "mf-h264";
        settings.Transcription = new() { Enabled = true, Model = "custom", CustomModelPath = typeof(ScreenshotTests).Assembly.Location };
        Backend.Session.Caption = "And this is where the timeline comes in: every track starts at the same moment.";
        settings.Audio.Devices = [new() { DeviceId = "out1", Loopback = true }, new() { DeviceId = "in1" }];
        settings.Cameras = [new() { DeviceName = "Logitech BRIO", SymbolicLink = "cam1", Width = 1920, Height = 1080, FrameRate = "30", EncoderPreset = "mf-h264" }];
        await Run(async w =>
        {
            Application.Current!.RequestedThemeVariant = theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light;
            var vm = w.ViewModel;
            foreach (var page in vm.Pages)
            {
                // The Windows encoders only validate elsewhere with ffmpeg; the Output page is shown without it.
                Backend.Ffmpeg = page == vm.Output ? null : "/ffmpeg";
                await vm.Ffmpeg.DetectAsync();
                vm.Page = page;
                await Shoot(w, $"{theme}-{page.Title.ToLowerInvariant()}");
            }
            vm.Page = vm.Transcript;
            vm.Transcript.Model = vm.Transcript.Models.Single(m => m.Id == "small");
            await Shoot(w, $"{theme}-transcript-model");
            vm.Transcript.Model = vm.Transcript.Models[^1];
            vm.Page = vm.Overview;
            vm.Output.Folder = "";
            await Until(() => vm.Overview.HasProblems);
            await Shoot(w, $"{theme}-overview-problem");
            vm.Output.Folder = settings.OutputFolder;
            vm.Page = vm.Screen;
            vm.Screen.Source = CaptureSourceKind.Region;
            await Shoot(w, $"{theme}-region");
            vm.Cameras.Cameras[1].IsEnabled = true;
            vm.PreviewCommand.Execute(null);
            await Until(() => Viewer is not null && vm.PreviewCommand.CanExecute(null));
            await Until(() => ((LayoutPreviewViewModel)Viewer!.DataContext!).Status.Contains("640x360"));
            await Shoot(Viewer!, $"{theme}-preview");
            Viewer!.WindowState = Avalonia.Controls.WindowState.FullScreen;
            ((LayoutPreviewViewModel)Viewer.DataContext!).Mirrored = true;
            await Shoot(Viewer, $"{theme}-preview-fullscreen");
            vm.StartStopCommand.Execute(null);
            await Until(() => vm.IsRecording);
            await Shoot(w, $"{theme}-recording");
            Assert.False(vm.TryClose());
            await Shoot(w, $"{theme}-dialog");
            vm.Dialog!.CancelCommand.Execute(null);
            await Until(() => vm.Dialog is null);
            var session = Backend.Session;
            session.StopGate = new TaskCompletionSource();
            session.Finish["screen"] = FinishStatus.Encoding(45000, 45160, 45261);
            session.Finish["camera-1"] = FinishStatus.Saving;
            vm.StartStopCommand.Execute(null);
            await Shoot(w, $"{theme}-finishing");
            session.Errors["camera-1"] = "ffmpeg exited with code 1: No space left on device";
            session.Finish["camera-1"] = FinishStatus.Done;
            await Until(() => vm.IsLogOpen);
            await Shoot(w, $"{theme}-finishing-problem");
            session.StopGate.SetResult();
            await Until(() => vm.IsIdle);
            await Shoot(w, $"{theme}-saved");
        }, settings);
        var problems = string.Join("\n", BindingErrors.Messages.Distinct());
        Assert.True(problems.Length == 0, problems);
    }
}
