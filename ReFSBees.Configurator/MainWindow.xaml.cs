using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.Storage.Pickers;
using Windows.UI;

namespace ReFSBees.Configurator;

public sealed partial class MainWindow : Window
{
    private static readonly SolidColorBrush Green = new(Color.FromArgb(255, 0x3F, 0xB9, 0x50));
    private static readonly SolidColorBrush Amber = new(Color.FromArgb(255, 0xD2, 0x99, 0x22));
    private static readonly SolidColorBrush Gray = new(Color.FromArgb(255, 0x8B, 0x94, 0x9E));

    private readonly DispatcherTimer _statsTimer;
    private List<VolumeItem> _volumes = [];
    private VolumeItem? _selected;
    private bool _loading;
    private bool _busy;

    public MainWindow()
    {
        _loading = true;
        InitializeComponent();
        HashSizeBox.Minimum = 0; HashSizeBox.Maximum = double.MaxValue; HashSizeBox.SmallChange = 1; HashSizeBox.LargeChange = 64; HashSizeBox.Value = 1;
        RescanDaysBox.Minimum = 0; RescanDaysBox.Maximum = 3650; RescanDaysBox.SmallChange = 1; RescanDaysBox.LargeChange = 10; RescanDaysBox.Value = 30;
        MinDedupBox.Minimum = 0; MinDedupBox.Maximum = double.MaxValue; MinDedupBox.SmallChange = 4; MinDedupBox.LargeChange = 16; MinDedupBox.Value = 16;
        ResizeWindow(1120, 840);
        _loading = false;
        _statsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _statsTimer.Tick += (_, _) =>
        {
            if (!_loading && !_busy && _selected is not null)
                UpdateStatistics();
        };
        Closed += (_, _) => _statsTimer.Stop();
        _statsTimer.Start();
        RefreshVolumes();
    }

    private void ResizeWindow(int width, int height)
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var appWindow = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(hwnd));
            appWindow.Resize(new SizeInt32(width, height));
            var icon = Path.Combine(AppContext.BaseDirectory, "app.ico");
            if (File.Exists(icon))
                appWindow.SetIcon(icon);
        }
        catch
        {
            // Keep the default size.
        }
    }

    private void RefreshVolumes(string? selectRoot = null)
    {
        var previous = selectRoot ?? _selected?.Root;
        _loading = true;
        _volumes = VolumeService.GetVolumes();
        VolumeList.ItemsSource = _volumes;
        EmptyVolumesText.Visibility = _volumes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var item = _volumes.FirstOrDefault(v => v.Root.Equals(previous, StringComparison.OrdinalIgnoreCase)) ?? _volumes.FirstOrDefault();
        VolumeList.SelectedItem = item;
        _loading = false;

        if (item is null)
        {
            _selected = null;
            ShowNoSelection();
        }
        else
        {
            LoadVolume(item);
        }
    }

    private void ShowNoSelection()
    {
        VolumeTitle.Text = "Select a volume";
        VolumeSubtitle.Text = "Choose a ReFS volume on the left to configure its deduplication service.";
        StatusText.Text = "No volume selected";
        StatusDot.Fill = Gray;
        ServiceSummary.Text = "Not installed.";
        LogPathText.Text = "";
        LogBox.Text = "";
        CommandPreview.Text = "";
        ClearStatistics();
        UpdateButtons();
    }

    private void LoadVolume(VolumeItem item)
    {
        _selected = item;
        VolumeTitle.Text = item.Title;
        VolumeSubtitle.Text = item.ClusterSize > 0
            ? $"{item.ClusterSize / 1024} KB clusters · {VolumeItem.FormatBytes(item.TotalBytes - item.FreeBytes)} used of {VolumeItem.FormatBytes(item.TotalBytes)}"
            : $"{VolumeItem.FormatBytes(item.TotalBytes - item.FreeBytes)} used of {VolumeItem.FormatBytes(item.TotalBytes)}";
        SetStatus(item.State);

        var installed = item.State is not (ServiceState.NotInstalled or ServiceState.Unknown);
        var commandLine = installed ? ServiceControl.GetCommandLine(item.Root) : null;
        var settings = ServiceControl.ParseSettings(commandLine);
        PopulateSettings(settings, item);

        ServiceSummary.Text = installed
            ? $"{item.ServiceName} · starts automatically (delayed) with Windows · log: {ServiceControl.LogPathFor(item.Root)}"
            : "Not installed. Install the service to deduplicate this volume in the background.";

        UpdateLog();
        UpdateStatistics();
        UpdateCommandPreview();
        UpdateButtons();
    }

    private void PopulateSettings(ServiceSettings settings, VolumeItem item)
    {
        _loading = true;
        try
        {
            var hash = Math.Max(settings.HashTableSize, 4096);
            if (hash >= 1L << 30 && hash % (1L << 30) == 0)
            {
                HashSizeUnit.SelectedIndex = 1;
                HashSizeBox.Value = hash / (double)(1L << 30);
            }
            else
            {
                HashSizeUnit.SelectedIndex = 0;
                HashSizeBox.Value = Math.Max(1, Math.Round(hash / (double)(1L << 20)));
            }

            UpdateBlockSizeAvailability(item.ClusterSize);
            SelectComboByTag(BlockSizeCombo, settings.BlockSize?.ToString(CultureInfo.InvariantCulture) ?? "0");

            var workerTag = settings.Workers?.ToString(CultureInfo.InvariantCulture) ?? "";
            EnsureComboTag(WorkersCombo, workerTag, settings.Workers?.ToString(CultureInfo.InvariantCulture));
            SelectComboByTag(WorkersCombo, workerTag);

            VerifySwitch.IsOn = settings.Verify;
            RescanDaysBox.Value = settings.RescanDays;
            MinDedupBox.Value = Math.Round(settings.MinDedupSize / 1024.0);
            StateDirectoryBox.Text = settings.StateDirectory ?? "";
            LogFileBox.Text = settings.LogFile ?? "";
        }
        finally
        {
            _loading = false;
        }
    }

    private void UpdateBlockSizeAvailability(int clusterSize)
    {
        foreach (var obj in BlockSizeCombo.Items)
        {
            if (obj is ComboBoxItem item && int.TryParse(item.Tag as string, NumberStyles.None, CultureInfo.InvariantCulture, out var size) && size > 0)
                item.IsEnabled = clusterSize <= 0 || size >= clusterSize;
        }
        if (BlockSizeCombo.SelectedItem is ComboBoxItem selected
            && int.TryParse(selected.Tag as string, NumberStyles.None, CultureInfo.InvariantCulture, out var selectedSize)
            && selectedSize > 0 && clusterSize > 0 && selectedSize < clusterSize)
        {
            SelectComboByTag(BlockSizeCombo, "0");
        }
    }

    private static void SelectComboByTag(ComboBox combo, string tag)
    {
        foreach (var obj in combo.Items)
        {
            if (obj is ComboBoxItem item && (item.Tag as string ?? "") == tag)
            {
                combo.SelectedItem = item;
                return;
            }
        }
    }

    private static void EnsureComboTag(ComboBox combo, string tag, string? content)
    {
        if (content is null)
            return;
        foreach (var obj in combo.Items)
        {
            if (obj is ComboBoxItem item && (item.Tag as string ?? "") == tag)
                return;
        }
        combo.Items.Add(new ComboBoxItem { Content = content, Tag = tag });
    }

    private (ServiceSettings? Settings, string? Error) ReadSettings()
    {
        if (_selected is null)
            return (null, "Select a volume first.");

        var hashValue = HashSizeBox.Value;
        if (double.IsNaN(hashValue) || hashValue <= 0)
            return (null, "Enter a hash table size.");
        var hashUnit = HashSizeUnit.SelectedIndex == 1 ? 1L << 30 : 1L << 20;
        var hashBytes = (long)Math.Round(hashValue * hashUnit);
        if (hashBytes < 4096)
            return (null, "The hash table must be at least 4 KB.");

        int? blockSize = null;
        if (BlockSizeCombo.SelectedItem is ComboBoxItem blockItem
            && int.TryParse(blockItem.Tag as string, NumberStyles.None, CultureInfo.InvariantCulture, out var block)
            && block > 0)
        {
            if (_selected.ClusterSize > 0 && block < _selected.ClusterSize)
                return (null, $"The block size must be at least the cluster size ({_selected.ClusterSize / 1024} KB).");
            blockSize = block;
        }

        int? workers = null;
        if (WorkersCombo.SelectedItem is ComboBoxItem workerItem
            && int.TryParse(workerItem.Tag as string, NumberStyles.None, CultureInfo.InvariantCulture, out var workerCount)
            && workerCount > 0)
        {
            workers = workerCount;
        }

        var rescanDays = double.IsNaN(RescanDaysBox.Value) ? 30 : (int)Math.Round(RescanDaysBox.Value);
        if (rescanDays < 0)
            return (null, "The rescan interval cannot be negative.");

        var minKb = double.IsNaN(MinDedupBox.Value) ? 16 : MinDedupBox.Value;
        if (minKb < 0)
            return (null, "The minimum match size cannot be negative.");
        var minBytes = (long)Math.Round(minKb * 1024);

        return (new ServiceSettings
        {
            HashTableSize = hashBytes,
            BlockSize = blockSize,
            Workers = workers,
            Verify = VerifySwitch.IsOn,
            RescanDays = rescanDays,
            MinDedupSize = minBytes,
            StateDirectory = string.IsNullOrWhiteSpace(StateDirectoryBox.Text) ? null : StateDirectoryBox.Text.Trim(),
            LogFile = string.IsNullOrWhiteSpace(LogFileBox.Text) ? null : LogFileBox.Text.Trim(),
        }, null);
    }

    private void UpdateCommandPreview()
    {
        if (_selected is null)
        {
            CommandPreview.Text = "";
            return;
        }
        var (settings, error) = ReadSettings();
        if (settings is null)
        {
            CommandPreview.Text = error ?? "Invalid settings.";
            return;
        }
        var args = new List<string> { ServiceControl.ReFSBeesPath, "--install-service" };
        args.AddRange(ServiceControl.BuildArgs(_selected.Root, settings));
        CommandPreview.Text = string.Join(" ", args.Select(static s => s.Length > 0 && !s.Any(char.IsWhiteSpace) ? s : $"\"{s}\""));
    }

    private void ClearStatistics()
    {
        SavedSpaceText.Text = "—";
        SavedSpaceDetailText.Text = "";
        SavedClonesText.Text = "—";
        SavedUpdatedText.Text = "";
        ProgressStateText.Text = "Not installed";
        ProgressDetailText.Text = "";
        LastProgressText.Text = "";
        LastProgressText.Visibility = Visibility.Collapsed;
        ProgressBar.Visibility = Visibility.Collapsed;
        ProgressBar.IsIndeterminate = false;
    }

    private void UpdateStatistics()
    {
        if (_selected is null)
        {
            ClearStatistics();
            return;
        }

        var stateDirectory = string.IsNullOrWhiteSpace(StateDirectoryBox.Text) ? null : StateDirectoryBox.Text.Trim();
        var stats = VolumeStatsReader.Read(_selected.Root, stateDirectory, ServiceControl.LogPathFor(_selected.Root));
        var running = _selected.State == ServiceState.Running;

        if (!stats.HasState)
        {
            SavedSpaceText.Text = "—";
            SavedSpaceDetailText.Text = "No saved state yet";
            SavedClonesText.Text = "—";
            SavedUpdatedText.Text = "";
        }
        else
        {
            SavedSpaceText.Text = VolumeItem.FormatBytes(stats.SavedBytes);
            var used = Math.Max(0, _selected.TotalBytes - _selected.FreeBytes);
            SavedSpaceDetailText.Text = stats.SavedBytes > 0 && used + stats.SavedBytes > 0
                ? $"{stats.SavedBytes * 100.0 / (used + stats.SavedBytes):0.#}% of data"
                : "No deduplication yet";
            SavedClonesText.Text = stats.SavedClones.ToString("N0", CultureInfo.CurrentCulture);
            SavedUpdatedText.Text = stats.SavedUpdated is { } updated
                ? $"Updated {updated.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)}"
                : "";
        }

        var pending = stats.HasState && (!stats.ScanComplete || stats.PendingDirectories > 0 || stats.QueuedFiles > 0 || stats.Retries > 0);
        if (!stats.HasState)
        {
            ProgressStateText.Text = _selected.State switch
            {
                ServiceState.Running => "Waiting for first scan",
                ServiceState.Stopped => "No progress saved",
                ServiceState.NotInstalled => "Not installed",
                _ => _selected.StateText,
            };
            ProgressDetailText.Text = _selected.State == ServiceState.NotInstalled
                ? "Install the service to deduplicate this volume."
                : "";
            ProgressBar.Visibility = Visibility.Collapsed;
            ProgressBar.IsIndeterminate = false;
        }
        else if (pending)
        {
            ProgressStateText.Text = running ? "Scanning…" : "Paused";
            var parts = new List<string>();
            if (stats.QueuedFiles > 0)
                parts.Add($"{stats.QueuedFiles:N0} file{(stats.QueuedFiles == 1 ? "" : "s")} queued");
            if (stats.PendingDirectories > 0)
                parts.Add($"{stats.PendingDirectories:N0} folder{(stats.PendingDirectories == 1 ? "" : "s")} to visit");
            if (stats.Retries > 0)
                parts.Add($"{stats.Retries:N0} to retry");
            ProgressDetailText.Text = string.Join(" · ", parts);
            ProgressBar.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
            ProgressBar.IsIndeterminate = running;
        }
        else
        {
            ProgressStateText.Text = running ? "Watching for changes" : "Up to date";
            ProgressDetailText.Text = stats.LastScan is { } scan
                ? $"Last full scan {scan.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)}"
                : "";
            ProgressBar.Visibility = Visibility.Collapsed;
            ProgressBar.IsIndeterminate = false;
        }

        if (!string.IsNullOrWhiteSpace(stats.LastProgressLine))
        {
            LastProgressText.Text = $"Last progress: {stats.LastProgressLine}";
            LastProgressText.Visibility = Visibility.Visible;
        }
        else
        {
            LastProgressText.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateLog()
    {
        if (_selected is null)
        {
            LogPathText.Text = "";
            LogBox.Text = "";
            return;
        }
        var path = ServiceControl.LogPathFor(_selected.Root);
        LogPathText.Text = path;
        try
        {
            if (!File.Exists(path))
            {
                LogBox.Text = "";
                return;
            }
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var start = Math.Max(0, stream.Length - 32 * 1024);
            stream.Seek(start, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var text = reader.ReadToEnd();
            if (start > 0)
            {
                var newline = text.IndexOf('\n');
                text = newline >= 0 ? text[(newline + 1)..] : text;
            }
            var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            LogBox.Text = string.Join(Environment.NewLine, lines.TakeLast(80));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogBox.Text = $"(could not read the log: {ex.Message})";
        }
    }

    private void UpdateButtons()
    {
        var hasVolume = _selected is not null;
        var state = _selected?.State ?? ServiceState.NotInstalled;
        var installed = hasVolume && state is not (ServiceState.NotInstalled or ServiceState.Unknown);

        InstallButton.IsEnabled = hasVolume && !_busy;
        InstallButton.Content = installed ? "Apply & restart" : "Install service";
        StartButton.IsEnabled = hasVolume && !_busy && state == ServiceState.Stopped;
        StopButton.IsEnabled = hasVolume && !_busy && state is ServiceState.Running or ServiceState.StartPending;
        RemoveButton.IsEnabled = hasVolume && !_busy && installed;
        RefreshButton.IsEnabled = !_busy;
    }

    private void SetStatus(ServiceState state)
    {
        var (text, brush) = state switch
        {
            ServiceState.Running => ("Running", Green),
            ServiceState.Stopped => ("Stopped", Amber),
            ServiceState.NotInstalled => ("Not installed", Gray),
            ServiceState.StartPending => ("Starting…", Amber),
            ServiceState.StopPending => ("Stopping…", Amber),
            ServiceState.Paused => ("Paused", Amber),
            _ => ("Unknown", Gray),
        };
        StatusText.Text = text;
        StatusDot.Fill = brush;
    }

    private void SetBusy(bool busy, string text = "")
    {
        _busy = busy;
        BusyPanel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        BusyRing.IsActive = busy;
        BusyText.Text = text;
        UpdateButtons();
    }

    private void ShowMessage(InfoBarSeverity severity, string title, string message)
    {
        MessageBar.Severity = severity;
        MessageBar.Title = title;
        MessageBar.Message = message;
        MessageBar.IsOpen = true;
    }

    private async Task<bool> ConfirmAsync(string title, string message, string primaryText)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = message,
            PrimaryButtonText = primaryText,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private async Task RunBusyAsync(string busyText, Func<Task<string>> action, string successTitle)
    {
        SetBusy(true, busyText);
        try
        {
            var output = await action();
            RefreshVolumes(_selected?.Root);
            ShowMessage(InfoBarSeverity.Success, successTitle, string.IsNullOrWhiteSpace(output) ? "Done." : output);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or IOException or TimeoutException or UnauthorizedAccessException)
        {
            ShowMessage(InfoBarSeverity.Error, "Operation failed", ex.Message);
            RefreshVolumes(_selected?.Root);
        }
        catch (Exception ex)
        {
            ShowMessage(InfoBarSeverity.Error, "Operation failed", ex.Message);
            RefreshVolumes(_selected?.Root);
        }
        finally
        {
            SetBusy(false);
            UpdateButtons();
        }
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e) => RefreshVolumes();

    private void VolumeList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading)
            return;
        if (VolumeList.SelectedItem is VolumeItem item)
            LoadVolume(item);
        else
        {
            _selected = null;
            ShowNoSelection();
        }
    }

    private async void InstallButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null || _busy)
            return;
        var item = _selected;
        var (settings, error) = ReadSettings();
        if (settings is null)
        {
            ShowMessage(InfoBarSeverity.Warning, "Check the settings", error ?? "Invalid settings.");
            return;
        }
        if (!File.Exists(ServiceControl.ReFSBeesPath))
        {
            ShowMessage(InfoBarSeverity.Error, "ReFSBees.exe not found", $"Expected it next to the configurator: {ServiceControl.ReFSBeesPath}");
            return;
        }

        var installed = item.State is not (ServiceState.NotInstalled or ServiceState.Unknown);
        if (installed)
        {
            var confirmed = await ConfirmAsync(
                "Restart the service?",
                $"The service on {item.DisplayName} will be stopped and installed again with these settings. Its hash table and scan position are kept.",
                "Apply & restart");
            if (!confirmed)
                return;
        }

        await RunBusyAsync(installed ? "Restarting service…" : "Installing service…", async () =>
        {
            if (installed)
            {
                var (code, output) = await ServiceControl.RunAsync(["--uninstall-service", "--volume", item.Root]);
                if (code != 0)
                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(output) ? "ReFSBees could not remove the old service." : output);
            }
            var args = new List<string> { "--install-service" };
            args.AddRange(ServiceControl.BuildArgs(item.Root, settings));
            var (installCode, installOutput) = await ServiceControl.RunAsync(args.ToArray());
            if (installCode != 0)
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(installOutput) ? "ReFSBees could not install the service." : installOutput);
            return installOutput;
        }, installed ? "Service restarted" : "Service installed");
    }

    private async void RemoveButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null || _busy)
            return;
        var item = _selected;
        var confirmed = await ConfirmAsync(
            "Remove the service?",
            $"The service on {item.DisplayName} will be stopped and removed. Its hash table and scan position are kept.",
            "Remove");
        if (!confirmed)
            return;

        await RunBusyAsync("Removing service…", async () =>
        {
            var (code, output) = await ServiceControl.RunAsync(["--uninstall-service", "--volume", item.Root]);
            if (code != 0)
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(output) ? "ReFSBees could not remove the service." : output);
            return output;
        }, "Service removed");
    }

    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null || _busy)
            return;
        var item = _selected;
        await RunBusyAsync("Starting service…", async () =>
        {
            await ServiceControl.StartAsync(item.Root);
            return "The service is running.";
        }, "Service started");
    }

    private async void StopButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null || _busy)
            return;
        var item = _selected;
        await RunBusyAsync("Stopping service (saving progress)…", async () =>
        {
            await ServiceControl.StopAsync(item.Root);
            return "The service stopped and saved its progress.";
        }, "Service stopped");
    }

    private void RefreshLog_Click(object sender, RoutedEventArgs e)
    {
        UpdateLog();
        UpdateStatistics();
    }

    private void OpenLog_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null)
            return;
        var path = ServiceControl.LogPathFor(_selected.Root);
        if (!File.Exists(path))
        {
            ShowMessage(InfoBarSeverity.Informational, "No log yet", $"The log will be created when the service starts: {path}");
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowMessage(InfoBarSeverity.Error, "Could not open the log", ex.Message);
        }
    }

    private async void BrowseState_Click(object sender, RoutedEventArgs e)
    {
        var folder = await PickFolderAsync();
        if (folder is not null)
            StateDirectoryBox.Text = folder;
    }

    private async void BrowseLog_Click(object sender, RoutedEventArgs e)
    {
        var folder = await PickFolderAsync();
        if (folder is null)
            return;
        var name = _selected?.DisplayName.Replace(":", "") ?? "volume";
        LogFileBox.Text = Path.Combine(folder, $"ReFSBees-{name}.tsv");
    }

    private async Task<string?> PickFolderAsync()
    {
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            var folder = await picker.PickSingleFolderAsync();
            return folder?.Path;
        }
        catch (Exception ex)
        {
            ShowMessage(InfoBarSeverity.Error, "Could not open the folder picker", ex.Message);
            return null;
        }
    }

    private void OnSettingChanged()
    {
        if (_loading)
            return;
        UpdateCommandPreview();
    }

    private void HashSize_Changed(NumberBox sender, NumberBoxValueChangedEventArgs args) => OnSettingChanged();
    private void RescanDays_Changed(NumberBox sender, NumberBoxValueChangedEventArgs args) => OnSettingChanged();
    private void MinDedup_Changed(NumberBox sender, NumberBoxValueChangedEventArgs args) => OnSettingChanged();
    private void Combo_Changed(object sender, SelectionChangedEventArgs e) => OnSettingChanged();
    private void Verify_Toggled(object sender, RoutedEventArgs e) => OnSettingChanged();
    private void Text_Changed(object sender, TextChangedEventArgs e) => OnSettingChanged();
}
