using System.Net;
using System.Security.Cryptography;
using System.Text;
using Snapshot.Protocol.Manifest;
using Snapshot.Protocol.Routes;
using Snapshot.Protocol.Validation;
using Xunit;

namespace Snapshot.Protocol.Tests;

public sealed class HostedContentTests
{
    [Fact]
    public async Task HTML_media_type_comparison_is_case_insensitive()
    {
        using var http = Client(_ =>
        {
            var response = Html(Page("/one"));
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("Text/HTML");
            return response;
        });
        var result = await new HostedSiteValidator(http).ValidateAsync(new Uri("https://example.test"), Manifest("/one"), new HostedSiteValidationOptions());
        Assert.True(result.Succeeded);
    }

    [Fact]
    public async Task A_successful_SPA_fallback_is_not_a_valid_route_snapshot()
    {
        using var http = Client(_ => Html("<html><body>SPA loader</body></html>"));
        var result = await new HostedSiteValidator(http).ValidateAsync(new Uri("https://example.test"),
            Manifest("/one", "/two"), new HostedSiteValidationOptions());
        Assert.False(result.Succeeded);
        Assert.Equal(2, result.Diagnostics.Count(d => d.Code == "HOST003"));
    }

    [Fact]
    public async Task Successful_JSON_is_rejected_by_HTML_validation()
    {
        using var http = Client(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") });
        var result = await new HostedSiteValidator(http).ValidateAsync(new Uri("https://example.test"), Manifest("/one"),
            new HostedSiteValidationOptions { ContentValidation = HostedContentValidationMode.Html });
        Assert.Contains(result.Diagnostics, d => d.Code == "HOST002");
    }

    [Fact]
    public async Task URLs_encode_logical_paths_once_and_root_snapshot_uses_index_gateway()
    {
        var paths = new System.Collections.Concurrent.ConcurrentBag<string>();
        using var http = Client(request =>
        {
            Assert.Equal(string.Empty, request.RequestUri!.Query);
            Assert.Equal(string.Empty, request.RequestUri.Fragment);
            paths.Add(request.RequestUri.AbsolutePath);
            var logical = request.RequestUri.AbsolutePath.EndsWith("index/", StringComparison.Ordinal) ? "/" : "/a#b?c%d%2F";
            return Html(Page(logical));
        });
        var result = await new HostedSiteValidator(http).ValidateAsync(new Uri("https://example.test/ipfs/cid"),
            Manifest("/", "/a#b?c%d%2F"), new HostedSiteValidationOptions());
        Assert.True(result.Succeeded, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        Assert.Contains("/ipfs/cid/index/", paths);
        Assert.Contains("/ipfs/cid/a%23b%3Fc%25d%252F/", paths);
    }

    [Fact]
    public async Task Exact_hash_validation_detects_a_wrong_body_even_if_route_metadata_matches()
    {
        using var http = Client(_ => Html(Page("/one") + "changed"));
        var result = await new HostedSiteValidator(http).ValidateAsync(new Uri("https://example.test"), Manifest("/one"),
            new HostedSiteValidationOptions { ContentValidation = HostedContentValidationMode.ExactHash });
        Assert.Contains(result.Diagnostics, d => d.Code == "HOST003");
    }

    [Fact]
    public async Task Exact_hash_accepts_the_artifact_bytes()
    {
        using var http = Client(_ => Html(Page("/one")));
        var result = await new HostedSiteValidator(http).ValidateAsync(new Uri("https://example.test"), Manifest("/one"),
            new HostedSiteValidationOptions { ContentValidation = HostedContentValidationMode.ExactHash });
        Assert.True(result.Succeeded);
    }

    [Fact]
    public async Task Duplicate_route_metadata_is_rejected()
    {
        using var http = Client(_ => Html(Page("/one").Replace("</head>", "<meta name='snapshot:route' content='/two'></head>", StringComparison.Ordinal)));
        var result = await new HostedSiteValidator(http).ValidateAsync(new Uri("https://example.test"), Manifest("/one"), new HostedSiteValidationOptions());
        Assert.Contains(result.Diagnostics, d => d.Code == "HOST003");
    }

    [Fact]
    public async Task Response_capture_is_bounded()
    {
        using var http = Client(_ => Html(new string('x', 1000)));
        var result = await new HostedSiteValidator(http).ValidateAsync(new Uri("https://example.test"), Manifest("/one"),
            new HostedSiteValidationOptions { MaximumResponseBytes = 100 });
        Assert.Contains(result.Diagnostics, d => d.Code == "HOST002");
        Assert.Equal(string.Empty, Assert.Single(result.Routes).BodySha256);
    }

    [Fact]
    public async Task Requests_obey_configured_concurrency_and_results_are_ordered()
    {
        var active = 0;
        var maximum = 0;
        using var http = new HttpClient(new AsyncHandler(async (request, token) =>
        {
            var current = Interlocked.Increment(ref active);
            int previous;
            do { previous = Volatile.Read(ref maximum); }
            while (current > previous && Interlocked.CompareExchange(ref maximum, current, previous) != previous);
            await Task.Delay(20, token);
            Interlocked.Decrement(ref active);
            return Html(Page(request.RequestUri!.AbsolutePath.TrimEnd('/')));
        }));
        var routes = Enumerable.Range(0, 8).Select(i => "/route" + i).ToArray();
        var result = await new HostedSiteValidator(http).ValidateAsync(new Uri("https://example.test"), Manifest(routes),
            new HostedSiteValidationOptions { MaximumConcurrency = 2 });
        Assert.True(result.Succeeded);
        Assert.InRange(maximum, 1, 2);
        Assert.Equal(routes, result.Routes.Select(r => r.Route));
    }

    [Fact]
    public async Task A_request_failure_does_not_hide_other_route_results()
    {
        using var http = Client(request => request.RequestUri!.AbsolutePath == "/one/"
            ? throw new HttpRequestException("synthetic failure") : Html(Page("/two")));
        var result = await new HostedSiteValidator(http).ValidateAsync(new Uri("https://example.test"), Manifest("/one", "/two"), new HostedSiteValidationOptions());
        Assert.Contains(result.Diagnostics, d => d.Code == "HOST004" && d.Route == "/one");
        Assert.Equal("/two", Assert.Single(result.Routes).Route);
    }

    [Fact]
    public async Task Caller_cancellation_is_propagated()
    {
        using var http = new HttpClient(new AsyncHandler(async (_, token) => { await Task.Delay(Timeout.Infinite, token); return Html(""); }));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new HostedSiteValidator(http).ValidateAsync(
            new Uri("https://example.test"), Manifest("/one"), new HostedSiteValidationOptions(), cancellation.Token));
    }

    private static string Page(string route) => "<html><head><meta name='snapshot:route' content='" + SnapshotRoute.FromPath(route).UrlPath + "'></head><body>snapshot</body></html>";
    private static SnapshotManifest Manifest(params string[] routes) => new()
    {
        CanonicalRouteCount = routes.Length,
        Entries = routes.Select(route => new SnapshotManifestEntry(
            SnapshotRoute.FromPath(route).OutputPath.Value, SnapshotManifestEntryKind.Snapshot,
            Encoding.UTF8.GetByteCount(Page(route)), Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Page(route)))).ToLowerInvariant(), route)).ToArray()
    };
    private static HttpResponseMessage Html(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/html") };
    private static HttpClient Client(Func<HttpRequestMessage, HttpResponseMessage> response) => new(new AsyncHandler((request, _) => Task.FromResult(response(request))));
    private sealed class AsyncHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => response(request, cancellationToken);
    }
}
