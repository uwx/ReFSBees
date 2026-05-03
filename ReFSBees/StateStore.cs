using System.Text.Json;

namespace ReFSBees;

public sealed class StateStore : IStateStore
{
    private readonly string _filePath;

    public StateStore(string stateDirectory)
    {
        _filePath = Path.Combine(stateDirectory, "refsbees-state.json");
    }

    public ScanState Load()
    {
        if (!File.Exists(_filePath))
            return new ScanState();

        var json = File.ReadAllText(_filePath);
        return JsonSerializer.Deserialize<ScanState>(json) ?? new ScanState();
    }

    public void Save(ScanState state)
    {
        var json = JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true });
        // Write to temp file then rename for atomicity
        var tmpPath = _filePath + ".tmp";
        File.WriteAllText(tmpPath, json);
        File.Move(tmpPath, _filePath, overwrite: true);
    }
}
