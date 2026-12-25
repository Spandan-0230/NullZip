using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace NullZip.App.Services;

/// <summary>
/// Keeps one NullZip process per Windows session. Later launches forward their command-line
/// arguments to the running window over a per-user named pipe, so Explorer verbs and file
/// associations always reuse the existing window.
/// </summary>
public static class SingleInstance
{
    private const string MutexName = @"Local\NullZip.SingleInstance";
    private const string PipeName = "NullZip.SingleInstance.Pipe";

    private static Mutex? _mutex;
    private static CancellationTokenSource? _listenerCts;
    private static Task? _listenerTask;

    public static bool TryAcquire()
    {
        var mutex = new Mutex(initiallyOwned: false, MutexName);
        bool acquired;
        try
        {
            acquired = mutex.WaitOne(0, exitContext: false);
        }
        catch (AbandonedMutexException)
        {
            // The previous instance ended without releasing the mutex; we own it now.
            acquired = true;
        }

        if (!acquired)
        {
            mutex.Dispose();
            return false;
        }

        _mutex = mutex;
        return true;
    }

    public static void StartListening(Action<string[]> onArguments)
    {
        _listenerCts = new CancellationTokenSource();
        _listenerTask = Task.Run(() => ListenLoopAsync(onArguments, _listenerCts.Token));
    }

    public static bool SendArguments(IReadOnlyList<string> args)
    {
        var payload = JsonSerializer.Serialize(args.ToArray());
        for (var attempt = 0; attempt < 15; attempt++)
        {
            try
            {
                using var client = new NamedPipeClientStream(
                    ".", PipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
                client.Connect(300);
                using var writer = new StreamWriter(client, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 1024, leaveOpen: true)
                {
                    AutoFlush = true
                };
                writer.WriteLine(payload);
                return true;
            }
            catch
            {
                // The first instance may still be creating its pipe; retry briefly.
                Thread.Sleep(150);
            }
        }

        return false;
    }

    public static void StopListening()
    {
        try
        {
            _listenerCts?.Cancel();
        }
        catch
        {
            // Ignore cancellation races.
        }

        _listenerCts?.Dispose();
        _listenerCts = null;
        _listenerTask = null;
    }

    public static void Release()
    {
        if (_mutex is null)
        {
            return;
        }

        try
        {
            _mutex.ReleaseMutex();
        }
        catch
        {
            // The mutex may already belong to a torn-down thread; releasing is best-effort.
        }

        _mutex.Dispose();
        _mutex = null;
    }

    private static async Task ListenLoopAsync(Action<string[]> onArguments, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    PipeName,
                    PipeDirection.In,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, 1024, leaveOpen: true);
                var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(line))
                {
                    string[] arguments;
                    try
                    {
                        arguments = JsonSerializer.Deserialize<string[]>(line) ?? [];
                    }
                    catch
                    {
                        arguments = [];
                    }

                    onArguments(arguments);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                try
                {
                    await Task.Delay(200, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }
}
