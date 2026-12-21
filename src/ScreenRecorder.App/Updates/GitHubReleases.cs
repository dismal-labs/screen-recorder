using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using ScreenRecorder.Core;
using ScreenRecorder.Core.Tools;
using Velopack;

namespace ScreenRecorder.App.Updates;

/// <summary>The latest release of <see cref="Repository"/> on GitHub, and downloads checked against GitHub's SHA-256 digests.</summary>
internal static partial class GitHubReleases
{
    /// <summary>A file of a release. <see cref="Sha256"/> is the digest GitHub computed when it was uploaded.</summary>
    public sealed record Asset(string Name, string DownloadUrl, string ApiUrl, string? Sha256);

    public sealed record Release(SemanticVersion Version, string? PageUrl, string? Notes, IReadOnlyList<Asset> Assets);

    /// <summary>e.g. https://github.com/dismal-labs/screen-recorder, from UpdateRepository in the project file.</summary>
    public static string Repository { get; } = (typeof(GitHubReleases).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(a => a.Key == "UpdateRepository")?.Value ?? "").TrimEnd('/');

    /// <summary>Set with SCREENRECORDER_GITHUB_TOKEN to read the releases of a private repository.</summary>
    public static string? Token { get; } = Environment.GetEnvironmentVariable("SCREENRECORDER_GITHUB_TOKEN") is { Length: > 0 } t ? t : null;

    public static HttpClient CreateClient(TimeSpan timeout)
    {
        var http = new HttpClient { Timeout = timeout };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ScreenRecorder/" + AppVersion.Version);
        if (Token is not null) http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        return http;
    }

    /// <summary>The latest release that isn't a draft or pre-release.</summary>
    public static async Task<Release> LatestAsync(CancellationToken ct)
    {
        var path = new Uri(Repository).AbsolutePath.Trim('/');
        using var http = CreateClient(TimeSpan.FromSeconds(30));
        using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{path}/releases/latest");
        req.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var resp = await http.SendAsync(req, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound)
            throw new HttpRequestException($"GitHub found no public release of {path}." + (Token is null ? " A private repository needs SCREENRECORDER_GITHUB_TOKEN." : ""));
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"GitHub returned HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}");
        return Parse(await resp.Content.ReadAsStringAsync(ct)) ?? throw new InvalidDataException("The latest release has no version tag such as v1.2.3.");
    }

    /// <summary>A release from GitHub's JSON, or null when its tag isn't a version.</summary>
    public static Release? Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
        if (!SemanticVersion.TryParse(tag.TrimStart('v', 'V'), out var version)) return null;
        var assets = new List<Asset>();
        if (root.TryGetProperty("assets", out var list))
        {
            foreach (var a in list.EnumerateArray())
            {
                var digest = a.TryGetProperty("digest", out var d) ? d.GetString() : null;
                var sha = digest is not null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? digest[7..].ToLowerInvariant() : null;
                assets.Add(new Asset(a.GetProperty("name").GetString() ?? "", a.GetProperty("browser_download_url").GetString() ?? "",
                    a.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "", sha is { Length: 64 } ? sha : null));
            }
        }
        return new Release(version, root.TryGetProperty("html_url", out var h) ? h.GetString() : null,
            PlainNotes(root.TryGetProperty("body", out var b) ? b.GetString() : null), assets);
    }

    /// <summary>True if <paramref name="release"/> is newer than the running version <paramref name="current"/>.</summary>
    public static bool IsNewer(Release release, string current) =>
        SemanticVersion.TryParse(current, out var mine) && release.Version > mine;

    /// <summary>Downloads an asset and checks it against GitHub's digest; one without a digest isn't trusted.</summary>
    public static async Task DownloadAsync(Asset asset, string path, Action<int> progress, CancellationToken ct)
    {
        var sha = asset.Sha256 ?? throw new InvalidDataException($"GitHub published no SHA-256 for {asset.Name}, so it can't be checked.");
        using var http = CreateClient(Timeout.InfiniteTimeSpan); // the download has its own stall timeout
        // A private repository's files come through the API; GitHub then redirects to storage, and the token isn't sent there.
        if (Token is not null) http.DefaultRequestHeaders.Accept.ParseAdd("application/octet-stream");
        await VerifiedDownload.ToFileAsync(http, Token is not null && asset.ApiUrl.Length > 0 ? asset.ApiUrl : asset.DownloadUrl, path, sha,
            new Progress<(long Done, long? Total)>(p => { if (p.Total is > 0) progress((int)(p.Done * 100 / p.Total.Value)); }), ct: ct);
    }

    /// <summary>Release notes are Markdown; the app shows plain text.</summary>
    public static string? PlainNotes(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return null;
        if (markdown.IndexOf("**Downloads**", StringComparison.Ordinal) is var cut and >= 0) markdown = markdown[..cut]; // the list of files
        var text = MarkupRegex().Replace(markdown.Replace("\r\n", "\n"), "");
        return Regex.Replace(text, @"^\s*[-*] ", "• ", RegexOptions.Multiline).Trim();
    }

    [GeneratedRegex(@"\*\*|`")]
    private static partial Regex MarkupRegex();
}
