namespace Polly.Utils;

#pragma warning disable S3236 // Remove this argument from the method call; it hides the caller information.
#pragma warning disable S5034 // "ValueTask" should be consumed correctly

internal static class TaskHelper
{
    /// <summary>
    /// Returns a <see cref="ValueTask{TResult}"/> that is not backed by a pooled object.
    /// </summary>
    /// <remarks>
    /// The asynchronous methods used to execute a pipeline use pooled state machines, so the value tasks they return
    /// must be consumed exactly once. Use this method for any that are handed out to code outside of this library.
    /// </remarks>
    public static ValueTask<TResult> Detach<TResult>(this ValueTask<TResult> task) =>
#if NET
        task.IsCompletedSuccessfully ? new(task.Result) : new(task.AsTask());
#else
        task;
#endif

    public static TResult GetResult<TResult>(this ValueTask<TResult> task)
    {
        Debug.Assert(
            task.IsCompleted,
            "The value task should be already completed at this point. If not, it's an indication that the strategy does not respect the ResilienceContext.IsSynchronous value.");

        // Stryker disable once boolean : no means to test this
        if (task.IsCompleted)
        {
            return task.Result;
        }

        return task.Preserve().GetAwaiter().GetResult();
    }
}
