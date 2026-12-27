using System.Diagnostics;
using System.Runtime.InteropServices;

namespace NullZip.Core.Power;

/// <summary>
/// Applies a Power Draw plan to the current process: scheduler priority and Windows efficiency
/// throttling. Failures are ignored because these are optimizations, never job requirements.
/// </summary>
public static class PowerRuntime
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

    public static void Apply(PowerPlan plan)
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
