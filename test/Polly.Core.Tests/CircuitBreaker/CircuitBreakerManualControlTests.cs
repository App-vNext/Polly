using Polly.CircuitBreaker;

namespace Polly.Core.Tests.CircuitBreaker;

public class CircuitBreakerManualControlTests
{
    [InlineData(true)]
    [InlineData(false)]
    [Theory]
    public void Ctor_Isolated(bool isolated)
    {
        var control = new CircuitBreakerManualControl(isolated);
        var isolateCalled = false;

        using var reg = control.Initialize(
            c =>
            {
                c.IsSynchronous.ShouldBeTrue();
                isolateCalled = true;
                return Task.CompletedTask;
            },
            _ => Task.CompletedTask);

        isolateCalled.ShouldBe(isolated);
    }

    [InlineData(true)]
    [InlineData(false)]
    [Theory]
    public async Task IsolateAsync_NotInitialized_Ok(bool closedAfter)
    {
        var cancellationToken = TestCancellation.Token;
        var control = new CircuitBreakerManualControl();
        await control.IsolateAsync(cancellationToken);
        if (closedAfter)
        {
            await control.CloseAsync(cancellationToken);
        }

        var isolated = false;

        using var reg = control.Initialize(
            c =>
            {
                c.IsSynchronous.ShouldBeTrue();
                isolated = true;
                return Task.CompletedTask;
            },
            _ => Task.CompletedTask);

        isolated.ShouldBe(!closedAfter);
    }

    [Fact]
    public async Task ResetAsync_NotInitialized_Ok()
    {
        var control = new CircuitBreakerManualControl();

        await Should.NotThrowAsync(() => control.CloseAsync(TestCancellation.Token));
    }

    [Fact]
    public async Task Initialize_Twice_Ok()
    {
        int called = 0;
        var cancellationToken = TestCancellation.Token;
        var control = new CircuitBreakerManualControl();
        control.Initialize(_ => Task.CompletedTask, _ => Task.CompletedTask);
        control.Initialize(_ => { called++; return Task.CompletedTask; }, _ => { called++; return Task.CompletedTask; });

        await control.IsolateAsync(cancellationToken);
        await control.CloseAsync(cancellationToken);

        called.ShouldBe(2);
    }

    [Fact]
    public async Task Initialize_DisposeRegistration_ShuldBeCancelled()
    {
        int called = 0;
        var cancellationToken = TestCancellation.Token;
        var control = new CircuitBreakerManualControl();
        var reg = control.Initialize(_ => { called++; return Task.CompletedTask; }, _ => { called++; return Task.CompletedTask; });

        await control.IsolateAsync(cancellationToken);
        await control.CloseAsync(cancellationToken);

        reg.Dispose();

        await control.IsolateAsync(cancellationToken);
        await control.CloseAsync(cancellationToken);

        called.ShouldBe(2);
    }

    [Fact]
    public async Task Initialize_Ok()
    {
        var cancellationToken = TestCancellation.Token;
        var control = new CircuitBreakerManualControl();
        var isolateCalled = false;
        var resetCalled = false;

        control.Initialize(
            context =>
            {
                context.IsVoid.ShouldBeTrue();
                context.IsSynchronous.ShouldBeFalse();
                isolateCalled = true;
                return Task.CompletedTask;
            },
            context =>
            {
                context.IsVoid.ShouldBeTrue();
                context.IsSynchronous.ShouldBeFalse();
                resetCalled = true;
                return Task.CompletedTask;
            });

        await control.IsolateAsync(cancellationToken);
        await control.CloseAsync(cancellationToken);

        isolateCalled.ShouldBeTrue();
        resetCalled.ShouldBeTrue();
    }

    [Fact]
    public async Task CloseAsync_WhileIsolateIsNotifying_LeavesEveryCircuitClosed()
    {
        var cancellationToken = TestCancellation.Token;
        var control = new CircuitBreakerManualControl();
        var notifying = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseNotification = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new CircuitBreakerStateProvider();
        var second = new CircuitBreakerStateProvider();

        _ = new ResiliencePipelineBuilder()
            .AddCircuitBreaker(new()
            {
                ManualControl = control,
                StateProvider = first,
                OnOpened = async _ =>
                {
                    notifying.TrySetResult(true);
                    await releaseNotification.Task;
                },
            })
            .Build();

        _ = new ResiliencePipelineBuilder()
            .AddCircuitBreaker(new() { ManualControl = control, StateProvider = second })
            .Build();

        var isolate = control.IsolateAsync(cancellationToken);
        await notifying.Task;

        // Close is requested after Isolate, so every circuit must end up closed, even though
        // Isolate is still waiting for the first circuit breaker's OnOpened notification.
        (await CompletesInTimeAsync(control.CloseAsync(cancellationToken))).ShouldBeTrue();
        isolate.IsCompleted.ShouldBeFalse();

        releaseNotification.SetResult(true);
        await isolate;

        first.CircuitState.ShouldBe(CircuitState.Closed);
        second.CircuitState.ShouldBe(CircuitState.Closed);
        IsolatesNewCircuitBreakers(control).ShouldBeFalse();
    }

    [Fact]
    public async Task IsolateAsync_WhenOnOpenedClosesCircuit_DoesNotDeadlock()
    {
        var cancellationToken = TestCancellation.Token;
        var control = new CircuitBreakerManualControl();
        var stateProvider = new CircuitBreakerStateProvider();

        _ = new ResiliencePipelineBuilder()
            .AddCircuitBreaker(new()
            {
                ManualControl = control,
                StateProvider = stateProvider,
                OnOpened = async _ => await control.CloseAsync(cancellationToken),
            })
            .Build();

        (await CompletesInTimeAsync(control.IsolateAsync(cancellationToken))).ShouldBeTrue();
        stateProvider.CircuitState.ShouldBe(CircuitState.Closed);
    }

    [Fact]
    public void Initialize_WhenClosedWhileIsolating_LeavesCircuitClosed()
    {
        var control = new CircuitBreakerManualControl(isIsolated: true);
        var breakerIsolated = false;
        Task? close = null;

        using var reg = control.Initialize(
            _ =>
            {
                // Close the control from another thread after Initialize has decided to isolate, but
                // before the isolation lands. Wait until the close has either finished or is blocked.
                var closeStarted = new ManualResetEventSlim();
                var thread = new Thread(() =>
                {
                    close = control.CloseAsync(TestCancellation.Token);
                    closeStarted.Set();
                });

                thread.Start();
                SpinWait.SpinUntil(() => closeStarted.IsSet || (thread.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0);

                breakerIsolated = true;
                return Task.CompletedTask;
            },
            _ =>
            {
                breakerIsolated = false;
                return Task.CompletedTask;
            });

        SpinWait.SpinUntil(() => close is not null);
        close!.GetAwaiter().GetResult();

        breakerIsolated.ShouldBeFalse();
        IsolatesNewCircuitBreakers(control).ShouldBeFalse();
    }

    private static async Task<bool> CompletesInTimeAsync(Task task)
    {
        // Bounds commands that would deadlock if they regressed, so that the test fails instead of hanging.
        if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(10), TestCancellation.Token)) != task)
        {
            return false;
        }

        await task;
        return true;
    }

    private static bool IsolatesNewCircuitBreakers(CircuitBreakerManualControl control)
    {
        var isolated = false;

        using var reg = control.Initialize(
            _ =>
            {
                isolated = true;
                return Task.CompletedTask;
            },
            _ => Task.CompletedTask);

        return isolated;
    }
}
