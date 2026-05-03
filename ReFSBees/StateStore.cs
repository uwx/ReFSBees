using System.Diagnostics;
using System.Text.Json;

namespace ReFSBees;

public sealed class StateStore(string stateDirectory) : IStateStore
{
    private readonly string _filePath = Path.Combine(stateDirectory, "refsbees-state.json");

    public async ValueTask<ScanState> LoadAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await using var stream = File.OpenRead(_filePath);
            return await JsonSerializer.DeserializeAsync<ScanState>(stream, ReFSBeesSerializationContext.Default.ScanState, cancellationToken)
                   ?? new ScanState();
        }
        catch (FileNotFoundException)
        {
            return new ScanState();
        }
    }

    public async ValueTask SaveAsync(ScanState state, CancellationToken cancellationToken = default)
    {
        // Write to temp file then rename for atomicity
        var tmpPath = $"{_filePath}.tmp_{Stopwatch.GetTimestamp()}";
        await using (var stream = File.Open(tmpPath, FileMode.Create))
            await JsonSerializer.SerializeAsync(stream, state, ReFSBeesSerializationContext.Default.ScanState, cancellationToken);
        File.Move(tmpPath, _filePath, overwrite: true);
    }
}
