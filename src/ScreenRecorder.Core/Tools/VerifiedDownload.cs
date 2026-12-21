using System.Security.Cryptography;

namespace ScreenRecorder.Core.Tools;

/// <summary>Downloads a file and checks its SHA-256 on the way.</summary>
public static class VerifiedDownload
{
    /// <summary>
    /// Throws if the server refuses, no data arrives for <paramref name="stallTimeout"/> (default 45 s), or the length or
    /// checksum is wrong. The caller deletes the partial file.
    /// </summary>
    public static async Task ToFileAsync(HttpClient http, string url, string path, string sha256,
        IProgress<(long Done, long? Total)>? progress = null, IProgress<string>? status = null, TimeSpan? stallTimeout = null, CancellationToken ct = default)
    {
        var stallAfter = stallTimeout ?? TimeSpan.FromSeconds(45);
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(TimeSpan.FromSeconds(60)); // until response headers arrive
        using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"download returned HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}");
        long? total = resp.Content.Headers.ContentLength;
        status?.Report(total is > 0 ? $"Size {total.Value / 1048576.0:F1} MB" : "Size unknown");
        await using var body = await resp.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
        await using var file = File.Create(path);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 16];
        long done = 0, lastReport = 0;
        progress?.Report((0, total));
        while (true)
        {
            stall.CancelAfter(stallAfter);
            int n;
            try { n = await body.ReadAsync(buffer, stall.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"download stalled (no data for {stallAfter.TotalSeconds:F0} s at {done / 1048576} MB)");
            }
            if (n == 0) break;
            await file.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            sha.AppendData(buffer, 0, n);
            done += n;
            if (done - lastReport > 256 * 1024) { progress?.Report((done, total)); lastReport = done; }
        }
        progress?.Report((done, total));
        if (total is > 0 && done != total)
            throw new IOException($"download ended early ({done} of {total} bytes)");
        status?.Report("Verifying checksum…");
        var actual = Convert.ToHexStringLower(sha.GetHashAndReset());
        if (actual != sha256)
            throw new InvalidDataException($"checksum mismatch (expected {sha256[..12]}…, got {actual[..12]}…)");
        status?.Report("Checksum OK");
    }
}
