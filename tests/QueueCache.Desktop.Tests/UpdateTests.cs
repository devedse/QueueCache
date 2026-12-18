using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using QueueCache.Desktop.Services;
using QueueCache.Desktop.ViewModels;
using static Test;

internal static class UpdateTests
{
    private static readonly byte[] Bytes = [0x11, 0x22, 0x33];
    private const string Latest = "https://api.github.com/repos/devedse/QueueCache/releases/latest";
    private const string Pages = "https://api.github.com/repos/devedse/QueueCache/releases?per_page=100&page=";

    private sealed class GitHub : HttpMessageHandler
    {
        public readonly List<string> Calls = [];
        public Func<string, HttpResponseMessage> Reply = _ => Json(Release());
        public TaskCompletionSource? Hold;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var url = request.RequestUri!.AbsoluteUri;
            Calls.Add(url);
            if (Hold is not null)
                await Hold.Task.WaitAsync(token);
            var response = Reply(url);
            response.RequestMessage = request;
            return response;
        }
    }

    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

    private static object Release(string tag = "5.4.3.2", bool record = true, bool draft = false, string? url = null,
        string? digest = null, bool? pre = null, bool duplicate = false)
    {
        var version = tag.Split('-')[0];
        var name = $"QueueCache-{version}-setup.exe";
        var assets = new List<object> { new
        {
            name, size = Bytes.Length, digest = digest ?? "sha256:" + Convert.ToHexString(SHA256.HashData(Bytes)).ToLowerInvariant(),
            browser_download_url = url ?? $"https://github.com/devedse/QueueCache/releases/download/{tag}/{name}"
        } };
        if (duplicate)
            assets.Add(assets[0]);
        if (record)
            assets.Add(new { name = $"QueueCache-{version}-x64-production.json" });
        return new { tag_name = tag, prerelease = pre ?? tag.Contains('-'), draft, assets };
    }

    public static void Run()
    {
        var dir = Directory.CreateTempSubdirectory("QueueCache-Updates-");
        try
        {
            var settingsPath = Path.Combine(dir.FullName, "settings.json");
            var store = new DesktopSettingsStore(settingsPath);
            File.WriteAllText(settingsPath, """{"Theme":2,"UpdateSeconds":2}""");
            var settings = new SettingsViewModel(store);
            Check(settings.Updates.Stable && settings.Updates.Automatic && settings.Current.Theme == AppTheme.Dark,
                "old settings default to Stable with automatic checks on");
            settings.Updates.Automatic = false;
            settings.Theme = 1;
            Check(store.Load() is { AutomaticUpdateChecks: false, Theme: AppTheme.Light }, "an explicit opt-out survives unrelated changes and reload");
            store.Save(new(Channel: UpdateChannel.Alpha));
            Check(store.Load().Channel == UpdateChannel.Alpha, "channel survives a settings round trip");
            Schedule();
            SelectionAndDownload(Path.Combine(dir.FullName, "test.bin"));
        }
        finally { dir.Delete(true); }
    }

    private static void Schedule()
    {
        var fake = new GitHub();
        using var client = new HttpClient(fake);
        var github = new GitHubUpdates(client);
        var saves = 0;
        var vm = new UpdatesViewModel(new(AutomaticUpdateChecks: false), () => saves++, () => "Busy", github, () => new(true, false));
        Settle(vm.StartAsync());
        Settle(vm.EnsurePlatformAsync());
        Settle(vm.AutomaticCheckAsync());
        Check(fake.Calls.Count == 0, "disabled means no startup, Updates page or hourly network traffic");
        Settle(vm.CheckCommand.ExecuteAsync(null));
        Check(fake.Calls.SequenceEqual([Latest]) && vm.Available && !vm.Busy, "manual Stable check makes one request with automatic checks off");
        Settle(vm.InstallCommand.ExecuteAsync(null));
        Check(vm.Status == "Busy" && fake.Calls.Count == 1, "busy desktop prevents downloading setup");
        vm.Alpha = true;
        Check(vm.Alpha && !vm.Available && vm.TestReady && vm.BootReady && saves == 1, "eligible channel change clears old installer");
        vm.Stop();

        fake.Calls.Clear();
        var auto = new UpdatesViewModel(new(Channel: UpdateChannel.Beta),
            () => { }, () => null, github, () => new(true, null));
        Settle(auto.StartAsync());
        auto.Beta = true;
        Settle(auto.AutomaticCheckAsync());
        Check(auto.Stable && !auto.AllowsLab && fake.Calls.SequenceEqual([Latest, Latest]),
            "unknown Secure Boot defaults to Stable and startup plus an hourly tick make two metadata requests");
        Check(!new UpdatePlatform(false, false).AllowsLab && !new UpdatePlatform(true, true).AllowsLab &&
              !new UpdatePlatform(null, false).AllowsLab, "both test signing on and Secure Boot off are required");
        fake.Hold = new();
        var pending = auto.AutomaticCheckAsync();
        Settle(auto.AutomaticCheckAsync());
        Check(auto.Busy && fake.Calls.Count == 3, "overlapping automatic checks are skipped");
        auto.Automatic = false;
        Settle(pending);
        Settle(auto.AutomaticCheckAsync());
        Check(!auto.Busy && fake.Calls.Count == 3 && auto.Status.Contains("cancelled"), "disabling cancels an active check and suppresses ticks");
        fake.Hold = null;
        auto.Automatic = true;
        Check(fake.Calls.Count == 4, "enabling checks immediately");
        auto.Stop();
        Settle(auto.AutomaticCheckAsync());
        Check(fake.Calls.Count == 4, "on exit no further checks run");
    }

    private static void SelectionAndDownload(string path)
    {
        var fake = new GitHub();
        using var client = new HttpClient(fake);
        var github = new GitHubUpdates(client);
        AppRelease LatestOn(UpdateChannel channel) => Settle(github.LatestAsync(channel, default));
        var stable = LatestOn(UpdateChannel.Stable);
        Check(stable.CanUpgrade(stable.Version, true) && !stable.CanUpgrade(stable.Version, false) &&
            !stable.CanUpgrade(new(6, 0, 0, 0), true), "only a known test build can be replaced at the same version, never downgrade");
        foreach (var invalid in new[] { Release(record: false), Release(draft: true), Release(pre: true), Release("05.4.3.2"),
                     Release(url: "https://example.org/setup.exe"), Release(digest: "sha256:0000"), Release(duplicate: true) })
        {
            fake.Reply = _ => Json(invalid);
            try { LatestOn(UpdateChannel.Stable); throw new Exception("Invalid Stable release accepted."); }
            catch (InvalidDataException) { }
        }
        Check(fake.Calls.All(url => url == Latest), "invalid latest release or installer fails without fallback");
        fake.Calls.Clear();
        fake.Reply = url =>
        {
            if (url == Pages + "2")
                return Json(new[] { Release("5.4.12.1-beta"), Release("5.4.12.1"), Release("6.0.0.0", draft: true) });
            var response = Json(new[] { Release("5.4.9.0-beta"), Release("5.4.20.1-alpha-main"), Release("5.4.25.0-beta", pre: false) });
            response.Headers.TryAddWithoutValidation("Link", "<https://example.org>; rel=\"next\"");
            return response;
        };
        Check(LatestOn(UpdateChannel.Beta) is { Channel: UpdateChannel.Stable, Tag: "5.4.12.1" } &&
              LatestOn(UpdateChannel.Alpha).Tag == "5.4.20.1-alpha-main" &&
              fake.Calls.SequenceEqual([Pages + "1", Pages + "2", Pages + "1", Pages + "2"]),
            "page order, numeric versions, ties, draft filtering and fixed page URLs");
        fake.Reply = _ => Json(new[] { Release(record: false) });
        Check(LatestOn(UpdateChannel.Beta).Channel == UpdateChannel.Beta, "legacy unsigned release is never treated as Stable");

        var pages = 0;
        fake.Reply = _ =>
        {
            pages++;
            var response = Json(new[] { Release() });
            response.Headers.TryAddWithoutValidation("Link", "<https://example.org>; rel=\"next\"");
            return response;
        };
        try { LatestOn(UpdateChannel.Alpha); throw new Exception("Incomplete page set accepted."); }
        catch (InvalidDataException) { }
        Check(pages == 20, "incomplete pagination stops at 20 pages without choosing a partial result");

        var percent = 0;
        var launched = 0;
        fake.Reply = _ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(Bytes) };
        Settle(github.DownloadAsync(stable, path, new Progress<int>(p => percent = p), default));
        Settle(GitHubUpdates.VerifyAndLaunchAsync(stable, path, _ => launched++, default));
        Check(fake.Calls.Last() == stable.Url && percent == 100 && launched == 1, "only complete verified installer reaches launch callback");
        File.WriteAllBytes(path, [1, 2, 3]);
        try { Settle(GitHubUpdates.VerifyAndLaunchAsync(stable, path, _ => launched++, default)); }
        catch (InvalidDataException) { }
        GitHubUpdates.Cleanup(path);
        Check(launched == 1 && !File.Exists(path), "modified download rejected and removed");
        fake.Reply = _ => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2]) };
        try
        {
            Settle(github.DownloadAsync(stable, path, new Progress<int>(), default));
            throw new Exception("Truncated download accepted.");
        }
        catch (InvalidDataException) { }
    }
}
