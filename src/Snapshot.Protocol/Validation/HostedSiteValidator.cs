using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using AngleSharp.Html.Parser;
using Snapshot.Protocol.Diagnostics;
using Snapshot.Protocol.Manifest;
using Snapshot.Protocol.Protocol;
using Snapshot.Protocol.Routes;

namespace Snapshot.Protocol.Validation;

public enum HostedContentValidationMode
{
    StatusOnly,
    Html,
    Route,
    ExactHash
}

public sealed class HostedSiteValidationOptions
{
    public HostedContentValidationMode ContentValidation { get; init; } = HostedContentValidationMode.Route;
    public int MaximumConcurrency { get; init; } = 4;
    public long MaximumResponseBytes { get; init; } = 16 * 1024 * 1024;
}

public sealed record HostedRouteResult(
    string Route,
    Uri Url,
    int StatusCode,
    string? ContentType,
    long? ContentLength,
    string? ETag,
    string? CacheControl,
    string BodySha256);

public sealed class HostedSiteValidationResult
{
    public required IReadOnlyList<HostedRouteResult> Routes { get; init; }
    public required IReadOnlyList<SnapshotDiagnostic> Diagnostics { get; init; }
    public bool Succeeded => Diagnostics.All(static diagnostic => diagnostic.Severity != SnapshotDiagnosticSeverity.Error);
}

public sealed class HostedSiteValidator
{
    private readonly HttpClient _httpClient;

    public HostedSiteValidator(HttpClient? httpClient = null)
    {
        _httpClient = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
    }

    // Preserve the original library overload's status/ETag contract. Callers can
    // opt into content checks through the options overload; the CLI does so by default.
    public Task<HostedSiteValidationResult> ValidateAsync(
        Uri baseUri,
        SnapshotManifest manifest,
        CancellationToken cancellationToken = default) =>
        ValidateAsync(baseUri, manifest, new HostedSiteValidationOptions
        {
            ContentValidation = HostedContentValidationMode.StatusOnly,
            MaximumConcurrency = 1,
            MaximumResponseBytes = long.MaxValue
        }, cancellationToken);

    public async Task<HostedSiteValidationResult> ValidateAsync(
        Uri baseUri,
        SnapshotManifest manifest,
        HostedSiteValidationOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(baseUri);
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(options);
        if (!baseUri.IsAbsoluteUri || baseUri.Scheme is not ("http" or "https") ||
            !string.IsNullOrEmpty(baseUri.Query) || !string.IsNullOrEmpty(baseUri.Fragment))
            throw new ArgumentException("The deployment base must be an absolute HTTP(S) URL without a query or fragment.", nameof(baseUri));
        if (options.MaximumConcurrency < 1 || options.MaximumResponseBytes < 1 || !Enum.IsDefined(options.ContentValidation))
            throw new ArgumentOutOfRangeException(nameof(options));

        var diagnostics = new ConcurrentBag<SnapshotDiagnostic>();
        var results = new ConcurrentBag<HostedRouteResult>();
        var entries = manifest.Entries
            .Where(static entry => entry.Route is not null && entry.Kind is SnapshotManifestEntryKind.Snapshot or SnapshotManifestEntryKind.Source)
            .GroupBy(static entry => entry.Route!, StringComparer.Ordinal)
            .Select(static group => group.OrderByDescending(entry => entry.Kind == SnapshotManifestEntryKind.Snapshot).First())
            .OrderBy(static entry => entry.Route, StringComparer.Ordinal)
            .ToArray();
        var deploymentBase = new Uri(baseUri.AbsoluteUri.TrimEnd('/') + '/');

        await Parallel.ForEachAsync(entries, new ParallelOptions
        {
            MaxDegreeOfParallelism = options.MaximumConcurrency,
            CancellationToken = cancellationToken
        }, async (entry, token) =>
        {
            var route = entry.Route!;
            // The '/' snapshot is published at /index/, while / remains the original SPA loader.
            var path = route == "/" && entry.Path == "index/index.html"
                ? "index/"
                : SnapshotRoute.FromPath(route).UrlPath.Trim('/') + '/';
            var requestUri = new Uri(deploymentBase, path == "/" ? string.Empty : path);
            void Error(string code, string message) => diagnostics.Add(new SnapshotDiagnostic(
                code, SnapshotDiagnosticSeverity.Error, message, route, requestUri.ToString()));
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
                using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                await using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                var captureHtml = options.ContentValidation == HostedContentValidationMode.Route && entry.Kind == SnapshotManifestEntryKind.Snapshot;
                using var captured = captureHtml ? new MemoryStream() : null;
                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[32 * 1024];
                long readBytes = 0;
                var complete = true;
                while (true)
                {
                    var read = await body.ReadAsync(buffer, token).ConfigureAwait(false);
                    if (read == 0) break;
                    if (readBytes > options.MaximumResponseBytes - read)
                    {
                        Error(SnapshotDiagnosticCodes.HostedContentInvalid, $"Hosted body exceeds the configured limit of {options.MaximumResponseBytes} bytes.");
                        complete = false;
                        break;
                    }
                    readBytes += read;
                    hasher.AppendData(buffer, 0, read);
                    captured?.Write(buffer, 0, read);
                }
                var bodyHash = complete ? Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant() : string.Empty;
                results.Add(new HostedRouteResult(route, requestUri, (int)response.StatusCode,
                    response.Content.Headers.ContentType?.ToString(), response.Content.Headers.ContentLength,
                    response.Headers.ETag?.Tag, response.Headers.CacheControl?.ToString(), bodyHash));

                if (!response.IsSuccessStatusCode)
                    Error(SnapshotDiagnosticCodes.SnapshotInvalid, $"Hosted route returned HTTP {(int)response.StatusCode}.");
                var mediaType = response.Content.Headers.ContentType?.MediaType;
                if (options.ContentValidation != HostedContentValidationMode.StatusOnly &&
                    !string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(mediaType, "application/xhtml+xml", StringComparison.OrdinalIgnoreCase))
                    Error(SnapshotDiagnosticCodes.HostedContentInvalid, "Hosted route did not return an HTML content type.");
                if (!complete) return;
                if (options.ContentValidation == HostedContentValidationMode.ExactHash &&
                    !string.Equals(bodyHash, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                    Error(SnapshotDiagnosticCodes.HostedContentMismatch, "Hosted body does not match the archive's SHA-256 hash.");
                if (captured is not null)
                {
                    var document = new HtmlParser().ParseDocument(Encoding.UTF8.GetString(captured.ToArray()));
                    var metadata = document.QuerySelectorAll("meta[name]")
                        .Where(element => string.Equals(element.GetAttribute("name"), SnapshotProtocolConstants.RouteMetaName, StringComparison.OrdinalIgnoreCase))
                        .ToArray();
                    var matches = false;
                    if (metadata.Length == 1)
                    {
                        try
                        {
                            matches = SnapshotRoute.Parse(metadata[0].GetAttribute("content") ?? string.Empty).Path.Equals(route, StringComparison.Ordinal);
                        }
                        catch (Exception exception) when (exception is SnapshotRouteException or ArgumentException) { }
                    }
                    if (!matches)
                        Error(SnapshotDiagnosticCodes.HostedContentMismatch, "Hosted snapshot is missing unique, matching snapshot:route metadata (possible SPA fallback or wrong route).");
                }
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException || exception is OperationCanceledException && !token.IsCancellationRequested)
            {
                Error(SnapshotDiagnosticCodes.HostedRequestFailed, $"Hosted request failed: {exception.Message}");
            }
        }).ConfigureAwait(false);

        foreach (var group in results.Where(static result => !string.IsNullOrWhiteSpace(result.ETag) && result.BodySha256.Length > 0)
                     .GroupBy(static result => result.ETag!, StringComparer.Ordinal)
                     .Where(static group => group.Select(result => result.BodySha256).Distinct(StringComparer.Ordinal).Count() > 1))
        {
            diagnostics.Add(new SnapshotDiagnostic(SnapshotDiagnosticCodes.DuplicateEtag, SnapshotDiagnosticSeverity.Error,
                $"Divergent HTML bodies share ETag {group.Key}: {string.Join(", ", group.Select(static result => result.Route).Order(StringComparer.Ordinal))}.",
                Suggestion: "Configure the hosting provider to suppress or differentiate ETags for distinct routes."));
        }
        return new HostedSiteValidationResult
        {
            Routes = results.OrderBy(static result => result.Route, StringComparer.Ordinal).ToArray(),
            Diagnostics = diagnostics.OrderBy(static diagnostic => diagnostic.Route, StringComparer.Ordinal).ThenBy(static diagnostic => diagnostic.Code, StringComparer.Ordinal).ToArray()
        };
    }
}
