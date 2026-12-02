using System.Reflection;
using System.Text.Json;
using Microsoft.Playwright;
using Snapshot.Playwright.Rendering;
using Snapshot.Protocol.Abstractions;
using Snapshot.Protocol.Build;
using Snapshot.Protocol.Routes;
using Xunit;

namespace Snapshot.EndToEndTests;

public sealed class BrowserWorkerTests
{
    [Fact]
    public async Task Stalled_dispatch_times_out_and_retires_the_page()
    {
        var page = PageProxy.Create();
        var dispatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        page.Dispatch = _ => dispatch.Task;
        await using var worker = CreateWorker(ContextProxy.Create(page), watchdog: TimeSpan.FromMilliseconds(60));
        await worker.InitializeAsync(CancellationToken.None);

        var result = await worker.RenderAsync(SnapshotRoute.Parse("/target"), 1, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));

        Assert.False(result.Succeeded);
        Assert.Equal("BROWSER_WATCHDOG_TIMEOUT", result.ErrorCode);
        Assert.True(page.Closed);
        // A transport may fail after its deadline; the worker observes that abandoned task.
        dispatch.SetException(new PlaywrightException("late transport error"));
    }

    [Fact]
    public async Task Cancellation_interrupts_a_pending_dispatch()
    {
        var page = PageProxy.Create();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        page.Dispatch = _ => { started.SetResult(); return dispatch.Task; };
        await using var worker = CreateWorker(ContextProxy.Create(page));
        await worker.InitializeAsync(CancellationToken.None);
        using var cancellation = new CancellationTokenSource();

        var rendering = worker.RenderAsync(SnapshotRoute.Parse("/target"), 1, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rendering.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(page.Closed);
        dispatch.SetResult();
    }

    [Fact]
    public async Task Dispatch_and_response_share_one_watchdog_budget()
    {
        var page = PageProxy.Create();
        Task? delayedResponse = null;
        page.Dispatch = async message =>
        {
            await Task.Delay(175);
            delayedResponse = Task.Run(async () =>
            {
                await Task.Delay(175);
                page.Reply(message!, "late result");
            });
        };
        await using var worker = CreateWorker(ContextProxy.Create(page), watchdog: TimeSpan.FromMilliseconds(250));
        await worker.InitializeAsync(CancellationToken.None);

        var result = await worker.RenderAsync(SnapshotRoute.Parse("/target"), 1, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));

        Assert.False(result.Succeeded);
        Assert.Equal("BROWSER_WATCHDOG_TIMEOUT", result.ErrorCode);
        if (delayedResponse is not null) await delayedResponse;
    }

    [Fact]
    public async Task Retry_uses_a_fresh_page_and_ignores_the_previous_session()
    {
        var first = PageProxy.Create();
        var second = PageProxy.Create();
        object? previousMessage = null;
        var dispatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first.Dispatch = message => { previousMessage = message; return dispatch.Task; };
        second.Dispatch = message =>
        {
            first.Reply(previousMessage!, "obsolete page");
            second.Reply(message!, "fresh page");
            return Task.CompletedTask;
        };
        await using var worker = CreateWorker(ContextProxy.Create(first, second), watchdog: TimeSpan.FromMilliseconds(60));
        await worker.InitializeAsync(CancellationToken.None);

        var result = await worker.RenderAsync(SnapshotRoute.Parse("/target"), 2, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));

        Assert.True(result.Succeeded);
        Assert.Equal(2, result.Attempts);
        Assert.Equal("fresh page", result.Html);
        Assert.True(first.Closed);
        dispatch.SetResult();
    }

    [Fact]
    public async Task A_stalled_close_does_not_prevent_a_watchdog_result()
    {
        var page = PageProxy.Create();
        var dispatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        page.Dispatch = _ => dispatch.Task;
        page.CloseOperation = closing.Task;
        await using var worker = CreateWorker(ContextProxy.Create(page), watchdog: TimeSpan.FromMilliseconds(60));
        await worker.InitializeAsync(CancellationToken.None);

        var result = await worker.RenderAsync(SnapshotRoute.Parse("/target"), 1, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(result.Succeeded);
        Assert.Equal("BROWSER_WATCHDOG_TIMEOUT", result.ErrorCode);
        Assert.True(page.Closed);
        dispatch.SetResult();
        closing.SetResult();
    }

    [Fact]
    public async Task Page_creation_has_a_startup_deadline_and_late_pages_are_closed()
    {
        var creation = new TaskCompletionSource<IPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var context = ContextProxy.Create();
        context.NewPage = () => creation.Task;
        await using var worker = CreateWorker(context, startup: TimeSpan.FromMilliseconds(60));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => worker.InitializeAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Contains("startup", exception.Message, StringComparison.Ordinal);

        var page = PageProxy.Create();
        creation.SetResult(page.Page);
        await page.CloseCalled.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Cancellation_interrupts_startup_transport_operations()
    {
        var page = PageProxy.Create();
        var expose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        page.ExposeOperation = expose.Task;
        await using var worker = CreateWorker(ContextProxy.Create(page));
        using var cancellation = new CancellationTokenSource();

        var initialization = worker.InitializeAsync(cancellation.Token);
        await page.ExposeCalled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => initialization.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(page.Closed);
        expose.SetResult();
    }

    [Fact]
    public async Task Navigation_sends_an_escaped_url_and_compares_the_logical_capture_path()
    {
        var page = PageProxy.Create();
        string? target = null;
        page.Dispatch = message =>
        {
            target = JsonSerializer.SerializeToElement(message).GetProperty("targetPath").GetString();
            page.Reply(message!, "escaped route");
            return Task.CompletedTask;
        };
        await using var worker = CreateWorker(ContextProxy.Create(page));
        await worker.InitializeAsync(CancellationToken.None);

        var result = await worker.RenderAsync(SnapshotRoute.Parse("/a%23b%3Fc%25d"), 1, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal("/a%23b%3Fc%25d", target);
    }

    private static BrowserWorker CreateWorker(ContextProxy context, TimeSpan? watchdog = null, TimeSpan? startup = null) => new(
        0,
        context.Context,
        new Uri("http://127.0.0.1:12345"),
        new SnapshotTimeoutOptions
        {
            StartupTimeout = startup ?? TimeSpan.FromSeconds(5),
            WatchdogTimeout = watchdog ?? TimeSpan.FromSeconds(30),
            RouteTimeout = TimeSpan.FromSeconds(1)
        },
        NullSnapshotLogger.Instance);

    public class ContextProxy : DispatchProxy
    {
        public IBrowserContext Context { get; private set; } = null!;
        public Func<Task<IPage>> NewPage { get; set; } = null!;

        public static ContextProxy Create(params PageProxy[] pages)
        {
            var context = DispatchProxy.Create<IBrowserContext, ContextProxy>();
            var proxy = (ContextProxy)(object)context;
            var queue = new Queue<PageProxy>(pages);
            proxy.Context = context;
            proxy.NewPage = () => Task.FromResult(queue.Dequeue().Page);
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod!.Name switch
        {
            "NewPageAsync" => NewPage(),
            _ => throw new NotSupportedException(targetMethod.Name)
        };
    }

    public class PageProxy : DispatchProxy
    {
        public IPage Page { get; private set; } = null!;
        public bool Closed { get; private set; }
        public TaskCompletionSource CloseCalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ExposeCalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task CloseOperation { get; set; } = Task.CompletedTask;
        public Task ExposeOperation { get; set; } = Task.CompletedTask;
        public Func<object?, Task> Dispatch { get; set; } = _ => Task.CompletedTask;
        private Action<string>? _emit;

        public static PageProxy Create()
        {
            var page = DispatchProxy.Create<IPage, PageProxy>();
            var proxy = (PageProxy)(object)page;
            proxy.Page = page;
            return proxy;
        }

        public void Reply(object message, string html)
        {
            var request = JsonSerializer.SerializeToElement(message);
            _emit!(JsonSerializer.Serialize(new
            {
                type = "snapshot:result",
                sessionToken = request.GetProperty("sessionToken").GetString(),
                requestId = request.GetProperty("requestId").GetString(),
                capturedPath = SnapshotRoute.Parse(request.GetProperty("targetPath").GetString()!).Path,
                html
            }));
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod!.Name)
            {
                case "get_IsClosed": return Closed;
                case "ExposeFunctionAsync":
                    _emit = (Action<string>)args![1]!;
                    ExposeCalled.TrySetResult();
                    return CompleteWithDefault(ExposeOperation, targetMethod.ReturnType);
                case "AddInitScriptAsync": return CompleteWithDefault(Task.CompletedTask, targetMethod.ReturnType);
                case "GotoAsync": return Task.FromResult<IResponse?>(null);
                case "WaitForFunctionAsync": return Task.FromResult<IJSHandle>(null!);
                case "EvaluateAsync":
                    return targetMethod.IsGenericMethod ? Task.FromResult(true) : CompleteWithDefault(Dispatch(args![1]), targetMethod.ReturnType);
                case "CloseAsync":
                    Closed = true;
                    CloseCalled.TrySetResult();
                    return CloseOperation;
                default:
                    if (targetMethod.Name.StartsWith("add_", StringComparison.Ordinal) || targetMethod.Name.StartsWith("remove_", StringComparison.Ordinal)) return null;
                    throw new NotSupportedException(targetMethod.Name);
            }
        }

        private static object CompleteWithDefault(Task operation, Type returnType) => returnType == typeof(Task)
            ? operation
            : typeof(PageProxy).GetMethod(nameof(CompleteWithDefaultAsync), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(returnType.GenericTypeArguments[0]).Invoke(null, [operation])!;

        private static async Task<T> CompleteWithDefaultAsync<T>(Task operation)
        {
            await operation;
            return default!;
        }
    }
}
