using System.Runtime.ExceptionServices;

namespace Polly.Utils.Pipeline;

internal sealed class ExecutionTrackingComponent : PipelineComponent
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan SleepDelay = TimeSpan.FromSeconds(1);

    private readonly TimeProvider _timeProvider;
    private int _pendingExecutions;

    public ExecutionTrackingComponent(PipelineComponent component, TimeProvider timeProvider)
    {
        Component = component;
        _timeProvider = timeProvider;
    }

    public PipelineComponent Component { get; }

    public bool HasPendingExecutions => Volatile.Read(ref _pendingExecutions) > 0;

    internal override ValueTask<Outcome<TResult>> ExecuteCore<TResult, TState>(
        Func<ResilienceContext, TState, ValueTask<Outcome<TResult>>> callback,
        ResilienceContext context,
        TState state)
    {
        Interlocked.Increment(ref _pendingExecutions);

        ValueTask<Outcome<TResult>> task;

        try
        {
            // Avoid the generic virtual method dispatch for the common case of a pipeline built by a builder.
            task = Component is CompositeComponent composite
                ? composite.ExecuteCore(callback, context, state)
                : Component.ExecuteCore(callback, context, state);
        }
#pragma warning disable CA1031 // Do not catch general exception types
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Interlocked.Decrement(ref _pendingExecutions);
            return ThrowAsync<TResult>(ExceptionDispatchInfo.Capture(ex));
        }

        // Avoid the overhead of an async state machine when the execution completed synchronously.
        if (task.IsCompleted)
        {
            Interlocked.Decrement(ref _pendingExecutions);
            return task;
        }

        return WaitForCompletionAsync(task, context.ContinueOnCapturedContext);
    }

    public override async ValueTask DisposeAsync()
    {
        var start = _timeProvider.GetTimestamp();

        // We don't want to introduce locks or any synchronization primitives to main execution path
        // so we will do "dummy" retries until there are no more executions.
        while (HasPendingExecutions)
        {
#if NET8_0_OR_GREATER
            await Task.Delay(SleepDelay, _timeProvider).ConfigureAwait(false);
#else
            await _timeProvider.Delay(SleepDelay).ConfigureAwait(false);
#endif

            // stryker disable once equality : no means to test this
            if (_timeProvider.GetElapsedTime(start) > Timeout)
            {
                break;
            }
        }

        await Component.DisposeAsync().ConfigureAwait(false);
    }

#pragma warning disable CS1998 // Async method lacks 'await' operators and will run synchronously
    // Exceptions are always surfaced through the returned task, never thrown to the caller directly.
    private static async ValueTask<Outcome<TResult>> ThrowAsync<TResult>(ExceptionDispatchInfo exception)
    {
        exception.Throw();
        return default;
    }
#pragma warning restore CS1998

    private async ValueTask<Outcome<TResult>> WaitForCompletionAsync<TResult>(ValueTask<Outcome<TResult>> task, bool continueOnCapturedContext)
    {
        try
        {
            return await task.ConfigureAwait(continueOnCapturedContext);
        }
        finally
        {
            Interlocked.Decrement(ref _pendingExecutions);
        }
    }
}
