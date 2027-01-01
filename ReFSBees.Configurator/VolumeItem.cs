using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace ReFSBees.Configurator;

/// <summary>A ReFS volume shown in the sidebar.</summary>
public sealed class VolumeItem
{
    private static readonly SolidColorBrush Green = new(Color.FromArgb(255, 0x3F, 0xB9, 0x50));
    private static readonly SolidColorBrush Amber = new(Color.FromArgb(255, 0xD2, 0x99, 0x22));
    private static readonly SolidColorBrush Gray = new(Color.FromArgb(255, 0x8B, 0x94, 0x9E));

    public required string Root { get; init; }
    public string Label { get; init; } = "";
    public long TotalBytes { get; init; }
    public long FreeBytes { get; init; }
    public int ClusterSize { get; init; }
    public ServiceState State { get; init; }

    public string DisplayName => Root.TrimEnd('\\');

    public string ServiceName => ServiceControl.ServiceName(Root);

    public string Title => string.IsNullOrWhiteSpace(Label) ? DisplayName : $"{DisplayName}  ·  {Label}";

    public string Summary => $"{StateText} · {VolumeItem.FormatBytes(TotalBytes - FreeBytes)} used of {VolumeItem.FormatBytes(TotalBytes)}";

    public string StateText => State switch
    {
        ServiceState.Running => "Running",
        ServiceState.Stopped => "Stopped",
        ServiceState.NotInstalled => "Not installed",
        ServiceState.StartPending => "Starting",
        ServiceState.StopPending => "Stopping",
        ServiceState.Paused => "Paused",
        _ => "Unknown",
    };

    public Brush StateBrush => State switch
    {
        ServiceState.Running => Green,
        ServiceState.Stopped => Amber,
        ServiceState.StartPending or ServiceState.StopPending => Amber,
        _ => Gray,
    };

    public static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{bytes} B" : $"{value:0.#} {units[unit]}";
    }
}

internal static class VolumeService
{
    public static List<VolumeItem> GetVolumes()
    {
        var volumes = new List<VolumeItem>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady || !string.Equals(drive.DriveFormat, "ReFS", StringComparison.OrdinalIgnoreCase))
                    continue;
                var root = drive.RootDirectory.FullName;
                volumes.Add(new VolumeItem
                {
                    Root = root,
                    Label = drive.VolumeLabel ?? "",
                    TotalBytes = drive.TotalSize,
                    FreeBytes = drive.TotalFreeSpace,
                    ClusterSize = ServiceControl.GetClusterSize(root),
                    State = ServiceControl.GetState(root),
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A drive that went away while we looked at it.
            }
        }
        return volumes;
    }
}
