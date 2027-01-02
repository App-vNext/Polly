using System.Threading.Tasks.Sources;
using Polly.Hedging;
using Polly.Retry;
using Polly.Utils;

#if NET
using Polly.Utils.Pipeline;
#endif

namespace Polly.Core.Tests;

#pragma warning disable CA2012 // Use ValueTasks correctly
#pragma warning disable S5034 // "ValueTask" should be consumed correctly

/// <summary>
/// Pipelines are executed using pooled async state machines, so the value tasks used internally can only be consumed once.
/// These tests ensure that the value tasks that are handed out to user code do not have that restriction.
/// </summary>
public class PooledValueTaskTests
{
    public enum CustomStrategy
    {
        NonGeneric,
        Generic,
        Nested,
        FollowedByPassthrough,
    }

    [Fact]
    public async Task ExecuteOutcomeAsync_ResultCanBeConsumedMultipleTimes()
    {
        var source = CreateSource();
        var context = ResilienceContextPool.Shared.Get(TestCancellation.Token);
        var pipeline = new ResiliencePipelineBuilder<string>()
            .AddRetry(new RetryStrategyOptions<string>())
            .Build();

        var task = pipeline.ExecuteOutcomeAsync(static (_, source) => new ValueTask<Outcome<string>>(source.Task), context, source);

        task.IsCompleted.ShouldBeFalse();
        source.SetResult(Outcome.FromResult("result"));

        (await task).Result.ShouldBe("result");
        (await task).Result.ShouldBe("result");
    }

    [InlineData(CustomStrategy.NonGeneric)]
    [InlineData(CustomStrategy.Generic)]
    [InlineData(CustomStrategy.Nested)]
    [InlineData(CustomStrategy.FollowedByPassthrough)]
    [Theory]
    public async Task CustomStrategy_CallbackResultCanBeConsumedMultipleTimes(CustomStrategy strategy)
    {
        var source = CreateSource();
        var context = ResilienceContextPool.Shared.Get(TestCancellation.Token);
        var builder = new ResiliencePipelineBuilder<string>();

        _ = strategy switch
        {
            CustomStrategy.NonGeneric => builder.AddStrategy(static _ => new ConsumeTwiceStrategy(), new TestResilienceStrategyOptions()),
            CustomStrategy.Generic => builder.AddStrategy(static _ => new ConsumeTwiceStrategy<string>(), new TestResilienceStrategyOptions()),
            CustomStrategy.FollowedByPassthrough => builder
                .AddStrategy(static _ => new ConsumeTwiceStrategy(), new TestResilienceStrategyOptions())
                .AddStrategy(static _ => new PassthroughStrategy(), new TestResilienceStrategyOptions()),
            _ => builder.AddPipeline(
                new ResiliencePipelineBuilder<string>()
                    .AddStrategy(static _ => new ConsumeTwiceStrategy<string>(), new TestResilienceStrategyOptions())
                    .Build()),
        };

        var pipeline = builder
            .AddRetry(new RetryStrategyOptions<string>())
            .Build();

        var task = pipeline.ExecuteOutcomeAsync(static (_, source) => new ValueTask<Outcome<string>>(source.Task), context, source);

        source.SetResult(Outcome.FromResult("result"));

        (await task).Result.ShouldBe("result");
    }

#if NET
    [InlineData(true)]
    [InlineData(false)]
    [Theory]
    public async Task CustomStrategy_Aot_CallbackResultCanBeConsumedMultipleTimes(bool generic)
    {
        var source = CreateSource();
        var context = ResilienceContextPool.Shared.Get(TestCancellation.Token);
        var retry = new ResiliencePipelineBuilder<string>().AddRetry(new RetryStrategyOptions<string>()).Build();

        await using PipelineComponent component = generic
            ? new BridgeComponent<string>(new ConsumeTwiceStrategy<string>())
            : new BridgeComponent(new ConsumeTwiceStrategy());

        await using var delegating = new DelegatingComponent(component) { Next = retry.Component };

        var task = delegating.ExecuteComponentAot(static (_, source) => new ValueTask<Outcome<string>>(source.Task), context, source);

        source.SetResult(Outcome.FromResult("result"));

        (await task).Result.ShouldBe("result");
    }

    [Fact]
    public async Task BuiltInStrategy_Aot_Ok()
    {
        var source = CreateSource();
        var attempts = 0;
        var context = ResilienceContextPool.Shared.Get(TestCancellation.Token);
        var retry = new ResiliencePipelineBuilder<string>()
            .AddRetry(new RetryStrategyOptions<string>
            {
                ShouldHandle = args => new(args.AttemptNumber == 0),
                Delay = TimeSpan.Zero,
            })
            .Build();

        var component = retry.Component.ShouldBeOfType<CompositeComponent>().FirstComponent;

        await using var delegating = new DelegatingComponent(component) { Next = retry.Component };

        var task = delegating.ExecuteComponentAot(
            (_, source) =>
            {
                attempts++;
                return new ValueTask<Outcome<string>>(source.Task);
            },
            context,
            source);

        source.SetResult(Outcome.FromResult("result"));

        (await task).Result.ShouldBe("result");

        // Both the outer and the inner strategy retry once
        attempts.ShouldBe(4);
    }

    [InlineData(true)]
    [InlineData(false)]
    [Theory]
    public async Task CustomStrategy_FollowedByCustomStrategy_CallbackResultIsNotDetached(bool aot)
    {
        var source = new SingleUseSource<Outcome<string>>();
        var context = ResilienceContextPool.Shared.Get(TestCancellation.Token);

        await using var component = new BridgeComponent(new PassthroughStrategy());
        await using var next = new BridgeComponent(new PassthroughStrategy());
        await using var delegating = new DelegatingComponent(component) { Next = next };

        // Custom strategies do not return pooled tasks, so there is no need to pay the cost of detaching them
        var expected = new ValueTask<Outcome<string>>(source, source.Version);
        var actual = aot
            ? delegating.ExecuteComponentAot(static (_, state) => state, context, expected)
            : delegating.ExecuteComponent(static (_, state) => state, context, expected);

        actual.Equals(expected).ShouldBeTrue();

        source.SetResult(Outcome.FromResult("result"));
        (await actual).Result.ShouldBe("result");
    }
#endif

    [Fact]
    public async Task HedgingActionGenerator_CallbackResultCanBeConsumedMultipleTimes()
    {
        var source = CreateSource();
        var attempts = 0;
        var context = ResilienceContextPool.Shared.Get(TestCancellation.Token);
        var pipeline = new ResiliencePipelineBuilder<string>()
            .AddHedging(new HedgingStrategyOptions<string>
            {
                ShouldHandle = static args => new(args.Outcome.Result == "primary"),
                MaxHedgedAttempts = 1,
                ActionGenerator = static args => async () =>
                {
                    var task = args.Callback(args.ActionContext);
                    _ = await task;
                    return await task;
                },
            })
            .AddRetry(new RetryStrategyOptions<string>())
            .Build();

        var task = pipeline.ExecuteOutcomeAsync(
            (_, source) => attempts++ == 0 ? Outcome.FromResultAsValueTask("primary") : new ValueTask<Outcome<string>>(source.Task),
            context,
            source);

        source.SetResult(Outcome.FromResult("secondary"));

        (await task).Result.ShouldBe("secondary");
        attempts.ShouldBe(2);
    }

    [InlineData(true)]
    [InlineData(false)]
    [Theory]
    public async Task Detach_CanBeConsumedMultipleTimes(bool completed)
    {
        var source = new SingleUseSource<int>();

        if (completed)
        {
            source.SetResult(42);
        }

        var task = new ValueTask<int>(source, source.Version).Detach();

        if (!completed)
        {
            source.SetResult(42);
        }

#if NET
        (await task).ShouldBe(42);
#endif
        (await task).ShouldBe(42);
    }

    [Fact]
    public void Detach_Completed_DoesNotCreateTask() =>
        new ValueTask<int>(42).Detach().Equals(new ValueTask<int>(42)).ShouldBeTrue();

    [Fact]
    public async Task Detach_Exception_Propagated()
    {
        var source = new SingleUseSource<int>();
        source.SetException(new InvalidOperationException());

        var task = new ValueTask<int>(source, source.Version).Detach().AsTask();

        await Should.ThrowAsync<InvalidOperationException>(() => task);
    }

    private static TaskCompletionSource<Outcome<string>> CreateSource() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class PassthroughStrategy : ResilienceStrategy
    {
        protected internal override ValueTask<Outcome<TResult>> ExecuteCore<TResult, TState>(
            Func<ResilienceContext, TState, ValueTask<Outcome<TResult>>> callback,
            ResilienceContext context,
            TState state) => callback(context, state);
    }

    private sealed class ConsumeTwiceStrategy : ResilienceStrategy
    {
        protected internal override async ValueTask<Outcome<TResult>> ExecuteCore<TResult, TState>(
            Func<ResilienceContext, TState, ValueTask<Outcome<TResult>>> callback,
            ResilienceContext context,
            TState state)
        {
            var task = callback(context, state);
            _ = await task;
            return await task;
        }
    }

    private sealed class ConsumeTwiceStrategy<T> : ResilienceStrategy<T>
    {
        protected internal override async ValueTask<Outcome<T>> ExecuteCore<TState>(
            Func<ResilienceContext, TState, ValueTask<Outcome<T>>> callback,
            ResilienceContext context,
            TState state)
        {
            var task = callback(context, state);
            _ = await task;
            return await task;
        }
    }

    // Like a pooled state machine, the source cannot be used again once the result is consumed
    private sealed class SingleUseSource<T> : IValueTaskSource<T>
    {
        private ManualResetValueTaskSourceCore<T> _core = new() { RunContinuationsAsynchronously = true };

        public short Version => _core.Version;

        public void SetResult(T result) => _core.SetResult(result);

        public void SetException(Exception exception) => _core.SetException(exception);

        public T GetResult(short token)
        {
            try
            {
                return _core.GetResult(token);
            }
            finally
            {
                _core.Reset();
            }
        }

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);
    }
}
