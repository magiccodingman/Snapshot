using System.Collections.Concurrent;
using System.IO.Compression;
using Snapshot.Protocol.Archive;
using Xunit;

namespace Snapshot.Archive.Tests;

public sealed class ParallelStreamingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "snapshot-streaming-tests", Guid.NewGuid().ToString("N"));

    public ParallelStreamingTests() => Directory.CreateDirectory(_root);

    [Theory]
    [InlineData(CompressionLevel.NoCompression)]
    [InlineData(CompressionLevel.Optimal)]
    public async Task Parallel_handlers_read_every_payload_once_with_bounded_concurrency(CompressionLevel compression)
    {
        const int count = 48;
        var path = CreateArchive(count, compression);
        await using var archive = await SnapshotArchive.OpenAsync(path);
        var observed = new ConcurrentDictionary<string, byte[]>();
        var contexts = new ConcurrentBag<Stream>();
        var allWorkersStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0;
        var maximum = 0;

        await archive.StreamFilesAsync(async context =>
        {
            var now = Interlocked.Increment(ref active);
            UpdateMaximum(ref maximum, now);
            try
            {
                if (now == 4) allWorkersStarted.TrySetResult();
                await allWorkersStarted.Task.WaitAsync(context.CancellationToken);
                contexts.Add(context.Content);
                using var output = new MemoryStream();
                await context.Content.CopyToAsync(output, context.CancellationToken);
                Assert.True(observed.TryAdd(context.Path, output.ToArray()), "Each entry must be handled once.");
            }
            finally { Interlocked.Decrement(ref active); }
        }, new SnapshotStreamFilesOptions { DegreeOfParallelism = 4 }).WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(4, maximum);
        Assert.Equal(0, active);
        Assert.Equal(count, observed.Count);
        for (var index = 0; index < count; index++)
            Assert.Equal(Payload(index), observed[$"files/{index:D4}.bin"]);
        Assert.All(contexts, stream => Assert.False(stream.CanRead));
    }

    [Fact]
    public async Task Partially_consumed_entries_do_not_corrupt_later_entries()
    {
        var path = CreateArchive(40, CompressionLevel.Optimal);
        await using var archive = await SnapshotArchive.OpenAsync(path);
        var observed = new ConcurrentDictionary<string, byte>();

        await archive.StreamFilesAsync(async context =>
        {
            var buffer = new byte[1];
            Assert.Equal(1, await context.Content.ReadAsync(buffer, context.CancellationToken));
            Assert.True(observed.TryAdd(context.Path, buffer[0]));
        }, new SnapshotStreamFilesOptions { DegreeOfParallelism = 4 });

        Assert.Equal(40, observed.Count);
        for (var index = 0; index < 40; index++) Assert.Equal((byte)index, observed[$"files/{index:D4}.bin"]);
    }

    [Fact]
    public async Task Handler_failure_cancels_peers_and_disposes_active_streams()
    {
        var path = CreateArchive(40, CompressionLevel.Optimal);
        await using var archive = await SnapshotArchive.OpenAsync(path);
        var started = 0;
        var active = 0;
        var contexts = new ConcurrentBag<Stream>();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => archive.StreamFilesAsync(async context =>
        {
            contexts.Add(context.Content);
            Interlocked.Increment(ref active);
            var worker = Interlocked.Increment(ref started);
            if (worker == 4) ready.TrySetResult();
            try
            {
                await ready.Task.WaitAsync(context.CancellationToken);
                if (worker == 1) throw new InvalidOperationException("handler failed");
                await Task.Delay(Timeout.Infinite, context.CancellationToken);
            }
            finally { Interlocked.Decrement(ref active); }
        }, new SnapshotStreamFilesOptions { DegreeOfParallelism = 4 }).WaitAsync(TimeSpan.FromSeconds(15)));

        Assert.Equal("handler failed", error.Message);
        Assert.Equal(4, started);
        Assert.Equal(0, active);
        Assert.All(contexts, stream => Assert.False(stream.CanRead));
    }

    [Fact]
    public async Task Cancellation_reaches_active_handlers_and_disposes_streams()
    {
        var path = CreateArchive(40, CompressionLevel.NoCompression);
        await using var archive = await SnapshotArchive.OpenAsync(path);
        using var cancellation = new CancellationTokenSource();
        var contexts = new ConcurrentBag<Stream>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => archive.StreamFilesAsync(async context =>
        {
            contexts.Add(context.Content);
            cancellation.Cancel();
            await Task.Delay(Timeout.Infinite, context.CancellationToken);
        }, new SnapshotStreamFilesOptions { DegreeOfParallelism = 4 }, cancellation.Token).WaitAsync(TimeSpan.FromSeconds(15)));

        Assert.NotEmpty(contexts);
        Assert.All(contexts, stream => Assert.False(stream.CanRead));
    }

    [Fact]
    public async Task Stream_backed_archive_remains_sequential_when_parallelism_requested()
    {
        var path = CreateArchive(8, CompressionLevel.Optimal);
        await using var input = File.OpenRead(path);
        await using var archive = await SnapshotArchive.OpenAsync(input, leaveOpen: true);
        var active = 0;
        var count = 0;
        await archive.StreamFilesAsync(async context =>
        {
            Assert.Equal(1, Interlocked.Increment(ref active));
            await Task.Yield();
            using var output = new MemoryStream();
            await context.Content.CopyToAsync(output, context.CancellationToken);
            Assert.Equal(4096, output.Length);
            Interlocked.Decrement(ref active);
            count++;
        }, new SnapshotStreamFilesOptions { DegreeOfParallelism = 4 });
        Assert.Equal(8, count);
    }

    [Fact]
    public async Task Empty_archive_does_not_call_handler()
    {
        var path = CreateArchive(0, CompressionLevel.NoCompression);
        await using var archive = await SnapshotArchive.OpenAsync(path);
        var count = 0;
        await archive.StreamFilesAsync(_ =>
        {
            Interlocked.Increment(ref count);
            return ValueTask.CompletedTask;
        }, new SnapshotStreamFilesOptions { DegreeOfParallelism = 4 });
        Assert.Equal(0, count);
    }

    [Fact]
    public async Task Failed_path_open_releases_owned_file_handle()
    {
        var path = Path.Combine(_root, "invalid.zip");
        await File.WriteAllTextAsync(path, "not a ZIP archive");

        await Assert.ThrowsAsync<InvalidDataException>(async () => await SnapshotArchive.OpenAsync(path));

        // This exclusive reopen also detects a leaked FileShare.Read handle on Windows.
        using var replacement = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        replacement.WriteByte(42);
    }

    private string CreateArchive(int count, CompressionLevel compression)
    {
        var path = Path.Combine(_root, "input.zip");
        using var stream = File.Create(path);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
        for (var index = 0; index < count; index++)
        {
            using var entry = zip.CreateEntry($"files/{index:D4}.bin", compression).Open();
            entry.Write(Payload(index));
        }
        return path;
    }

    private static byte[] Payload(int index) => Enumerable.Range(0, 4096).Select(offset => (byte)(index + offset % 251)).ToArray();

    private static void UpdateMaximum(ref int maximum, int value)
    {
        int previous;
        do
        {
            previous = Volatile.Read(ref maximum);
            if (previous >= value) return;
        } while (Interlocked.CompareExchange(ref maximum, value, previous) != previous);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
