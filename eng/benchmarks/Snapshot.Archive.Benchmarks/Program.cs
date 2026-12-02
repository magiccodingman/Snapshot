using System.Buffers;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using Snapshot.Protocol.Archive;

var options = ParseOptions(args);
if (options is null) return;
var output = Path.GetFullPath(options.OutputPath);
Directory.CreateDirectory(Path.GetDirectoryName(output)!);
var fixtures = Path.Combine(Path.GetTempPath(), "snapshot-streaming-benchmark", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(fixtures);
using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
var environment = new
{
    runtime = RuntimeInformation.FrameworkDescription,
    os = RuntimeInformation.OSDescription,
    architecture = RuntimeInformation.ProcessArchitecture.ToString(),
    logicalProcessors = Environment.ProcessorCount,
    serverGc = System.Runtime.GCSettings.IsServerGC,
    protocolAssemblyVersion = typeof(SnapshotArchive).Assembly.GetName().Version?.ToString(),
    protocolAssembly = typeof(SnapshotArchive).Assembly.Location,
    cache = "Warm local filesystem: fixtures created in this process",
    allocationMeasurement = "GC.GetTotalAllocatedBytes(true), cumulative managed allocation across all threads",
    options.Repetitions,
    options.DegreesOfParallelism
};
var cases = new[]
{
    new Scenario("tiny-500", 500, 64, CompressionLevel.NoCompression),
    new Scenario("tiny-2000", 2000, 64, CompressionLevel.NoCompression),
    new Scenario("tiny-5000", 5000, 64, CompressionLevel.NoCompression),
    new Scenario("compressible", 64, 256 * 1024, CompressionLevel.Optimal),
    new Scenario("random", 64, 256 * 1024, CompressionLevel.Optimal, RandomPayload: true),
    new Scenario("delayed", 200, 4096, CompressionLevel.Optimal, HandlerDelayMilliseconds: 1)
};
var selected = options.Cases is null ? cases : cases.Where(item => options.Cases.Contains(item.Name)).ToArray();
if (selected.Length == 0 || options.Cases?.Except(cases.Select(item => item.Name)).Any() == true)
    throw new ArgumentException("Unknown scenario. Use --help to list available cases.");
var samples = new List<Sample>();
Console.WriteLine(JsonSerializer.Serialize(new { environment }));
try
{
    var warmup = new Scenario("warmup", 100, 64, CompressionLevel.NoCompression);
    var warmupPath = CreateFixture(warmup);
    foreach (var dop in options.DegreesOfParallelism)
        await Measure(warmup, warmupPath, dop, 0, cancellation.Token);

    foreach (var scenario in selected)
    {
        var path = CreateFixture(scenario);
        for (var repetition = 1; repetition <= options.Repetitions; repetition++)
        {
            // Alternate order so one mode does not always run immediately after GC/warmup.
            var order = repetition % 2 == 1 ? options.DegreesOfParallelism : options.DegreesOfParallelism.Reverse();
            foreach (var dop in order)
            {
                var sample = await Measure(scenario, path, dop, repetition, cancellation.Token);
                samples.Add(sample);
                Console.WriteLine(JsonSerializer.Serialize(sample));
                await File.WriteAllTextAsync(output,
                    JsonSerializer.Serialize(new { environment, scenarios = selected, samples }, new JsonSerializerOptions { WriteIndented = true }),
                    cancellation.Token);
            }
        }
    }
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        summary = samples.GroupBy(sample => new { sample.Scenario, sample.DegreeOfParallelism })
            .Select(group => new
            {
                group.Key.Scenario,
                group.Key.DegreeOfParallelism,
                medianMilliseconds = Median(group.Select(sample => sample.ElapsedMilliseconds)),
                medianAllocatedMiB = Median(group.Select(sample => sample.AllocatedBytes / 1048576d))
            }),
        resultsPath = output
    }));
}
finally { Directory.Delete(fixtures, recursive: true); }

string CreateFixture(Scenario scenario)
{
    var path = Path.Combine(fixtures, scenario.Name + ".zip");
    var payload = new byte[scenario.BytesPerEntry];
    if (scenario.RandomPayload) new Random(1729).NextBytes(payload);
    else for (var i = 0; i < payload.Length; i++) payload[i] = (byte)(i % 64);
    using var file = File.Create(path);
    using var archive = new ZipArchive(file, ZipArchiveMode.Create);
    for (var i = 0; i < scenario.Entries; i++)
    {
        using var entry = archive.CreateEntry($"data/file-{i:D6}.bin", scenario.Compression).Open();
        entry.Write(payload);
    }
    return path;
}

static async Task<Sample> Measure(Scenario scenario, string path, int dop, int repetition, CancellationToken cancellationToken)
{
    GC.Collect();
    GC.WaitForPendingFinalizers();
    GC.Collect();
    var allocationsBefore = GC.GetTotalAllocatedBytes(precise: true);
    var gcBefore = Enumerable.Range(0, 3).Select(GC.CollectionCount).ToArray();
    using var process = Process.GetCurrentProcess();
    var cpuBefore = process.TotalProcessorTime;
    long bytes = 0;
    var files = 0;
    var timer = Stopwatch.StartNew();
    await using (var archive = await SnapshotArchive.OpenAsync(path, cancellationToken))
    {
        await archive.StreamFilesAsync(async context =>
        {
            var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                long length = 0;
                int read;
                while ((read = await context.Content.ReadAsync(buffer, context.CancellationToken)) > 0) length += read;
                if (length != scenario.BytesPerEntry) throw new InvalidDataException($"Incorrect entry length: {context.Path}");
                if (scenario.HandlerDelayMilliseconds > 0)
                    await Task.Delay(scenario.HandlerDelayMilliseconds, context.CancellationToken);
                Interlocked.Add(ref bytes, length);
                Interlocked.Increment(ref files);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }, new SnapshotStreamFilesOptions { DegreeOfParallelism = dop }, cancellationToken);
    }
    timer.Stop();
    var allocated = GC.GetTotalAllocatedBytes(precise: true) - allocationsBefore;
    var cpu = process.TotalProcessorTime - cpuBefore;
    if (files != scenario.Entries || bytes != (long)scenario.Entries * scenario.BytesPerEntry)
        throw new InvalidDataException($"Incorrect total: {files} files, {bytes} bytes.");
    return new(scenario.Name, dop, repetition, new FileInfo(path).Length, timer.Elapsed.TotalMilliseconds,
        cpu.TotalMilliseconds, allocated, Enumerable.Range(0, 3).Select(i => GC.CollectionCount(i) - gcBefore[i]).ToArray(), files, bytes);
}

static Options? ParseOptions(string[] arguments)
{
    var repetitions = 3;
    var dop = new[] { 1, 4 };
    string[]? cases = null;
    var output = Path.Combine(Path.GetTempPath(), "snapshot-streaming-benchmark-results.json");
    for (var i = 0; i < arguments.Length; i++)
    {
        if (arguments[i] is "--help" or "-h")
        {
            Console.WriteLine("""
                Snapshot archive streaming benchmark
                  --output <results.json>  Result path (default: temporary directory)
                  --repetitions <count>    Positive run count (default: 3)
                  --dops <1,2,4,8>         Positive parallelism values (default: 1,4)
                  --cases <names>          Comma-separated scenario subset; default all:
                                          tiny-500,tiny-2000,tiny-5000,compressible,random,delayed
                Cumulative managed allocations are allocation churn over a run, not a peak-memory metric.
                """);
            return null;
        }
        var key = arguments[i];
        if (++i == arguments.Length) throw new ArgumentException($"Missing value for {key}.");
        switch (key)
        {
            case "--output": output = arguments[i]; break;
            case "--repetitions": repetitions = int.Parse(arguments[i]); break;
            case "--dops": dop = arguments[i].Split(',').Select(int.Parse).Distinct().ToArray(); break;
            case "--cases": cases = arguments[i].Split(',', StringSplitOptions.RemoveEmptyEntries); break;
            default: throw new ArgumentException($"Unknown option: {key}");
        }
    }
    if (repetitions < 1 || dop.Length == 0 || dop.Any(value => value < 1)) throw new ArgumentOutOfRangeException(nameof(arguments));
    return new(output, repetitions, dop, cases);
}

static double Median(IEnumerable<double> values)
{
    var sorted = values.Order().ToArray();
    return sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
}

record Options(string OutputPath, int Repetitions, int[] DegreesOfParallelism, string[]? Cases);
record Scenario(string Name, int Entries, int BytesPerEntry, CompressionLevel Compression, bool RandomPayload = false, int HandlerDelayMilliseconds = 0);
record Sample(string Scenario, int DegreeOfParallelism, int Repetition, long ZipBytes, double ElapsedMilliseconds,
    double ProcessCpuMilliseconds, long AllocatedBytes, int[] GcCollections, int FilesRead, long PayloadBytesRead);
