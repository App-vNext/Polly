using Polly.Utils.Pipeline;

namespace Polly.Core.Tests.Utils.Pipeline;

public static class DelegatingComponentTests
{
    [Fact]
    public static async Task ExecuteComponent_ReturnsCorrectResult()
    {
        await using var component = new CallbackComponent();
        var next = new CallbackComponent();
        var context = ResilienceContextPool.Shared.Get(TestCancellation.Token);
        var state = 1;

        await using var delegating = new DelegatingComponent(component) { Next = next };

        var actual = await delegating.ExecuteComponent(
            async static (_, state) => await Outcome.FromResultAsValueTask(state + 1),
            context,
            state);

        actual.Result.ShouldBe(2);
    }

#if NET
    [Fact]
    public static async Task ExecuteComponentAot_ReturnsCorrectResult()
    {
        await using var component = new CallbackComponent();
        var next = new CallbackComponent();
        var context = ResilienceContextPool.Shared.Get(TestCancellation.Token);
        var state = 1;

        await using var delegating = new DelegatingComponent(component) { Next = next };

        var actual = await delegating.ExecuteComponentAot(
            async static (_, state) => await Outcome.FromResultAsValueTask(state + 1),
            context,
            state);

        actual.Result.ShouldBe(2);
    }

    [Fact]
    public static async Task ExecuteComponentAot_WithBridgeComponent_ExecutesStrategy()
    {
        var executed = false;
        var strategy = new TestResilienceStrategy { Before = (_, _) => executed = true };
        await using var component = new BridgeComponent(strategy);
        var next = new CallbackComponent();
        var context = ResilienceContextPool.Shared.Get(TestCancellation.Token);
        var state = 1;

        await using var delegating = new DelegatingComponent(component) { Next = next };

        var actual = await delegating.ExecuteComponentAot(
            async static (_, state) => await Outcome.FromResultAsValueTask(state + 1),
            context,
            state);

        actual.Result.ShouldBe(2);
        executed.ShouldBeTrue();
    }
#endif

    [InlineData(false)]
    [InlineData(true)]
    [Theory]
    public static async Task ExecuteComponent_WithGenericBridgeComponent_ExecutesStrategies(bool aot)
    {
        // The strategies for int match the type of the result and can be unwrapped, the one for object cannot
        var outcomes = new List<object?>();
        await using var first = new BridgeComponent<int>(new RecordingStrategy<int>(outcomes, "first"));
        await using var second = new BridgeComponent<object>(new RecordingStrategy<object>(outcomes, "second"));
        await using var last = new BridgeComponent<int>(new RecordingStrategy<int>(outcomes, "last"));

        await using var inner = new DelegatingComponent(second) { Next = last };
        await using var outer = new DelegatingComponent(first) { Next = inner };

        var context = ResilienceContextPool.Shared.Get(TestCancellation.Token);

        var actual = await Execute(outer, aot, context);

        actual.Result.ShouldBe(2);
        outcomes.ShouldBe(["last", 2, "second", 2, "first", 2]);
    }

    [InlineData(false)]
    [InlineData(true)]
    [Theory]
    public static async Task ExecuteComponent_CanceledByComponent_NextComponentNotExecuted(bool aot)
    {
        using var cts = new CancellationTokenSource();
        var outcomes = new List<object?>();

        await using var first = new BridgeComponent(new TestResilienceStrategy { Before = (_, _) => cts.Cancel() });
        await using var second = new BridgeComponent<int>(new RecordingStrategy<int>(outcomes, "second"));

        await using var inner = new DelegatingComponent(second) { Next = new CallbackComponent() };
        await using var outer = new DelegatingComponent(first) { Next = inner };

        var context = ResilienceContextPool.Shared.Get(cts.Token);

        var actual = await Execute(outer, aot, context);

        actual.Exception.ShouldBeOfType<OperationCanceledException>();
        outcomes.ShouldBeEmpty();
    }

#if NET
    [Fact]
    public static async Task ExecuteComponentAot_MultipleComponents_StateBoxedOnce()
    {
        var states = new List<object?>();
        await using var component = new CallbackComponent(states.Add);

        await using var third = new DelegatingComponent(component) { Next = new CallbackComponent() };
        await using var second = new DelegatingComponent(component) { Next = third };
        await using var first = new DelegatingComponent(component) { Next = second };

        var context = ResilienceContextPool.Shared.Get(TestCancellation.Token);

        var actual = await first.ExecuteComponentAot(static (_, state) => Outcome.FromResultAsValueTask(state), context, 42);

        actual.Result.ShouldBe(42);

        var boxed = states.ConvertAll(static (state) => state!.GetType().GetProperty("State")!.GetValue(state));

        boxed.Count.ShouldBe(3);
        boxed[0].ShouldBe(42);
        boxed[1].ShouldBeSameAs(boxed[0]);
        boxed[2].ShouldBeSameAs(boxed[0]);
    }
#endif

    [Fact]
    public static async Task ExecuteComponent_WithBridgeComponent_ExecutesStrategy()
    {
        var executed = false;
        var strategy = new TestResilienceStrategy { Before = (_, _) => executed = true };
        await using var component = new BridgeComponent(strategy);
        var next = new CallbackComponent();
        var context = ResilienceContextPool.Shared.Get(TestCancellation.Token);
        var state = 1;

        await using var delegating = new DelegatingComponent(component) { Next = next };

        var actual = await delegating.ExecuteComponent(
            async static (_, state) => await Outcome.FromResultAsValueTask(state + 1),
            context,
            state);

        actual.Result.ShouldBe(2);
        executed.ShouldBeTrue();
    }

    private static ValueTask<Outcome<int>> Execute(DelegatingComponent component, bool aot, ResilienceContext context)
    {
#if NET
        if (aot)
        {
            return component.ExecuteComponentAot(static (_, state) => Outcome.FromResultAsValueTask(state + 1), context, 1);
        }
#else
        _ = aot;
#endif

        return component.ExecuteComponent(static (_, state) => Outcome.FromResultAsValueTask(state + 1), context, 1);
    }

    private sealed class RecordingStrategy<T>(List<object?> outcomes, string name) : ResilienceStrategy<T>
    {
        protected internal override async ValueTask<Outcome<T>> ExecuteCore<TState>(
            Func<ResilienceContext, TState, ValueTask<Outcome<T>>> callback,
            ResilienceContext context,
            TState state)
        {
            var outcome = await callback(context, state);
            outcomes.Add(name);
            outcomes.Add(outcome.Result);
            return outcome;
        }
    }

    private sealed class CallbackComponent(Action<object?>? onState = null) : PipelineComponent
    {
        public override ValueTask DisposeAsync() => default;

        internal override ValueTask<Outcome<TResult>> ExecuteCore<TResult, TState>(
            Func<ResilienceContext, TState, ValueTask<Outcome<TResult>>> callback,
            ResilienceContext context,
            TState state)
        {
            onState?.Invoke(state);
            return callback(context, state);
        }
    }
}
