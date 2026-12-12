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
    public async Task CloseAsync_WhileIsolating_LeavesCircuitClosed()
    {
        var cancellationToken = TestCancellation.Token;
        var control = new CircuitBreakerManualControl();
        var isolateEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseIsolate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var breakerIsolated = false;

        using var reg = control.Initialize(
            async _ =>
            {
                isolateEntered.TrySetResult(true);
                await releaseIsolate.Task;
                breakerIsolated = true;
            },
            _ =>
            {
                breakerIsolated = false;
                return Task.CompletedTask;
            });

        var isolate = control.IsolateAsync(cancellationToken);
        await isolateEntered.Task;

        // Close is requested after Isolate, so the circuit must end up closed, whichever
        // order the two calls apply their callbacks in.
        var close = control.CloseAsync(cancellationToken);
        releaseIsolate.SetResult(true);
        await isolate;
        await close;

        breakerIsolated.ShouldBeFalse();
        IsolatesNewCircuitBreakers(control).ShouldBeFalse();
    }

    [Fact]
    public void Initialize_WhenClosedWhileIsolating_LeavesCircuitClosed()
    {
        var control = new CircuitBreakerManualControl(isIsolated: true);
        var breakerIsolated = false;
        var closed = false;

        using var reg = control.Initialize(
            _ =>
            {
                // Simulate CloseAsync running concurrently, after Initialize has decided to isolate
                // but before the isolation lands.
                if (!closed)
                {
                    closed = true;
                    control.CloseAsync(TestCancellation.Token).GetAwaiter().GetResult();
                }

                breakerIsolated = true;
                return Task.CompletedTask;
            },
            _ =>
            {
                breakerIsolated = false;
                return Task.CompletedTask;
            });

        closed.ShouldBeTrue();
        breakerIsolated.ShouldBeFalse();
        IsolatesNewCircuitBreakers(control).ShouldBeFalse();
    }

    [Fact]
    public void Initialize_WhenStateChangesRepeatedlyWhileApplying_ConvergesToControlState()
    {
        var cancellationToken = TestCancellation.Token;
        var control = new CircuitBreakerManualControl(isIsolated: true);
        var breakerIsolated = false;
        var isolateCalls = 0;
        var resetCalls = 0;

        using var reg = control.Initialize(
            _ =>
            {
                // The control is closed while Initialize is isolating...
                if (++isolateCalls == 1)
                {
                    control.CloseAsync(cancellationToken).GetAwaiter().GetResult();
                }

                breakerIsolated = true;
                return Task.CompletedTask;
            },
            _ =>
            {
                // ...and isolated again while Initialize is re-applying the close.
                if (++resetCalls == 2)
                {
                    control.IsolateAsync(cancellationToken).GetAwaiter().GetResult();
                }

                breakerIsolated = false;
                return Task.CompletedTask;
            });

        isolateCalls.ShouldBe(3);
        resetCalls.ShouldBe(2);
        breakerIsolated.ShouldBeTrue();
        IsolatesNewCircuitBreakers(control).ShouldBeTrue();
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
