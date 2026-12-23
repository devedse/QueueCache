using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QueueCache.Desktop.Services;

namespace QueueCache.Desktop.ViewModels;

public sealed partial class UpdatesViewModel : ObservableObject
{
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromHours(1) };
    private readonly GitHubUpdates github;
    private readonly Func<UpdatePlatform> probe;
    private readonly Func<string?> installBlock;
    private readonly Action save;
    private readonly Version running = typeof(UpdatesViewModel).Assembly.GetName().Version!;
    private readonly bool lab;
    private Task? platformCheck;
    private CancellationTokenSource? operation;
    private AppRelease? candidate;
    private bool started, background;

    internal UpdatesViewModel(DesktopSettings settings, Action save, Func<string?> installBlock,
        GitHubUpdates? github = null, Func<UpdatePlatform>? probe = null)
    {
        this.github = github ?? GitHubUpdates.Shared;
        this.probe = probe ?? UpdatePlatform.Read;
        this.installBlock = installBlock;
        this.save = save;
        lab = UpdatePlatform.IsLab(running);
        channel = settings.Channel;
        automatic = settings.AutomaticUpdateChecks;
        timer.Tick += async (_, _) => await AutomaticCheckAsync();
    }

    public string Installed => $"Installed version {running}";
    public string InstallLabel => $"Download and install {candidate?.Version}";
    public string NavigationLabel => Available ? "Updates, update available" : "Updates";
    [ObservableProperty] private string? saveError;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(NavigationLabel), nameof(InstallLabel))] private bool available;
    [ObservableProperty] private bool busy;
    [ObservableProperty] private bool downloading;
    [ObservableProperty] private int percent;
    [ObservableProperty] private string status = "No check yet this session.";
    [ObservableProperty] private bool automatic;
    [ObservableProperty] private bool allowsLab;
    [ObservableProperty] private string testSigning = "Checking test signing…";
    [ObservableProperty] private string secureBoot = "Checking Secure Boot…";
    [ObservableProperty] private bool testReady;
    [ObservableProperty] private bool bootReady;

    private UpdateChannel channel;
    public UpdateChannel Channel => channel;
    public bool Stable { get => channel == UpdateChannel.Stable; set { if (value) Select(UpdateChannel.Stable); } }
    public bool Beta { get => channel == UpdateChannel.Beta; set { if (value) Select(UpdateChannel.Beta); } }
    public bool Alpha { get => channel == UpdateChannel.Alpha; set { if (value) Select(UpdateChannel.Alpha); } }

    private void Select(UpdateChannel value)
    {
        if (channel == value || value != UpdateChannel.Stable && !AllowsLab)
            return;
        channel = value;
        OnPropertyChanged(nameof(Stable));
        OnPropertyChanged(nameof(Beta));
        OnPropertyChanged(nameof(Alpha));
        candidate = null;
        Available = false;
        Status = $"Ready to check for {value} updates.";
        save();
    }

    // Boot state is fixed for this process. Opening Settings only reads local state.
    internal Task EnsurePlatformAsync() => platformCheck ??= ReadPlatformAsync();

    private async Task ReadPlatformAsync()
    {
        UpdatePlatform state;
        try { state = await Task.Run(probe); }
        catch (Exception) { state = new(null, null); }
        TestReady = state.TestSigning == true;
        BootReady = state.SecureBoot == false;
        TestSigning = state.TestSigning is null ? "Test signing unknown" : TestReady ? "Test signing on" : "Test signing off";
        SecureBoot = state.SecureBoot is null ? "Secure Boot unknown" : BootReady ? "Secure Boot off" : "Secure Boot on";
        AllowsLab = state.AllowsLab;
        if (!AllowsLab && !Stable)
        {
            Select(UpdateChannel.Stable);
            Status = "Switched to Stable because the test driver requirements aren't met.";
        }
    }

    internal Task StartAsync()
    {
        started = true;
        if (Automatic)
            timer.Start();
        return AutomaticCheckAsync();
    }

    internal void Stop()
    {
        started = false;
        timer.Stop();
        operation?.Cancel();
    }

    partial void OnAutomaticChanged(bool value)
    {
        save();
        if (started && value)
        {
            timer.Start();
            _ = AutomaticCheckAsync();
        }
        else
        {
            timer.Stop();
            if (background)
                operation?.Cancel();
        }
    }

    internal Task AutomaticCheckAsync() => started && Automatic ? CheckAsync(true) : Task.CompletedTask;

    [RelayCommand]
    private Task Check() => CheckAsync(false);

    private async Task CheckAsync(bool automaticCheck)
    {
        if (Busy)
            return;
        using var source = new CancellationTokenSource();
        operation = source;
        background = automaticCheck;
        Busy = true;
        Status = "Checking GitHub for updates…"; // An update found earlier stays available if this check fails.
        try
        {
            if (!Stable)
                await EnsurePlatformAsync();
            source.Token.ThrowIfCancellationRequested();
            var latest = await github.LatestAsync(Channel, source.Token);
            source.Token.ThrowIfCancellationRequested();
            candidate = latest.CanUpgrade(running, lab) ? latest : null;
            Available = candidate is not null;
            Status = Available ? $"{latest.Channel} {latest.Version} is available." :
                $"You're up to date on {Channel}. Checked at {DateTime.Now:t}.";
        }
        catch (OperationCanceledException)
        {
            Status = source.IsCancellationRequested ? "Update check cancelled." : "GitHub took too long to respond. Try again later.";
        }
        catch (Exception ex)
        {
            Status = $"Could not check for updates. {ex.Message}";
        }
        finally
        {
            background = Busy = false;
            operation = null;
        }
    }

    [RelayCommand]
    private void Cancel() => operation?.Cancel();

    [RelayCommand]
    private async Task Install()
    {
        if (Busy || candidate is not { } release)
            return;
        using var source = new CancellationTokenSource();
        operation = source;
        Busy = Downloading = true;
        Percent = 0;
        var path = GitHubUpdates.InstallerPath;
        var launched = false;
        var attempted = false;
        try
        {
            CheckReady();
            Status = $"Downloading {release.Tag}…";
            GitHubUpdates.Cleanup(path);
            attempted = true;
            var progress = new Progress<int>(value => { if (operation == source) Percent = value; });
            await github.DownloadAsync(release, path, progress, source.Token);
            Status = "Verifying the installer…";
            await GitHubUpdates.VerifyAndLaunchAsync(release, path, installer =>
            {
                CheckReady();
                GitHubUpdates.Launch(installer);
                launched = true;
            }, source.Token);
            candidate = null;
            Available = false;
            Status = "Setup started. Follow the prompts to finish updating.";
        }
        catch (OperationCanceledException)
        {
            Status = source.IsCancellationRequested ? "Download cancelled." : "Download timed out. Try again later.";
        }
        catch (Exception ex)
        {
            Status = ex.Message;
        }
        finally
        {
            if (attempted && !launched)
                GitHubUpdates.Cleanup(path);
            operation = null;
            Busy = Downloading = false;
        }

        void CheckReady()
        {
            if (release.Channel > Channel || (release.Channel != UpdateChannel.Stable && !AllowsLab))
                throw new InvalidOperationException("Check for updates again on an eligible channel.");
            if (installBlock() is { } reason)
                throw new InvalidOperationException(reason);
        }
    }
}
