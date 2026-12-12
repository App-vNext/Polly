namespace Polly.CircuitBreaker;

/// <summary>
/// Allows manual control of the circuit-breaker.
/// </summary>
/// <remarks>
/// The instance of this class can be reused across multiple circuit breakers.
/// </remarks>
#pragma warning disable CA1001 // The semaphore never allocates a wait handle, so it does not need to be disposed
public sealed class CircuitBreakerManualControl
#pragma warning restore CA1001
{
    private readonly object _lock = new();
    private readonly HashSet<Func<ResilienceContext, Task>> _onIsolate = [];
    private readonly HashSet<Func<ResilienceContext, Task>> _onReset = [];

    // Serializes IsolateAsync and CloseAsync so that each one applies its state to every
    // circuit breaker before the next one starts. Otherwise the callbacks of concurrent calls
    // interleave, and the circuit breakers can end up in a different state to _isolated.
    private readonly SemaphoreSlim _commandLock = new(1, 1);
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

    internal bool IsEmpty => _onIsolate.Count == 0;

    internal IDisposable Initialize(Func<ResilienceContext, Task> onIsolate, Func<ResilienceContext, Task> onReset)
    {
        bool isolated;
        lock (_lock)
        {
            _onIsolate.Add(onIsolate);
            _onReset.Add(onReset);
            isolated = _isolated;
        }

        // if the control indicates that circuit breaker should be isolated, we isolate it right away
        if (isolated)
        {
            var context = ResilienceContextPool.Shared.Get().Initialize<VoidResult>(isSynchronous: true);
            onIsolate(context).GetAwaiter().GetResult();

            // A command that ran while we were isolating has already been applied to this circuit breaker,
            // possibly before the isolation above. Re-apply the current state until it is the one we last applied.
            // Waiting for the command lock instead would block, and this runs synchronously while a pipeline is built.
            while (true)
            {
                lock (_lock)
                {
                    if (_isolated == isolated)
                    {
                        break;
                    }

                    isolated = _isolated;
                }

                var callback = isolated ? onIsolate : onReset;
                callback(context).GetAwaiter().GetResult();
            }
        }

        return new RegistrationDisposable(this, onIsolate, onReset);
    }

    private void Remove(Func<ResilienceContext, Task> onIsolate, Func<ResilienceContext, Task> onReset)
    {
        lock (_lock)
        {
            _onIsolate.Remove(onIsolate);
            _onReset.Remove(onReset);
        }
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
        await _commandLock.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            Func<ResilienceContext, Task>[] callbacks;
            lock (_lock)
            {
                callbacks = isolate ? [.. _onIsolate] : [.. _onReset];
                _isolated = isolate;
            }

            var context = ResilienceContextPool.Shared.Get(cancellationToken).Initialize<VoidResult>(isSynchronous: false);

            try
            {
                foreach (var action in callbacks)
                {
                    await action(context).ConfigureAwait(context.ContinueOnCapturedContext);
                }
            }
            finally
            {
                ResilienceContextPool.Shared.Return(context);
            }
        }
        finally
        {
            _commandLock.Release();
        }
    }

    private sealed class RegistrationDisposable(CircuitBreakerManualControl owner, Func<ResilienceContext, Task> onIsolate, Func<ResilienceContext, Task> onReset) : IDisposable
    {
        private readonly CircuitBreakerManualControl _owner = owner;
        private readonly Func<ResilienceContext, Task> _onIsolate = onIsolate;
        private readonly Func<ResilienceContext, Task> _onReset = onReset;

        public void Dispose() => _owner.Remove(_onIsolate, _onReset);
    }
}
