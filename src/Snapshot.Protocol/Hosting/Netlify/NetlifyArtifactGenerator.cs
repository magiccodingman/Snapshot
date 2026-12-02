using System.Text;
using Snapshot.Protocol.Output;
using Snapshot.Protocol.Routes;

namespace Snapshot.Protocol.Hosting.Netlify;

public sealed record NetlifyArtifacts(string Headers, string Redirects);

public static class NetlifyArtifactGenerator
{
    private const string BeginMarker = "# BEGIN Snapshot Protocol";
    private const string EndMarker = "# END Snapshot Protocol";

    public static NetlifyArtifacts Generate(
        string sourceDirectory,
        IReadOnlyList<SnapshotRoute> canonicalRoutes,
        IReadOnlyList<SnapshotGeneratedEntry> generatedEntries)
    {
        var headersBlock = BuildHeadersBlock(canonicalRoutes, generatedEntries);
        var redirectsBlock = BuildRedirectsBlock(canonicalRoutes, generatedEntries);

        var existingHeaders = ReadIfExists(Path.Combine(sourceDirectory, "_headers"));
        var existingRedirects = ReadIfExists(Path.Combine(sourceDirectory, "_redirects"));

        return new NetlifyArtifacts(
            MergeGeneratedBlock(existingHeaders, headersBlock),
            MergeGeneratedBlock(existingRedirects, redirectsBlock));
    }

    public static string MergeGeneratedBlock(string existing, string generatedBody)
    {
        var start = existing.IndexOf(BeginMarker, StringComparison.Ordinal);
        var end = existing.IndexOf(EndMarker, StringComparison.Ordinal);

        var newline = existing.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var body = generatedBody.TrimEnd().Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", newline, StringComparison.Ordinal);
        var block = $"{BeginMarker}{newline}{body}{newline}{EndMarker}";
        if (start >= 0 && end >= start)
        {
            // Redirect rules are evaluated in order. Preserve the managed block's position.
            return existing[..start] + block + existing[(end + EndMarker.Length)..];
        }
        return string.IsNullOrWhiteSpace(existing)
            ? block + newline
            : existing.TrimEnd() + newline + newline + block + newline;
    }

    private static string BuildHeadersBlock(
        IReadOnlyList<SnapshotRoute> canonicalRoutes,
        IReadOnlyList<SnapshotGeneratedEntry> generatedEntries)
    {
        var paths = new HashSet<string>(StringComparer.Ordinal)
        {
            "/",
            "/index.html",
            "/index/"
        };

        foreach (var route in canonicalRoutes)
        {
            paths.Add(WithTrailingSlash(route.UrlPath));
        }

        foreach (var entry in generatedEntries.Where(static entry => entry.Route is not null))
        {
            paths.Add(WithTrailingSlash(SnapshotRoute.FromPath(entry.Route!).UrlPath));
        }

        var builder = new StringBuilder();
        foreach (var path in paths.OrderBy(static path => path, StringComparer.Ordinal))
        {
            builder.AppendLine(path)
                .AppendLine("  Cache-Control: no-store")
                .AppendLine("  ETag: \"\"")
                .AppendLine();
        }

        return builder.ToString();
    }

    private static string BuildRedirectsBlock(
        IReadOnlyList<SnapshotRoute> canonicalRoutes,
        IReadOnlyList<SnapshotGeneratedEntry> generatedEntries)
    {
        var rules = new HashSet<string>(StringComparer.Ordinal);

        foreach (var route in canonicalRoutes.Where(static route => route.Path != "/"))
        {
            rules.Add($"{route.UrlPath}  {WithTrailingSlash(route.UrlPath)}  200!");
        }

        foreach (var alias in generatedEntries.Where(static entry => entry.Kind == SnapshotGeneratedEntryKind.CaseAlias))
        {
            var aliasPath = SnapshotRoute.FromPath(alias.Route!).UrlPath;
            var canonicalPath = SnapshotRoute.FromPath(alias.CanonicalRoute!).UrlPath;
            rules.Add($"{aliasPath}  {WithTrailingSlash(canonicalPath)}  200!");
            rules.Add($"{WithTrailingSlash(aliasPath)}  {WithTrailingSlash(canonicalPath)}  200!");
        }

        return string.Join(Environment.NewLine, rules.OrderBy(static rule => rule, StringComparer.Ordinal)) + Environment.NewLine;
    }

    private static string ReadIfExists(string path) => File.Exists(path) ? File.ReadAllText(path) : string.Empty;

    private static string WithTrailingSlash(string path) => path == "/" || path.EndsWith('/') ? path : path + '/';
}
