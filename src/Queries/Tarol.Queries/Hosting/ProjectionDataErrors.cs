using System.Data.Common;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tarol.Persistence;

namespace Tarol.Queries;

/// <summary>
/// The store of a projection refuses data for good: the same write fails however often it is repeated (a document a search
/// engine cannot index). A read store or index of your own throws it so that a <see cref="ProjectionHost"/> with a
/// <see cref="ProjectionHost.Quarantine"/> isolates the stream instead of retrying the batch for ever. PostgreSQL's data errors
/// (SQLSTATE classes 22 and 54, 23502, 23514) and decode errors are recognised without it.
/// </summary>
public sealed class ProjectionDataException : Exception
{
    /// <summary>Creates the exception.</summary>
    public ProjectionDataException()
    {
    }

    /// <summary>Creates the exception.</summary>
    /// <param name="message">What was refused.</param>
    public ProjectionDataException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception.</summary>
    /// <param name="message">What was refused.</param>
    /// <param name="innerException">The store's error.</param>
    public ProjectionDataException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Which failures of a batch are about the data of one stream, and which pass by themselves.</summary>
internal static class ProjectionDataErrors
{
    /// <summary>
    /// Whether the failure is about the data and stays: only these are isolated. Everything else (a lost connection, a deadlock, a
    /// timeout, a missing master key, a missing column, an exception of the projection's code) is retried by the loop as a whole batch.
    /// </summary>
    public static bool IsData(Exception error) => error switch
    {
        MasterKeyException => false,
        ProjectionDataException or JsonException or CryptographicException or EncoderFallbackException or DecoderFallbackException => true,
        DbException { SqlState: { Length: 5 } state } => state is "23502" or "23514"
            || state.StartsWith("22", StringComparison.Ordinal) || state.StartsWith("54", StringComparison.Ordinal),
        _ => false,
    };

    /// <summary>Whether the failure is about the database, the network or the master key, not about the stream a retry runs.</summary>
    public static bool IsTransient(Exception error) => error switch
    {
        DbException { SqlState: { Length: 5 } state } => state[..2] is "08" or "40" or "53" or "55" or "57" or "58",
        MasterKeyException or DbException or TimeoutException or IOException or SocketException or HttpRequestException or OperationCanceledException => true,
        _ => false,
    };

    /// <summary>
    /// The error as it is stored with the quarantined stream: never a value of the row. PostgreSQL's class 22 messages and JSON
    /// messages may quote one, so they keep their code or type only; the log has the exception.
    /// </summary>
    public static string Describe(Exception error) => error switch
    {
        DbException { SqlState: { Length: 5 } state } => state.StartsWith("22", StringComparison.Ordinal)
            ? $"{error.GetType().Name}: {state}"
            : $"{error.GetType().Name}: {error.Message}",
        _ => error.GetType().Name,
    };
}
