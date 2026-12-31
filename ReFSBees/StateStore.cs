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
            return JsonSerializer.Deserialize(stream, ReFSBeesSerializationContext.Default.ScanState)
                   ?? new ScanState();
        }
        catch (FileNotFoundException)
        {
            return new ScanState();
        }
        catch (JsonException ex)
        {
            Console.Error.WriteLine($"State file is corrupt, starting a full scan: {ex.Message}");
            return new ScanState();
        }
    }

    public void Save(ScanState state)
    {
        // Write to a temp file, flush it, then rename: a crash leaves either the old or the new state.
        var tmpPath = _filePath + ".tmp";
        using (var stream = File.Create(tmpPath))
        {
            JsonSerializer.Serialize(stream, state, ReFSBeesSerializationContext.Default.ScanState);
            stream.Flush(flushToDisk: true);
        }
        File.Move(tmpPath, _filePath, overwrite: true);
    }
}
