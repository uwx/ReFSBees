using System.Globalization;
using System.Text;
using System.Text.Json;
using static Windows.Win32.PInvoke;

namespace ReFSBees.Configurator;

/// <summary>Saved-space statistics and current scan progress for a volume.</summary>
internal sealed record VolumeStats(
    bool HasState,
    long SavedBytes,
    long SavedClones,
    DateTime? SavedUpdated,
    bool ScanComplete,
    DateTime? LastScan,
    int PendingDirectories,
    int QueuedFiles,
    int Retries,
    string? LastProgressLine)
{
    public static readonly VolumeStats None = new(false, 0, 0, null, false, null, 0, 0, 0, null);
}

internal static class VolumeStatsReader
{
    public static VolumeStats Read(string volumeRoot, string? stateDirectory, string logPath)
    {
        var path = StateFilePath(volumeRoot, stateDirectory);
        var stats = path is not null && File.Exists(path) ? ReadState(path) ?? VolumeStats.None : VolumeStats.None;
        return stats with { LastProgressLine = ReadLastProgressLine(logPath) };
    }

    private static string? StateFilePath(string volumeRoot, string? stateDirectory)
    {
        var root = Path.EndsInDirectorySeparator(volumeRoot) ? volumeRoot : volumeRoot + "\\";
        if (string.IsNullOrWhiteSpace(stateDirectory))
            return Path.Combine(root, ".refsbees", "refsbees-state.json");

        try
        {
            Span<char> name = stackalloc char[50];
            if (!GetVolumeNameForVolumeMountPoint(root, name))
                return null;
            var end = name.IndexOf('\0');
            var volumeName = (end >= 0 ? name[..end] : name).TrimEnd('\\').ToString();
            var brace = volumeName.IndexOf('{');
            if (brace < 0)
                return null;
            return Path.Combine(stateDirectory, volumeName[brace..], "refsbees-state.json");
        }
        catch
        {
            return null;
        }
    }

    private static VolumeStats? ReadState(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            return new VolumeStats(
                HasState: true,
                SavedBytes: GetLong(root, "SavedBytes"),
                SavedClones: GetLong(root, "SavedClones"),
                SavedUpdated: GetDate(root, "SavedUpdated"),
                ScanComplete: GetBool(root, "ScanComplete"),
                LastScan: GetDate(root, "LastScan"),
                PendingDirectories: GetArrayLength(root, "PendingDirectories"),
                QueuedFiles: GetArrayLength(root, "Files"),
                Retries: GetArrayLength(root, "Retries"),
                LastProgressLine: null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static string? ReadLastProgressLine(string logPath)
    {
        try
        {
            if (!File.Exists(logPath))
                return null;
            using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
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
            for (var i = lines.Length - 1; i >= 0; i--)
            {
                var line = lines[i].Trim();
                if (line.Contains("files processed", StringComparison.OrdinalIgnoreCase))
                    return line;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return null;
    }

    private static bool TryGet(JsonElement root, string name, out JsonElement value)
    {
        if (root.TryGetProperty(name, out value))
            return true;
        foreach (var property in root.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static long GetLong(JsonElement root, string name)
        => TryGet(root, name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
            ? number
            : 0;

    private static bool GetBool(JsonElement root, string name)
        => TryGet(root, name, out var value) && value.ValueKind == JsonValueKind.True;

    private static int GetArrayLength(JsonElement root, string name)
        => TryGet(root, name, out var value) && value.ValueKind == JsonValueKind.Array ? value.GetArrayLength() : 0;

    private static DateTime? GetDate(JsonElement root, string name)
        => TryGet(root, name, out var value) && value.ValueKind == JsonValueKind.String
           && DateTime.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var date)
            ? date
            : null;
}
