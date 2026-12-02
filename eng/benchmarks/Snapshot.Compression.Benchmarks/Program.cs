using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Snapshot.Protocol.Abstractions;
using Snapshot.Protocol.Build;
using Snapshot.Protocol.Manifest;
using Snapshot.Protocol.Routes;

var output = Path.GetFullPath(args.Length > 0 ? args[0] : Path.Combine(Path.GetTempPath(), "snapshot-compression-benchmark.json"));
var repetitions = args.Length > 1 ? int.Parse(args[1], CultureInfo.InvariantCulture) : 3;
if (repetitions < 1) throw new ArgumentOutOfRangeException(nameof(repetitions));
Directory.CreateDirectory(Path.GetDirectoryName(output)!);
var root = Path.Combine(Path.GetTempPath(), "snapshot-compression-benchmark", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
var environment = new
{
    runtime = RuntimeInformation.FrameworkDescription,
    os = RuntimeInformation.OSDescription,
    architecture = RuntimeInformation.ProcessArchitecture.ToString(),
    logicalProcessors = Environment.ProcessorCount,
    cache = "Warm local filesystem; fixtures created before measurement",
    timing = "Complete SnapshotEngine.BuildAsync including copy, compression, hashing and archive validation; browser rendering is a deterministic in-process fixture",
    repetitions
};
var engine = SnapshotEngine.CreateBuilder().UseRenderer(new FixtureRenderer()).Build();
var levels = new[] { CompressionLevel.SmallestSize, CompressionLevel.Optimal, CompressionLevel.Fastest, CompressionLevel.NoCompression };
var samples = new List<Sample>();
try
{
    foreach (var kind in new[] { "text", "random", "gzip-random" })
    {
        var source = await CreateFixture(kind);
        var sourceBytes = Directory.EnumerateFiles(source).Sum(path => new FileInfo(path).Length);
        IReadOnlyList<SnapshotManifestEntry>? expected = null;
        // Untimed warmup makes JIT and first library initialization less prominent.
        await Build(source, Path.Combine(root, "warmup.zip"), CompressionLevel.Optimal);
        for (var repetition = 1; repetition <= repetitions; repetition++)
        {
            foreach (var level in repetition % 2 == 1 ? levels : levels.Reverse())
            {
                var artifact = Path.Combine(root, "artifact.zip");
                var timer = Stopwatch.StartNew();
                var result = await Build(source, artifact, level);
                timer.Stop();
                var entries = result.Manifest!.Entries;
                if (expected is null) expected = entries;
                else if (!expected.SequenceEqual(entries))
                    throw new InvalidDataException("Changing compression altered a manifest entry or its content hash.");
                var sample = new Sample(kind, level.ToString(), repetition, sourceBytes,
                    new FileInfo(artifact).Length, timer.Elapsed.TotalMilliseconds, entries.Count,
                    entries.Sum(entry => entry.Length));
                samples.Add(sample);
                Console.WriteLine(JsonSerializer.Serialize(sample));
                await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new { environment, samples }, new JsonSerializerOptions { WriteIndented = true }), cancellation.Token);
            }
        }
    }
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        summary = samples.GroupBy(sample => new { sample.Scenario, sample.Compression })
            .Select(group => new
            {
                group.Key.Scenario,
                group.Key.Compression,
                medianMilliseconds = Median(group.Select(sample => sample.ElapsedMilliseconds)),
                medianZipBytes = Median(group.Select(sample => (double)sample.ZipBytes))
            }),
        output
    }));
}
finally { Directory.Delete(root, recursive: true); }

async Task<SnapshotBuildResult> Build(string source, string artifact, CompressionLevel level)
{
    var result = await engine.BuildAsync(new SnapshotBuildRequest
    {
        SourceDirectory = source,
        OutputPath = artifact,
        CompressionLevel = level,
        Discovery = new SnapshotRouteDiscoveryOptions { Mode = SnapshotRouteDiscoveryMode.ExplicitOnly, AdditionalRoutes = ["/bench"] },
        CaseAliases = new SnapshotCaseAliasOptions { Enabled = false }
    }, cancellationToken: cancellation.Token);
    if (!result.Succeeded || result.Manifest is null)
        throw new InvalidDataException(string.Join(Environment.NewLine, result.Diagnostics.Select(item => item.Message)));
    return result;
}

async Task<string> CreateFixture(string kind)
{
    var source = Path.Combine(root, kind);
    Directory.CreateDirectory(source);
    await File.WriteAllTextAsync(Path.Combine(source, "index.html"),
        "<!doctype html><html><head><script id=\"snapshot-protocol\" data-site-version=\"benchmark\" src=\"snapshot-protocol.js\"></script></head><body>Loader</body></html>", cancellation.Token);
    var block = Encoding.UTF8.GetBytes("<section><h2>Snapshot archive benchmark</h2><p>Representative repeated HTML and JSON text content.</p></section>\n");
    var random = new Random(1729);
    for (var file = 0; file < 4; file++)
    {
        var bytes = new byte[512 * 1024];
        if (kind == "text") for (var i = 0; i < bytes.Length; i++) bytes[i] = block[i % block.Length];
        else random.NextBytes(bytes);
        var path = Path.Combine(source, $"asset-{file:D2}" + (kind == "text" ? ".txt" : kind == "random" ? ".bin" : ".gz"));
        if (kind == "gzip-random")
        {
            await using var target = File.Create(path);
            await using var gzip = new GZipStream(target, CompressionLevel.Optimal);
            await gzip.WriteAsync(bytes, cancellation.Token);
        }
        else await File.WriteAllBytesAsync(path, bytes, cancellation.Token);
    }
    return source;
}

static double Median(IEnumerable<double> values)
{
    var ordered = values.Order().ToArray();
    return ordered.Length % 2 == 1 ? ordered[ordered.Length / 2] : (ordered[ordered.Length / 2 - 1] + ordered[ordered.Length / 2]) / 2;
}

sealed record Sample(string Scenario, string Compression, int Repetition, long SourceBytes, long ZipBytes,
    double ElapsedMilliseconds, int ManifestEntryCount, long ManifestedPayloadBytes);

sealed class FixtureRenderer : ISnapshotRenderer
{
    public async IAsyncEnumerable<SnapshotRenderResult> RenderAsync(SnapshotRenderRequest request,
        IProgress<SnapshotProgress>? progress, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var route in request.Routes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return new SnapshotRenderResult(route, true,
                $"<!doctype html><html><head><link rel=\"canonical\" href=\"https://example.test{route.Path}\"><meta name=\"snapshot:route\" content=\"{route.Path}\"></head><body>Snapshot compression benchmark</body></html>",
                1, TimeSpan.Zero);
            await Task.Yield();
        }
    }
}
