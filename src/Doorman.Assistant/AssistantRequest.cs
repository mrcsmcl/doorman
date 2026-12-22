using Doorman.Core;

namespace Doorman.Assistant;

/// <summary>What the assistant is asked to do. Chooses the instructions and the model.</summary>
public enum AssistantTask
{
    /// <summary>Points out problems and improvements in the SQL.</summary>
    Review,

    /// <summary>Writes SQL from <see cref="AssistantRequest.Instruction"/>.</summary>
    Generate,

    /// <summary>Corrects the SQL after the error in <see cref="AssistantRequest.DatabaseText"/>.</summary>
    Fix,

    /// <summary>Explains the SQL, or the plan in <see cref="AssistantRequest.DatabaseText"/>.</summary>
    Explain,

    /// <summary>Continues the SQL at <see cref="AssistantRequest.CursorPosition"/>, with the fast model.</summary>
    Suggest,

    /// <summary>The "Testar" button of the settings.</summary>
    Test,
}

/// <summary>Input of <see cref="AssistantService.PrepareAsync"/>.</summary>
public sealed record AssistantRequest
{
    public required AssistantTask Task { get; init; }

    public required Guid ConnectionId { get; init; }

    public string Sql { get; init; } = "";

    /// <summary>What the owner typed, e.g. the description of the SQL to generate.</summary>
    public string? Instruction { get; init; }

    /// <summary>Error message or plan returned by the database. Always masked before it is sent.</summary>
    public string? DatabaseText { get; init; }

    /// <summary>Tables to describe besides the ones in the SQL ("TABLE" or "SCHEMA.TABLE").</summary>
    public IReadOnlyList<string> Tables { get; init; } = [];

    /// <summary>Offset of the cursor in <see cref="Sql"/>; null when it does not matter.</summary>
    public int? CursorPosition { get; init; }

    /// <summary>Results to show to the model. Ignored unless the owner turned samples on; always masked again.</summary>
    public QueryResult? Sample { get; init; }
}

/// <summary>
/// Exactly what <see cref="AssistantService.SendAsync"/> will send, for the owner to see first. Only
/// <see cref="AssistantService"/> creates it, so nothing skips its checks.
/// </summary>
public sealed class AssistantPreparedRequest
{
    internal AssistantPreparedRequest()
    {
    }

    public required AssistantTask Task { get; init; }

    /// <summary>Server that will receive the text.</summary>
    public required string Origin { get; init; }

    public required string Model { get; init; }

    /// <summary>Fixed instructions, sent as the system text.</summary>
    public required string SystemText { get; init; }

    /// <summary>SQL, structure and the rest, sent as the user's message.</summary>
    public required string UserText { get; init; }

    /// <summary>Tables whose structure goes along, as written in the SQL.</summary>
    public IReadOnlyList<string> Tables { get; init; } = [];

    /// <summary>Tables left out: blocked by the connection's rules, not found, or over the limit.</summary>
    public IReadOnlyList<string> OmittedTables { get; init; } = [];

    public bool IncludesSample { get; init; }

    internal AssistantProvider Provider { get; init; }

    /// <summary>Null for the test, which uses no connection.</summary>
    internal ConnectionProfile? Connection { get; init; }
}

/// <summary>Text written by the model. It is data: nothing in this library runs it.</summary>
/// <param name="Text">The whole answer.</param>
/// <param name="IsTruncated">The model stopped at the size limit.</param>
/// <param name="EstimatedCostUsd">Null when the price is not known.</param>
public sealed record AssistantAnswer(string Text, bool IsTruncated, decimal? EstimatedCostUsd);
