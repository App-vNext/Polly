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
    private bool _isolated;

    /// <summary>
    /// Initializes a new instance of the <see cref="CircuitBreakerManualControl"/> class.
    /// </summary>
    public CircuitBreakerManualControl()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="CircuitBreakerManualControl"/> class.
    /// </summary>
    /// <param name="isIsolated">Determines whether the circuit breaker is isolated immediately after construction.</param>
    public CircuitBreakerManualControl(bool isIsolated) => _isolated = isIsolated;

    internal bool IsEmpty => _registrations.Count == 0;

    internal IDisposable Initialize(Func<ResilienceContext, Task> onIsolate, Func<ResilienceContext, Task> onReset)
    {
        var registration = new Registration(this, onIsolate, onReset);
        bool isolated;

        lock (_lock)
        {
            _registrations.Add(registration);
            isolated = _isolated;
        }

        // if the control indicates that circuit breaker should be isolated, we isolate it right away
        if (isolated)
        {
            // A command that runs from here on also applies its state to this circuit breaker, possibly
            // before the isolation below lands, so re-apply the state until it is the one last applied.
            while (true)
            {
                var context = ResilienceContextPool.Shared.Get().Initialize<VoidResult>(isSynchronous: true);
                try
                {
                    registration.Apply(isolated, context).GetAwaiter().GetResult();
                }
                finally
                {
                    ResilienceContextPool.Shared.Return(context);
                }

                if (!TryGetChangedState(registration, ref isolated))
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
    public Task IsolateAsync(CancellationToken cancellationToken = default) => ApplyAsync(isolate: true, cancellationToken);

    /// <summary>
    /// Closes the circuit, and resets any statistics controlling automated circuit-breaking.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The instance of <see cref="Task"/> that represents the asynchronous execution.</returns>
    /// <exception cref="ObjectDisposedException">Thrown when calling this method after this object is disposed.</exception>
    public Task CloseAsync(CancellationToken cancellationToken = default) => ApplyAsync(isolate: false, cancellationToken);

    private async Task ApplyAsync(bool isolate, CancellationToken cancellationToken)
    {
        Registration[] registrations;

        lock (_lock)
        {
            _isolated = isolate;
            registrations = [.. _registrations];
        }

        // The circuit breakers are called without holding the lock, because they can run user code
        // (telemetry listeners, break duration generators) synchronously while holding their own locks.
        // Their state changes synchronously; the task only completes once the OnOpened or OnClosed
        // notification has run. A concurrent command can therefore reach a circuit breaker before this
        // one does. After applying a state, check whether the control is still in it, and if not apply the
        // current one: whichever command reaches a circuit breaker last then leaves it in the control's state.
        var contexts = new List<ResilienceContext>();
        var notifications = new List<Task>();

        try
        {
            var current = isolate;

            foreach (var registration in registrations)
            {
                while (true)
                {
                    var context = ResilienceContextPool.Shared.Get(cancellationToken).Initialize<VoidResult>(isSynchronous: false);
                    contexts.Add(context);
                    notifications.Add(registration.Apply(current, context));

                    if (!TryGetChangedState(registration, ref current))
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

    private bool TryGetChangedState(Registration registration, ref bool isolated)
    {
        lock (_lock)
        {
            if (_isolated == isolated)
            {
                return false;
            }

            isolated = _isolated;
            return _registrations.Contains(registration);
        }
    }

    private void Remove(Registration registration)
    {
        lock (_lock)
        {
            _registrations.Remove(registration);
        }
    }

    private sealed class Registration(CircuitBreakerManualControl owner, Func<ResilienceContext, Task> onIsolate, Func<ResilienceContext, Task> onReset) : IDisposable
    {
        private readonly CircuitBreakerManualControl _owner = owner;
        private readonly Func<ResilienceContext, Task> _onIsolate = onIsolate;
        private readonly Func<ResilienceContext, Task> _onReset = onReset;

        public Task Apply(bool isolate, ResilienceContext context) => isolate ? _onIsolate(context) : _onReset(context);

        public void Dispose() => _owner.Remove(this);
    }
}
