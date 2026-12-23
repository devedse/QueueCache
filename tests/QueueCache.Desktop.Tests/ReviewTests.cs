using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using QueueCache.Desktop.Services;
using QueueCache.Desktop.ViewModels;
using QueueCache.Desktop.Views;
using QueueCache.Management;
using QueueCache.Operations;
using QueueCache.Operations.ManagedDisks;
using static Test;

/// <summary>Regressions for the December 2026 review: states and keys the other tests did not reach.</summary>
internal static class ReviewTests
{
    public static void Run()
    {
        FailingImageDisk();
        StalledVolume();
        TypedNumbers();
        Shutdown();
    }

    private static ShellViewModel Shell(VolumeFixture volumes, DiskFixture disks, Func<DateTimeOffset>? clock = null) =>
        new(volumes, disks, new FakeDialogs(), new MemorySettingsStore(), () => 8UL << 30, () => new HashSet<char>(), _ => new VolumeSpace(2UL << 30, 1UL << 30), clock);
    private static T Named<T>(Control root, string name) where T : Control => root.GetVisualDescendants().OfType<T>().First(c => c.Name == name);

    // Its cache is the only place that knows its writes fail; the volume itself is not listed on the Caches page.
    private static void FailingImageDisk()
    {
        var volumes = new VolumeFixture(); var disks = DiskFixture.Sample();
        var image = disks.Records[2];
        const string path = @"\\?\Volume{00000000-0000-0000-0000-0000000000a3}\";
        disks.Records.Clear();
        disks.Records.Add(image with { Runtime = image.Runtime! with { State = ManagedDiskState.Ready, Volume = "V:" }, VolumePath = path, PhysicalDiskNumber = 5 });
        volumes.Volumes = [new("V:", "VMs", "NTFS", 64L << 30, path, 5, "Msft Virtual Disk", "fixture-vhd", 64L << 30, false, false, false)];
        var healthy = volumes.State;
        var shell = Shell(volumes, disks);
        Settle(shell.Monitor.RefreshAsync()); Settle(shell.Monitor.TickAsync());
        var disk = shell.Monitor.VirtualDisks.Single();
        Check(disk.Health == Health.Ok && disk.StatusText == "Running" && shell.Monitor.HealthDetail.Contains("writes only in RAM"),
            "a healthy disk image is running, and its unwritten data counts in the summary");
        var flushes = volumes.Flushes;
        Settle(shell.FlushAllCommand.ExecuteAsync(null));
        Check(volumes.Flushes == flushes + 1, "writing all pending data also writes a disk image's cache");

        volumes.State = healthy with { Flags = healthy.Flags | 2, LastError = unchecked((int)0xC000007F) };
        Settle(shell.Monitor.SampleAsync());
        Check(disk.Health == Health.Error && disk.StatusText == "Error" && shell.Monitor.OverallHealth == Health.Error,
            "failing writes to an image show on its disk and in the overall state");
        Settle(shell.Monitor.SampleVirtualDisksAsync());
        Check(disk.Health == Health.Error, "a new disk sample does not hide its cache's error");
        volumes.State = healthy;
        Settle(shell.Monitor.SampleAsync());
        Check(disk.Health == Health.Ok && disk.StatusText == "Running" && shell.Monitor.OverallHealth != Health.Error, "it is running again after a successful retry");

        volumes.State = healthy with { Flags = healthy.Flags & ~512u }; // Enabled without confirmed routing.
        Settle(shell.Monitor.SampleAsync());
        Check(shell.Monitor.OverallHealth == Health.Attention && shell.Monitor.HealthTitle.Contains("not active"), "an enabled cache that does not work is not 'everything is running'");
        shell.Stop();
    }

    private static void StalledVolume()
    {
        var volumes = new VolumeFixture { PendingSystem = new() }; var now = DateTimeOffset.UtcNow;
        var shell = Shell(volumes, DiskFixture.Sample(), () => now);
        Settle(shell.Monitor.RefreshAsync());
        volumes.Volumes = [.. volumes.Volumes, new("T:", "New", "NTFS", 8L << 30, @"\\?\Volume{00000000-0000-0000-0000-0000000000b1}\", 9, "USB", "usb", 8L << 30, false, false, false)];
        now += TimeSpan.FromMinutes(3);
        Settle(shell.Monitor.RefreshAsync());
        Check(shell.Monitor.Volumes.Any(v => v.Letter == "T"), "a volume that never answers does not stop later discoveries");
        volumes.PendingSystem.SetResult(volumes.NoCache);
        shell.Stop();
    }

    private static void TypedNumbers()
    {
        var volumes = new VolumeFixture();
        var editor = new CacheSettingsViewModel(volumes.Volumes[1], volumes.State, true, 16384);
        editor.SelectedMemory = editor.MemoryChoices.Count - 1; // Custom size
        var owner = new Window(); owner.Show();
        var settings = new CacheSettingsWindow { DataContext = editor };
        var closed = settings.ShowDialog<CacheSettingsResult?>(owner);
        Dispatcher.UIThread.RunJobs();
        var text = Named<FANumberBox>(settings, "CustomBudget").GetVisualDescendants().OfType<TextBox>().First();
        text.Focus(); text.SelectAll();
        settings.KeyTextInput("12000");
        settings.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        Dispatcher.UIThread.RunJobs();
        Check(closed.IsCompleted && closed.Result?.Configuration.BudgetMiB == 12000, "Enter in a number box saves the number that was typed");
        owner.Close();

        var disks = new DiskFixture();
        var create = new CreateDiskViewModel(disks, new HashSet<char>());
        Settle(create.LoadAsync());
        Check(create.CanCreate, "a new disk starts with a usable size");
        foreach (var size in new[] { double.NaN, 0, -1, 1e30, double.PositiveInfinity })
        {
            create.CapacityGiB = size;
            Check(!create.CanCreate && create.Status == "Enter a size.", $"a size of {size} is refused in the dialog");
            Settle(create.CreateCommand.ExecuteAsync(null));
            Check(disks.Creates == 0 && !create.IsWorking, "nothing is created without a size");
        }
        create.CapacityGiB = 2;
        Check(create.CanCreate && create.Status == "" && create.Definition().CapacityBytes == 2UL << 30, "a new size makes the disk creatable again");
    }

    private static void Shutdown()
    {
        var volumes = new VolumeFixture();
        var shell = Shell(volumes, DiskFixture.Sample());
        var window = new MainWindow { DataContext = shell };
        window.Show();
        Settle(shell.Monitor.RefreshAsync());
        volumes.PendingFlush = new();
        var flush = shell.Monitor.Volumes.Single(v => v.Letter == "Q").FlushCommand.ExecuteAsync(null);
        Check(shell.HasRunningOperation, "the flush is running");
        window.Exit(); Dispatcher.UIThread.RunJobs();
        Check(window.IsVisible && shell.Page == AppPage.Caches && shell.Monitor.Message?.Contains("Exit again") == true, "exit waits for the operation and says so on a page that shows it");
        typeof(Window).GetMethod("CloseCore", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(window, [WindowCloseReason.OSShutdown, false, false]);
        Dispatcher.UIThread.RunJobs();
        Check(!window.IsVisible, "a running operation never refuses a Windows shutdown");
        volumes.PendingFlush.SetResult(); Settle(flush);
    }
}
