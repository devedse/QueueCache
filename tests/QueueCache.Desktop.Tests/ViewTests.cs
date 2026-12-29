using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using QueueCache.Desktop.Services;
using QueueCache.Desktop.ViewModels;
using QueueCache.Desktop.Views;
using QueueCache.Operations.ManagedDisks;
using static Test;

/// <summary>Every page and dialog renders in light and dark from fixture data; screenshots go to the output folder for review.</summary>
internal static class ViewTests
{
    public static void Run(string output)
    {
        foreach (var (variant, name) in new[] { (ThemeVariant.Light, "light"), (ThemeVariant.Dark, "dark") })
        {
            Application.Current!.RequestedThemeVariant = variant;
            RenderStartup(output, name);
            RenderShell(output, name);
            RenderDialogs(output, name);
        }
        Application.Current!.RequestedThemeVariant = ThemeVariant.Default;
        ChartHover();
        ClosingTheWindow();
        Console.WriteLine("View contracts passed; screenshots in " + Path.GetFullPath(output));
    }

    // Closing the window keeps QueueCache in the notification area, but Windows shutting down must not be refused.
    private static void ClosingTheWindow()
    {
        Check(MainWindow.ClosesToTray(false, WindowCloseReason.WindowClosing), "the user closing the window hides it");
        Check(!MainWindow.ClosesToTray(false, WindowCloseReason.OSShutdown) && !MainWindow.ClosesToTray(false, WindowCloseReason.ApplicationShutdown),
            "Windows shutting down or signing out closes the window");
        Check(!MainWindow.ClosesToTray(true, WindowCloseReason.WindowClosing), "closing from code closes the window");
    }

    // The activity chart draws only thin lines; the whole plot must still take the pointer, or the values
    // appear only while the pointer happens to be on a grid or data line.
    private static void ChartHover()
    {
        var chart = new QueueCache.Desktop.Controls.ActivityChart
        {
            Capacity = 10, Width = 300, Height = 140, GridBrush = Avalonia.Media.Brushes.Gray, Foreground = Avalonia.Media.Brushes.White,
            ReadBrush = Avalonia.Media.Brushes.Blue, IncomingBrush = Avalonia.Media.Brushes.Orange, DrainedBrush = Avalonia.Media.Brushes.Green,
            // One early spike sets a 100 MiB/s axis; the rest stay near the bottom, far from the probed point.
            Samples = [new(100, 0, 0), .. Enumerable.Repeat(new RateSample(1, 1, 1), 9)],
        };
        var window = new Window { Content = chart, Width = 300, Height = 140, SizeToContent = SizeToContent.Manual };
        window.Show();
        for (var i = 0; i < 3; i++)
        {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
        }
        // A third of the way across (sample 3 of 0-9, 6 s old), a quarter of the way down the plot: between the top
        // and middle grid lines, with no data line there.
        var empty = new Point(100, 18 + (140 - 18 - 4) * 0.25);
        Check(Avalonia.Input.InputExtensions.InputHitTest(window, empty) == chart, "the activity chart takes the pointer between its lines");
        window.MouseMove(empty);
        Dispatcher.UIThread.RunJobs();
        Check(ToolTip.GetIsOpen(chart) && ToolTip.GetTip(chart) is string tip && tip.StartsWith("6 s ago\nReads 1"),
            "hovering empty plot space shows the values at that moment");
        window.Close();
    }

    private static void RenderStartup(string output, string theme)
    {
        var volumes = new VolumeFixture { Startup = BrokerStartup.WaitingForWindows };
        volumes.Remember("C:");
        var shell = new ShellViewModel(volumes, new DiskFixture(), new FakeDialogs(), new MemorySettingsStore(),
            () => 8UL << 30, () => new HashSet<char>());
        shell.Monitor.WindowsUptime = () => TimeSpan.FromSeconds(75);
        var window = new MainWindow { DataContext = shell, Width = 1040, Height = 720 };
        window.Show();
        Settle(shell.Monitor.RefreshAsync());
        Show(window, shell, AppPage.Overview);
        var c = shell.Monitor.Volumes.Single(v => v.Volume.Volume == "C:");
        Check(Texts(window).Contains("Waiting 75 s") && !window.GetVisualDescendants().OfType<Button>().Any(b =>
            b.DataContext == c && b.IsEffectivelyVisible && b.Content as string == "Add cache"),
            $"{theme}: a saved volume waiting for Windows has no duplicate Add action");
        Save(window, output, $"startup-overview-{theme}");
        Show(window, shell, AppPage.Caches);
        shell.Caches.Select(c);
        Dispatcher.UIThread.RunJobs();
        Check(!Named<Button>(window, "EditButton").IsEffectivelyVisible &&
            !Named<ProgressBar>(window, "StartupProgress").IsEffectivelyVisible,
            $"{theme}: a delay has no progress animation or Add button");
        Save(window, output, $"startup-waiting-{theme}");
        volumes.Startup = BrokerStartup.Starting;
        Settle(shell.Monitor.RefreshAsync());
        Dispatcher.UIThread.RunJobs();
        Check(Named<ProgressBar>(window, "StartupProgress").IsEffectivelyVisible,
            $"{theme}: real service startup shows progress");
        Save(window, output, $"startup-details-{theme}");
        volumes.Startup = BrokerStartup.Running;
        volumes.Profiles[^1] = volumes.Profiles[^1] with { Instance = "another disk" };
        volumes.Restores.Add(new("C:", c.Volume.VolumeId, QueueCache.Operations.ProfileRestoreState.NotRestored,
            "Windows now reports this volume on a different disk. To use a cache here, add it again.", DateTime.UtcNow));
        Settle(shell.Monitor.RefreshAsync());
        Show(window, shell, AppPage.Caches);
        var dismiss = Named<Button>(window, "DismissRestore");
        Check(dismiss.IsEffectivelyVisible, $"{theme}: a failed restore offers Dismiss");
        Save(window, output, $"failed-restore-{theme}");
        dismiss.Command!.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Check(!dismiss.IsEffectivelyVisible && !c.ShowStatus && !Texts(window).Contains("Not restored"),
            $"{theme}: dismiss clears the warning from the list and selected volume");
        shell.Stop();
        window.Close();
    }

    private static void RenderShell(string output, string theme)
    {
        var volumes = new VolumeFixture { FaultStick = theme == "dark" };
        var dialogs = new FakeDialogs();
        var disks = DiskFixture.Sample();
        var statusPolicy = new StatusPolicyFixture();
        var now = DateTimeOffset.UtcNow;
        var shell = new ShellViewModel(volumes, disks, dialogs, new MemorySettingsStore(), () => 8UL << 30, () => new HashSet<char>(),
            _ => new VolumeSpace(2UL << 30, 1300UL << 20), () => now, windowsStatus: statusPolicy);
        var window = new MainWindow { DataContext = shell, Width = 1180, Height = 820 };
        window.Show();
        Settle(shell.Monitor.RefreshAsync());
        // A few samples so the activity chart has a line.
        for (var i = 0; i < 3; i++)
            Settle(shell.Monitor.SampleAsync());
        Check(window.Icon is not null, $"{theme}: the window icon is embedded");

        Show(window, shell, AppPage.Overview);
        Check(Named<Control>(window, "HealthCard").IsEffectivelyVisible && Named<Control>(window, "RamCard").IsEffectivelyVisible, $"{theme}: the overview opens with health and RAM");
        Check(Texts(window).Contains("I: Builds") && Texts(window).Contains("Save now") && Texts(window).Contains("Add cache"), $"{theme}: the overview lists disks and volumes with their main action");
        Save(window, output, $"overview-{theme}");

        Show(window, shell, AppPage.Caches);
        var list = Named<ListBox>(window, "VolumeList");
        var headers = list.GetRealizedContainers().Where(c => c.DataContext is DiskGroupViewModel).ToArray();
        Check(headers.Length == 2 && headers.All(h => !h.IsEnabled && !h.Focusable), $"{theme}: disk headers in the volume list are not selectable");
        shell.Caches.Select(shell.Monitor.Volumes.Single(v => v.Volume.Volume == (theme == "dark" ? "S:" : "Q:")));
        Dispatcher.UIThread.RunJobs();
        Check(Named<Button>(window, "EditButton").IsEffectivelyVisible && Texts(window).Contains("What is in RAM"),
            $"{theme}: the selected volume shows its actions and contents");
        if (theme == "dark")
            Check(Named<FAInfoBar>(window, "ProblemBar").IsOpen, "dark: a failing cache shows its problem with Retry");
        Save(window, output, $"caches-{theme}");
        var selected = shell.Caches.Selected!;
        selected.LayoutMap = Test.DemoMap(8017);
        Dispatcher.UIThread.RunJobs();
        Named<Button>(window, "PopoutMapButton").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        var mapWindow = CacheMapWindow.OpenWindows.Single();
        Check(mapWindow.Owner is null && mapWindow.ShowInTaskbar && window.OwnedWindows.Count == 0,
            $"{theme}: the pop-out is a window of its own (not kept in front of the app, listed in the taskbar and by capture tools)");
        Check(Texts(mapWindow).Contains("Darker: fuller") && Texts(mapWindow).Contains("Lighter: partly used"),
            $"{theme}: the map legend explains both shade strengths");
        Named<Button>(mapWindow, "FullScreenButton").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Check(mapWindow.WindowState == WindowState.FullScreen && Equals(Named<Button>(mapWindow, "FullScreenButton").Content, "Exit full screen"),
            $"{theme}: the pop-out enters full screen and offers an exit");
        mapWindow.KeyPress(Avalonia.Input.Key.Escape, Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PhysicalKey.Escape, null);
        mapWindow.KeyRelease(Avalonia.Input.Key.Escape, Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PhysicalKey.Escape, null);
        Check(mapWindow.WindowState == WindowState.Maximized, $"{theme}: Escape restores the map window");
        mapWindow.KeyPress(Avalonia.Input.Key.F11, Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PhysicalKey.F11, null);
        mapWindow.KeyRelease(Avalonia.Input.Key.F11, Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PhysicalKey.F11, null);
        Check(mapWindow.WindowState == WindowState.FullScreen, $"{theme}: F11 toggles full screen");
        mapWindow.Width = 1180;
        mapWindow.Height = 820;
        Save(mapWindow, output, $"memory-map-{theme}");
        mapWindow.Close();

        Show(window, shell, AppPage.VirtualDisks);
        shell.VirtualDisks.Select(shell.Monitor.VirtualDisks.Single(d => d.IsImage));
        Dispatcher.UIThread.RunJobs();
        Check(Named<Button>(window, "SaveButton").IsEffectivelyVisible && !Named<Button>(window, "StartButton").IsEffectivelyVisible &&
              Named<Control>(window, "FactsCard").IsEffectivelyVisible, $"{theme}: a running image offers Save now, not Start, and lists its details");
        Save(window, output, $"virtual-disks-{theme}");

        // A busy RAM disk: activity, totals, Direct share and (in dark) driver timing.
        for (var i = 0; i < 20; i++)
        {
            now += TimeSpan.FromSeconds(1);
            var ram = disks.Records[1];
            var wave = (ulong)(400 + 300 * Math.Sin(i / 3.0));
            disks.Records[1] = ram with
            {
                Native = ram.Native! with { ReadBytes = ram.Native.ReadBytes + (wave << 18), WriteBytes = ram.Native.WriteBytes + (wave << 17),
                    Flags = theme == "dark" ? ram.Native.Flags | QueueCache.Management.RamDiskFlags.Timing : ram.Native.Flags },
                Direct = ram.Direct! with { ReadBytes = ram.Direct.ReadBytes + (wave << 20), WriteBytes = ram.Direct.WriteBytes + (wave << 19) },
                Statistics = ram.Statistics! with { ReadRequests = ram.Statistics.ReadRequests + wave * 40, TimedReads = 120_000, ReadTicks = 380_000,
                    MaxReadTicks = 410, TimedWrites = 61_000, WriteTicks = 290_000, MaxWriteTicks = 880 }
            };
            Settle(shell.Monitor.SampleVirtualDisksAsync());
        }
        shell.VirtualDisks.Select(shell.Monitor.VirtualDisks.Single(d => d.IsRamDisk));
        Dispatcher.UIThread.RunJobs();
        Check(Named<Control>(window, "ActivityCard").IsEffectivelyVisible && Named<Control>(window, "SpaceCard").IsEffectivelyVisible &&
              Named<Control>(window, "TimingCard").IsEffectivelyVisible == (theme == "dark"),
            $"{theme}: a running RAM disk shows its space, activity and (when on) driver timing");
        Save(window, output, $"ram-disk-{theme}");
        // The whole details pane, down to the driver timing and facts.
        window.Height = 1400;
        Show(window, shell, AppPage.VirtualDisks);
        Save(window, output, $"ram-disk-full-{theme}");
        window.Height = 820;

        Show(window, shell, AppPage.Diagnostics);
        Save(window, output, $"diagnostics-{theme}");
        Show(window, shell, AppPage.Updates);
        Settle(shell.Settings.Updates.EnsurePlatformAsync());
        var automatic = Named<ToggleSwitch>(window, "AutomaticUpdates");
        var updateItem = Named<FANavigationView>(window, "Navigation").FooterMenuItems.OfType<FANavigationViewItem>().Single(i => Equals(i.Tag, "Updates"));
        Check(automatic.IsChecked == true && updateItem.InfoBadge is { IsVisible: false } &&
              Named<RadioButton>(window, "BetaChannel").IsEffectivelyEnabled == shell.Settings.Updates.AllowsLab &&
              Named<RadioButton>(window, "AlphaChannel").IsEffectivelyEnabled == shell.Settings.Updates.AllowsLab,
            $"{theme}: Updates defaults on and channels follow boot eligibility");
        Save(window, output, $"updates-{theme}");
        // This fixture never starts the shell or its timers, so changing preferences cannot query GitHub.
        automatic.IsChecked = false;
        Dispatcher.UIThread.RunJobs();
        Check(!shell.Settings.Current.AutomaticUpdateChecks && Named<Button>(window, "CheckUpdates").IsEffectivelyEnabled,
            $"{theme}: automatic check switch opts out and leaves manual checks available");
        shell.Settings.Updates.Available = true;
        Show(window, shell, AppPage.Settings);
        Check(updateItem.InfoBadge!.IsEffectivelyVisible, $"{theme}: update badge is visible on the separate navigation item");
        Save(window, output, $"update-available-{theme}");
        shell.Settings.Updates.Available = false;
        Check(Named<ComboBox>(window, "UpdateBox").SelectedIndex == Array.IndexOf(DesktopSettings.UpdateChoices, 1d), $"{theme}: Settings shows the update interval");
        var statusView = window.GetVisualDescendants().OfType<WindowsStatusView>().Single();
        var statusToggle = Named<ToggleSwitch>(window, "WindowsStatusToggle");
        statusToggle.IsChecked = true;
        Dispatcher.UIThread.RunJobs();
        Check(statusPolicy.Value.Enabled && statusToggle.IsChecked == true, $"{theme}: the bound toggle changes the Windows policy adapter");
        statusPolicy.Value = new(false, true);
        statusView.RefreshIfVisible();
        Dispatcher.UIThread.RunJobs();
        Check(statusToggle.IsChecked == false && Named<TextBlock>(window, "WindowsStatusState").Text!.StartsWith("Blocked by Windows policy", StringComparison.Ordinal),
            $"{theme}: an external edit refreshes both the toggle and the suppression message");
        statusPolicy.Value = new(false, false);
        Show(window, shell, AppPage.Caches);
        var reads = statusPolicy.Reads;
        statusView.RefreshIfVisible();
        Check(statusPolicy.Reads == reads, $"{theme}: a hidden status control does not poll Windows");
        Show(window, shell, AppPage.Settings);
        Save(window, output, $"settings-{theme}");
        Named<FASettingsExpander>(window, "AdvancedSettings").IsExpanded = true;
        Show(window, shell, AppPage.Settings);
        Check(Named<ToggleSwitch>(window, "TimingToggle").IsChecked == false && Named<ToggleSwitch>(window, "CallerPathToggle").IsChecked == true,
            $"{theme}: Advanced settings start with timing off and the caller path on");
        Save(window, output, $"settings-advanced-{theme}");

        // The navigation and the shell agree in both directions.
        var navigation = Named<FANavigationView>(window, "Navigation");
        Check(navigation.SelectedItem is FANavigationViewItem { Tag: "Settings" }, $"{theme}: the selected page is highlighted in the navigation");
        navigation.SelectedItem = navigation.MenuItems.OfType<FANavigationViewItem>().Single(i => Equals(i.Tag, "Caches"));
        Dispatcher.UIThread.RunJobs();
        Check(shell.Page == AppPage.Caches, $"{theme}: choosing a navigation item opens its page");

        // Narrow window: the navigation collapses and the pages still fit.
        window.Width = 760;
        Show(window, shell, AppPage.Overview);
        Save(window, output, $"overview-narrow-{theme}");

        // A destructive confirmation as a content dialog: Cancel is the default, the destructive button is marked.
        var service = new DialogService(() => window);
        var pending = service.ConfirmAsync(new("Stop X: Scratch?", "X: is a RAM disk. Stopping it permanently erases everything on it.",
            [new("discard", "Erase and stop", ChoiceKind.Destructive)]));
        Dispatcher.UIThread.RunJobs();
        var dialog = window.GetVisualDescendants().OfType<FAContentDialog>().Single();
        Check(dialog.DefaultButton == FAContentDialogButton.Close && dialog.GetVisualDescendants().OfType<Button>().Any(b => b.Name == "PrimaryButton" && b.Classes.Contains("danger")),
            $"{theme}: a destructive confirmation defaults to Cancel and marks the destructive button");
        Save(window, output, $"confirm-{theme}");
        dialog.Hide(FAContentDialogResult.Primary);
        Check(Settle(pending) == "discard", $"{theme}: the confirmation returns the chosen action");

        shell.Stop();
        window.Close();
    }

    private static void RenderDialogs(string output, string theme)
    {
        var volumes = new VolumeFixture();
        var settings = new CacheSettingsWindow { DataContext = new CacheSettingsViewModel(volumes.Volumes[1], volumes.State, true, 8192) };
        settings.Show();
        Dispatcher.UIThread.RunJobs();
        Check(Named<RadioButton>(settings, "FastOption").IsChecked == true && !Named<Control>(settings, "CustomBudget").IsEffectivelyVisible,
            $"{theme}: cache settings show the RAM size and Fast or Strict first");
        Save(settings, output, $"cache-settings-{theme}");
        Named<Expander>(settings, "AdvancedExpander").IsExpanded = true;
        Dispatcher.UIThread.RunJobs();
        Check(Named<Control>(settings, "IdleInterval").IsEffectivelyVisible && !Named<Control>(settings, "WriteShare").IsEffectivelyVisible,
            $"{theme}: advanced tuning shows only what the chosen drain uses");
        Save(settings, output, $"cache-settings-advanced-{theme}");
        Named<Control>(settings, "OrderingSection").BringIntoView();
        Dispatcher.UIThread.RunJobs();
        Check(Named<CheckBox>(settings, "OrderingBox") is { IsEnabled: true, IsChecked: false, IsEffectivelyVisible: true },
            $"{theme}: advanced tuning offers write ordering, off, for a Fast cache");
        Save(settings, output, $"cache-settings-ordering-{theme}");
        var orderingHelp = Named<Button>(settings, "OrderingHelpButton");
        Check(orderingHelp.IsEffectivelyVisible && orderingHelp.IsEnabled && orderingHelp.Focusable &&
              orderingHelp.Content is PathIcon && AutomationProperties.GetName(orderingHelp) == "About write ordering",
            $"{theme}: write ordering has a visible, named, keyboard-accessible question-mark button");
        // Use an immediate hover in the headless host, which does not run the desktop timer loop.
        // Render the real popup inside the window so it is included in the capture.
        ToolTip.SetShouldUseOverlayLayer(orderingHelp, true);
        ToolTip.SetShowDelay(orderingHelp, 0);
        var helpPoint = orderingHelp.TranslatePoint(new Point(orderingHelp.Bounds.Width / 2, orderingHelp.Bounds.Height / 2), settings)!.Value;
        settings.MouseMove(new Point(0, 0));
        settings.MouseMove(helpPoint);
        Dispatcher.UIThread.RunJobs();
        Check(ToolTip.GetIsOpen(orderingHelp), $"{theme}: hovering over the question mark opens its explanation");
        Save(settings, output, $"cache-settings-ordering-help-{theme}");
        var helpContent = (Control)((ToolTip)ToolTip.GetTip(orderingHelp)!).Content!;
        Check(helpContent.IsEffectivelyVisible && helpContent.Bounds.Height > 0,
            $"{theme}: the ordering explanation is rendered");
        var tip = (ToolTip)ToolTip.GetTip(orderingHelp)!;
        Check(tip.TranslatePoint(new Point(0, tip.Bounds.Height), settings)!.Value.Y <=
              orderingHelp.TranslatePoint(default, settings)!.Value.Y,
            $"{theme}: the explanation leaves its question-mark button visible");
        settings.MouseMove(new Point(0, 0));
        Dispatcher.UIThread.RunJobs();
        Check(!ToolTip.GetIsOpen(orderingHelp), $"{theme}: moving away dismisses the hover explanation");
        // Help remains available when Strict makes the setting unavailable.
        ((CacheSettingsViewModel)settings.DataContext!).IsStrict = true;
        Dispatcher.UIThread.RunJobs();
        Check(!Named<CheckBox>(settings, "OrderingBox").IsEnabled && orderingHelp.IsEnabled,
            $"{theme}: disabling ordering leaves its help available");
        orderingHelp.Focus();
        Dispatcher.UIThread.RunJobs();
        Check(ToolTip.GetIsOpen(orderingHelp), $"{theme}: keyboard focus also opens the ordering explanation");
        Named<Button>(settings, "CancelButton").Focus();
        Dispatcher.UIThread.RunJobs();
        Check(!ToolTip.GetIsOpen(orderingHelp), $"{theme}: leaving the help button dismisses its explanation");
        settings.MouseMove(helpPoint);
        settings.MouseDown(helpPoint, Avalonia.Input.MouseButton.Left);
        settings.MouseUp(helpPoint, Avalonia.Input.MouseButton.Left);
        Check(ToolTip.GetIsOpen(orderingHelp) && !((CacheSettingsViewModel)settings.DataContext!).Result()!.Configuration.WriteOrdering!.Value,
            $"{theme}: pressing the question mark opens help without enabling write ordering");
        settings.Close();

        var status = new WindowsStatusViewModel(new StatusPolicyFixture());
        var create = new CreateDiskWindow { DataContext = new CreateDiskViewModel(new DiskFixture(), new HashSet<char> { 'C' }, status) };
        create.Show();
        Settle(((CreateDiskViewModel)create.DataContext!).LoadAsync());
        Check(!Named<Control>(create, "DiskImagePath").IsEffectivelyVisible && Named<Button>(create, "CreateManagedDisk").IsEnabled,
            $"{theme}: a RAM disk asks only for size, letter and name");
        Check(!Named<Control>(create, "DiskWindowsStatusGuidance").IsEffectivelyVisible, $"{theme}: the VHDX status recommendation is hidden for a temporary RAM disk");
        Save(create, output, $"new-disk-{theme}");
        Named<RadioButton>(create, "ImageOption").IsChecked = true;
        Dispatcher.UIThread.RunJobs();
        Check(Named<Control>(create, "DiskImagePath").IsEffectivelyVisible && Named<Control>(create, "DiskCheckpointDirectory").IsEffectivelyVisible,
            $"{theme}: an image in RAM asks for its file and the folder for saved copies");
        Check(Named<Control>(create, "DiskWindowsStatusGuidance").IsEffectivelyVisible && Named<ToggleSwitch>(create, "WindowsStatusToggle").IsChecked == false,
            $"{theme}: image creation recommends detailed Windows messages and exposes the real setting");
        Save(create, output, $"new-disk-image-{theme}");
        Named<Control>(create, "DiskWindowsStatusGuidance").BringIntoView();
        Dispatcher.UIThread.RunJobs();
        Save(create, output, $"new-disk-shutdown-{theme}");
        Named<RadioButton>(create, "CachedImageOption").IsChecked = true;
        Dispatcher.UIThread.RunJobs();
        Check(Named<Control>(create, "DiskWindowsStatusGuidance").IsEffectivelyVisible, $"{theme}: cached VHDX creation also offers the recommendation");
        create.Close();

        var disks = DiskFixture.Sample();
        var export = new DiskActionWindow { DataContext = new DiskActionViewModel(disks, disks.Records[0], ManagedDiskAction.Export) };
        export.Show();
        Dispatcher.UIThread.RunJobs();
        Check(Named<Control>(export, "ActionPath").IsEffectivelyVisible && Named<CheckBox>(export, "ActionCommit").IsChecked == false,
            $"{theme}: Export asks for a path and keeps the startup image by default");
        Save(export, output, $"export-{theme}");
        export.Close();
    }

    private static void Show(Window window, ShellViewModel shell, AppPage page)
    {
        shell.Page = page;
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    private static T Named<T>(Visual root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().FirstOrDefault(c => c.Name == name) ?? throw new Exception($"FAIL: no {typeof(T).Name} named {name}");

    private static HashSet<string> Texts(Visual root) =>
        root.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && t.Text is not null).Select(t => t.Text!).ToHashSet();

    private static void Save(Window window, string output, string name)
    {
        // Let transitions (navigation indicator, expanders) finish before the capture.
        for (var i = 0; i < 60; i++)
        {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        using var frame = window.CaptureRenderedFrame() ?? throw new Exception("No rendered frame for " + name);
        frame.Save(Path.Combine(output, name + ".png"), PngBitmapEncoderOptions.Default);
    }
}
