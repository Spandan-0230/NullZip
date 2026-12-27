using System.Globalization;
using System.Text.RegularExpressions;
using NullZip.Core.Engine;
using NullZip.Core.Hashing;
using NullZip.Core.Models;
using NullZip.Core.Power;

namespace NullZip.Core.Cli;

public enum CliCommandKind
{
    Help,
    Version,
    Create,
    Extract,
    Test,
    List,
    Hash,
    Bench
}

/// <summary>Raised when the command line is malformed or asks for an unsupported combination.</summary>
public sealed class CliUsageException : Exception
{
    public CliUsageException(string message) : base(message)
    {
    }
}

/// <summary>Parsed, validated command-line invocation for the NullZip CLI.</summary>
public sealed class CliInvocation
{
    public CliCommandKind Command { get; init; } = CliCommandKind.Help;
    public bool Help { get; init; }
    public string? HelpTopic { get; init; }
    public bool Json { get; init; }
    public bool Quiet { get; init; }
    public bool Overwrite { get; init; }
    public bool EncryptHeaders { get; init; }
    public bool Solid { get; init; } = true;
    public bool CreateSfx { get; init; }
    public int Level { get; init; } = 5;
    public string? Format { get; init; }
    public string? Password { get; init; }
    public string? Output { get; init; }
    public long VolumeSizeBytes { get; init; }
    public PowerMode PowerMode { get; init; } = PowerMode.Balanced;
    public int BenchmarkSizeBytes { get; init; } = BenchmarkRunner.DefaultDataSizeBytes;
    public IReadOnlyList<string> Positionals { get; init; } = [];
    public IReadOnlyList<string> Algorithms { get; init; } = [];
    public IReadOnlyList<string> Formats { get; init; } = [];
}

/// <summary>
/// Clean-room command line parser for NullZip.Cli. Free of console and file-system access so it
/// can be unit tested and shared by the help renderer.
/// </summary>
public static class CliCommandLine
{
    private static readonly Regex SizePattern = new(
        @"^\s*(?<value>\d+(?:\.\d+)?)\s*(?<unit>[kmgt]?i?b?)?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static CliInvocation Parse(IReadOnlyList<string> args)
    {
        var tokens = args.Where(a => a is not null).ToArray();

        // Global output switches may appear before the command as well as after it.
        var leadingJson = false;
        var leadingQuiet = false;
        var prefix = 0;
        while (prefix < tokens.Length &&
               (tokens[prefix].Equals("--json", StringComparison.OrdinalIgnoreCase) ||
                tokens[prefix].Equals("--quiet", StringComparison.OrdinalIgnoreCase)))
        {
            if (tokens[prefix].Equals("--json", StringComparison.OrdinalIgnoreCase))
            {
                leadingJson = true;
            }
            else
            {
                leadingQuiet = true;
            }
            prefix++;
        }
        if (prefix > 0)
        {
            tokens = tokens[prefix..];
        }
        if (tokens.Length == 0)
        {
            return new CliInvocation { Command = CliCommandKind.Help, Json = leadingJson, Quiet = leadingQuiet };
        }

        var first = tokens[0];
        if (first.Equals("--help", StringComparison.OrdinalIgnoreCase) ||
            first.Equals("-h", StringComparison.OrdinalIgnoreCase) ||
            first.Equals("/?", StringComparison.Ordinal))
        {
            var globalTopic = tokens.Length > 1 ? NormalizeTopic(tokens[1]) : null;
            return new CliInvocation { Command = CliCommandKind.Help, HelpTopic = globalTopic, Json = leadingJson, Quiet = leadingQuiet };
        }

        if (first.Equals("--version", StringComparison.OrdinalIgnoreCase) || first.Equals("-V", StringComparison.Ordinal))
        {
            return new CliInvocation
            {
                Command = CliCommandKind.Version,
                Json = leadingJson || tokens.Skip(1).Any(t => t.Equals("--json", StringComparison.OrdinalIgnoreCase)),
                Quiet = leadingQuiet || tokens.Skip(1).Any(t => t.Equals("--quiet", StringComparison.OrdinalIgnoreCase))
            };
        }

        var command = ParseCommand(first);
        if (command == CliCommandKind.Help)
        {
            string? topic = null;
            foreach (var token in tokens.Skip(1))
            {
                if (token.StartsWith("-", StringComparison.Ordinal))
                {
                    continue;
                }
                topic = NormalizeTopic(token);
                break;
            }
            return new CliInvocation { Command = CliCommandKind.Help, HelpTopic = topic, Json = leadingJson, Quiet = leadingQuiet };
        }

        var canonical = CanonicalName(command);
        var positionals = new List<string>();
        var formatValues = new List<string>();
        var algorithmValues = new List<string>();
        string? output = null;
        string? password = null;
        var level = 5;
        var overwrite = false;
        var encryptHeaders = false;
        var solid = true;
        var sfx = false;
        var volumeBytes = 0L;
        var benchmarkSize = BenchmarkRunner.DefaultDataSizeBytes;
        var power = PowerMode.Balanced;
        var json = leadingJson;
        var quiet = leadingQuiet;
        var helpRequested = false;
        var endOfOptions = false;

        void RequireOption(string option, params CliCommandKind[] allowed)
        {
            if (!allowed.Contains(command))
            {
                throw new CliUsageException($"Option '{option}' is not valid for '{canonical}'.");
            }
        }

        static void FlagOnly(string option, string? inline)
        {
            if (inline is not null)
            {
                throw new CliUsageException($"Option '{option}' does not take a value.");
            }
        }

        static string TakeValue(string option, string? inline, IReadOnlyList<string> source, ref int index)
        {
            if (inline is not null)
            {
                if (inline.Length == 0)
                {
                    throw new CliUsageException($"Option '{option}' needs a value.");
                }
                return inline;
            }

            if (index + 1 >= source.Count)
            {
                throw new CliUsageException($"Option '{option}' needs a value.");
            }

            var next = source[index + 1];
            if (next.StartsWith("-", StringComparison.Ordinal) && next is not "-" and not "--")
            {
                throw new CliUsageException($"Option '{option}' needs a value.");
            }

            index++;
            return next;
        }

        static void AddListValues(List<string> target, string option, string value)
        {
            var parts = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 0)
            {
                throw new CliUsageException($"Option '{option}' needs a value.");
            }
            target.AddRange(parts);
        }

        for (var i = 1; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (!endOfOptions && token == "--")
            {
                endOfOptions = true;
                continue;
            }

            if (endOfOptions || !token.StartsWith("-", StringComparison.Ordinal) || token == "-")
            {
                positionals.Add(token);
                continue;
            }

            if (token.StartsWith("--", StringComparison.Ordinal))
            {
                var equals = token.IndexOf('=');
                var name = (equals >= 0 ? token[..equals] : token).ToLowerInvariant();
                var inline = equals >= 0 ? token[(equals + 1)..] : null;
                switch (name)
                {
                    case "--help":
                        FlagOnly(name, inline);
                        helpRequested = true;
                        break;
                    case "--json":
                        FlagOnly(name, inline);
                        json = true;
                        break;
                    case "--quiet":
                        FlagOnly(name, inline);
                        quiet = true;
                        break;
                    case "--overwrite":
                        FlagOnly(name, inline);
                        RequireOption(name, CliCommandKind.Create, CliCommandKind.Extract);
                        overwrite = true;
                        break;
                    case "--encrypt-headers":
                        FlagOnly(name, inline);
                        RequireOption(name, CliCommandKind.Create);
                        encryptHeaders = true;
                        break;
                    case "--solid":
                        FlagOnly(name, inline);
                        RequireOption(name, CliCommandKind.Create);
                        solid = true;
                        break;
                    case "--no-solid":
                        FlagOnly(name, inline);
                        RequireOption(name, CliCommandKind.Create);
                        solid = false;
                        break;
                    case "--sfx":
                        FlagOnly(name, inline);
                        RequireOption(name, CliCommandKind.Create);
                        sfx = true;
                        break;
                    case "--format":
                        RequireOption(name, CliCommandKind.Create, CliCommandKind.Bench);
                        AddListValues(formatValues, name, TakeValue(name, inline, tokens, ref i));
                        break;
                    case "--level":
                        RequireOption(name, CliCommandKind.Create, CliCommandKind.Bench);
                        level = ParseLevel(TakeValue(name, inline, tokens, ref i));
                        break;
                    case "--password":
                        RequireOption(name, CliCommandKind.Create, CliCommandKind.Extract, CliCommandKind.Test, CliCommandKind.List);
                        password = TakeValue(name, inline, tokens, ref i);
                        break;
                    case "--output":
                        RequireOption(name, CliCommandKind.Create, CliCommandKind.Extract);
                        output = TakeValue(name, inline, tokens, ref i);
                        break;
                    case "--volume":
                        RequireOption(name, CliCommandKind.Create);
                        volumeBytes = ParseByteSize(TakeValue(name, inline, tokens, ref i), 16 * 1024L, 1024L * 1024 * 1024 * 1024, "volume size");
                        break;
                    case "--power":
                        RequireOption(name, CliCommandKind.Create, CliCommandKind.Extract, CliCommandKind.Test, CliCommandKind.List);
                        power = ParsePower(TakeValue(name, inline, tokens, ref i));
                        break;
                    case "--algorithm":
                        RequireOption(name, CliCommandKind.Hash);
                        AddListValues(algorithmValues, name, TakeValue(name, inline, tokens, ref i));
                        break;
                    case "--size":
                        RequireOption(name, CliCommandKind.Bench);
                        benchmarkSize = (int)ParseByteSize(
                            TakeValue(name, inline, tokens, ref i),
                            BenchmarkRunner.MinimumDataSizeBytes,
                            BenchmarkRunner.MaximumDataSizeBytes,
                            "benchmark size");
                        break;
                    default:
                        throw new CliUsageException($"Unknown option '{name}'.");
                }
                continue;
            }

            // Short options. -mx (compression level) is handled first because it has no alias clash.
            if (token.StartsWith("-mx", StringComparison.OrdinalIgnoreCase))
            {
                RequireOption("-mx", CliCommandKind.Create, CliCommandKind.Bench);
                var inline = token.Length > 3 ? token[3..] : null;
                if (inline is not null && inline.StartsWith("=", StringComparison.Ordinal))
                {
                    inline = inline[1..];
                }
                if (inline is { Length: 0 })
                {
                    inline = null;
                }
                level = ParseLevel(TakeValue("-mx", inline, tokens, ref i));
                continue;
            }

            if (TryShortValue(token, "-t", out var shortInline))
            {
                RequireOption("-t", CliCommandKind.Create, CliCommandKind.Bench);
                AddListValues(formatValues, "-t", TakeValue("-t", shortInline, tokens, ref i));
                continue;
            }

            if (TryShortValue(token, "-p", out shortInline))
            {
                RequireOption("-p", CliCommandKind.Create, CliCommandKind.Extract, CliCommandKind.Test, CliCommandKind.List);
                password = TakeValue("-p", shortInline, tokens, ref i);
                continue;
            }

            if (TryShortValue(token, "-o", out shortInline))
            {
                RequireOption("-o", CliCommandKind.Create, CliCommandKind.Extract);
                output = TakeValue("-o", shortInline, tokens, ref i);
                continue;
            }

            if (TryShortValue(token, "-v", out shortInline))
            {
                RequireOption("-v", CliCommandKind.Create);
                volumeBytes = ParseByteSize(TakeValue("-v", shortInline, tokens, ref i), 16 * 1024L, 1024L * 1024 * 1024 * 1024, "volume size");
                continue;
            }

            if (TryShortValue(token, "-a", out shortInline))
            {
                RequireOption("-a", CliCommandKind.Hash);
                AddListValues(algorithmValues, "-a", TakeValue("-a", shortInline, tokens, ref i));
                continue;
            }

            if (token.Equals("-y", StringComparison.OrdinalIgnoreCase))
            {
                RequireOption("-y", CliCommandKind.Create, CliCommandKind.Extract);
                overwrite = true;
                continue;
            }

            if (token.Equals("-h", StringComparison.OrdinalIgnoreCase))
            {
                helpRequested = true;
                continue;
            }

            throw new CliUsageException($"Unknown option '{token}'.");
        }

        if (helpRequested)
        {
            return new CliInvocation
            {
                Command = command,
                Help = true,
                HelpTopic = canonical,
                Json = json,
                Quiet = quiet
            };
        }

        if (encryptHeaders && string.IsNullOrEmpty(password))
        {
            throw new CliUsageException("Option '--encrypt-headers' requires --password.");
        }

        string? resolvedFormat = null;
        var benchFormats = new List<string>();
        if (command == CliCommandKind.Create)
        {
            if (formatValues.Count > 1)
            {
                throw new CliUsageException("Specify one format for create.");
            }
            if (formatValues.Count == 1)
            {
                resolvedFormat = ResolveCreatableFormat(formatValues[0]);
            }
        }
        else if (command == CliCommandKind.Bench)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var value in formatValues)
            {
                var id = ResolveCreatableFormat(value);
                if (seen.Add(id))
                {
                    benchFormats.Add(id);
                }
            }
        }

        var algorithms = new List<ChecksumAlgorithm>();
        if (command == CliCommandKind.Hash)
        {
            if (algorithmValues.Count == 0)
            {
                algorithms.AddRange(ChecksumCatalog.DefaultSelection);
            }
            else
            {
                foreach (var value in algorithmValues)
                {
                    var definition = FindChecksumDefinition(value)
                                     ?? throw new CliUsageException($"Unknown checksum algorithm '{value}'.");
                    if (!algorithms.Contains(definition.Algorithm))
                    {
                        algorithms.Add(definition.Algorithm);
                    }
                }
            }
        }

        switch (command)
        {
            case CliCommandKind.Create when positionals.Count == 0:
                throw new CliUsageException("Add at least one file or folder to compress.");
            case CliCommandKind.Extract or CliCommandKind.Test or CliCommandKind.List when positionals.Count == 0:
                throw new CliUsageException($"Specify an archive for '{canonical}'.");
            case CliCommandKind.Extract or CliCommandKind.Test or CliCommandKind.List when positionals.Count > 1:
                throw new CliUsageException($"'{canonical}' accepts exactly one archive.");
            case CliCommandKind.Hash when positionals.Count == 0:
                throw new CliUsageException("Specify at least one file to hash.");
            case CliCommandKind.Bench when positionals.Count > 0:
                throw new CliUsageException("'bench' does not take file paths. Use -t to choose formats.");
            case CliCommandKind.Version when positionals.Count > 0:
                throw new CliUsageException("'version' does not take arguments.");
        }

        if (command == CliCommandKind.Create && sfx && resolvedFormat is not null && resolvedFormat != "7z")
        {
            throw new CliUsageException("Self-extracting archives require the 7z format.");
        }

        if (command == CliCommandKind.Create && volumeBytes > 0 && resolvedFormat is not null && resolvedFormat != "7z")
        {
            throw new CliUsageException("Split volumes are only supported for 7z archives.");
        }

        if (command == CliCommandKind.Create && encryptHeaders && resolvedFormat is not null && resolvedFormat != "7z")
        {
            throw new CliUsageException("Header encryption is only supported for 7z archives.");
        }

        return new CliInvocation
        {
            Command = command,
            Json = json,
            Quiet = quiet,
            Overwrite = overwrite,
            EncryptHeaders = encryptHeaders,
            Solid = solid,
            CreateSfx = sfx,
            Level = level,
            Format = resolvedFormat,
            Password = string.IsNullOrEmpty(password) ? null : password,
            Output = output,
            VolumeSizeBytes = volumeBytes,
            PowerMode = power,
            BenchmarkSizeBytes = benchmarkSize,
            Positionals = positionals,
            Algorithms = algorithms.Select(a => ChecksumCatalog.Get(a).Id).ToArray(),
            Formats = benchFormats
        };
    }

    public static string CanonicalName(CliCommandKind command) => command switch
    {
        CliCommandKind.Create => "create",
        CliCommandKind.Extract => "extract",
        CliCommandKind.Test => "test",
        CliCommandKind.List => "list",
        CliCommandKind.Hash => "hash",
        CliCommandKind.Bench => "bench",
        CliCommandKind.Version => "version",
        _ => "help"
    };

    public static string NormalizeFormatAlias(string value)
    {
        return value.Trim().ToLowerInvariant() switch
        {
            "7zip" => "7z",
            "tgz" => "tar.gz",
            "tbz" or "tbz2" => "tar.bz2",
            "txz" => "tar.xz",
            "tzst" => "tar.zst",
            "tlz" => "tar.lz",
            "gzip" => "gz",
            "bzip2" => "bz2",
            "zstd" => "zst",
            "lzip" => "lz",
            var other => other
        };
    }

    public static long ParseByteSize(string value, long minimum, long maximum, string label)
    {
        var match = SizePattern.Match(value ?? string.Empty);
        if (!match.Success)
        {
            throw new CliUsageException($"Invalid {label} '{value}'. Use bytes or a suffix such as 64M or 1G.");
        }

        var number = double.Parse(match.Groups["value"].Value, CultureInfo.InvariantCulture);
        var unit = match.Groups["unit"].Value.ToLowerInvariant().TrimEnd('b', 'i');
        var multiplier = unit switch
        {
            "" => 1d,
            "k" => 1024d,
            "m" => 1024d * 1024,
            "g" => 1024d * 1024 * 1024,
            "t" => 1024d * 1024 * 1024 * 1024,
            _ => 0d
        };
        if (multiplier <= 0)
        {
            throw new CliUsageException($"Invalid {label} unit in '{value}'.");
        }

        var bytes = Math.Round(number * multiplier, MidpointRounding.AwayFromZero);
        if (double.IsNaN(bytes) || bytes < minimum || bytes > maximum)
        {
            throw new CliUsageException($"The {label} must be between {minimum:N0} and {maximum:N0} bytes.");
        }

        return (long)bytes;
    }

    private static int ParseLevel(string value)
    {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var level) || level is < 1 or > 9)
        {
            throw new CliUsageException($"Invalid compression level '{value}'. Use a number from 1 to 9.");
        }
        return level;
    }

    private static PowerMode ParsePower(string value)
    {
        if (!Enum.TryParse<PowerMode>(value, ignoreCase: true, out var mode) || !Enum.IsDefined(mode))
        {
            throw new CliUsageException($"Unknown power mode '{value}'. Use eco, balanced, high, or unlimited.");
        }
        return mode;
    }

    private static string ResolveCreatableFormat(string raw)
    {
        var normalized = NormalizeFormatAlias(raw);
        var format = ArchiveFormatCatalog.Find(normalized);
        if (format is null)
        {
            throw new CliUsageException($"Unknown archive format '{raw}'.");
        }
        if (!format.CanCreate)
        {
            throw new CliUsageException($"{format.Name} creation is not available. Supported creation formats: {string.Join(", ", ArchiveFormatCatalog.Creatable.Select(f => f.Id))}.");
        }
        return format.Id;
    }

    private static ChecksumDefinition? FindChecksumDefinition(string value)
    {
        var direct = ChecksumCatalog.Find(value);
        if (direct is not null)
        {
            return direct;
        }

        var normalized = NormalizeToken(value);
        return ChecksumCatalog.All.FirstOrDefault(d =>
            NormalizeToken(d.Id) == normalized ||
            NormalizeToken(d.ShortName) == normalized ||
            NormalizeToken(d.Name) == normalized ||
            NormalizeToken(d.Algorithm.ToString()) == normalized);
    }

    private static string NormalizeToken(string value)
    {
        Span<char> buffer = stackalloc char[value.Length];
        var length = 0;
        foreach (var ch in value)
        {
            if (char.IsLetterOrDigit(ch))
            {
                buffer[length++] = char.ToLowerInvariant(ch);
            }
        }
        return new string(buffer[..length]);
    }

    private static CliCommandKind ParseCommand(string token)
    {
        return token.Trim().ToLowerInvariant() switch
        {
            "create" or "c" or "a" or "add" => CliCommandKind.Create,
            "extract" or "x" or "e" => CliCommandKind.Extract,
            "test" or "t" => CliCommandKind.Test,
            "list" or "l" or "ls" => CliCommandKind.List,
            "hash" or "h" or "checksum" => CliCommandKind.Hash,
            "bench" or "benchmark" => CliCommandKind.Bench,
            "version" or "ver" => CliCommandKind.Version,
            "help" or "?" => CliCommandKind.Help,
            _ => throw new CliUsageException($"Unknown command '{token}'. Run 'NullZip.Cli help' for usage.")
        };
    }

    private static string? NormalizeTopic(string token)
    {
        try
        {
            return CanonicalName(ParseCommand(token));
        }
        catch (CliUsageException)
        {
            throw new CliUsageException($"Unknown help topic '{token}'.");
        }
    }

    private static bool TryShortValue(string token, string shortName, out string? inline)
    {
        inline = null;
        if (token.Equals(shortName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (token.StartsWith(shortName + "=", StringComparison.OrdinalIgnoreCase))
        {
            inline = token[(shortName.Length + 1)..];
            return true;
        }
        if (token.StartsWith(shortName, StringComparison.OrdinalIgnoreCase) && token.Length > shortName.Length)
        {
            inline = token[shortName.Length..];
            return true;
        }
        return false;
    }
}

/// <summary>Help text for the NullZip CLI, kept in Core so it can be tested and reused.</summary>
public static class CliHelp
{
    public static string General(string version) =>
        $"""
         NullZip CLI {version} - command-line archiver

         Usage:
           NullZip.Cli <command> [options] <paths...>

         Commands:
           create     Compress files or folders into an archive
           extract    Extract an archive to a folder
           test       Verify archive integrity
           list       List archive contents
           hash       Compute file checksums
           bench      Benchmark compression formats on synthetic data
           version    Show version information
           help       Show help, optionally for one command

         Global options:
           --json          Emit machine-readable JSON on stdout
           --quiet         Suppress progress and status messages
           -h, --help      Show help for a command

         Run 'NullZip.Cli help <command>' for command-specific options.
         """;

    public static string ForTopic(string? topic)
    {
        return topic?.ToLowerInvariant() switch
        {
            "create" => Create,
            "extract" => Extract,
            "test" => Test,
            "list" => List,
            "hash" => Hash,
            "bench" => Bench,
            "version" => Version,
            "help" => Help,
            _ => throw new CliUsageException($"Unknown help topic '{topic}'.")
        };
    }

    private const string Create =
        """
        NullZip.Cli create - compress files or folders into an archive

        Usage:
          NullZip.Cli create [options] <source>...
          NullZip.Cli create -t zip -o out.zip <source>...

        Options:
          -t, --format <id>     Format: 7z, zip, tar, tar.gz, tar.bz2, tar.zst, tar.lz,
                                gz, bz2, zst, lz (default: inferred from output, else 7z)
          -mx, --level <1-9>    Compression level (default: 5)
          -o, --output <path>   Output archive. Default: current folder, named after the source.
          -p, --password <pw>   Encrypt with a password (7z uses AES-256)
          --encrypt-headers     Encrypt 7z file names and headers (requires --password)
          --solid               Use a solid 7z block (default)
          --no-solid            Use independent 7z blocks
          -v, --volume <size>   Split 7z output into volumes (for example 64M)
          --sfx                 Build a 7z self-extracting .exe (output must end in .exe)
          --power <mode>        Power plan label: eco, balanced (default), high, unlimited
          -y, --overwrite       Accepted for symmetry; archives are always replaced atomically
          --json, --quiet       Machine-readable output / suppress progress

        Examples:
          NullZip.Cli create -t zip -o release.zip build\*
          NullZip.Cli create docs -t tar.zst -mx 7 -o docs.tar.zst
          NullZip.Cli create -t 7z -p secret --encrypt-headers app.exe --sfx
          NullZip.Cli create big.bin -v 64M
        """;

    private const string Extract =
        """
        NullZip.Cli extract - extract an archive to a folder

        Usage:
          NullZip.Cli extract [options] <archive>

        Options:
          -o, --output <dir>    Destination folder. Default: a folder named after the archive
                                in the current directory.
          -y, --overwrite       Replace existing files. Without it, existing files are skipped.
          -p, --password <pw>   Password for encrypted archives
          --power <mode>        Power plan label: eco, balanced (default), high, unlimited
          --json, --quiet       Machine-readable output / suppress progress

        Examples:
          NullZip.Cli extract bundle.7z
          NullZip.Cli extract bundle.7z -o C:\Work\bundle -y
          NullZip.Cli extract secret.7z -p secret -o out --json
        """;

    private const string Test =
        """
        NullZip.Cli test - verify archive integrity without writing files

        Usage:
          NullZip.Cli test [options] <archive>

        Options:
          -p, --password <pw>   Password for encrypted archives
          --power <mode>        Power plan label: eco, balanced (default), high, unlimited
          --json, --quiet       Machine-readable output / suppress progress

        Exit codes: 0 = archive passed, 1 = archive failed or unreadable, 2 = usage error.
        """;

    private const string List =
        """
        NullZip.Cli list - list archive contents

        Usage:
          NullZip.Cli list [options] <archive>

        Options:
          -p, --password <pw>   Password for encrypted archives
          --power <mode>        Power plan label: eco, balanced (default), high, unlimited
          --json, --quiet       Machine-readable output / suppress status messages

        Examples:
          NullZip.Cli list photos.7z
          NullZip.Cli list photos.7z --json
        """;

    private const string Hash =
        """
        NullZip.Cli hash - compute file checksums in one streaming pass per file

        Usage:
          NullZip.Cli hash [options] <file>...

        Options:
          -a, --algorithm <name>  Repeat or comma-separate: crc32, crc64, xxh64, blake3,
                                  blake2sp, sha256, sha512, sha384, sha1
                                  Default: crc32, sha256, blake3
          --json, --quiet         Machine-readable output / suppress status messages

        Examples:
          NullZip.Cli hash setup.exe
          NullZip.Cli hash -a sha256,blake3 *.zip
          NullZip.Cli hash setup.exe --json
        """;

    private const string Bench =
        """
        NullZip.Cli bench - benchmark compression formats on deterministic synthetic data

        Usage:
          NullZip.Cli bench [options]

        Options:
          -t, --format <id>     Format to test; repeat or comma-separate. Default: 7z, zip, tar.zst, zst
          -mx, --level <1-9>    Compression level (default: 5)
          --size <size>         Synthetic payload size, 64K to 128M (default: 4M)
          --json, --quiet       Machine-readable output / suppress progress

        The workload is generated locally and never touches your files. Results show the
        compressed-to-original ratio plus encode and decode throughput, and every case
        is extracted and verified before it is reported.
        """;

    private const string Version =
        """
        NullZip.Cli version - show version information

        Usage:
          NullZip.Cli version [--json] [--quiet]
        """;

    private const string Help =
        """
        NullZip.Cli help - show help

        Usage:
          NullZip.Cli help [command]
        """;
}
