using ScreenRecorder.Core.Video;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using ScreenRecorder.Core.Tools;

namespace ScreenRecorder.Core.Tests;

public class FfmpegInstallerTests
{
    private const string HashA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string HashB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    [Fact]
    public void ExtractsLinuxTarball()
    {
        if (!OperatingSystem.IsLinux()) return;
        var dir = Directory.CreateTempSubdirectory("sr-tar").FullName;
        try
        {
            var bin = Directory.CreateDirectory(Path.Combine(dir, "in", "ffmpeg-n8-linux64-gpl", "bin")).FullName;
            File.WriteAllText(Path.Combine(bin, "ffmpeg"), "FFMPEG");
            File.WriteAllText(Path.Combine(bin, "ffprobe"), "FFPROBE");
            var archive = Path.Combine(dir, "x.tar.xz");
            using (var p = System.Diagnostics.Process.Start("tar", ["-cJf", archive, "-C", Path.Combine(dir, "in"), "."])) { p!.WaitForExit(); Assert.Equal(0, p.ExitCode); }
            var dest = Path.Combine(dir, "out");
            var exe = FfmpegInstaller.ExtractTools(archive, dest);
            Assert.Equal(Path.Combine(dest, "ffmpeg"), exe);
            Assert.Equal("FFMPEG", File.ReadAllText(exe));
            Assert.True(File.GetUnixFileMode(exe).HasFlag(UnixFileMode.UserExecute));
            Assert.Equal(2, Directory.GetFileSystemEntries(dest).Length); // the scratch folder is gone
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void EveryPlatformHasASourceOrAHint()
    {
        Assert.NotEmpty(FfmpegInstaller.SourcesFor(DesktopPlatform.Linux, System.Runtime.InteropServices.Architecture.X64));
        Assert.Empty(FfmpegInstaller.SourcesFor(DesktopPlatform.MacOS, System.Runtime.InteropServices.Architecture.Arm64));
        Assert.Same(FfmpegInstaller.Sources, FfmpegInstaller.SourcesFor(DesktopPlatform.Windows, System.Runtime.InteropServices.Architecture.X64));
    }

    [Fact]
    public void ParsesChecksumFormats()
    {
        Assert.Equal(HashA, FfmpegInstaller.ParseSha256(HashA + "\n", "x.zip"));                       // gyan: bare hash
        Assert.Equal(HashB, FfmpegInstaller.ParseSha256($"{HashA}  other.zip\n{HashB.ToUpperInvariant()} *x.zip\n", "x.zip"));
        Assert.Null(FfmpegInstaller.ParseSha256($"{HashA}  other.zip", "x.zip"));
        Assert.Null(FfmpegInstaller.ParseSha256("not a hash", "x.zip"));
    }

    private static byte[] BuildZip(bool withBin = true)
    {
        using var ms = new MemoryStream();
        using (var z = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string name, string content)
            {
                using var w = new StreamWriter(z.CreateEntry(name).Open());
                w.Write(content);
            }
            Add("ffmpeg-7.1-essentials_build/README.txt", "readme");
            Add("ffmpeg-7.1-essentials_build/doc/ffmpeg.exe", "decoy");
            if (withBin)
            {
                Add("ffmpeg-7.1-essentials_build/bin/ffmpeg.exe", "FFMPEG");
                Add("ffmpeg-7.1-essentials_build/bin/ffprobe.exe", "FFPROBE");
            }
        }
        return ms.ToArray();
    }

    private sealed class FakeHandler(Dictionary<string, byte[]> files) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request.RequestUri!.ToString());
            return Task.FromResult(files.TryGetValue(request.RequestUri!.ToString(), out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private static FfmpegInstaller.Source Src(string n) => new(n, $"https://{n}/f.zip", $"https://{n}/f.sha256", "f.zip");

    [Fact]
    public async Task InstallsVerifiedBuildAndFallsBackOnBadSource()
    {
        var zip = BuildZip();
        var hash = Convert.ToHexStringLower(SHA256.HashData(zip));
        var handler = new FakeHandler(new()
        {
            ["https://bad/f.sha256"] = System.Text.Encoding.ASCII.GetBytes(HashA),      // wrong checksum
            ["https://bad/f.zip"] = zip,
            ["https://good/f.sha256"] = System.Text.Encoding.ASCII.GetBytes($"{hash}  f.zip\n"),
            ["https://good/f.zip"] = zip,
        });
        var dir = Directory.CreateTempSubdirectory("ffinst-").FullName;
        try
        {
            var reports = new List<long>();
            var path = await FfmpegInstaller.InstallAsync(new HttpClient(handler), dir,
                new SyncProgress(p => reports.Add(p.Done)), sources: [Src("bad"), Src("good")]);
            Assert.Equal(Path.Combine(dir, "ffmpeg.exe"), path);
            Assert.Equal("FFMPEG", File.ReadAllText(path));
            Assert.Equal("FFPROBE", File.ReadAllText(Path.Combine(dir, "ffprobe.exe")));
            Assert.Contains((long)zip.Length, reports);
            Assert.Equal(2, Directory.GetFiles(dir).Length);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task FailsWithAllReasonsWhenNothingWorks()
    {
        var handler = new FakeHandler(new());
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            FfmpegInstaller.InstallAsync(new HttpClient(handler), Path.GetTempPath(), sources: [Src("a"), Src("b")]));
        Assert.Contains("a:", ex.Message);
        Assert.Contains("b:", ex.Message);
    }

    [Fact]
    public void RejectsZipWithoutBin()
    {
        var zipPath = Path.GetTempFileName();
        File.WriteAllBytes(zipPath, BuildZip(withBin: false));
        try { Assert.Throws<InvalidDataException>(() => FfmpegInstaller.ExtractTools(zipPath, Directory.CreateTempSubdirectory().FullName)); }
        finally { File.Delete(zipPath); }
    }

    private sealed class SyncProgress(Action<(long Done, long? Total, string Source)> a) : IProgress<(long Done, long? Total, string Source)>
    {
        public void Report((long Done, long? Total, string Source) value) => a(value);
    }
}

public class FfmpegInstallerStallTests
{
    private sealed class StallingStream : Stream
    {
        private bool _sent;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (!_sent) { _sent = true; buffer.Span[0] = 1; return 1; }
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }
        public override int Read(byte[] b, int o, int c) => throw new NotSupportedException();
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) { }
        public override void Write(byte[] b, int o, int c) { }
    }

    private sealed class Handler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) =>
            Task.FromResult(r.RequestUri!.AbsolutePath.EndsWith(".sha256")
                ? new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(new string('a', 64)) }
                : new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StreamContent(new StallingStream()) });
    }

    [Fact]
    public async Task StalledDownloadFailsWithReadableMessage()
    {
        var old = FfmpegInstaller.StallTimeout;
        FfmpegInstaller.StallTimeout = TimeSpan.FromMilliseconds(300);
        try
        {
            var steps = new List<string>();
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => FfmpegInstaller.InstallAsync(new HttpClient(new Handler()),
                Path.GetTempPath(), sources: [new("s", "https://s/f.zip", "https://s/f.zip.sha256", "f.zip")],
                status: new Sync(steps.Add)));
            Assert.Contains("stalled", ex.Message);
            Assert.Contains(steps, s => s.StartsWith("Getting checksum"));
            Assert.Contains(steps, s => s.StartsWith("FAILED"));
        }
        finally { FfmpegInstaller.StallTimeout = old; }
    }

    private sealed class Sync(Action<string> a) : IProgress<string> { public void Report(string v) => a(v); }
}

public class FfmpegGitHubSourceTests
{
    private const string Release = """
    {"tag_name":"9.1","assets":[
      {"name":"ffmpeg-9.1-full_build.zip","browser_download_url":"https://x/full.zip","digest":"sha256:1111111111111111111111111111111111111111111111111111111111111111"},
      {"name":"ffmpeg-9.1-essentials_build.7z","browser_download_url":"https://x/ess.7z","digest":"sha256:2222222222222222222222222222222222222222222222222222222222222222"},
      {"name":"ffmpeg-9.1-essentials_build.zip","browser_download_url":"https://x/ess.zip","digest":"sha256:B9BBBB3ACECE000CBEEC994F856649354E52C773807841E78908374B24D658FD"}]}
    """;

    [Fact]
    public void PicksEssentialsZipAndDigest()
    {
        var pattern = FfmpegInstaller.Sources[0].ZipFileName;
        Assert.Equal("GyanD/codexffmpeg", FfmpegInstaller.Sources[0].GitHubRepo);
        var pick = FfmpegInstaller.PickGitHubAsset(Release, pattern);
        Assert.Equal(("https://x/ess.zip", "b9bbbb3acece000cbeec994f856649354e52c773807841e78908374b24d658fd"), pick);
    }

    [Fact]
    public void NoDigestMeansNoPick()
    {
        Assert.Null(FfmpegInstaller.PickGitHubAsset("""{"assets":[{"name":"ffmpeg-9.1-essentials_build.zip","browser_download_url":"u"}]}""",
            FfmpegInstaller.Sources[0].ZipFileName));
    }

    [Fact]
    public async Task InstallsFromGitHubRelease()
    {
        var zip = TestZip();
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(zip));
        var json = "{\"assets\":[{\"name\":\"ffmpeg-9.1-essentials_build.zip\",\"browser_download_url\":\"https://dl/f.zip\",\"digest\":\"sha256:" + hash + "\"}]}";
        var handler = new MapHandler(new()
        {
            ["https://api.github.com/repos/o/r/releases/latest"] = System.Text.Encoding.UTF8.GetBytes(json),
            ["https://dl/f.zip"] = zip,
        });
        var dir = Directory.CreateTempSubdirectory("ffgh-").FullName;
        try
        {
            var exe = await FfmpegInstaller.InstallAsync(new HttpClient(handler), dir,
                sources: [new("gh", "", "", FfmpegInstaller.Sources[0].ZipFileName, GitHubRepo: "o/r")]);
            Assert.Equal("FFMPEG", File.ReadAllText(exe));
            Assert.Contains(handler.AcceptHeaders, h => h.Contains("vnd.github"));
        }
        finally { Directory.Delete(dir, true); }
    }

    private static byte[] TestZip()
    {
        using var ms = new MemoryStream();
        using (var z = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, true))
        {
            using var w = new StreamWriter(z.CreateEntry("ffmpeg-9.1-essentials_build/bin/ffmpeg.exe").Open());
            w.Write("FFMPEG");
        }
        return ms.ToArray();
    }

    private sealed class MapHandler(Dictionary<string, byte[]> files) : HttpMessageHandler
    {
        public List<string> AcceptHeaders { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            AcceptHeaders.Add(r.Headers.Accept.ToString());
            return Task.FromResult(files.TryGetValue(r.RequestUri!.ToString(), out var b)
                ? new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(b) }
                : new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        }
    }
}
