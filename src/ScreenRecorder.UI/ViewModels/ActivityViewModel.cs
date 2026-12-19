using System.Collections.ObjectModel;

namespace ScreenRecorder.UI.ViewModels;

public sealed class ActivityViewModel : PageViewModel
{
    private const int MaxLines = 2000;
    private readonly string _logFile;
    private readonly Action<Action> _post;
    private readonly Lock _fileLock = new();

    public ActivityViewModel(string logFile, Action<Action> post) : base("Activity", "IconList")
    {
        (_logFile, _post) = (logFile, post);
    }

    public ObservableCollection<string> Lines { get; } = [];
    public string LogFile => _logFile;
    public override string Summary => "Log";
    public override IReadOnlyList<string> Details => [];

    /// <summary>Callable from any thread.</summary>
    public void Log(string message)
    {
        var now = DateTime.Now;
        lock (_fileLock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_logFile)!);
                File.AppendAllText(_logFile, $"{now:yyyy-MM-dd HH:mm:ss}  {message}{Environment.NewLine}");
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        _post(() =>
        {
            Lines.Add($"{now:HH:mm:ss}  {message}");
            if (Lines.Count > MaxLines) Lines.RemoveAt(0);
        });
    }
}
