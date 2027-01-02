namespace Polly.Core.Tests.Simmy;

#pragma warning disable CS8625 // Cannot convert null literal to non-nullable reference type.

public class ChaosStrategyTTests
{
    private readonly TestChaosStrategyOptions<int> _options;
    private bool _wasChaosUnleashed;
    private bool _enableGeneratorExecuted;
    private bool _injectionRateGeneratorExecuted;

    public ChaosStrategyTTests()
    {
        _options = new();
        _wasChaosUnleashed = false;
        _enableGeneratorExecuted = false;
        _injectionRateGeneratorExecuted = false;
    }

    [Fact]
    public void InvalidCtor()
    {
        Action act = () =>
        {
            var _ = new TestChaosStrategy<int>(null);
        };

        act.ShouldThrow<ArgumentNullException>();
        _wasChaosUnleashed.ShouldBeFalse();
        _enableGeneratorExecuted.ShouldBeFalse();
        _injectionRateGeneratorExecuted.ShouldBeFalse();
    }

    [Fact]
    public async Task Ctor_Ok()
    {
        var context = ResilienceContextPool.Shared.Get(TestCancellation.Token);
        _options.EnabledGenerator = (_) => new ValueTask<bool>(true);
        _options.InjectionRate = 0.5;

        var sut = CreateSut();

        sut.EnabledGenerator.ShouldNotBeNull();
        (await sut.EnabledGenerator(new(context))).ShouldBeTrue();

        sut.InjectionRateGenerator.ShouldNotBeNull();
        (await sut.InjectionRateGenerator(new(context))).ShouldBe(0.5);

        _wasChaosUnleashed.ShouldBeFalse();
        _enableGeneratorExecuted.ShouldBeFalse();
        _injectionRateGeneratorExecuted.ShouldBeFalse();
    }

    [InlineData(0, false)]
    [InlineData(0.5, false)]
    [InlineData(-1, false)]
    [InlineData(1, true)]
    [InlineData(1.1, true)]
    [Theory]
    public async Task Should_coerce_injection_rate_generator_result_is_not_valid(double injectionRateGeneratorResult, bool shouldBeInjected)
    {
        _options.EnabledGenerator = (_) => new ValueTask<bool>(true);
        _options.InjectionRateGenerator = (_) => new ValueTask<double>(injectionRateGeneratorResult);
        _options.Randomizer = () => 0.5;

        var sut = CreateSut();
        sut.OnExecute = (_, _) => { _wasChaosUnleashed = true; return Task.CompletedTask; };

        await sut.AsPipeline().ExecuteAsync<int>((_) => { return default; }, TestCancellation.Token);

        _wasChaosUnleashed.ShouldBe(shouldBeInjected);
        _enableGeneratorExecuted.ShouldBeFalse();
        _injectionRateGeneratorExecuted.ShouldBeFalse();
    }

    [Fact]
    public async Task Should_not_inject_chaos_when_it_was_cancelled_before_evaluating_strategy()
    {
        _options.Randomizer = () => 0.5;
        _options.EnabledGenerator = (_) =>
        {
            _enableGeneratorExecuted = true;
            return new ValueTask<bool>(true);
        };
        _options.InjectionRateGenerator = (_) =>
        {
            _injectionRateGeneratorExecuted = true;
            return new ValueTask<double>(0.6);
        };

        using var cts = new CancellationTokenSource();
        var sut = CreateSut();
        sut.Before = (_, _) => { cts.Cancel(); };

        await Should.ThrowAsync<OperationCanceledException>(() => sut.AsPipeline().ExecuteAsync(async _ => await Task.FromResult(5), cts.Token).AsTask());

        _wasChaosUnleashed.ShouldBeFalse();
        _enableGeneratorExecuted.ShouldBeFalse();
        _injectionRateGeneratorExecuted.ShouldBeFalse();
    }

    [Fact]
    public async Task Should_not_inject_chaos_when_it_was_cancelled_on_enable_generator()
    {
        using var cts = new CancellationTokenSource();
        _options.Randomizer = () => 0.5;
        _options.EnabledGenerator = (_) =>
        {
            cts.Cancel();
            _enableGeneratorExecuted = true;
            return new ValueTask<bool>(true);
        };
        _options.InjectionRateGenerator = (_) =>
        {
            _injectionRateGeneratorExecuted = true;
            return new ValueTask<double>(0.6);
        };

        var sut = CreateSut();

        await Should.ThrowAsync<OperationCanceledException>(() => sut.AsPipeline().ExecuteAsync(async _ => await Task.FromResult(5), cts.Token).AsTask());

        _wasChaosUnleashed.ShouldBeFalse();
        _enableGeneratorExecuted.ShouldBeTrue();
        _injectionRateGeneratorExecuted.ShouldBeFalse();
    }

    [Fact]
    public async Task Should_not_inject_chaos_when_it_was_cancelled_on_injection_rate_generator()
    {
        using var cts = new CancellationTokenSource();
        _options.Randomizer = () => 0.5;
        _options.EnabledGenerator = (_) =>
        {
            _enableGeneratorExecuted = true;
            return new ValueTask<bool>(true);
        };
        _options.InjectionRateGenerator = (_) =>
        {
            cts.Cancel();
            _injectionRateGeneratorExecuted = true;
            return new ValueTask<double>(0.6);
        };

        var sut = CreateSut();

        await Should.ThrowAsync<OperationCanceledException>(() => sut.AsPipeline().ExecuteAsync(async _ => await Task.FromResult(5), cts.Token).AsTask());

        _wasChaosUnleashed.ShouldBeFalse();
        _enableGeneratorExecuted.ShouldBeTrue();
        _injectionRateGeneratorExecuted.ShouldBeTrue();
    }

    [Fact]
    public async Task Should_inject_chaos()
    {
        _options.EnabledGenerator = (_) => new ValueTask<bool>(true);
        _options.InjectionRate = 0.6;
        _options.Randomizer = () => 0.5;

        var sut = CreateSut();
        sut.OnExecute = (_, _) => { _wasChaosUnleashed = true; return Task.CompletedTask; };

        await sut.AsPipeline().ExecuteAsync<int>((_) => { return default; }, TestCancellation.Token);

        _wasChaosUnleashed.ShouldBeTrue();
        _enableGeneratorExecuted.ShouldBeFalse();
        _injectionRateGeneratorExecuted.ShouldBeFalse();
    }

    [InlineData(true, 1, true)]
    [InlineData(true, 0, false)]
    [InlineData(false, 1, false)]
    [Theory]
    public async Task Should_wait_for_asynchronous_generators(bool enabled, double injectionRate, bool shouldBeInjected)
    {
        var enabledSource = new TaskCompletionSource<bool>();
        var injectionRateSource = new TaskCompletionSource<double>();

        _options.EnabledGenerator = (_) => new ValueTask<bool>(enabledSource.Task);
        _options.InjectionRateGenerator = (_) => new ValueTask<double>(injectionRateSource.Task);
        _options.Randomizer = () => 0.5;

        var sut = CreateSut();
        sut.OnExecute = (_, _) => { _wasChaosUnleashed = true; return Task.CompletedTask; };

        var task = sut.AsPipeline().ExecuteAsync((_) => new ValueTask<int>(42), TestCancellation.Token).AsTask();

        task.IsCompleted.ShouldBeFalse();
        enabledSource.SetResult(enabled);

        if (enabled)
        {
            task.IsCompleted.ShouldBeFalse();
            _wasChaosUnleashed.ShouldBeFalse();
        }

        injectionRateSource.SetResult(injectionRate);

        (await task).ShouldBe(42);
        _wasChaosUnleashed.ShouldBe(shouldBeInjected);
    }

    [InlineData(true)]
    [InlineData(false)]
    [Theory]
    public async Task Should_propagate_exception_from_asynchronous_generator(bool enabledGeneratorThrows)
    {
        var exception = new InvalidOperationException();
        var enabledSource = new TaskCompletionSource<bool>();
        var injectionRateSource = new TaskCompletionSource<double>();

        _options.EnabledGenerator = (_) => new ValueTask<bool>(enabledSource.Task);
        _options.InjectionRateGenerator = (_) => new ValueTask<double>(injectionRateSource.Task);

        var sut = CreateSut();
        sut.OnExecute = (_, _) => { _wasChaosUnleashed = true; return Task.CompletedTask; };

        var task = sut.AsPipeline().ExecuteAsync((_) => new ValueTask<int>(42), TestCancellation.Token).AsTask();

        task.IsCompleted.ShouldBeFalse();

        if (enabledGeneratorThrows)
        {
            enabledSource.SetException(exception);
        }
        else
        {
            enabledSource.SetResult(true);
            injectionRateSource.SetException(exception);
        }

        (await Should.ThrowAsync<InvalidOperationException>(() => task)).ShouldBeSameAs(exception);
        _wasChaosUnleashed.ShouldBeFalse();
    }

    [InlineData(true)]
    [InlineData(false)]
    [Theory]
    public async Task Should_not_inject_chaos_when_it_was_cancelled_while_waiting_for_asynchronous_generator(bool cancelEnabledGenerator)
    {
        using var cts = new CancellationTokenSource();
        var enabledSource = new TaskCompletionSource<bool>();
        var injectionRateSource = new TaskCompletionSource<double>();

        _options.EnabledGenerator = (_) => new ValueTask<bool>(enabledSource.Task);
        _options.InjectionRateGenerator = (_) =>
        {
            _injectionRateGeneratorExecuted = true;
            return new ValueTask<double>(injectionRateSource.Task);
        };

        var sut = CreateSut();
        sut.OnExecute = (_, _) => { _wasChaosUnleashed = true; return Task.CompletedTask; };

        var task = sut.AsPipeline().ExecuteAsync((_) => new ValueTask<int>(42), cts.Token).AsTask();

        if (!cancelEnabledGenerator)
        {
            enabledSource.SetResult(true);
        }

        task.IsCompleted.ShouldBeFalse();
        cts.Cancel();

        if (cancelEnabledGenerator)
        {
            enabledSource.SetResult(true);
        }
        else
        {
            injectionRateSource.SetResult(1);
        }

        await Should.ThrowAsync<OperationCanceledException>(() => task);

        _wasChaosUnleashed.ShouldBeFalse();
        _injectionRateGeneratorExecuted.ShouldBe(!cancelEnabledGenerator);
    }

    private TestChaosStrategy<int> CreateSut() => new(_options);
}
