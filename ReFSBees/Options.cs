using System.Globalization;

namespace ReFSBees;

/// <summary>Command-line options.</summary>
public sealed record Options
{
    public required string Volume { get; init; }
    public long HashTableSize { get; init; } = 1L << 30;

    /// <summary>Number of worker threads; null to choose depending on the drive.</summary>
    public int? Workers { get; init; }

    /// <summary>Size of the blocks to look up; null for the cluster size.</summary>
    public int? BlockSize { get; init; }

    /// <summary>Where to keep the hash table and state, instead of on the volume.</summary>
    public string? StateDirectory { get; init; }

    /// <summary>How long to work on files before looking at the journal again. Not on the command line.</summary>
    public TimeSpan SliceDuration { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Smallest number of bytes a clone must free, unless it covers a whole file.</summary>
    public long MinDedupSize { get; init; } = 16 * 1024;

    /// <summary>Exit once the initial scan is complete and the journal is drained.</summary>
    public bool Once { get; init; }

    /// <summary>Read regions back from disk after deduplicating them.</summary>
    public bool Verify { get; init; }

    /// <summary>Only count what would be deduplicated, without changing anything on the volume.</summary>
    public bool DryRun { get; init; }

    /// <summary>File to log every change to.</summary>
    public string? LogFile { get; init; }

    /// <summary>Days between scans of the whole volume; 0 to scan it only once.</summary>
    public int RescanDays { get; init; } = 30;

    public const string Usage = """
        Usage: ReFSBees --volume <drive or mount point> [options]
               ReFSBees --install-service --volume <drive or mount point> [options]
               ReFSBees --uninstall-service --volume <drive or mount point>
               ReFSBees --uninstall-all-services

        A service starts with Windows, and has time to save its work when Windows shuts down.

          --volume <path>            ReFS volume drive letter or mount point (required)
          --hash-table-size <size>   Hash table size, e.g. 512MB (default: 1GB)
          --min-dedup-size <size>    Skip matches that free less than this, unless they
                                     cover a whole file (default: 16KB)
          --block-size <size>        Size of the blocks to look up, from the cluster size to 1MB.
                                     Larger ones need a smaller hash table, but find less
                                     (default: cluster size)
          --state-directory <path>   Keep the hash table and scan position here, not on the volume
          --workers <n>              Worker threads (default: 1 on hard drives, else CPU count)
          --once                     Exit after the volume is scanned and the journal is drained
          --rescan-days <n>          Scan the whole volume again after this many days, to find
                                     what was missed; 0 for never (default: 30)
          --log <file>               Append every change to this tab-separated file
          --dry-run                  Scan once and report what would be deduplicated, but change
                                     nothing on the volume
          --verify                   Read deduplicated data back from disk, and stop if it changed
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

            if (name == "--verify")
            {
                options = options with { Verify = true };
                continue;
            }
            if (name == "--dry-run")
            {
                options = options with { DryRun = true };
                continue;
            }

            if (name is not ("--log" or "--block-size" or "--state-directory" or "--rescan-days" or "--volume" or "--hash-table-size" or "--min-dedup-size" or "--workers"))
                throw new FormatException($"Unknown option '{name}'.");
            if (++i == args.Length)
                throw new FormatException($"{name} requires a value.");

            var value = args[i];
            switch (name)
            {
                case "--volume":
                    volume = value;
                    break;
                case "--log":
                    options = options with { LogFile = value };
                    break;
                case "--rescan-days":
                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var days))
                        throw new FormatException($"{name} must be a number of days.");
                    options = options with { RescanDays = days };
                    break;
                case "--hash-table-size":
                    options = options with { HashTableSize = ParseSize(name, value) };
                    if (options.HashTableSize < HashTable.BucketSize)
                        throw new FormatException($"{name} must be at least {HashTable.BucketSize} bytes.");
                    break;
                case "--block-size":
                    var blockSize = ParseSize(name, value);
                    if (blockSize is < 4096 or > BlockHasher.MaxBlockSize || !long.IsPow2(blockSize))
                        throw new FormatException($"{name} must be a power of two from 4KB to 1MB.");
                    options = options with { BlockSize = (int)blockSize };
                    break;
                case "--state-directory":
                    if (string.IsNullOrWhiteSpace(value))
                        throw new FormatException($"{name} must not be empty.");
                    options = options with { StateDirectory = value };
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
