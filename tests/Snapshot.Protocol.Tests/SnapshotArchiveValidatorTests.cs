using System.Runtime.CompilerServices;
using AngleSharp.Html.Parser;
using Snapshot.Protocol.Abstractions;
using Snapshot.Protocol.Archive;
using Snapshot.Protocol.Build;
using Snapshot.Protocol.Diagnostics;
using Snapshot.Protocol.Routes;
using Xunit;

namespace Snapshot.Protocol.Tests;

public sealed class SnapshotArchiveValidatorTests
{
    private const string RouteMeta = "<meta name=\"snapshot:route\" content=\"/target\">";
    private const string CanonicalLink = "<link rel=\"canonical\" href=\"https://example.test/target\">";

    [Fact]
    public async Task Retained_script_templates_comments_and_text_are_not_live_readiness_elements()
    {
        const string script = """
            window.addEventListener("popstate", () => {
              document.getElementById("app").innerHTML = `<snapshot-ready><title>Target</title></snapshot-ready>`;
            });
            """;
        var body = $"""
            <div id="app">Target</div>
            <script>{script}</script>
            <!-- <snapshot-ready>an inert comment</snapshot-ready> -->
            <pre>&lt;snapshot-ready&gt;example&lt;/snapshot-ready&gt;</pre>
            <snapshot-ready-state>A different element name</snapshot-ready-state>
            """;

        var (result, html) = await BuildAsync(RouteMeta + CanonicalLink, body);

        Assert.True(result.Succeeded, FormatDiagnostics(result));
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Code == SnapshotDiagnosticCodes.SnapshotInvalid);
        var document = new HtmlParser().ParseDocument(html!);
        Assert.Null(document.QuerySelector("snapshot-ready"));
        Assert.Equal(script, document.QuerySelector("script")!.TextContent);
        Assert.Equal("<snapshot-ready>example</snapshot-ready>", document.QuerySelector("pre")!.TextContent);
        Assert.NotNull(document.QuerySelector("snapshot-ready-state"));
    }

    [Theory]
    [InlineData("<snapshot-ready><title>Not consumed</title></snapshot-ready>")]
    [InlineData("<SNAPSHOT-READY data-snapshot-processed='true'>Still present</SNAPSHOT-READY>")]
    public async Task Actual_readiness_elements_are_rejected(string body)
    {
        var (result, _) = await BuildAsync(RouteMeta + CanonicalLink, body);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, diagnostic =>
            diagnostic.Code == SnapshotDiagnosticCodes.SnapshotInvalid &&
            diagnostic.Message.Contains("still contains <snapshot-ready>", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("<script>const metadata = `<meta name=\"snapshot:route\" content=\"/target\">`;</script>")]
    [InlineData("<!-- <meta name='snapshot:route' content='/target'> -->")]
    [InlineData("<main>Target</main><meta name='snapshot:route' content='/target'>")]
    public async Task Route_metadata_lookalikes_do_not_replace_a_real_head_meta_element(string body)
    {
        var (result, _) = await BuildAsync(CanonicalLink, body);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, diagnostic =>
            diagnostic.Code == SnapshotDiagnosticCodes.SnapshotInvalid &&
            diagnostic.Message.Contains("missing Snapshot Protocol route metadata", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("<script>const metadata = `<link rel=\"canonical\" href=\"https://example.test/target\">`;</script>")]
    [InlineData("<!-- <link rel='canonical' href='https://example.test/target'> -->")]
    [InlineData("<main>Target</main><link rel='canonical' href='https://example.test/target'>")]
    public async Task Canonical_lookalikes_do_not_hide_the_missing_head_link_warning(string body)
    {
        var (result, _) = await BuildAsync(RouteMeta, body);

        Assert.True(result.Succeeded, FormatDiagnostics(result));
        Assert.Contains(result.Diagnostics, diagnostic =>
            diagnostic.Code == SnapshotDiagnosticCodes.SnapshotMissingCanonical &&
            diagnostic.Severity == SnapshotDiagnosticSeverity.Warning);
    }

    [Fact]
    public async Task Valid_head_elements_support_html_attribute_syntax_and_relation_tokens()
    {
        const string head = """
            <META NAME=SNAPSHOT:ROUTE CONTENT=/target>
            <LINK REL="alternate CANONICAL" HREF=https://example.test/target>
            """;

        var (result, _) = await BuildAsync(head, "<main>Target</main>");

        Assert.True(result.Succeeded, FormatDiagnostics(result));
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Code is
            SnapshotDiagnosticCodes.SnapshotInvalid or SnapshotDiagnosticCodes.SnapshotMissingCanonical);
    }

    private static async Task<(SnapshotBuildResult Result, string? Html)> BuildAsync(string head, string body)
    {
        var root = Path.Combine(Path.GetTempPath(), "snapshot-validator-tests", Guid.NewGuid().ToString("N"));
        var source = Path.Combine(root, "site");
        Directory.CreateDirectory(source);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(source, "index.html"), """
                <!doctype html><html><head><script id="snapshot-protocol"></script></head><body>Loader</body></html>
                """);
            var html = $"<!doctype html><html><head>{head}</head><body>{body}</body></html>";
            var result = await SnapshotEngine.CreateBuilder().UseRenderer(new FixtureRenderer(html)).Build().BuildAsync(new SnapshotBuildRequest
            {
                SourceDirectory = source,
                OutputPath = Path.Combine(root, "site.zip"),
                Discovery = new SnapshotRouteDiscoveryOptions
                {
                    Mode = SnapshotRouteDiscoveryMode.ExplicitOnly,
                    AdditionalRoutes = ["/target"]
                },
                CaseAliases = new SnapshotCaseAliasOptions { Enabled = false, GenerateMissingPrefixGateways = false }
            });
            if (!result.Succeeded) return (result, null);
            await using var archive = await SnapshotArchive.OpenAsync(result.OutputPath!);
            return (result, await archive.ReadTextAsync("target/index.html"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string FormatDiagnostics(SnapshotBuildResult result) => string.Join(Environment.NewLine,
        result.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}"));

    private sealed class FixtureRenderer(string html) : ISnapshotRenderer
    {
        public async IAsyncEnumerable<SnapshotRenderResult> RenderAsync(
            SnapshotRenderRequest request,
            IProgress<SnapshotProgress>? progress,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            foreach (var route in request.Routes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return new SnapshotRenderResult(route, true, html, 1, TimeSpan.Zero);
            }
        }
    }
}
