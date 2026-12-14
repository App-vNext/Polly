namespace Polly.CircuitBreaker;

/// <summary>
/// Allows manual control of the circuit-breaker.
/// </summary>
/// <remarks>
/// The instance of this class can be reused across multiple circuit breakers.
/// </remarks>
public sealed class CircuitBreakerManualControl
{
    private readonly object _lock = new();
    private readonly HashSet<Registration> _registrations = [];

    // Replaced, never mutated, by every command, so that a reference comparison tells whether another
    // command has run since the state was read.
    private ControlState _state;

    /// <summary>
    /// Initializes a new instance of the <see cref="CircuitBreakerManualControl"/> class.
    /// </summary>
    public CircuitBreakerManualControl() => _state = new(isIsolated: false);

    /// <summary>
    /// Initializes a new instance of the <see cref="CircuitBreakerManualControl"/> class.
    /// </summary>
    /// <param name="isIsolated">Determines whether the circuit breaker is isolated immediately after construction.</param>
    public CircuitBreakerManualControl(bool isIsolated) => _state = new(isIsolated);

    internal bool IsEmpty => _registrations.Count == 0;

    internal IDisposable Initialize(Func<ResilienceContext, Task> onIsolate, Func<ResilienceContext, Task> onReset)
    {
        var registration = new Registration(this, onIsolate, onReset);
        ControlState state;

        lock (_lock)
        {
            _registrations.Add(registration);
            state = _state;
        }

        // if the control indicates that circuit breaker should be isolated, we isolate it right away
        if (state.IsIsolated)
        {
            var context = ResilienceContextPool.Shared.Get().Initialize<VoidResult>(isSynchronous: true);

            // A command that runs from here on also applies its state to this circuit breaker, possibly
            // before the isolation below lands, so re-apply the current state until no command intervened.
            while (true)
            {
                registration.Apply(state, context).GetAwaiter().GetResult();

                if (!TryGetNewerState(ref state))
                {
                    break;
                }
            }
        }

        return registration;
    }

    /// <summary>
    /// Isolates (opens) the circuit manually, and holds it in this state until a call to <see cref="CloseAsync(CancellationToken)"/> is made.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The instance of <see cref="Task"/> that represents the asynchronous execution.</returns>
    /// <exception cref="ObjectDisposedException">Thrown when calling this method after this object is disposed.</exception>
    public Task IsolateAsync(CancellationToken cancellationToken = default) => ApplyAsync(new(isIsolated: true), cancellationToken);

    /// <summary>
    /// Closes the circuit, and resets any statistics controlling automated circuit-breaking.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The instance of <see cref="Task"/> that represents the asynchronous execution.</returns>
    /// <exception cref="ObjectDisposedException">Thrown when calling this method after this object is disposed.</exception>
    public Task CloseAsync(CancellationToken cancellationToken = default) => ApplyAsync(new(isIsolated: false), cancellationToken);

    private async Task ApplyAsync(ControlState state, CancellationToken cancellationToken)
    {
        Registration[] registrations;

        lock (_lock)
        {
            _state = state;
            registrations = [.. _registrations];
        }

        // The circuit breakers are called without holding the lock, because they can run user code
        // (telemetry listeners, break duration generators) synchronously while holding their own locks.
        // Their state changes synchronously; the task only completes once the OnOpened or OnClosed
        // notification has run. A concurrent command can therefore reach a circuit breaker before this
        // one does, so the current state is re-applied until no command intervened.
        var contexts = new List<ResilienceContext>();
        var notifications = new List<Task>();

        try
        {
            foreach (var registration in registrations)
            {
                var current = state;

                while (true)
                {
                    var context = ResilienceContextPool.Shared.Get(cancellationToken).Initialize<VoidResult>(isSynchronous: false);
                    contexts.Add(context);
                    notifications.Add(registration.Apply(current, context));

                    if (!TryGetNewerState(ref current))
                    {
                        break;
                    }
                }
            }
        }
#pragma warning disable CA1031 // Do not catch general exception types
        catch (Exception e)
#pragma warning restore CA1031 // Do not catch general exception types
        {
            // Stop at the first circuit breaker that fails, but wait for the notifications already started.
            notifications.Add(Task.FromException(e));
        }

        try
        {
            await Task.WhenAll(notifications).ConfigureAwait(false);
        }
        finally
        {
            foreach (var context in contexts)
            {
                ResilienceContextPool.Shared.Return(context);
            }
        }
    }

    private bool TryGetNewerState(ref ControlState state)
    {
        lock (_lock)
        {
            if (_state == state)
            {
                return false;
            }

            state = _state;
            return true;
        }
    }

    private void Remove(Registration registration)
    {
        lock (_lock)
        {
            _registrations.Remove(registration);
        }
    }

    private sealed class ControlState(bool isIsolated)
    {
        public bool IsIsolated { get; } = isIsolated;
    }

    private sealed class Registration(CircuitBreakerManualControl owner, Func<ResilienceContext, Task> onIsolate, Func<ResilienceContext, Task> onReset) : IDisposable
    {
        private readonly CircuitBreakerManualControl _owner = owner;
        private readonly Func<ResilienceContext, Task> _onIsolate = onIsolate;
        private readonly Func<ResilienceContext, Task> _onReset = onReset;

        public Task Apply(ControlState state, ResilienceContext context) => state.IsIsolated ? _onIsolate(context) : _onReset(context);

        public void Dispose() => _owner.Remove(this);
    }
}
