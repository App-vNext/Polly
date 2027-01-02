namespace Polly.CircuitBreaker.Health;

/// <inheritdoc/>
internal sealed class RollingHealthMetrics : HealthMetrics
{
    private readonly TimeSpan _samplingDuration;
    private readonly TimeSpan _windowDuration;
    private readonly Queue<HealthWindow> _windows;

    private HealthWindow? _currentWindow;

    // The totals for all of the windows in the queue
    private int _successes;
    private int _failures;

    public RollingHealthMetrics(TimeSpan samplingDuration, short numberOfWindows, TimeProvider timeProvider)
        : base(timeProvider)
    {
        _samplingDuration = samplingDuration;
        _windowDuration = TimeSpan.FromTicks(_samplingDuration.Ticks / numberOfWindows);
        _windows = new Queue<HealthWindow>();
    }

    public override void IncrementSuccess()
    {
        UpdateCurrentWindow().Successes++;
        _successes++;
    }

    public override HealthInfo IncrementFailure()
    {
        UpdateCurrentWindow().Failures++;
        _failures++;

        return HealthInfo.Create(_successes, _failures);
    }

    public override void Reset()
    {
        _currentWindow = null;
        _windows.Clear();
        _successes = 0;
        _failures = 0;
    }

    public override HealthInfo GetHealthInfo()
    {
        UpdateCurrentWindow();

        return HealthInfo.Create(_successes, _failures);
    }

    private HealthWindow UpdateCurrentWindow()
    {
        var now = TimeProvider.GetUtcNow();
        if (_currentWindow == null || now - _currentWindow.StartedAt >= _windowDuration)
        {
            _currentWindow = new()
            {
                StartedAt = now
            };
            _windows.Enqueue(_currentWindow);
        }

        while (now - _windows.Peek().StartedAt >= _samplingDuration)
        {
            var expired = _windows.Dequeue();
            _successes -= expired.Successes;
            _failures -= expired.Failures;
        }

        return _currentWindow;
    }

    private sealed class HealthWindow
    {
        public int Successes { get; set; }

        public int Failures { get; set; }

        public DateTimeOffset StartedAt { get; set; }
    }
}
