using System.Runtime.InteropServices;

namespace NullZip.Core.Power;

public sealed record PowerPlan(
    PowerMode Mode,
    string Name,
    string Tagline,
    int CpuPercent,
    int LogicalCores,
    int Threads,
    long TotalMemoryBytes,
    long ReservedMemoryBytes,
    long MemoryBudgetBytes,
    WorkerPriority Priority,
    bool EfficiencyThrottling,
    bool IsUnlimited)
{
    public string PriorityLabel => Priority switch
    {
        WorkerPriority.BelowNormal => "Below Normal",
        WorkerPriority.AboveNormal => "Above Normal",
        _ => "Normal"
    };

    public string ThreadSummary => IsUnlimited
        ? $"All {LogicalCores} logical cores"
        : $"{Threads} of {LogicalCores} threads";

    public string MemorySummary => $"{FormatBytes(MemoryBudgetBytes)} budget";

    public string Summary => $"{ThreadSummary}  ·  {MemorySummary}  ·  {PriorityLabel} priority";

    public string PercentLabel => $"{CpuPercent}%";

    public string EfficiencyLabel => EfficiencyThrottling ? "Efficiency throttling on" : "No efficiency throttling";

    public string ReservationLabel => $"Reserves {FormatBytes(ReservedMemoryBytes)} for Windows";

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? $"{value:0} {units[unit]}" : $"{value:0.#} {units[unit]}";
    }
}

public static class PowerPlanner
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    public static long GetTotalPhysicalMemory()
    {
        try
        {
            var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (GlobalMemoryStatusEx(ref status) && status.TotalPhys > 0)
            {
                return (long)Math.Min(status.TotalPhys, long.MaxValue);
            }
        }
        catch
        {
            // Fall back to the runtime's view below.
        }

        var info = GC.GetGCMemoryInfo();
        return info.TotalAvailableMemoryBytes > 0 ? info.TotalAvailableMemoryBytes : 8L * 1024 * 1024 * 1024;
    }

    public static int GetLogicalCores() => Math.Max(1, Environment.ProcessorCount);

    public static IReadOnlyList<PowerPlan> All() => Enum.GetValues<PowerMode>().Select(Create).ToArray();

    public static PowerPlan Create(PowerMode mode)
    {
        var cores = GetLogicalCores();
        var total = GetTotalPhysicalMemory();
        var percent = mode switch
        {
            PowerMode.Eco => 25,
            PowerMode.Balanced => 50,
            PowerMode.High => 80,
            _ => 100
        };

        var threads = mode == PowerMode.Unlimited
            ? cores
            : Math.Clamp((int)Math.Round(cores * (percent / 100.0), MidpointRounding.AwayFromZero), 1, cores);

        // Keep enough memory for Windows and the rest of the desktop. "Unlimited" removes
        // NullZip's own cap, not the operating system's need to stay responsive.
        var reserved = Math.Min(total / 2, Math.Max(2L * 1024 * 1024 * 1024, (long)(total * 0.20)));
        var budget = Math.Max(64L * 1024 * 1024, total - reserved);

        var (name, tagline, priority, eco) = mode switch
        {
            PowerMode.Eco => ("Eco", "Quiet background work", WorkerPriority.BelowNormal, true),
            PowerMode.Balanced => ("Balanced", "Everyday speed", WorkerPriority.Normal, false),
            PowerMode.High => ("High", "Serious throughput", WorkerPriority.AboveNormal, false),
            _ => ("Unlimited", "No cap. Full hardware potential.", WorkerPriority.AboveNormal, false)
        };

        return new PowerPlan(mode, name, tagline, percent, cores, threads, total, reserved, budget, priority, eco, mode == PowerMode.Unlimited);
    }

    public static PowerMode Parse(string? value) =>
        Enum.TryParse<PowerMode>(value, ignoreCase: true, out var mode) ? mode : PowerMode.Balanced;
}
