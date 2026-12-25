using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace NoteManager.App.Services;

/// <summary>
/// Decides which UI-thread failures should be logged without terminating the process.
/// </summary>
public static class UnhandledUiExceptionPolicy
{
    public static bool ShouldKeepApplicationRunning(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return IsRecoverable(exception);
    }

    private static bool IsRecoverable(Exception exception)
    {
        // Operational errors can be reported without taking down the editor.
        if (exception is UnauthorizedAccessException or COMException or IOException or SqliteException
            or HttpRequestException or TimeoutException or JsonException or OperationCanceledException)
        {
            return true;
        }

        if (exception is AggregateException aggregate)
        {
            var errors = aggregate.Flatten().InnerExceptions;
            return errors.Count > 0 && errors.All(IsRecoverable);
        }

        return exception.InnerException is not null
            && IsRecoverable(exception.InnerException);
    }
}
