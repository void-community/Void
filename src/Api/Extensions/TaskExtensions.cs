using Microsoft.Extensions.Logging;

namespace Void.Proxy.Api.Extensions;

/// <summary>
/// Provides helpers for observing and logging asynchronous operation failures.
/// </summary>
public static class TaskExtensions
{
    /// <summary>
    /// Attaches a continuation that logs failures or cancellations from <paramref name="task"/> and returns the continuation task.
    /// </summary>
    /// <remarks>
    /// <para>
    /// For faulted tasks, this method logs the exception that awaiting the task throws. For canceled tasks, it logs the exception that canceled the task, together with the call-site stack trace captured when this method was invoked.
    /// </para>
    /// <para>
    /// The returned <see cref="Task"/> represents only the logging continuation, not the original task result. Because it does not rethrow antecedent failures, awaiting the returned task usually completes successfully unless logging itself throws.
    /// </para>
    /// </remarks>
    /// <param name="task">The task to observe for non-successful completion.</param>
    /// <param name="logger">The logger used to emit error messages.</param>
    /// <param name="message">A message prefix included in each error log entry.</param>
    /// <returns>
    /// A continuation task that completes after any required logging for <paramref name="task"/> has finished.
    /// </returns>
    /// <example>
    /// <code>
    /// _ = backgroundTask.CatchExceptions(logger, "Background processing failed");
    /// </code>
    /// </example>
    /// <seealso cref="CatchExceptions(ValueTask, ILogger, string)"/>
    public static async Task CatchExceptions(this Task task, ILogger logger, string message)
    {
        var stackTrace = Environment.StackTrace;

        try
        {
            await task;
        }
        catch (OperationCanceledException exception)
        {
            logger.LogError("{Message} (Canceled)\n{Exception}\n{StackTrace}", message, exception, stackTrace);
        }
        catch (Exception exception)
        {
            logger.LogError("{Message}:\n{Exception}", message, exception);
        }
    }

    /// <summary>
    /// Converts <paramref name="task"/> to <see cref="Task"/> and applies <see cref="CatchExceptions(Task, ILogger, string)"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This overload delegates all logging behavior and error-handling semantics to <see cref="CatchExceptions(Task, ILogger, string)"/>.
    /// </para>
    /// <para>
    /// The returned <see cref="ValueTask"/> wraps the continuation task created for logging. As a result, awaiting it waits for logging completion rather than rethrowing the original failure from <paramref name="task"/>.
    /// </para>
    /// </remarks>
    /// <param name="task">The value task to observe for non-successful completion.</param>
    /// <param name="logger">The logger used to emit error messages.</param>
    /// <param name="message">A message prefix included in each error log entry.</param>
    /// <returns>
    /// A <see cref="ValueTask"/> wrapping the logging continuation produced from <paramref name="task"/>.
    /// </returns>
    /// <example>
    /// <code>
    /// await valueTask.CatchExceptions(logger, "Link stop handler failed");
    /// </code>
    /// </example>
    /// <see cref="CatchExceptions(Task, ILogger, string)"/>
    /// <seealso cref="ValueTask.AsTask"/>
    public static ValueTask CatchExceptions(this ValueTask task, ILogger logger, string message)
    {
        return new ValueTask(task.AsTask().CatchExceptions(logger, message));
    }
}
