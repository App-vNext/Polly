using Polly.CircuitBreaker;
using Polly.Telemetry;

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
    public async Task CloseAsync_FromTelemetryWhileAnotherCommandWaitsForCircuit_DoesNotDeadlock()
    {
        var cancellationToken = TestCancellation.Token;
        var control = new CircuitBreakerManualControl();
        var stateProvider = new CircuitBreakerStateProvider();
        var handled = 0;
        Thread? isolating = null;
        Task? isolate = null;
        Task? close = null;

        var pipeline = new ResiliencePipelineBuilder
        {
            TelemetryListener = new CallbackTelemetryListener(args =>
            {
                if (args is OnCircuitOpenedArguments<object> { IsManual: false } && Interlocked.Exchange(ref handled, 1) == 0)
                {
                    // The circuit breaker holds its lock while it reports the automatic transition. Isolate from
                    // another thread, which has to wait for that lock, and then close from this listener.
                    // The thread only stores the task, so nothing can be thrown on it.
                    var thread = new Thread(() => Volatile.Write(ref isolate, control.IsolateAsync(cancellationToken))) { IsBackground = true };
                    isolating = thread;
                    thread.Start();
                    SpinWait.SpinUntil(
                        () => Volatile.Read(ref isolate) is not null || (thread.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0,
                        TimeSpan.FromSeconds(10));

                    close = control.CloseAsync(cancellationToken);
                }
            }),
        }
        .AddCircuitBreaker(new() { ManualControl = control, StateProvider = stateProvider, MinimumThroughput = 2, FailureRatio = 1 })
        .Build();

        // Run on a dedicated thread, so that a deadlock fails the test instead of hanging it, and observe the
        // task so that a failed assertion fails the test instead of the test host.
        var executing = Task.Factory.StartNew(
            () =>
            {
                for (var i = 0; i < 2; i++)
                {
                    Should.Throw<InvalidOperationException>(() => pipeline.Execute(() => throw new InvalidOperationException()));
                }
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        (await CompletesInTimeAsync(executing)).ShouldBeTrue();
        isolating.ShouldNotBeNull();
        isolating.Join(TimeSpan.FromSeconds(10)).ShouldBeTrue();
        (await CompletesInTimeAsync(isolate!)).ShouldBeTrue();
        (await CompletesInTimeAsync(close!)).ShouldBeTrue();

        var isolated = IsolatesNewCircuitBreakers(control);
        stateProvider.CircuitState.ShouldBe(isolated ? CircuitState.Isolated : CircuitState.Closed);
    }

    [Fact]
    public async Task IsolateAsync_WhenTelemetryBuildsPipelineSharingControl_IsolatesEveryCircuit()
    {
        var control = new CircuitBreakerManualControl();
        var first = new CircuitBreakerStateProvider();
        var second = new CircuitBreakerStateProvider();
        var third = new CircuitBreakerStateProvider();
        var built = 0;

        _ = new ResiliencePipelineBuilder
        {
            TelemetryListener = new CallbackTelemetryListener(args =>
            {
                // Registers a circuit breaker with the control while the control is isolating the circuit breakers.
                if (args is OnCircuitOpenedArguments<object> && Interlocked.Exchange(ref built, 1) == 0)
                {
                    _ = new ResiliencePipelineBuilder()
                        .AddCircuitBreaker(new() { ManualControl = control, StateProvider = third })
                        .Build();
                }
            }),
        }
        .AddCircuitBreaker(new() { ManualControl = control, StateProvider = first })
        .Build();

        _ = new ResiliencePipelineBuilder()
            .AddCircuitBreaker(new() { ManualControl = control, StateProvider = second })
            .Build();

        (await CompletesInTimeAsync(control.IsolateAsync(TestCancellation.Token))).ShouldBeTrue();

        first.CircuitState.ShouldBe(CircuitState.Isolated);
        second.CircuitState.ShouldBe(CircuitState.Isolated);
        third.CircuitState.ShouldBe(CircuitState.Isolated);
    }

    [Fact]
    public async Task IsolateAsync_WhenCircuitBreakerThrows_WaitsForStartedNotificationsThenThrows()
    {
        var control = new CircuitBreakerManualControl();
        var notifying = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseNotification = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new CircuitBreakerStateProvider();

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
            .AddCircuitBreaker(new()
            {
                ManualControl = control,
                BreakDurationGenerator = _ => throw new InvalidOperationException("Break duration generator failed."),
            })
            .Build();

        var isolate = control.IsolateAsync(TestCancellation.Token);
        await notifying.Task;

        // The second circuit breaker has already thrown, but the first one's notification is still running.
        isolate.IsCompleted.ShouldBeFalse();

        releaseNotification.SetResult(true);

        var exception = await Should.ThrowAsync<InvalidOperationException>(isolate);
        exception.Message.ShouldBe("Break duration generator failed.");
        first.CircuitState.ShouldBe(CircuitState.Isolated);
    }

    [Fact]
    public async Task IsolateAsync_WhenIsolatedAgainWhileApplying_IsolatesOncePerCommand()
    {
        var cancellationToken = TestCancellation.Token;
        var control = new CircuitBreakerManualControl();
        Task? overlapping = null;
        var isolations = 0;

        using var reg = control.Initialize(
            _ =>
            {
                // A second IsolateAsync overlaps the first one, which is still applying its state.
                if (++isolations == 1)
                {
                    overlapping = control.IsolateAsync(cancellationToken);
                }

                return Task.CompletedTask;
            },
            _ => Task.CompletedTask);

        await control.IsolateAsync(cancellationToken);
        await overlapping!;

        // The control was isolated throughout, so the circuit breaker is not isolated again.
        isolations.ShouldBe(2);
    }

    [Fact]
    public async Task Initialize_WhenClosedWhileIsolating_LeavesCircuitClosed()
    {
        var control = new CircuitBreakerManualControl(isIsolated: true);
        var key = new ResiliencePropertyKey<string>("state");
        var breakerIsolated = false;
        using var closeStarted = new ManualResetEventSlim();
        Thread? closing = null;
        Task? close = null;

        using var reg = control.Initialize(
            context =>
            {
                context.IsSynchronous.ShouldBeTrue();
                context.Properties.Set(key, "isolated");

                // Close the control from another thread after Initialize has decided to isolate, but
                // before the isolation lands. Wait until the close has either finished or is blocked.
                var thread = new Thread(() =>
                {
                    Volatile.Write(ref close, control.CloseAsync(TestCancellation.Token));
                    closeStarted.Set();
                })
                {
                    IsBackground = true,
                };

                closing = thread;
                thread.Start();
                SpinWait.SpinUntil(
                    () => closeStarted.IsSet || (thread.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0,
                    TimeSpan.FromSeconds(10));

                breakerIsolated = true;
                return Task.CompletedTask;
            },
            context =>
            {
                if (context.IsSynchronous)
                {
                    context.Properties.TryGetValue(key, out _).ShouldBeFalse();
                }

                breakerIsolated = false;
                return Task.CompletedTask;
            });

        closing.ShouldNotBeNull();
        closing.Join(TimeSpan.FromSeconds(10)).ShouldBeTrue();
        var closeTask = close.ShouldNotBeNull();
        (await CompletesInTimeAsync(closeTask)).ShouldBeTrue();

        breakerIsolated.ShouldBeFalse();
        IsolatesNewCircuitBreakers(control).ShouldBeFalse();
    }

    [Fact]
    public async Task CloseAsync_WhileIsolateIsApplyingFirstBreaker_DoesNotIsolateRemainingBreakers()
    {
        var cancellationToken = TestCancellation.Token;
        var control = new CircuitBreakerManualControl();
        var first = new CircuitBreakerStateProvider();
        var second = new CircuitBreakerStateProvider();
        var secondOpened = false;
        var closedFromTelemetry = 0;
        Task? close = null;

        _ = new ResiliencePipelineBuilder
        {
            TelemetryListener = new CallbackTelemetryListener(args =>
            {
                if (args is OnCircuitOpenedArguments<object> && Interlocked.Exchange(ref closedFromTelemetry, 1) == 0)
                {
                    close = control.CloseAsync(cancellationToken);
                }
            }),
        }
        .AddCircuitBreaker(new() { ManualControl = control, StateProvider = first })
        .Build();

        _ = new ResiliencePipelineBuilder
        {
            TelemetryListener = new CallbackTelemetryListener(args =>
            {
                if (args is OnCircuitOpenedArguments<object>)
                {
                    secondOpened = true;
                }
            }),
        }
        .AddCircuitBreaker(new() { ManualControl = control, StateProvider = second })
        .Build();

        (await CompletesInTimeAsync(control.IsolateAsync(cancellationToken))).ShouldBeTrue();
        var closeTask = close.ShouldNotBeNull();
        (await CompletesInTimeAsync(closeTask)).ShouldBeTrue();

        secondOpened.ShouldBeFalse();
        first.CircuitState.ShouldBe(CircuitState.Closed);
        second.CircuitState.ShouldBe(CircuitState.Closed);
        IsolatesNewCircuitBreakers(control).ShouldBeFalse();
    }

    [Fact]
    public async Task IsolateAsync_WhenRegistrationDisposedAndClosedWhileApplying_DoesNotRetryDisposedRegistration()
    {
        var cancellationToken = TestCancellation.Token;
        var control = new CircuitBreakerManualControl();
        var secondIsolations = 0;
        var secondIsolated = false;
        Task? close = null;

        IDisposable? first = null;
        first = control.Initialize(
            _ =>
            {
                first!.Dispose();
                close = control.CloseAsync(cancellationToken);
                return Task.CompletedTask;
            },
            _ => throw new ObjectDisposedException("first"));

        using var second = control.Initialize(
            _ =>
            {
                secondIsolations++;
                secondIsolated = true;
                return Task.CompletedTask;
            },
            _ =>
            {
                secondIsolated = false;
                return Task.CompletedTask;
            });

        (await CompletesInTimeAsync(control.IsolateAsync(cancellationToken))).ShouldBeTrue();
        var closeTask = close.ShouldNotBeNull();
        (await CompletesInTimeAsync(closeTask)).ShouldBeTrue();

        secondIsolations.ShouldBe(0);
        secondIsolated.ShouldBeFalse();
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

    private sealed class CallbackTelemetryListener(Action<object?> onEvent) : TelemetryListener
    {
        public override void Write<TResult, TArgs>(in TelemetryEventArguments<TResult, TArgs> args) => onEvent(args.Arguments);
    }
}
