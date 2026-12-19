using ScreenRecorder.App.UI;

namespace ScreenRecorder.App;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(UI.MainForm.LogFile)!);
                File.AppendAllText(UI.MainForm.LogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  UNHANDLED {e.Exception}{Environment.NewLine}");
            }
            catch (IOException) { }
            MessageBox.Show(e.Exception.ToString(), "ScreenRecorder error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        };
        try { Application.Run(new MainForm()); }
        finally { MediaFoundation.MfRuntime.Shutdown(); }
    }
}
