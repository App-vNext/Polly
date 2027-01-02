using System.Threading.Tasks.Sources;
using Microsoft.Extensions.Time.Testing;
using Polly.Utils;
using Polly.Utils.Pipeline;

namespace Polly.Core.Tests.Utils.Pipeline;

public class ExecutionTrackingComponentTests
{
    private readonly FakeTimeProvider _timeProvider = new();

    [Fact]
    public async Task DisposeAsync_PendingOperations_Delayed()
    {
        using var assert = new ManualResetEvent(false);
        using var executing = new ManualResetEvent(false);

        await using var inner = new Inner
        {
            OnExecute = () =>
            {
                executing.Set();
                assert.WaitOne();
            }
        };

        var component = new ExecutionTrackingComponent(inner, _timeProvider);
        var execution = Task.Run(() => new ResiliencePipeline(component, Polly.Utils.DisposeBehavior.Allow, null).Execute(() => { }), TestCancellation.Token);
        executing.WaitOne();

        var disposeTask = component.DisposeAsync().AsTask();
        _timeProvider.Advance(ExecutionTrackingComponent.SleepDelay);
        inner.Disposed.ShouldBeFalse();
        assert.Set();

        _timeProvider.Advance(ExecutionTrackingComponent.SleepDelay);
        await execution;

        _timeProvider.Advance(ExecutionTrackingComponent.SleepDelay);
        await disposeTask;

        inner.Disposed.ShouldBeTrue();
    }

    [Fact]
    public async Task HasPendingExecutions_Ok()
    {
        using var assert = new ManualResetEvent(false);
        using var executing = new ManualResetEvent(false);

        await using var inner = new Inner
        {
            OnExecute = () =>
            {
                executing.Set();
                assert.WaitOne();
            }
        };

        await using var component = new ExecutionTrackingComponent(inner, _timeProvider);
        var execution = Task.Run(() => new ResiliencePipeline(component, Polly.Utils.DisposeBehavior.Allow, null).Execute(() => { }), TestCancellation.Token);
        executing.WaitOne();

        component.HasPendingExecutions.ShouldBeTrue();
        assert.Set();
        await execution;

        component.HasPendingExecutions.ShouldBeFalse();
    }

    [Fact]
    public async Task DisposeAsync_Timeout_Ok()
    {
        using var assert = new ManualResetEvent(false);
        using var executing = new ManualResetEvent(false);

        await using var inner = new Inner
        {
            OnExecute = () =>
            {
                executing.Set();
                assert.WaitOne();
            }
        };

        var component = new ExecutionTrackingComponent(inner, _timeProvider);
        var execution = Task.Run(() => new ResiliencePipeline(component, Polly.Utils.DisposeBehavior.Allow, null).Execute(() => { }), TestCancellation.Token);
        executing.WaitOne();

        var disposeTask = component.DisposeAsync().AsTask();
        inner.Disposed.ShouldBeFalse();
        _timeProvider.Advance(ExecutionTrackingComponent.Timeout - TimeSpan.FromSeconds(1));
        inner.Disposed.ShouldBeFalse();
        _timeProvider.Advance(TimeSpan.FromSeconds(1));
        _timeProvider.Advance(TimeSpan.FromSeconds(1));
        await disposeTask;
        inner.Disposed.ShouldBeTrue();

        assert.Set();
        await execution;
    }

    [Fact]
    public async Task DisposeAsync_WhenRunningMultipleTasks_Ok()
    {
        var tasks = new ConcurrentQueue<ManualResetEvent>();
        await using var inner = new Inner
        {
            OnExecute = () =>
            {
                var ev = new ManualResetEvent(false);
                tasks.Enqueue(ev);
                ev.WaitOne();
            }
        };

        var component = new ExecutionTrackingComponent(inner, TimeProvider.System);
        var pipeline = new ResiliencePipeline(component, Polly.Utils.DisposeBehavior.Allow, null);

        var allTasks = new List<Task>();

        for (int i = 0; i < 10; i++)
        {
            allTasks.Add(Task.Run(() => pipeline.Execute(() => { }), TestCancellation.Token));
        }

        while (tasks.Count != 10)
        {
            await Task.Delay(1, TestCancellation.Token);
        }

        var disposeTask = component.DisposeAsync().AsTask();

        while (tasks.Count > 1)
        {
            tasks.TryDequeue(out var ev).ShouldBeTrue();
            ev!.Set();
            ev.Dispose();
            disposeTask.Wait(1, TestCancellation.Token).ShouldBeFalse();
            inner.Disposed.ShouldBeFalse();
        }

        // last one
        tasks.TryDequeue(out var last).ShouldBeTrue();
        last!.Set();
        last.Dispose();
        await disposeTask;
        inner.Disposed.ShouldBeTrue();

        await Task.WhenAll(allTasks);
    }

    [InlineData(true)]
    [InlineData(false)]
    [Theory]
    public async Task ExecuteCore_Asynchronous_TrackedUntilCompleted(bool failure)
    {
        var source = new TaskCompletionSource<Outcome<string>>();
        await using var inner = new Inner();
        await using var component = new ExecutionTrackingComponent(inner, _timeProvider);
        var context = ResilienceContextPool.Shared.Get(TestCancellation.Token);

        var execution = component.ExecuteCore(static (_, state) => new ValueTask<Outcome<string>>(state), context, source.Task).AsTask();

        execution.IsCompleted.ShouldBeFalse();
        component.HasPendingExecutions.ShouldBeTrue();

        if (failure)
        {
            source.SetException(new InvalidOperationException());
            await Should.ThrowAsync<InvalidOperationException>(() => execution);
        }
        else
        {
            source.SetResult(Outcome.FromResult("dummy"));
            (await execution).Result.ShouldBe("dummy");
        }

        component.HasPendingExecutions.ShouldBeFalse();
    }

    [InlineData(true)]
    [InlineData(false)]
    [Theory]
    public async Task ExecuteCore_Synchronous_Completed(bool composite)
    {
        await using var inner = new Inner();
        await using var component = new ExecutionTrackingComponent(composite ? CreateComposite(inner) : inner, _timeProvider);
        var context = ResilienceContextPool.Shared.Get(TestCancellation.Token);
        var pending = false;

        inner.OnExecute = () => pending = component.HasPendingExecutions;

        var execution = component.ExecuteCore(static (_, state) => Outcome.FromResultAsValueTask(state), context, "dummy");

        execution.IsCompleted.ShouldBeTrue();
        (await execution).Result.ShouldBe("dummy");
        pending.ShouldBeTrue();
        component.HasPendingExecutions.ShouldBeFalse();
    }

    [InlineData(true)]
    [InlineData(false)]
    [Theory]
    public async Task ExecuteCore_ThrowsSynchronously_ExceptionReturnedInTask(bool canceled)
    {
        Exception exception = canceled ? new OperationCanceledException() : new InvalidOperationException();

        await using var component = new ExecutionTrackingComponent(PipelineComponent.Empty, _timeProvider);
        var context = ResilienceContextPool.Shared.Get(TestCancellation.Token);

        // The exception must not be thrown until the task is awaited
        var execution = component.ExecuteCore<string, Exception>(static (_, state) => throw state, context, exception).AsTask();

        execution.IsCanceled.ShouldBe(canceled);
        execution.IsFaulted.ShouldBe(!canceled);
        component.HasPendingExecutions.ShouldBeFalse();

        (await Assert.ThrowsAnyAsync<Exception>(() => execution)).ShouldBeSameAs(exception);
    }

    [InlineData(true)]
    [InlineData(false)]
    [Theory]
    public async Task ExecuteCore_CompletedValueTaskSource_ConsumedWhileTracked(bool failure)
    {
        await using var inner = new ValueTaskSourceComponent(failure);
        await using var component = new ExecutionTrackingComponent(inner, _timeProvider);
        var context = ResilienceContextPool.Shared.Get(TestCancellation.Token);

        inner.OnConsumed = () => component.HasPendingExecutions.ShouldBeTrue();

        var execution = component.ExecuteCore(static (_, state) => Outcome.FromResultAsValueTask(state), context, "dummy");

        execution.IsCompleted.ShouldBeTrue();
        inner.Consumed.ShouldBeTrue();
        component.HasPendingExecutions.ShouldBeFalse();

        // The result must still be available after the component that created it is disposed
        await component.DisposeAsync();

        if (failure)
        {
#pragma warning disable S5034 // "ValueTask" should be consumed correctly
            await Assert.ThrowsAsync<InvalidOperationException>(() => execution.AsTask());
#pragma warning restore S5034 // "ValueTask" should be consumed correctly
        }
        else
        {
            (await execution).Result.ShouldBe("dummy");
        }
    }

    private CompositeComponent CreateComposite(PipelineComponent component) =>
        (CompositeComponent)PipelineComponentFactory.CreateComposite(
            [component],
            new Polly.Telemetry.ResilienceStrategyTelemetry(new("name", "instance", "strategy"), null),
            _timeProvider);

    // Returns completed tasks that are backed by a source owned by the component
    private sealed class ValueTaskSourceComponent(bool failure) : PipelineComponent
    {
        private readonly bool _failure = failure;
        private bool _disposed;

        public Action? OnConsumed { get; set; }

        public bool Consumed { get; private set; }

        public override ValueTask DisposeAsync()
        {
            _disposed = true;
            return default;
        }

        internal override ValueTask<Outcome<TResult>> ExecuteCore<TResult, TState>(
            Func<ResilienceContext, TState, ValueTask<Outcome<TResult>>> callback,
            ResilienceContext context,
            TState state) => new(new Source<TResult>(this, callback(context, state).GetResult()), 0);

        private sealed class Source<TResult>(ValueTaskSourceComponent component, Outcome<TResult> outcome) : IValueTaskSource<Outcome<TResult>>
        {
            public Outcome<TResult> GetResult(short token)
            {
                if (component._disposed)
                {
                    throw new ObjectDisposedException(nameof(ValueTaskSourceComponent));
                }

                component.Consumed = true;
                component.OnConsumed?.Invoke();
                return component._failure ? throw new InvalidOperationException() : outcome;
            }

            public ValueTaskSourceStatus GetStatus(short token) =>
                component._failure ? ValueTaskSourceStatus.Faulted : ValueTaskSourceStatus.Succeeded;

            public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
                throw new NotSupportedException();
        }
    }

    private class Inner : PipelineComponent
    {
        public bool Disposed { get; private set; }

        public override ValueTask DisposeAsync()
        {
            Disposed = true;
            return default;
        }

        public Action OnExecute { get; set; } = () => { };

        internal override async ValueTask<Outcome<TResult>> ExecuteCore<TResult, TState>(Func<ResilienceContext, TState, ValueTask<Outcome<TResult>>> callback, ResilienceContext context, TState state)
        {
            OnExecute();

            return await callback(context, state);
        }
    }
}
