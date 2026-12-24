using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using NullZip.Core.Engine;
using NullZip.Core.Power;
using NullZip.Core.Worker;

Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
Console.InputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

if (args.Length < 1 || !File.Exists(args[0]))
{
    Console.Error.WriteLine("NullZip.Worker requires a request JSON file.");
    return 2;
}

var outputGate = new object();

void Emit(WorkerEvent workerEvent)
{
    var line = JsonSerializer.Serialize(workerEvent, WorkerJson.Options);
    lock (outputGate)
    {
        Console.Out.WriteLine(line);
        Console.Out.Flush();
    }
}

WorkerRequest request;
try
{
    request = JsonSerializer.Deserialize<WorkerRequest>(await File.ReadAllTextAsync(args[0]), WorkerJson.Options)
              ?? throw new InvalidDataException("Empty worker request.");
}
catch (Exception ex)
{
    Emit(new WorkerEvent { Type = "error", Success = false, Message = "Invalid worker request: " + ex.Message, ErrorCode = "bad-request" });
    return 2;
}

var plan = PowerPlanner.Create(PowerPlanner.Parse(request.PowerMode));
WorkerRuntime.ApplyPowerPlan(plan);

using var pause = new PauseController();
using var cancellation = new CancellationTokenSource();

var controlThread = new Thread(() =>
{
    try
    {
        while (Console.In.ReadLine() is { } line)
        {
            switch (line.Trim().ToUpperInvariant())
            {
                case WorkerCommands.Pause:
                    pause.Pause();
                    break;
                case WorkerCommands.Resume:
                    pause.Resume();
                    break;
                case WorkerCommands.Cancel:
                    pause.Resume();
                    cancellation.Cancel();
                    return;
            }
        }
    }
    catch
    {
        // The parent process closed the pipe; cancellation below is still governed by the job.
    }
})
{
    IsBackground = true,
    Name = "NullZip worker control"
};
controlThread.Start();

try
{
    var engine = new ArchiveEngine();
    var result = await engine.ExecuteAsync(request, Emit, pause, cancellation.Token);
    result.PowerSummary ??= plan.Summary;
    Emit(result);
    return result.Success == true ? 0 : 1;
}
catch (OperationCanceledException)
{
    Emit(new WorkerEvent
    {
        Type = "result",
        Success = false,
        Cancelled = true,
        Message = "Cancelled",
        PowerSummary = plan.Summary
    });
    return 0;
}
catch (Exception ex)
{
    Emit(new WorkerEvent
    {
        Type = "error",
        Success = false,
        Message = ArchiveErrorFormatter.Describe(ex),
        ErrorCode = ex.GetType().Name,
        PowerSummary = plan.Summary
    });
    return 1;
}

static class WorkerRuntime
{
    private const int ProcessPowerThrottling = 4;
    private const uint PowerThrottlingExecutionSpeed = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessInformation(IntPtr process, int informationClass, ref ProcessPowerThrottlingState information, uint informationLength);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    public static void ApplyPowerPlan(PowerPlan plan)
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            process.PriorityClass = plan.Priority switch
            {
                WorkerPriority.BelowNormal => ProcessPriorityClass.BelowNormal,
                WorkerPriority.AboveNormal => ProcessPriorityClass.AboveNormal,
                _ => ProcessPriorityClass.Normal
            };
        }
        catch
        {
            // Priority is an optimization. Never fail a job because the OS rejected it.
        }

        try
        {
            var state = new ProcessPowerThrottlingState
            {
                Version = 1,
                ControlMask = PowerThrottlingExecutionSpeed,
                StateMask = plan.EfficiencyThrottling ? PowerThrottlingExecutionSpeed : 0
            };
            SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, ref state, (uint)Marshal.SizeOf<ProcessPowerThrottlingState>());
        }
        catch
        {
            // Efficiency throttling is only available on newer Windows versions.
        }
    }
}
