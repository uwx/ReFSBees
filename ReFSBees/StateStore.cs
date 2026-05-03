using System.Diagnostics;
using System.Text.Json;

namespace ReFSBees;

public sealed class StateStore(string stateDirectory) : IStateStore
{
    private readonly string _filePath = Path.Combine(stateDirectory, "refsbees-state.json");

    public ScanState Load()
    {
        try
        {
            using var stream = File.OpenRead(_filePath);
            return JsonSerializer.Deserialize<ScanState>(stream, ReFSBeesSerializationContext.Default.ScanState)
                   ?? new ScanState();
        }
        catch (FileNotFoundException)
        {
            return new ScanState();
        }
    }

    public void Save(ScanState state)
    {
        // Write to temp file then rename for atomicity
        var tmpPath = $"{_filePath}.tmp_{Stopwatch.GetTimestamp()}";
        using (var stream = File.Open(tmpPath, FileMode.Create))
            JsonSerializer.Serialize(stream, state, ReFSBeesSerializationContext.Default.ScanState);
        File.Move(tmpPath, _filePath, overwrite: true);
    }
}
