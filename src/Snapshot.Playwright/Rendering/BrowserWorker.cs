using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Playwright;
using Snapshot.Protocol.Abstractions;
using Snapshot.Protocol.Build;
using Snapshot.Protocol.Diagnostics;
using Snapshot.Protocol.Protocol;
using Snapshot.Protocol.Routes;

namespace Snapshot.Playwright.Rendering;

internal sealed class BrowserWorker : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const int DiagnosticSampleLimit = 100;
    private const string BridgeScript = """
        window.addEventListener("message", event => {
          const data = event?.data;
          const isExecutorResponse = data?.type === "snapshot:result" || data?.type === "snapshot:error";
          if (event.source === window && isExecutorResponse) {
            window.snapshotProtocolEmit(JSON.stringify(data));
          }
        });
        """;
    private readonly int _workerId;
    private readonly IBrowserContext _context;
    private readonly Uri _baseUri;
    private readonly SnapshotTimeoutOptions _timeouts;
    private readonly ISnapshotLogger _logger;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ProtocolEnvelope>> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _consoleErrors = new();
    private readonly ConcurrentQueue<string> _failedRequests = new();
    private IPage? _page;
    private string _sessionToken = string.Empty;

    public BrowserWorker(int workerId, IBrowserContext context, Uri baseUri, SnapshotTimeoutOptions timeouts, ISnapshotLogger logger)
    {
        _workerId = workerId;
        _context = context;
        _baseUri = baseUri;
        _timeouts = timeouts;
        _logger = logger;
    }

    public Task InitializeAsync(CancellationToken cancellationToken) => ResetPageAsync(cancellationToken);

    public async Task<SnapshotRenderResult> RenderAsync(SnapshotRoute route, int maximumAttempts, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        string? lastCode = null;
        string? lastMessage = null;
        for (var attempt = 1; attempt <= maximumAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_page is null || _page.IsClosed || attempt > 1) await ResetPageAsync(cancellationToken).ConfigureAwait(false);
            _consoleErrors.Clear();
            _failedRequests.Clear();
            var requestId = Guid.NewGuid().ToString("N");
            var completion = new TaskCompletionSource<ProtocolEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[requestId] = completion;
            try
            {
                // One deadline includes dispatch AND the response. An unresponsive
                // browser can stall EvaluateAsync before the client sees our timeout.
                var response = DispatchAndReceiveAsync(_page!, route, requestId, completion.Task);
                var envelope = await BrowserOperation.WaitAsync(response, _timeouts.WatchdogTimeout, cancellationToken).ConfigureAwait(false);
                if (envelope.Type == SnapshotProtocolConstants.ResultMessage && envelope.Html is not null)
                {
                    if (!string.Equals(envelope.CapturedPath, route.Path, StringComparison.Ordinal))
                    {
                        lastCode = "ROUTE_MISMATCH";
                        lastMessage = $"Expected {route.Path} but the client captured {envelope.CapturedPath}.";
                    }
                    else
                    {
                        stopwatch.Stop();
                        return new SnapshotRenderResult(route, true, envelope.Html, attempt, stopwatch.Elapsed, ConsoleErrors: _consoleErrors.ToArray(), FailedRequests: _failedRequests.ToArray());
                    }
                }
                else
                {
                    lastCode = envelope.Code ?? SnapshotDiagnosticCodes.BrowserFailure;
                    lastMessage = envelope.Message ?? "The Snapshot Protocol client returned an unknown failure.";
                }
            }
            catch (TimeoutException)
            {
                lastCode = "BROWSER_WATCHDOG_TIMEOUT";
                lastMessage = $"Browser worker {_workerId} did not complete dispatch and receive a protocol response within {_timeouts.WatchdogTimeout}.";
                await RetirePageAsync().ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await RetirePageAsync().ConfigureAwait(false);
                throw;
            }
            catch (PlaywrightException exception)
            {
                lastCode = SnapshotDiagnosticCodes.BrowserFailure;
                lastMessage = exception.Message;
            }
            finally
            {
                _pending.TryRemove(requestId, out _);
                completion.TrySetCanceled();
            }
            _logger.Log(new SnapshotLogEntry(SnapshotLogLevel.Warning, $"Worker {_workerId} failed {route.Path} on attempt {attempt}/{maximumAttempts}: {lastMessage}"));
        }
        stopwatch.Stop();
        return new SnapshotRenderResult(route, false, null, maximumAttempts, stopwatch.Elapsed, lastCode ?? SnapshotDiagnosticCodes.BrowserFailure, lastMessage ?? "Snapshot rendering failed.", _consoleErrors.ToArray(), _failedRequests.ToArray());
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var completion in _pending.Values) completion.TrySetCanceled();
        _pending.Clear();
        await RetirePageAsync().ConfigureAwait(false);
    }

    private async Task ResetPageAsync(CancellationToken cancellationToken)
    {
        await RetirePageAsync().ConfigureAwait(false);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        startup.CancelAfter(_timeouts.StartupTimeout);
        var startupToken = startup.Token;
        try
        {
            _sessionToken = Guid.NewGuid().ToString("N");
            var sessionToken = _sessionToken;
            _page = await CreatePageAsync(startupToken).ConfigureAwait(false);
            await BrowserOperation.WaitAsync(_page.ExposeFunctionAsync("snapshotProtocolEmit", (string payload) => Receive(payload)), startupToken).ConfigureAwait(false);
            await BrowserOperation.WaitAsync(_page.AddInitScriptAsync(BridgeScript), startupToken).ConfigureAwait(false);
            _page.Console += (_, message) =>
            {
                if (!string.Equals(sessionToken, _sessionToken, StringComparison.Ordinal)) return;
                if (message.Type == "error") AddDiagnosticSample(_consoleErrors, message.Text);
                _logger.Log(new SnapshotLogEntry(message.Type == "error" ? SnapshotLogLevel.Error : SnapshotLogLevel.Trace, $"Browser {_workerId}: {message.Text}"));
            };
            _page.RequestFailed += (_, request) =>
            {
                if (string.Equals(sessionToken, _sessionToken, StringComparison.Ordinal))
                    AddDiagnosticSample(_failedRequests, $"{request.Method} {request.Url}: {request.Failure}");
            };
            var activationUri = new Uri(_baseUri, $"?{SnapshotProtocolConstants.ActivationQueryKey}={Uri.EscapeDataString(_sessionToken)}");
            await BrowserOperation.WaitAsync(_page.GotoAsync(activationUri.ToString(), new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = (float)_timeouts.StartupTimeout.TotalMilliseconds }), startupToken).ConfigureAwait(false);

            var protocolScriptPresent = await BrowserOperation.WaitAsync(_page.EvaluateAsync<bool>("() => document.getElementById('snapshot-protocol') !== null"), startupToken).ConfigureAwait(false);
            if (!protocolScriptPresent)
            {
                var legacyClientPresent = await BrowserOperation.WaitAsync(_page.EvaluateAsync<bool>("""
                () => Array.from(document.scripts).some(script =>
                  /truthorigin-snapshot|truthseo-snapshot|truth-snapshot/i.test(`${script.id} ${script.src}`))
                """), startupToken).ConfigureAwait(false);
                var legacyDetail = legacyClientPresent
                    ? " A legacy TruthOrigin/TruthSEO snapshot client was detected, but it is not compatible with the new Snapshot Protocol messages."
                    : string.Empty;
                throw new InvalidOperationException(
                    "The published application does not contain <script id=\"snapshot-protocol\">." + legacyDetail +
                    " Add the new Snapshot Protocol browser client to index.html and rebuild/publish the application before creating a snapshot.");
            }

            await BrowserOperation.WaitAsync(_page.WaitForFunctionAsync("() => window.__snapshotProtocolReady === true", null, new PageWaitForFunctionOptions { Timeout = (float)_timeouts.StartupTimeout.TotalMilliseconds }), startupToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (Exception exception) when ((exception is TimeoutException || exception is OperationCanceledException) && !cancellationToken.IsCancellationRequested)
        {
            var details = BuildStartupDetails();
            await RetirePageAsync().ConfigureAwait(false);
            throw new InvalidOperationException($"The browser worker did not finish startup and announce Snapshot Protocol readiness within {_timeouts.StartupTimeout}.{details}", exception);
        }
        catch
        {
            await RetirePageAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
    }

    private async Task<ProtocolEnvelope> DispatchAndReceiveAsync(IPage page, SnapshotRoute route, string requestId, Task<ProtocolEnvelope> completion)
    {
        await page.EvaluateAsync("message => window.postMessage(message, window.location.origin)", new
        {
            type = SnapshotProtocolConstants.NavigateMessage,
            sessionToken = _sessionToken,
            requestId,
            targetPath = route.UrlPath,
            timeoutMs = (long)_timeouts.RouteTimeout.TotalMilliseconds
        }).ConfigureAwait(false);
        return await completion.ConfigureAwait(false);
    }

    private async Task<IPage> CreatePageAsync(CancellationToken cancellationToken)
    {
        var creation = _context.NewPageAsync();
        try
        {
            return await BrowserOperation.WaitAsync(creation, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            BrowserOperation.ObserveFailure(CloseLatePageAsync(creation));
            throw;
        }
    }

    private async Task CloseLatePageAsync(Task<IPage> creation)
    {
        var page = await creation.ConfigureAwait(false);
        await BrowserOperation.CloseAsync(() => page.CloseAsync(), _logger, $"late browser page {_workerId}").ConfigureAwait(false);
    }

    private async Task RetirePageAsync()
    {
        var page = Interlocked.Exchange(ref _page, null);
        _sessionToken = string.Empty;
        if (page is not null && !page.IsClosed)
            await BrowserOperation.CloseAsync(() => page.CloseAsync(), _logger, $"browser page {_workerId}").ConfigureAwait(false);
    }

    private static void AddDiagnosticSample(ConcurrentQueue<string> samples, string message)
    {
        lock (samples)
        {
            if (samples.Count < DiagnosticSampleLimit) samples.Enqueue(message);
        }
    }

    private string BuildStartupDetails()
    {
        var console = _consoleErrors.Take(3).ToArray();
        var requests = _failedRequests.Take(3).ToArray();
        var parts = new List<string>();
        if (console.Length > 0) parts.Add($" Browser console errors: {string.Join(" | ", console)}");
        if (requests.Length > 0) parts.Add($" Failed requests: {string.Join(" | ", requests)}");
        return parts.Count == 0
            ? " Check that snapshot-protocol.js loaded successfully and did not throw during startup."
            : string.Concat(parts);
    }

    private void Receive(string payload)
    {
        try
        {
            var envelope = JsonSerializer.Deserialize<ProtocolEnvelope>(payload, JsonOptions);
            if (envelope?.RequestId is not null && string.Equals(envelope.SessionToken, _sessionToken, StringComparison.Ordinal) && _pending.TryGetValue(envelope.RequestId, out var completion)) completion.TrySetResult(envelope);
        }
        catch (JsonException exception)
        {
            _logger.Log(new SnapshotLogEntry(SnapshotLogLevel.Warning, "Ignored an invalid Snapshot Protocol browser message.", exception));
        }
    }
}
