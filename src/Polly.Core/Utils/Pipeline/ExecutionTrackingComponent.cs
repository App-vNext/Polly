#if NET
using System.Runtime.CompilerServices;
#endif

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

        Outcome<TResult> outcome;

        try
        {
            // Avoid the generic virtual method dispatch for the common case of a pipeline built by a builder.
            var task = Component is CompositeComponent composite
                ? composite.ExecuteCore(callback, context, state)
                : Component.ExecuteCore(callback, context, state);

            if (!task.IsCompletedSuccessfully)
            {
                return WaitForCompletionAsync(task, context.ContinueOnCapturedContext);
            }

            // Avoid the overhead of an async state machine when the execution completed synchronously. The result is consumed
            // while the execution is still tracked as it could be owned by a strategy that is disposed of once it is not.
            outcome = task.Result;
        }
#pragma warning disable CA1031 // Do not catch general exception types
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Interlocked.Decrement(ref _pendingExecutions);
            return FromExceptionAsync<TResult>(ex);
        }

        Interlocked.Decrement(ref _pendingExecutions);
        return new(outcome);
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

    // Exceptions are always surfaced through the returned task, never thrown to the caller directly. The task
    // is awaited, rather than returned as-is, so that an OperationCanceledException results in a canceled task.
    private static async ValueTask<Outcome<TResult>> FromExceptionAsync<TResult>(Exception exception) =>
        await Task.FromException<Outcome<TResult>>(exception).ConfigureAwait(false);

#if NET
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
#endif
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
