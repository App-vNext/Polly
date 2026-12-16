namespace Polly.Telemetry;

internal static class TelemetryUtil
{
    internal const string PollyDiagnosticSource = "Polly";

    internal const string ExecutionAttempt = "ExecutionAttempt";

    internal const string PipelineExecuting = "PipelineExecuting";

    internal const string PipelineExecuted = "PipelineExecuted";

    public static void ReportExecutionAttempt<TResult>(
        ResilienceStrategyTelemetry telemetry,
        ResilienceContext context,
        Outcome<TResult> outcome,
        int attempt,
        TimeSpan executionTime,
        bool handled)
    {
        ReportAttempt(
            telemetry,
            new(handled ? ResilienceEventSeverity.Warning : ResilienceEventSeverity.Information, ExecutionAttempt),
            context,
            outcome,
            new ExecutionAttemptArguments(attempt, executionTime, handled));
    }

    public static void ReportFinalExecutionAttempt<TResult>(
        ResilienceStrategyTelemetry telemetry,
        ResilienceContext context,
        Outcome<TResult> outcome,
        int attempt,
        TimeSpan executionTime,
        bool handled)
    {
        ReportAttempt(
            telemetry,
            new(handled ? ResilienceEventSeverity.Error : ResilienceEventSeverity.Information, ExecutionAttempt),
            context,
            outcome,
            new ExecutionAttemptArguments(attempt, executionTime, handled));
    }

    private static void ReportAttempt<TResult>(
        ResilienceStrategyTelemetry telemetry,
        ResilienceEvent resilienceEvent,
        ResilienceContext context,
        Outcome<TResult> outcome,
        ExecutionAttemptArguments args)
    {
        // Stryker disable once Boolean : Report ignores the event without a listener, which is when telemetry is not enabled
        if (telemetry.Enabled)
        {
            telemetry.Report(resilienceEvent, context, outcome, args);
        }
    }
}
