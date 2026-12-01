using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Snapshot.Protocol.Abstractions;
using Snapshot.Protocol.Build;
using Snapshot.Protocol.Hosting;
using Snapshot.Protocol.Output;
using Snapshot.Protocol.Processing;
using Snapshot.Protocol.Routes;
using Xunit;

namespace Snapshot.Archive.Tests;

public sealed class CompressionPolicyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "snapshot-compression-tests", Guid.NewGuid().ToString("N"));

    public CompressionPolicyTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task Compression_modes_preserve_all_payloads_and_manifest_hashes()
    {
        var source = Path.Combine(_root, "source");
        Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "index.html"),
            "<!doctype html><html><head><script id=\"snapshot-protocol\" data-site-version=\"test\" src=\"snapshot-protocol.js\"></script></head><body>Loader</body></html>");
        await File.WriteAllTextAsync(Path.Combine(source, "content.txt"), string.Concat(Enumerable.Repeat("Snapshot text content with repeated words.\n", 5000)));
        var random = new byte[100_000];
        new Random(17).NextBytes(random);
        await File.WriteAllBytesAsync(Path.Combine(source, "random.bin"), random);
        await using (var compressedFile = File.Create(Path.Combine(source, "already-compressed.gz")))
        await using (var gzip = new GZipStream(compressedFile, CompressionLevel.Optimal))
            await gzip.WriteAsync(random);

        var engine = SnapshotEngine.CreateBuilder().UseRenderer(new FixtureRenderer()).Build();
        Dictionary<string, byte[]>? expected = null;
        var sizes = new Dictionary<CompressionLevel, long>();
        foreach (var level in new[] { CompressionLevel.SmallestSize, CompressionLevel.Optimal, CompressionLevel.Fastest, CompressionLevel.NoCompression })
        {
            var output = Path.Combine(_root, level + ".zip");
            var result = await engine.BuildAsync(new SnapshotBuildRequest
            {
                SourceDirectory = source,
                OutputPath = output,
                CompressionLevel = level,
                Discovery = new SnapshotRouteDiscoveryOptions { Mode = SnapshotRouteDiscoveryMode.ExplicitOnly, AdditionalRoutes = ["/", "/Products/Item"] },
                Hosting = new SnapshotHostingOptions { Provider = SnapshotHostingProvider.Netlify }
            });
            Assert.True(result.Succeeded, string.Join(Environment.NewLine, result.Diagnostics.Select(item => item.Message)));
            Assert.NotNull(result.Manifest);
            using var input = File.OpenRead(output);
            using var zip = new ZipArchive(input, ZipArchiveMode.Read);
            var actual = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var entry in zip.Entries)
            {
                using var content = entry.Open();
                using var bytes = new MemoryStream();
                await content.CopyToAsync(bytes);
                actual.Add(entry.FullName, bytes.ToArray());
                if (level == CompressionLevel.NoCompression)
                    Assert.Equal(entry.Length, entry.CompressedLength);
            }

            foreach (var entry in result.Manifest.Entries)
            {
                Assert.Equal(entry.Length, actual[entry.Path].LongLength);
                Assert.Equal(entry.Sha256, Convert.ToHexString(SHA256.HashData(actual[entry.Path])).ToLowerInvariant());
            }

            Assert.Contains("index.html", actual.Keys);
            Assert.Contains("index/index.html", actual.Keys);
            Assert.Contains("Products/Item/index.html", actual.Keys);
            Assert.Contains("Products/index.html", actual.Keys);
            Assert.Contains("Products/item/index.html", actual.Keys);
            Assert.Contains("_headers", actual.Keys);
            Assert.Contains("_redirects", actual.Keys);

            // Creation time is intentionally different for each artifact. Every
            // other manifest field and every content hash must remain identical.
            var manifest = JsonNode.Parse(actual["snapshot-manifest.json"])!.AsObject();
            Assert.True(manifest.Remove("createdUtc"));
            actual["snapshot-manifest.json"] = Encoding.UTF8.GetBytes(manifest.ToJsonString());
            if (expected is null) expected = actual;
            else
            {
                Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), actual.Keys.Order(StringComparer.Ordinal));
                foreach (var (path, bytes) in expected) Assert.Equal(bytes, actual[path]);
            }
            sizes[level] = input.Length;
        }

        Assert.True(sizes[CompressionLevel.SmallestSize] < sizes[CompressionLevel.NoCompression]);
        Assert.Equal(CompressionLevel.SmallestSize, new SnapshotBuildRequest { SourceDirectory = source }.CompressionLevel);
    }

    [Fact]
    public async Task Invalid_compression_level_is_rejected_before_touching_output()
    {
        var output = Path.Combine(_root, "artifact.zip");
        await File.WriteAllTextAsync(output + ".partial", "existing partial");
        var request = new SnapshotBuildRequest { SourceDirectory = _root, CompressionLevel = (CompressionLevel)100 };
        var plan = new SnapshotOutputPlan
        {
            SourceDirectory = _root, CanonicalRoutes = [], RoutesToRender = [], GeneratedEntries = [],
            SourceEntries = new HashSet<string>(StringComparer.Ordinal), Diagnostics = []
        };
        var writer = new SnapshotZipWriter(NullSnapshotLogger.Instance, PassthroughSnapshotProcessor.Instance);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => writer.WriteAsync(request, plan, EmptyResults(), output, null, null, CancellationToken.None));

        Assert.Equal("existing partial", await File.ReadAllTextAsync(output + ".partial"));
        Assert.False(File.Exists(output));
    }

    private static async IAsyncEnumerable<SnapshotRenderResult> EmptyResults()
    {
        await Task.CompletedTask;
        yield break;
    }

    private sealed class FixtureRenderer : ISnapshotRenderer
    {
        public async IAsyncEnumerable<SnapshotRenderResult> RenderAsync(SnapshotRenderRequest request,
            IProgress<SnapshotProgress>? progress, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach (var route in request.Routes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return new SnapshotRenderResult(route, true,
                    $"<!doctype html><html><head><link rel=\"canonical\" href=\"https://example.test{route.Path}\"><meta name=\"snapshot:route\" content=\"{route.Path}\"></head><body>Snapshot content</body></html>",
                    1, TimeSpan.Zero);
                await Task.Yield();
            }
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
