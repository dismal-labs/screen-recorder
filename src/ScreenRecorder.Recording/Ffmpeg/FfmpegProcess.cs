using System.Diagnostics;
using System.Text;
using ScreenRecorder.Core.Video;

namespace ScreenRecorder.Recording.Ffmpeg;

/// <summary>Runs ffmpeg with optional stdin/stdout pipes and keeps the tail of stderr for error reports.</summary>
public sealed class FfmpegProcess : IDisposable
{
    private readonly Process _process;
    private readonly LinkedList<string> _stderrTail = new();
    private readonly object _tailLock = new();

    public string CommandLine { get; }
    public Stream? StandardInput => _process.StartInfo.RedirectStandardInput ? _process.StandardInput.BaseStream : null;
    public Stream? StandardOutput => _process.StartInfo.RedirectStandardOutput ? _process.StandardOutput.BaseStream : null;
    public bool HasExited { get { try { return _process.HasExited; } catch (InvalidOperationException) { return true; } } }
    public int ExitCode => _process.ExitCode;

    public FfmpegProcess(string ffmpegPath, IReadOnlyList<string> args, bool stdin, bool stdout)
    {
        var psi = new ProcessStartInfo(ffmpegPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = stdin,
            RedirectStandardOutput = stdout,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        CommandLine = FfmpegArgs.Quote(ffmpegPath) + " " + FfmpegArgs.ToCommandLine(args);
        _process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (_tailLock)
            {
                _stderrTail.AddLast(e.Data);
                while (_stderrTail.Count > 40) _stderrTail.RemoveFirst();
            }
        };
        _process.Start();
        _process.BeginErrorReadLine();
        try { _process.PriorityClass = ProcessPriorityClass.AboveNormal; } catch (Exception) { }
    }

    public string StderrTail
    {
        get { lock (_tailLock) return string.Join(Environment.NewLine, _stderrTail); }
    }

    /// <summary>Closes stdin (signals end of stream) and waits for ffmpeg to finish writing the file.</summary>
    public bool CloseInputAndWait(TimeSpan timeout)
    {
        try { _process.StandardInput.BaseStream.Flush(); } catch (Exception) { }
        try { _process.StandardInput.Close(); } catch (Exception) { }
        return _process.WaitForExit(timeout);
    }

    public bool WaitForExit(TimeSpan timeout) => _process.WaitForExit(timeout);

    public void Kill()
    {
        try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); } catch (Exception) { }
    }

    public void Dispose()
    {
        Kill();
        _process.Dispose();
    }

    /// <summary>Runs ffmpeg to completion and returns its stderr (used for device listings).</summary>
    public static async Task<string> RunForStderrAsync(string ffmpegPath, IReadOnlyList<string> args, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo(ffmpegPath)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, RedirectStandardOutput = true,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stderr = p.StandardError.ReadToEndAsync();
        _ = p.StandardOutput.ReadToEndAsync();
        using var cts = new CancellationTokenSource(timeout);
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch (Exception) { } }
        return await stderr;
    }
}
