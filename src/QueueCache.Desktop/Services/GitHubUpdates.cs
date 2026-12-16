using System.Diagnostics;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace QueueCache.Desktop.Services;

public enum UpdateChannel { Stable, Beta, Alpha }

internal sealed record AppRelease(Version Version, UpdateChannel Channel, string Tag, string Url, string Digest, long Size)
{
    public bool CanUpgrade(Version running, bool lab) =>
        Version > running || (Version == running && lab && Channel == UpdateChannel.Stable);
}

/// <summary>Reads public release metadata. Only an explicit install action fetches an executable.</summary>
internal sealed class GitHubUpdates(HttpClient client)
{
    private const string Releases = "https://api.github.com/repos/devedse/QueueCache/releases";
    private const long MaxInstallerBytes = 512L << 20;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private sealed record Asset(string? Name, string? BrowserDownloadUrl, string? Digest, long Size);
    private sealed record Release(string? TagName, bool? Draft, bool? Prerelease, Asset?[]? Assets);

    public static GitHubUpdates Shared { get; } = new(new HttpClient(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    }) { MaxResponseContentBufferSize = 32 << 20 });

    public async Task<AppRelease> LatestAsync(UpdateChannel channel, CancellationToken cancellation)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        AppRelease? best = null;
        for (var page = 1; page <= 20; page++)
        {
            var stable = channel == UpdateChannel.Stable;
            var url = stable ? $"{Releases}/latest" : $"{Releases}?per_page=100&page={page}";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("QueueCache-Desktop");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await client.SendAsync(request, limit.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.RequestMessage?.RequestUri?.AbsoluteUri != url)
                throw new InvalidDataException("Unexpected redirect from the GitHub releases API.");
            if (stable)
            {
                var latest = await response.Content.ReadFromJsonAsync<Release>(Json, limit.Token).ConfigureAwait(false);
                return Parse(latest) is { Channel: UpdateChannel.Stable } result
                    ? Validate(result) : throw new InvalidDataException("GitHub's latest release is missing the Stable production record.");
            }

            var releases = await response.Content.ReadFromJsonAsync<Release?[]>(Json, limit.Token).ConfigureAwait(false)
                ?? throw new InvalidDataException("Empty GitHub response.");
            foreach (var release in releases)
            {
                if (Parse(release) is not { } candidate || candidate.Channel > channel)
                    continue;
                if (best is null || candidate.Version > best.Version ||
                    candidate.Version == best.Version && (candidate.Channel < best.Channel ||
                    candidate.Channel == best.Channel && string.CompareOrdinal(candidate.Tag, best.Tag) < 0))
                    best = candidate;
            }
            // Never follow a supplied URL. Use only its indication that there is another page.
            var hasLinks = response.Headers.TryGetValues("Link", out var links);
            if (hasLinks ? !links!.Any(link => link.Contains("rel=\"next\"", StringComparison.Ordinal)) : releases.Length < 100)
                return Validate(best ?? throw new InvalidDataException($"No published {channel} updates found."));
        }
        throw new InvalidDataException("The GitHub release list is incomplete. Try again later.");
    }

    private static AppRelease? Parse(Release? release)
    {
        if (release is not { Draft: false, TagName: { } tag, Prerelease: { } pre })
            return null;
        var match = Regex.Match(tag, @"^([0-9]+\.[0-9]+\.[0-9]+\.[0-9]+)(?:-([A-Za-z0-9._-]+))?\z");
        if (!match.Success || match.Groups[2].Success != pre ||
            !Version.TryParse(match.Groups[1].Value, out var version) || version.ToString() != match.Groups[1].Value)
            return null;

        var assets = release.Assets ?? [];
        var channel = pre ? match.Groups[2].Value == "beta" ? UpdateChannel.Beta : UpdateChannel.Alpha
            : assets.Any(a => a?.Name == $"QueueCache-{version}-x64-production.json") ? UpdateChannel.Stable : UpdateChannel.Beta;
        var installers = assets.Where(a => a?.Name == $"QueueCache-{version}-setup.exe").ToArray();
        var installer = installers.Length == 1 ? installers[0] : null;
        return new(version, channel, tag, installer?.BrowserDownloadUrl ?? "", installer?.Digest ?? "", installer?.Size ?? 0);
    }

    private static AppRelease Validate(AppRelease release)
    {
        var url = $"https://github.com/devedse/QueueCache/releases/download/{release.Tag}/QueueCache-{release.Version}-setup.exe";
        if (release.Url != url || release.Size is <= 0 or > MaxInstallerBytes ||
            !Regex.IsMatch(release.Digest, @"^sha256:[a-fA-F0-9]{64}\z"))
            throw new InvalidDataException($"Missing or invalid installer, size or SHA-256 for {release.Tag}.");
        return release;
    }

    // Keep the download alongside the installed app, away from shared temp directories.
    // Setup can close this process, so the next start also removes a leftover copy.
    internal static string InstallerPath => Path.Combine(AppContext.BaseDirectory, "QueueCache-update.exe");

    internal static void Cleanup(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public async Task DownloadAsync(AppRelease release, string path, IProgress<int> progress, CancellationToken cancellation)
    {
        Validate(release);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromMinutes(15));
        var token = limit.Token;
        using var response = await client.GetAsync(release.Url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is long length && release.Size != length)
            throw new InvalidDataException("Unexpected installer size.");
        await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
        var buffer = new byte[81920];
        long received = 0;
        var percent = -1;
        int count;
        while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            received += count;
            if (received > release.Size)
                throw new InvalidDataException("Installer exceeds its published size.");
            await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            var next = (int)(received * 100 / release.Size);
            if (next != percent)
                progress.Report(percent = next);
        }
        if (received != release.Size)
            throw new InvalidDataException("Incomplete installer download.");
    }

    // Keep a read lock from verification through launch. Setup does its own driver and machine checks.
    internal static async Task VerifyAndLaunchAsync(AppRelease release, string path, Action<string> launch, CancellationToken token)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        var hash = await SHA256.HashDataAsync(file, token);
        if (!release.Digest.Equals("sha256:" + Convert.ToHexString(hash), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Installer SHA-256 mismatch. Setup was not started.");
        token.ThrowIfCancellationRequested();
        launch(path);
    }

    public static void Launch(string path)
    {
        using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, Verb = "runas" })
            ?? throw new InvalidOperationException("Windows could not start QueueCache setup.");
    }
}
