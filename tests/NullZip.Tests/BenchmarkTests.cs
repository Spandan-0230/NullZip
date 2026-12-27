using System.Text;
using NullZip.Core.Engine;
using NullZip.Core.Models;

namespace NullZip.Tests;

public sealed class BenchmarkTests
{
    private const int SmallSize = 64 * 1024;

    private sealed class CollectingProgress<T> : IProgress<T>
    {
        private readonly Action<T>? _onReport;
        private readonly object _gate = new();

        public CollectingProgress(Action<T>? onReport = null)
        {
            _onReport = onReport;
        }

        public List<T> Items { get; } = [];

        public void Report(T value)
        {
            lock (_gate)
            {
                Items.Add(value);
            }
            _onReport?.Invoke(value);
        }
    }

    [Fact]
    public void SyntheticData_IsDeterministic_AndMixesCompressibleAndRandomRegions()
    {
        var first = BenchmarkRunner.CreateSyntheticData(SmallSize);
        var second = BenchmarkRunner.CreateSyntheticData(SmallSize);

        Assert.Equal(SmallSize, first.Length);
        Assert.Equal(first, second);
        Assert.NotEqual(first, BenchmarkRunner.CreateSyntheticData(SmallSize * 2));

        var head = Encoding.ASCII.GetString(first, 0, 512);
        Assert.Contains("NullZip synthetic record", head);

        var tail = first.AsSpan(first.Length - SmallSize / 10);
        var distinct = new HashSet<byte>();
        foreach (var value in tail)
        {
            distinct.Add(value);
        }
        Assert.True(distinct.Count > 200, $"Expected pseudo-random tail, found only {distinct.Count} distinct byte values.");

        Assert.Equal(BenchmarkRunner.MinimumDataSizeBytes, BenchmarkRunner.CreateSyntheticData(1).Length);
    }

    [Fact]
    public async Task AllCreatableFormats_RoundTrip_Verify_AndCleanUp()
    {
        var before = SnapshotBenchmarkDirectories();
        var requests = ArchiveFormatCatalog.Creatable
            .Select(format => new BenchmarkRequest(format.Id, 1))
            .ToArray();
        var progress = new CollectingProgress<BenchmarkProgress>();

        var results = await BenchmarkRunner.RunAsync(requests, SmallSize, progress);

        Assert.Equal(requests.Length, results.Count);
        for (var i = 0; i < requests.Length; i++)
        {
            var result = results[i];
            Assert.Equal(requests[i].FormatId, result.FormatId);
            Assert.Equal(1, result.Level);
            Assert.Equal(SmallSize, result.InputBytes);
            Assert.True(result.OutputBytes > 0);
            Assert.True(result.Ratio > 0);
            Assert.True(result.EncodeMilliseconds > 0);
            Assert.True(result.DecodeMilliseconds > 0);
            Assert.True(result.EncodeMegabytesPerSecond > 0);
            Assert.True(result.DecodeMegabytesPerSecond > 0);
            Assert.True(result.Verified, $"{result.FormatName} did not verify.");
            Assert.False(string.IsNullOrWhiteSpace(result.FormatName));
        }

        var done = progress.Items.Where(p => p.Phase == "Done").ToList();
        Assert.Equal(requests.Length, done.Count);
        for (var i = 0; i < done.Count; i++)
        {
            Assert.Equal(i, done[i].CaseIndex);
            Assert.Equal(requests.Length, done[i].CaseCount);
            Assert.NotNull(done[i].Result);
            Assert.Equal((i + 1) * 100.0 / requests.Length, done[i].OverallPercent, 6);
        }
        Assert.Contains(progress.Items, p => p.Phase == "Encoding");
        Assert.Contains(progress.Items, p => p.Phase == "Decoding");
        Assert.Equal("Done", progress.Items[^1].Phase);
        Assert.Equal(requests.Length - 1, progress.Items[^1].CaseIndex);
        Assert.Equal(100, progress.Items[^1].OverallPercent, 6);
        AssertSameDirectories(before);
    }

    [Fact]
    public async Task EngineProgress_AdvancesSmoothly_WithinEachCase()
    {
        var progress = new CollectingProgress<BenchmarkProgress>();
        var results = await BenchmarkRunner.RunAsync([new BenchmarkRequest("zip", 5)], 1024 * 1024, progress);

        Assert.True(Assert.Single(results).Verified);
        var items = progress.Items.Where(p => p.CaseIndex == 0).ToList();
        for (var i = 1; i < items.Count; i++)
        {
            Assert.True(items[i].OverallPercent >= items[i - 1].OverallPercent,
                $"Progress went backwards: {items[i - 1].OverallPercent} -> {items[i].OverallPercent}");
        }

        Assert.Contains(items, p => p.Phase == "Encoding" && p.OverallPercent > 5 && p.OverallPercent < 50);
        Assert.Contains(items, p => p.Phase == "Decoding" && p.OverallPercent > 55 && p.OverallPercent < 95);
        Assert.Equal("Done", items[^1].Phase);
        Assert.Equal(100, items[^1].OverallPercent, 6);
    }

    [Fact]
    public async Task EmptyRequest_UnsupportedFormat_AndReadOnlyFormat_AreRejected()
    {
        var empty = await Assert.ThrowsAsync<ArgumentException>(() => BenchmarkRunner.RunAsync([], SmallSize));
        Assert.Contains("at least one format", empty.Message, StringComparison.OrdinalIgnoreCase);

        var unknown = await Assert.ThrowsAsync<ArgumentException>(() =>
            BenchmarkRunner.RunAsync([new BenchmarkRequest("bogus", 5)], SmallSize));
        Assert.Contains("Unsupported archive format", unknown.Message, StringComparison.OrdinalIgnoreCase);

        var readOnly = await Assert.ThrowsAsync<ArgumentException>(() =>
            BenchmarkRunner.RunAsync([new BenchmarkRequest("xz", 5)], SmallSize));
        Assert.Contains("not available", readOnly.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Level_IsClamped_AndUnknownLevelsStillVerify()
    {
        var high = await BenchmarkRunner.RunAsync([new BenchmarkRequest("tar", 99)], SmallSize);
        var low = await BenchmarkRunner.RunAsync([new BenchmarkRequest("tar", -4)], SmallSize);

        Assert.Equal(9, Assert.Single(high).Level);
        Assert.Equal(1, Assert.Single(low).Level);
        Assert.True(high[0].Verified);
        Assert.True(low[0].Verified);
    }

    [Fact]
    public async Task MidRunCancellation_StopsAndRemovesTemporaryFiles()
    {
        var before = SnapshotBenchmarkDirectories();
        using var cts = new CancellationTokenSource();
        var progress = new CollectingProgress<BenchmarkProgress>(_ => cts.Cancel());
        var requests = new[]
        {
            new BenchmarkRequest("zip", 9),
            new BenchmarkRequest("7z", 9)
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            BenchmarkRunner.RunAsync(requests, SmallSize, progress, cts.Token));

        Assert.NotEmpty(progress.Items);
        AssertSameDirectories(before);
    }

    private static HashSet<string> SnapshotBenchmarkDirectories()
    {
        var root = Path.Combine(Path.GetTempPath(), "NullZipBench");
        if (!Directory.Exists(root))
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        return Directory.GetDirectories(root)
            .Select(Path.GetFileName)
            .Where(name => name is not null)
            .Select(name => name!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static void AssertSameDirectories(HashSet<string> before)
    {
        var after = SnapshotBenchmarkDirectories();
        after.ExceptWith(before);
        Assert.True(after.Count == 0, "Benchmark left temporary directories behind: " + string.Join(", ", after));
    }
}
