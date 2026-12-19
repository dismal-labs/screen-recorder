using ScreenRecorder.Core.Tools;

namespace ScreenRecorder.App.UI;

/// <summary>Progress window for the one-time ffmpeg download: progress bar plus a running list of steps.</summary>
internal sealed class FfmpegDownloadForm : Form
{
    private readonly Label _lblStatus = new() { AutoSize = false, Dock = DockStyle.Top, Height = 36, Text = "Starting…" };
    private readonly ProgressBar _bar = new() { Dock = DockStyle.Top, Height = 22, Style = ProgressBarStyle.Marquee };
    private readonly TextBox _steps = new()
    {
        Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, WordWrap = true,
        Font = new Font(FontFamily.GenericMonospace, 8.5f),
    };
    private readonly Button _btn = new() { Text = "Cancel", AutoSize = true, Anchor = AnchorStyles.Right };
    private readonly CancellationTokenSource _cts = new();
    private readonly Action<string> _log;
    private bool _finished;

    public string? InstalledPath { get; private set; }

    public FfmpegDownloadForm(Action<string> log)
    {
        _log = log;
        Text = "Downloading ffmpeg";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(640, 300);
        MinimizeBox = false;
        MaximizeBox = false;
        Padding = new Padding(10);
        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true };
        bottom.Controls.Add(_btn);
        Controls.Add(_steps);
        Controls.Add(new Panel { Dock = DockStyle.Top, Height = 8 });
        Controls.Add(_bar);
        Controls.Add(_lblStatus);
        Controls.Add(bottom);
        _btn.Click += (_, _) => { if (_finished) Close(); else { _btn.Enabled = false; Step("Cancelling…"); _cts.Cancel(); } };
        FormClosing += (_, e) => { if (!_finished) { e.Cancel = true; _cts.Cancel(); } };
        Shown += async (_, _) => await RunAsync();
    }

    private void Step(string text)
    {
        _steps.AppendText($"{DateTime.Now:HH:mm:ss}  {text}{Environment.NewLine}");
        _log("ffmpeg download: " + text);
    }

    private async Task RunAsync()
    {
        Step("Install folder: " + FfmpegInstaller.DefaultInstallDir);
        try
        {
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };   // per-step timeouts are in the installer
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) ScreenRecorder/" + ScreenRecorder.Core.AppVersion.Version);
            var progress = new Progress<(long Done, long? Total, string Source)>(p =>
            {
                if (p.Total is > 0)
                {
                    _bar.Style = ProgressBarStyle.Continuous;
                    _bar.Value = (int)Math.Clamp(p.Done * 1000 / p.Total.Value, 0, 1000);
                    _lblStatus.Text = $"Downloading from {p.Source}: {p.Done * 100 / p.Total.Value}%   ({p.Done / 1048576.0:F1} of {p.Total.Value / 1048576.0:F1} MB)";
                }
                else _lblStatus.Text = $"Downloading from {p.Source}: {p.Done / 1048576.0:F1} MB";
            });
            var status = new Progress<string>(s => { Step(s); if (!s.StartsWith("Size")) _lblStatus.Text = s; });
            _bar.Maximum = 1000;
            InstalledPath = await FfmpegInstaller.InstallAsync(http, progress: progress, ct: _cts.Token, status: status);
            _bar.Style = ProgressBarStyle.Continuous;
            _bar.Value = 1000;
            _lblStatus.ForeColor = Color.DarkGreen;
            _lblStatus.Text = "ffmpeg is installed.";
            Step("Done.");
            _finished = true;
            DialogResult = DialogResult.OK;
            Close();
        }
        catch (OperationCanceledException)
        {
            Fail("Cancelled.");
        }
        catch (Exception ex)
        {
            Fail(ex.Message + Environment.NewLine + Environment.NewLine +
                 "Alternative: open a terminal and run  winget install Gyan.FFmpeg , then restart ScreenRecorder.");
        }
    }

    private void Fail(string message)
    {
        _bar.Style = ProgressBarStyle.Continuous;
        _bar.Value = 0;
        _lblStatus.ForeColor = Color.Firebrick;
        _lblStatus.Text = "ffmpeg was not installed – details below (also in the log file).";
        Step(message);
        _finished = true;
        _btn.Text = "Close";
        _btn.Enabled = true;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _cts.Dispose();
        base.Dispose(disposing);
    }
}
