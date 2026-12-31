using System.Globalization;

namespace ReFSBees;

/// <summary>Command-line options.</summary>
public sealed record Options
{
    public required string Volume { get; init; }
    public long HashTableSize { get; init; } = 1L << 30;
    public int Workers { get; init; } = Environment.ProcessorCount;

    /// <summary>Smallest number of bytes a clone must free, unless it covers a whole file.</summary>
    public long MinDedupSize { get; init; } = 16 * 1024;

    /// <summary>Exit once the initial scan is complete and the journal is drained.</summary>
    public bool Once { get; init; }

    public const string Usage = """
        Usage: ReFSBees --volume <drive or mount point> [options]

          --volume <path>            ReFS volume drive letter or mount point (required)
          --hash-table-size <size>   Hash table size, e.g. 512MB (default: 1GB)
          --min-dedup-size <size>    Skip matches that free less than this, unless they
                                     cover a whole file (default: 16KB)
          --workers <n>              Worker threads (default: CPU count)
          --once                     Exit after the volume is scanned and the journal is drained
          --help                     Show this help
        """;

    /// <exception cref="FormatException">The arguments are invalid.</exception>
    public static Options Parse(ReadOnlySpan<string> args)
    {
        string? volume = null;
        var options = new Options { Volume = "" };

        for (var i = 0; i < args.Length; i++)
        {
            var name = args[i];
            if (name == "--once")
            {
                options = options with { Once = true };
                continue;
            }

            if (name is not ("--volume" or "--hash-table-size" or "--min-dedup-size" or "--workers"))
                throw new FormatException($"Unknown option '{name}'.");
            if (++i == args.Length)
                throw new FormatException($"{name} requires a value.");

            var value = args[i];
            switch (name)
            {
                case "--volume":
                    volume = value;
                    break;
                case "--hash-table-size":
                    options = options with { HashTableSize = ParseSize(name, value) };
                    if (options.HashTableSize < HashTable.BucketSize)
                        throw new FormatException($"{name} must be at least {HashTable.BucketSize} bytes.");
                    break;
                case "--min-dedup-size":
                    options = options with { MinDedupSize = ParseSize(name, value) };
                    break;
                case "--workers":
                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var workers) || workers < 1)
                        throw new FormatException($"{name} must be a positive integer.");
                    options = options with { Workers = workers };
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(volume))
            throw new FormatException("--volume is required.");
        return options with { Volume = volume };
    }

    private static long ParseSize(string name, string text)
    {
        var digits = text.AsSpan().TrimEnd("KMGTBkmgtb");
        var shift = text.AsSpan(digits.Length).ToString().ToUpperInvariant() switch
        {
            "" or "B" => 0,
            "K" or "KB" => 10,
            "M" or "MB" => 20,
            "G" or "GB" => 30,
            "T" or "TB" => 40,
            _ => -1,
        };

        if (shift < 0
            || !long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            || number > long.MaxValue >> shift)
            throw new FormatException($"{name}: '{text}' is not a valid size (examples: 65536, 512MB, 1GB).");
        return number << shift;
    }
}
