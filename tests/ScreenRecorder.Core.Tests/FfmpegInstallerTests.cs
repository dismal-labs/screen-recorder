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
