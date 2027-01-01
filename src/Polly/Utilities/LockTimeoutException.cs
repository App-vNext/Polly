#nullable enable

namespace Polly.Utilities;

#pragma warning disable CA1064 // Exceptions should be public
internal sealed class LockTimeoutException : Exception
#pragma warning restore CA1064 // Exceptions should be public
{
    /// <summary>
    /// Initializes a new instance of the <see cref="LockTimeoutException"/> class.
    /// </summary>
    public LockTimeoutException()
        : base("Timeout waiting for lock")
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="LockTimeoutException"/> class.
    /// </summary>
    /// <param name="message">The message that describes the error.</param>
    public LockTimeoutException(string message)
        : base(message)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="LockTimeoutException"/> class.
    /// </summary>
    /// <param name="message">The message that describes the error.</param>
    /// <param name="innerException">The inner exception.</param>
    public LockTimeoutException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
