using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using ScreenRecorder.Core.Layout;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Recording;
using ScreenRecorder.UI.ViewModels;
using ScreenRecorder.UI.Views;

namespace ScreenRecorder.UI.Tests;

public class LayoutPreviewTests : UiTest
{
    private static async Task<LayoutPreviewWindow> Open(MainWindow w)
    {
        w.ViewModel.PreviewCommand.Execute(null);
        await Until(() => Viewer is not null && !w.ViewModel.IsOpeningPreview);
        return Viewer!;
    }

    private static LayoutPreviewViewModel Vm(Window viewer) => (LayoutPreviewViewModel)viewer.DataContext!;
    private static void Press(Window w, Key key) => w.KeyPress(key, RawInputModifiers.None, PhysicalKey.None, null);

    [Fact]
    public async Task KeysAndClicksSwitchLayoutsAndTheLastOneIsRemembered()
    {
        await Run(async w =>
        {
            var viewer = await Open(w);
            var vm = Vm(viewer);
            Assert.Equal("circle-ring", vm.Selected.Layout.Id);
            Press(viewer, Key.Right);
            Assert.Equal("circle-bar", vm.Selected.Layout.Id);
            Press(viewer, Key.D1);
            Press(viewer, Key.Left); // round the end
            Assert.Equal("presenter", vm.Selected.Layout.Id);
            Press(viewer, Key.D9); // there is no ninth
            Assert.Equal("Layout preview – Presenter", viewer.Title);

            await Until(() => true);
            var tile = viewer.GetVisualDescendants().OfType<ListBoxItem>().ElementAt(5);
            var at = tile.TranslatePoint(new(tile.Bounds.Width / 2, 20), viewer)!.Value;
            viewer.MouseDown(at, MouseButton.Left);
            viewer.MouseUp(at, MouseButton.Left);
            Assert.Equal("side-by-side", vm.Selected.Layout.Id);

            Press(viewer, Key.F11);
            Assert.Equal(WindowState.FullScreen, viewer.WindowState);
            Press(viewer, Key.Escape);
            Assert.Equal(WindowState.Normal, viewer.WindowState);
            Press(viewer, Key.Escape);
            await Until(() => Viewer is null && Backend.Preview!.Released);
            Assert.Equal("side-by-side", Vm(await Open(w)).Selected.Layout.Id);
        }, new RecordingSettings { OutputFolder = "/out", PreviewLayout = "circle-ring" });
        Assert.Equal("side-by-side", SavedSettings().PreviewLayout);
        Assert.True(Backend.Preview!.Released); // closing the app closed the viewer too
        Assert.Null(Viewer);
    }

    [Fact]
    public Task ItShowsLivePicturesAndSwitchesCameras() => Run(async w =>
    {
        foreach (var c in w.ViewModel.Cameras.Cameras) c.IsEnabled = true;
        var viewer = await Open(w);
        await Until(() => Vm(viewer).Status.Contains("Camera 1 640x360"));
        Assert.Contains("Shure", Vm(viewer).Status);
        Assert.Equal(1 + LayoutPreset.All.Count, viewer.GetVisualDescendants().OfType<PictureView>().Count(p => p.PixelSize.Width > 16));
        var box = viewer.GetVisualDescendants().OfType<ComboBox>().Single();
        Assert.True(box.IsVisible);
        box.SelectedIndex = 1;
        await Until(() => Vm(viewer).Status.Contains("Camera 2 640x360"));
        Assert.Equal(1, Backend.Preview!.OpenedCamera);
    });

    [Fact]
    public async Task FullScreenShowsOnlyThePictureAndMirroringIsRemembered()
    {
        await Run(async w =>
        {
            var viewer = await Open(w);
            var picture = viewer.GetVisualDescendants().OfType<PictureView>().First(p => p.Name == "View");
            var strip = viewer.GetVisualDescendants().OfType<ListBox>().Single();
            var button = viewer.GetVisualDescendants().OfType<Button>().Single(b => b.Content is "Full screen");
            await Until(() => button.Bounds.Width > 0);
            void Click(Visual v)
            {
                var at = v.TranslatePoint(new(v.Bounds.Width / 2, v.Bounds.Height / 2), viewer)!.Value;
                viewer.MouseDown(at, MouseButton.Left);
                viewer.MouseUp(at, MouseButton.Left);
            }

            Click(button);
            Assert.Equal(WindowState.FullScreen, viewer.WindowState);
            await Until(() => picture.Bounds.Size == viewer.ClientSize);
            Assert.False(strip.IsEffectivelyVisible);
            Assert.False(button.IsEffectivelyVisible);

            // The keys still work although the button that had the focus is gone.
            var before = Vm(viewer).Selected;
            Press(viewer, Key.Right);
            Assert.NotEqual(before, Vm(viewer).Selected);
            Press(viewer, Key.M);
            Assert.Equal(-1, picture.RenderTransform!.Value.M11);
            Press(viewer, Key.Escape);
            Assert.Equal(WindowState.Normal, viewer.WindowState);
            await Until(() => strip.IsEffectivelyVisible && picture.Bounds.Height < viewer.ClientSize.Height);

            Click(picture);
            Click(picture);
            Assert.Equal(WindowState.FullScreen, viewer.WindowState);
            viewer.Close();
            await Until(() => Viewer is null && Backend.Preview!.Released);

            viewer = await Open(w);
            Assert.True(Vm(viewer).Mirrored);
            Assert.Equal(-1, viewer.GetVisualDescendants().OfType<PictureView>().First(p => p.Name == "View").RenderTransform!.Value.M11);
        });
        Assert.True(SavedSettings().PreviewMirrored);
    }

    [Fact]
    public Task OneCameraNeedsNoChoice() => Run(async w =>
    {
        w.ViewModel.Cameras.Cameras[0].IsEnabled = true;
        Assert.False(Vm(await Open(w)).HasCameraChoice);
    });

    [Fact]
    public Task ReopeningAndRecordingTakeTurnsWithTheDevices() => Run(async w => // the fake throws if they're still held
    {
        var vm = w.ViewModel;
        Backend.Ffmpeg = "/ffmpeg"; // the cameras' default encoder
        await vm.Ffmpeg.DetectAsync();
        foreach (var c in vm.Cameras.Cameras) c.IsEnabled = true;
        var first = await Open(w);
        vm.PreviewCommand.Execute(null);
        Assert.False(vm.StartStopCommand.CanExecute(null));
        await Until(() => Viewer is not null && Viewer != first && !vm.IsOpeningPreview);
        var viewer = Viewer!;
        Vm(viewer).CameraIndex = 1;
        Press(viewer, Key.F11);

        var own = Backend.Preview!;
        Backend.Hotkey!();
        await Until(() => vm.IsRecording);
        Assert.True(own.Released);
        await Until(() => Backend.Session.Preview is { Released: false, OpenedCamera: 1 }); // the recording's pictures
        Assert.Same(viewer, Viewer);
        Assert.Equal(WindowState.FullScreen, viewer.WindowState);

        vm.StartStopCommand.Execute(null);
        await Until(() => vm.IsIdle && Backend.Preview != own && Backend.Preview!.OpenedCamera == 1);
        Assert.True(Backend.Session.Preview!.Released);
        Assert.Same(viewer, Viewer);
    });

    [Fact]
    public Task ItCanBeOpenedAndClosedDuringARecording() => Run(async w =>
    {
        var vm = w.ViewModel;
        vm.StartStopCommand.Execute(null);
        await Until(() => vm.IsRecording);
        var viewer = await Open(w);
        await Until(() => Vm(viewer).Status.Contains("Screen 960x540"));
        Assert.Null(Backend.Preview); // no device was opened again
        viewer.Close();
        await Until(() => Backend.Session.Preview!.Released);
        Assert.True(vm.IsRecording);
        await Open(w);
        vm.StartStopCommand.Execute(null);
        await Until(() => vm.IsIdle && Backend.Preview is { Released: false });
        Assert.NotNull(Viewer);
    });

    [Fact]
    public Task ItIsLiveAgainWhileTheTranscriptIsFinished() => Run(async w =>
    {
        var vm = w.ViewModel;
        await Open(w);
        var before = Backend.Preview!;
        Backend.Session.TranscriptGate = new TaskCompletionSource();
        vm.StartStopCommand.Execute(null);
        await Until(() => vm.IsRecording);
        vm.StartStopCommand.Execute(null);
        await Until(() => vm.CanSkipTranscript && Backend.Preview != before && !Backend.Preview!.Released);
        var after = Backend.Preview;
        vm.StartStopCommand.Execute(null); // skips the rest
        await Until(() => vm.IsIdle);
        Assert.Same(after, Backend.Preview); // not opened once more
        Assert.NotNull(Viewer);
    });

    [Fact]
    public Task ItGoesOnWhenARecordingFailsToStartOrStop() => Run(async w =>
    {
        var vm = w.ViewModel;
        var viewer = await Open(w);
        async Task ExpectOwnDevicesAfterDialog(FakePreviewInputs before)
        {
            await Until(() => vm.Dialog is not null);
            vm.Dialog!.CancelCommand.Execute(null);
            await Until(() => vm.IsIdle && Backend.Preview != before && !Backend.Preview!.Released);
            Assert.Same(viewer, Viewer);
        }

        var before = Backend.Preview!;
        Backend.Session.StartError = new InvalidOperationException("No encoder.");
        vm.StartStopCommand.Execute(null);
        await ExpectOwnDevicesAfterDialog(before);

        before = Backend.Preview!;
        Backend.Session.StartError = null;
        Backend.Session.StopError = new IOException("Disk full.");
        vm.StartStopCommand.Execute(null);
        await Until(() => vm.IsRecording);
        vm.StartStopCommand.Execute(null);
        await ExpectOwnDevicesAfterDialog(before);
    });

    [Fact]
    public Task ReasonsNotToOpenAreShown() => Run(async w =>
    {
        var vm = w.ViewModel;
        async Task Expect(string message)
        {
            vm.PreviewCommand.Execute(null);
            await Until(() => vm.Dialog is not null);
            Assert.Contains(message, vm.Dialog!.Message);
            vm.Dialog.CancelCommand.Execute(null);
            await Until(() => vm.Dialog is null && vm.PreviewCommand.CanExecute(null));
            Assert.Null(Viewer);
            Assert.Null(Backend.Preview);
        }

        vm.Screen.Source = CaptureSourceKind.Window;
        vm.Screen.Window = null;
        await Expect("Choose a window");
        vm.Screen.Source = CaptureSourceKind.Monitor;
        Backend.Permissions.Add("Allow the camera.");
        await Expect("Allow the camera.");
        Backend.Capabilities = new PlatformCapabilities { LayoutPreviewUnavailable = "Not on this desktop." };
        await Expect("Not on this desktop.");
    });
}
