using System.Text.Json;
using System.Text.Json.Serialization;

namespace NullZip.Core.Worker;

public static class WorkerJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum WorkerOperation
{
    Create,
    Extract,
    Test
}

public sealed class WorkerRequest
{
    public WorkerOperation Operation { get; set; } = WorkerOperation.Extract;
    public string? InputPath { get; set; }
    public string? OutputPath { get; set; }
    public List<string> Sources { get; set; } = [];
    public string FormatId { get; set; } = "7z";
    public int CompressionLevel { get; set; } = 5;
    public string? Password { get; set; }
    public bool EncryptHeaders { get; set; }
    public bool Solid { get; set; } = true;
    public long VolumeSizeBytes { get; set; }
    public bool CreateSfx { get; set; }
    public string? SfxStubPath { get; set; }
    public string PowerMode { get; set; } = "Balanced";
    public bool Overwrite { get; set; } = true;
    public bool PreserveFileTime { get; set; } = true;
    public List<string>? SelectedEntries { get; set; }
    public int BufferSizeKb { get; set; } = 256;
}

public sealed class WorkerEvent
{
    public string Type { get; set; } = "progress";
    public string? Phase { get; set; }
    public string? CurrentFile { get; set; }
    public long BytesDone { get; set; }
    public long BytesTotal { get; set; }
    public int EntriesDone { get; set; }
    public int EntriesTotal { get; set; }
    public double Percent { get; set; }
    public double BytesPerSecond { get; set; }
    public double EtaSeconds { get; set; }
    public double Ratio { get; set; }
    public bool? Success { get; set; }
    public bool Cancelled { get; set; }
    public string? Message { get; set; }
    public string? OutputPath { get; set; }
    public int Entries { get; set; }
    public int Skipped { get; set; }
    public long InputBytes { get; set; }
    public long OutputBytes { get; set; }
    public long ElapsedMs { get; set; }
    public string? PowerSummary { get; set; }
    public string? ErrorCode { get; set; }
}

public static class WorkerCommands
{
    public const string Pause = "PAUSE";
    public const string Resume = "RESUME";
    public const string Cancel = "CANCEL";
}

public sealed class PauseController : IDisposable
{
    private readonly ManualResetEventSlim _resume = new(true);

    public bool IsPaused => !_resume.IsSet;

    public void Pause() => _resume.Reset();

    public void Resume() => _resume.Set();

    public void WaitIfPaused(CancellationToken cancellationToken)
    {
        if (_resume.IsSet)
        {
            return;
        }

        while (!_resume.IsSet)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _resume.Wait(40, cancellationToken);
        }
    }

    public void Dispose() => _resume.Dispose();
}
