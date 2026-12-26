using System.Text;
using NullZip.Core.Engine;
using NullZip.Core.Engine.SevenZip;

namespace NullZip.Sfx;

internal sealed class SfxArguments
{
    public string? OutputDirectory { get; set; }
    public string? Password { get; set; }
    public bool Overwrite { get; set; } = true;
    public bool Silent { get; set; }
    public bool TestOnly { get; set; }
    public bool ShowHelp { get; set; }
    public string? Error { get; set; }
}

internal static class Program
{
    private const int MaxPasswordAttempts = 3;

    private static int Main(string[] args)
    {
        var options = ParseArguments(args);
        if (options.ShowHelp)
        {
            PrintUsage();
            return 0;
        }

        if (options.Error is not null)
        {
            Console.Error.WriteLine("NullZip SFX: " + options.Error);
            PrintUsage();
            return 2;
        }

        var archivePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
        {
            Console.Error.WriteLine("NullZip SFX: This archive cannot locate its own executable.");
            return 1;
        }

        var outputDirectory = options.TestOnly
            ? null
            : ResolveOutputDirectory(options.OutputDirectory, archivePath);

        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += cancelHandler;
        try
        {
            return Run(archivePath, outputDirectory, options, cancellation.Token);
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    private static int Run(string archivePath, string? outputDirectory, SfxArguments options, CancellationToken cancellationToken)
    {
        var password = string.IsNullOrEmpty(options.Password) ? null : options.Password;
        var passwordAttempts = 0;

        while (true)
        {
            try
            {
                var result = SfxArchive.Extract(archivePath, new SfxExtractOptions
                {
                    OutputDirectory = outputDirectory,
                    Password = password,
                    Overwrite = options.Overwrite,
                    PreserveFileTime = true,
                    TestOnly = options.TestOnly,
                    OnEntry = options.Silent ? null : name => Console.WriteLine("  " + name)
                }, cancellationToken);

                if (!options.Silent)
                {
                    Console.WriteLine(result.Message + (options.TestOnly ? string.Empty : "  ->  " + result.OutputPath));
                }
                return 0;
            }
            catch (OperationCanceledException)
            {
                if (!options.Silent)
                {
                    Console.Error.WriteLine("Cancelled.");
                }
                return 1;
            }
            catch (ArchivePasswordRequiredException)
            {
                if (options.Silent)
                {
                    Console.Error.WriteLine("NullZip SFX: This archive is encrypted. Pass the password with -p<password>.");
                    return 1;
                }

                if (passwordAttempts >= MaxPasswordAttempts)
                {
                    Console.Error.WriteLine("Too many password attempts.");
                    return 1;
                }

                passwordAttempts++;
                Console.Write("Password: ");
                password = ReadPassword();
                if (string.IsNullOrEmpty(password))
                {
                    Console.Error.WriteLine("A password is required to extract this archive.");
                    return 1;
                }
            }
            catch (ArchiveWrongPasswordException)
            {
                if (options.Silent)
                {
                    Console.Error.WriteLine("NullZip SFX: Incorrect password.");
                    return 1;
                }

                if (passwordAttempts >= MaxPasswordAttempts)
                {
                    Console.Error.WriteLine("Too many password attempts.");
                    return 1;
                }

                Console.Error.WriteLine("Incorrect password. Try again.");
                passwordAttempts++;
                Console.Write("Password: ");
                password = ReadPassword();
                if (string.IsNullOrEmpty(password))
                {
                    Console.Error.WriteLine("A password is required to extract this archive.");
                    return 1;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Console.Error.WriteLine("NullZip SFX: " + ArchiveErrorFormatter.Describe(ex));
                return 1;
            }
        }
    }

    private static string? ReadPassword()
    {
        try
        {
            if (Console.IsInputRedirected)
            {
                return Console.ReadLine();
            }

            var builder = new StringBuilder();
            while (true)
            {
                var key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Enter)
                {
                    Console.WriteLine();
                    return builder.ToString();
                }
                if (key.Key == ConsoleKey.Backspace)
                {
                    if (builder.Length > 0)
                    {
                        builder.Length--;
                    }
                    continue;
                }
                if (key.Key == ConsoleKey.Escape)
                {
                    Console.WriteLine();
                    return null;
                }
                if (!char.IsControl(key.KeyChar))
                {
                    builder.Append(key.KeyChar);
                }
            }
        }
        catch (InvalidOperationException)
        {
            return Console.ReadLine();
        }
    }

    private static string ResolveOutputDirectory(string? requested, string archivePath)
    {
        if (!string.IsNullOrWhiteSpace(requested))
        {
            return Path.GetFullPath(requested);
        }

        var archiveDirectory = Path.GetDirectoryName(Path.GetFullPath(archivePath)) ?? Environment.CurrentDirectory;
        var baseName = Path.GetFileNameWithoutExtension(archivePath);
        if (string.IsNullOrWhiteSpace(baseName))
        {
            baseName = "NullZip SFX";
        }
        return Path.Combine(archiveDirectory, baseName);
    }

    private static SfxArguments ParseArguments(string[] args)
    {
        var options = new SfxArguments();
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (string.IsNullOrEmpty(arg))
            {
                continue;
            }

            var lower = arg.ToLowerInvariant();
            if (lower is "-h" or "--help" or "/?" or "-?")
            {
                options.ShowHelp = true;
                return options;
            }

            if (lower is "/s" or "--silent" or "-s")
            {
                options.Silent = true;
                continue;
            }

            if (lower is "/t" or "--test" or "-t")
            {
                options.TestOnly = true;
                continue;
            }

            if (lower is "-y" or "--overwrite" or "/y")
            {
                options.Overwrite = true;
                continue;
            }

            if (lower is "-n" or "--no-overwrite")
            {
                options.Overwrite = false;
                continue;
            }

            if (TryTakeValue(arg, lower, "-o", "--output", args, ref i, out var value))
            {
                if (string.IsNullOrWhiteSpace(value))
                {
                    options.Error = "Choose an output folder after -o.";
                    return options;
                }
                options.OutputDirectory = value;
                continue;
            }

            if (TryTakeValue(arg, lower, "-p", "--password", args, ref i, out var password))
            {
                options.Password = password;
                continue;
            }

            options.Error = $"Unknown argument: {arg}";
            return options;
        }

        return options;
    }

    private static bool TryTakeValue(string arg, string lower, string shortName, string longName, string[] args, ref int index, out string value)
    {
        value = string.Empty;
        if (lower == shortName || lower == longName)
        {
            if (index + 1 >= args.Length)
            {
                return true;
            }
            value = args[++index];
            return true;
        }

        if (lower.StartsWith(shortName, StringComparison.Ordinal) && arg.Length > shortName.Length)
        {
            value = arg[shortName.Length..];
            if (value.StartsWith("=", StringComparison.Ordinal))
            {
                value = value[1..];
            }
            return true;
        }

        if (lower.StartsWith(longName + "=", StringComparison.Ordinal))
        {
            value = arg[(longName.Length + 1)..];
            return true;
        }

        return false;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("NullZip self-extracting archive");
        Console.WriteLine();
        Console.WriteLine("Usage: <archive>.exe [options]");
        Console.WriteLine("Multi-volume archives: keep <archive>.exe next to <archive>.7z.001, .002, ...");
        Console.WriteLine();
        Console.WriteLine("  -o<folder>, --output <folder>   Extract files into this folder");
        Console.WriteLine("                                  (default: a folder named after the archive)");
        Console.WriteLine("  -p<password>, --password <pw>   Password for encrypted archives");
        Console.WriteLine("  -y, --overwrite                 Overwrite existing files (default)");
        Console.WriteLine("  -n, --no-overwrite              Skip files that already exist");
        Console.WriteLine("  /T, --test                      Check integrity without extracting");
        Console.WriteLine("  /S, --silent                    Never prompt; print errors only");
        Console.WriteLine("  -h, --help                      Show this help");
    }
}
