namespace Polly.Utils.Pipeline;

internal abstract class BridgeComponentBase(object strategy) : PipelineComponent
{
    private readonly object _strategy = strategy;

    public bool IsBuiltInStrategy { get; } = strategy.GetType().Assembly == typeof(BridgeComponentBase).Assembly;

    public override ValueTask DisposeAsync()
    {
        if (_strategy is IAsyncDisposable asyncDisposable)
        {
            return asyncDisposable.DisposeAsync();
        }
        else if (_strategy is IDisposable disposable)
        {
            disposable.Dispose();
        }

        return default;
    }

    protected static Outcome<TTo> ConvertOutcome<TFrom, TTo>(Outcome<TFrom> outcome)
    {
        if (outcome.ExceptionDispatchInfo is not null)
        {
            return new(outcome.ExceptionDispatchInfo);
        }

        return new((TTo?)(object?)outcome.Result);
    }
}
