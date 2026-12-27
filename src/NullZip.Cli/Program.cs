using System.Text;
using System.Text.Json;
using NullZip.Core.Cli;

Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
Console.InputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    // Let the operation unwind cleanly so temporary .nzpart files are removed and we can return 130.
    e.Cancel = true;
    cancellation.Cancel();
};

CliInvocation invocation;
try
{
    invocation = CliCommandLine.Parse(args);
}
catch (CliUsageException ex)
{
    if (WantsJson(args))
    {
        Console.Out.WriteLine(JsonSerializer.Serialize(
            new { success = false, error = ex.Message },
            new JsonSerializerOptions { WriteIndented = true }));
    }
    else
    {
        Console.Error.WriteLine("Error: " + ex.Message);
        Console.Error.WriteLine("Run 'NullZip.Cli help' for usage.");
    }
    return 2;
}

var runner = new CliRunner();
var interactive = !Console.IsErrorRedirected && !Console.IsOutputRedirected;
return await runner.RunAsync(invocation, Console.Out, Console.Error, cancellation.Token, interactive);

static bool WantsJson(string[] args)
{
    foreach (var arg in args)
    {
        if (arg == "--")
        {
            break;
        }
        if (arg.Equals("--json", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
    }
    return false;
}
