using AngleSharp.Html.Parser;
using Snapshot.Protocol.Build;
using Snapshot.Protocol.Diagnostics;
using Snapshot.Protocol.Hosting;
using Snapshot.Protocol.Hosting.Netlify;
using Snapshot.Protocol.Output;
using Snapshot.Protocol.Routes;
using Xunit;

namespace Snapshot.Protocol.Tests;

public sealed class OutputNamespaceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "snapshot-planner", Guid.NewGuid().ToString("N"));
    public OutputNamespaceTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, true);

    private SnapshotOutputPlan Plan(string route, SnapshotTargetFilesystem target = SnapshotTargetFilesystem.CaseSensitive,
        SnapshotHostingProvider hosting = SnapshotHostingProvider.Generic, SnapshotCaseAliasOptions? aliases = null) =>
        new SnapshotOutputPlanner().Create(_root, [SnapshotRoute.Parse(route)], target,
            aliases ?? new SnapshotCaseAliasOptions { Enabled = false }, [], hosting);

    [Fact]
    public void Windows_target_checks_source_and_generated_entries_together()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Foo"));
        File.WriteAllText(Path.Combine(_root, "Foo", "index.html"), "source");
        Assert.Contains(Plan("/foo", SnapshotTargetFilesystem.Windows).Diagnostics,
            diagnostic => diagnostic.Code == SnapshotDiagnosticCodes.WindowsPathConflict);
    }

    [Fact]
    public void Source_file_cannot_be_a_generated_parent_directory()
    {
        File.WriteAllText(Path.Combine(_root, "products"), "asset");
        Assert.Contains(Plan("/products/one").Diagnostics, IsCollision);
    }

    [Theory]
    [InlineData("/snapshot-manifest.json", SnapshotHostingProvider.Generic)]
    [InlineData("/_headers", SnapshotHostingProvider.Netlify)]
    [InlineData("/_redirects", SnapshotHostingProvider.Netlify)]
    public void Reserved_generated_files_cannot_be_route_directories(string route, SnapshotHostingProvider provider) =>
        Assert.Contains(Plan(route, hosting: provider).Diagnostics, IsCollision);

    [Fact]
    public void Reserved_file_cannot_replace_a_source_directory()
    {
        Directory.CreateDirectory(Path.Combine(_root, "snapshot-manifest.json"));
        File.WriteAllText(Path.Combine(_root, "snapshot-manifest.json", "child"), "asset");
        Assert.Contains(Plan("/normal").Diagnostics, IsCollision);
    }

    [Fact]
    public void Existing_provider_files_can_be_regenerated_without_false_collision()
    {
        File.WriteAllText(Path.Combine(_root, "_headers"), "developer headers");
        File.WriteAllText(Path.Combine(_root, "_redirects"), "developer redirects");
        File.WriteAllText(Path.Combine(_root, "snapshot-manifest.json"), "old manifest");
        Assert.DoesNotContain(Plan("/normal", hosting: SnapshotHostingProvider.Netlify).Diagnostics, IsCollision);
    }

    [Theory]
    [InlineData("/CON")]
    [InlineData("/bad%3Fname")]
    [InlineData("/trailing%20")]
    public void Windows_target_rejects_unsafe_route_segments(string route) =>
        Assert.Contains(Plan(route, SnapshotTargetFilesystem.Windows).Diagnostics,
            diagnostic => diagnostic.Code == SnapshotDiagnosticCodes.WindowsPathConflict);

    [Fact]
    public void Exhaustive_alias_cap_stops_before_materializing_the_product()
    {
        var route = '/' + string.Join('/', Enumerable.Repeat("segment", 30));
        var plan = Plan(route, aliases: new SnapshotCaseAliasOptions
        {
            Strategy = SnapshotCaseAliasStrategy.Exhaustive,
            MaximumAliasesPerRoute = 2,
            GenerateMissingPrefixGateways = false
        });
        Assert.Contains(plan.Diagnostics, IsCollision);
        Assert.Empty(plan.GeneratedEntries.Where(entry => entry.Kind == SnapshotGeneratedEntryKind.CaseAlias));
    }

    [Fact]
    public void Alias_script_serialization_and_links_preserve_URL_boundaries()
    {
        var route = SnapshotRoute.Parse("/Ab%3Cscript%3E%23%3F%25");
        var plan = Plan(route.UrlPath, aliases: new SnapshotCaseAliasOptions { GenerateMissingPrefixGateways = false });
        foreach (var alias in plan.GeneratedEntries.Where(entry => entry.Kind == SnapshotGeneratedEntryKind.CaseAlias))
        {
            var document = new HtmlParser().ParseDocument(alias.Content!);
            Assert.Single(document.QuerySelectorAll("script"));
            Assert.Equal(route.UrlPath + '/', document.QuerySelector("link[rel=canonical]")!.GetAttribute("href"));
            Assert.Contains("location.search+location.hash", document.QuerySelector("script")!.TextContent, StringComparison.Ordinal);
            Assert.DoesNotContain("<script>", document.QuerySelector("script")!.TextContent, StringComparison.OrdinalIgnoreCase);
        }
        Assert.NotEmpty(plan.GeneratedEntries.Where(entry => entry.Kind == SnapshotGeneratedEntryKind.CaseAlias));
    }

    [Fact]
    public void Netlify_update_preserves_rule_position_and_encodes_route_tokens()
    {
        const string existing = "# developer\n# BEGIN Snapshot Protocol\n/old /old/ 200!\n# END Snapshot Protocol\n/* /index.html 200!\n";
        File.WriteAllText(Path.Combine(_root, "_redirects"), existing);
        var route = SnapshotRoute.Parse("/special%20offer%23%3F%25");
        var generated = NetlifyArtifactGenerator.Generate(_root, [route], []);
        Assert.Contains("/special%20offer%23%3F%25  /special%20offer%23%3F%25/  200!", generated.Redirects, StringComparison.Ordinal);
        Assert.True(generated.Redirects.IndexOf("# END Snapshot Protocol", StringComparison.Ordinal) < generated.Redirects.IndexOf("/* /index.html", StringComparison.Ordinal));
        Assert.Equal(generated.Redirects, NetlifyArtifactGenerator.MergeGeneratedBlock(generated.Redirects,
            "/special%20offer%23%3F%25  /special%20offer%23%3F%25/  200!"));
    }

    private static bool IsCollision(SnapshotDiagnostic diagnostic) =>
        diagnostic.Severity == SnapshotDiagnosticSeverity.Error && diagnostic.Code == SnapshotDiagnosticCodes.OutputCollision;
}
