using System.Reflection;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Recording;

namespace ScreenRecorder.Platform.Tests;

public class PreviewInputsTests
{
    /// <summary>An <see cref="IPlatformBackend"/> that answers only what a test sets up.</summary>
    public class Backend : DispatchProxy
    {
        public Func<MethodInfo, object?[], object?> Handler = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => Handler(method!, args!);
        public static IPlatformBackend Create(Func<MethodInfo, object?[], object?> handler)
        {
            var proxy = Create<IPlatformBackend, Backend>();
            ((Backend)(object)proxy).Handler = handler;
            return proxy;
        }
    }

    private static readonly ScreenTarget Target = new(CaptureSourceKind.Monitor, null, null, null);

    [Fact]
    public void Screen_request_hides_the_app_and_shows_the_cursor_when_the_mouse_is_recorded()
    {
        ScreenCaptureRequest? request = null;
        var backend = Backend.Create((_, args) => { request = (ScreenCaptureRequest)args[0]!; throw new OperationCanceledException("cancelled in the dialog"); });
        var settings = new RecordingSettings { ExcludeRecorderWindowFromCapture = false };
        settings.Screen.CaptureCursor = false;
        settings.Mouse.Enabled = true;

        using var screen = new PreviewInputs(backend, Target, settings, null, _ => { }).OpenScreen()!;
        Assert.Null(request); // nothing is opened before Start
        Assert.Throws<OperationCanceledException>(() => screen.Start(default));
        Assert.True(request!.ExcludeOwnWindows);
        Assert.True(request.CaptureCursor);
    }

    [Fact]
    public void Only_what_is_recorded_is_opened_and_system_audio_is_left_out()
    {
        var opened = new List<AudioRequest>();
        var backend = Backend.Create((_, args) => { lock (opened) opened.Add((AudioRequest)args[0]!); throw new InvalidOperationException("in use"); });
        var settings = new RecordingSettings();
        settings.Screen.Enabled = false;
        settings.Audio.Devices = [new() { DeviceId = "out", Name = "Speakers", Loopback = true }, new() { DeviceId = "in", Name = "Mic" }];

        var inputs = new PreviewInputs(backend, Target, settings, null, _ => { });
        Assert.Null(inputs.OpenScreen());
        Assert.Equal(0, inputs.CameraCount);
        var mic = Assert.Single(inputs.OpenMicrophones());
        mic.Dispose(); // waits for the attempt to open it
        Assert.Equal("in use", mic.Error);
        Assert.Equal("in", Assert.Single(opened).Id);
    }
}
