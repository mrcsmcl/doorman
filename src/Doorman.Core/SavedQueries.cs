namespace Doorman.Core;

public enum SavedQueryParameterType
{
    Text,
    Number,
    Date,
}

/// <summary>A named parameter of a saved query, bound by the provider when the query runs.</summary>
public sealed record SavedQueryParameter
{
    public required string Name { get; init; }
    public SavedQueryParameterType Type { get; init; }
    public bool Required { get; init; } = true;

    /// <summary>Text form of the value used when the caller omits the parameter. Null: no default.</summary>
    public string? DefaultValue { get; init; }
}

/// <summary>A SQL statement the user wrote and named, so an AI can run it by name with parameters.</summary>
public sealed record SavedQuery
{
    public Guid Id { get; init; } = Guid.NewGuid();

    /// <summary>Unique, case-insensitive. This is what the AI uses to run the query.</summary>
    public required string Name { get; init; }

    public string Description { get; init; } = "";
    public Guid ConnectionId { get; init; }

    /// <summary>Plain text in memory; the repository stores it encrypted by the vault.</summary>
    public required string Sql { get; init; }

    public IReadOnlyList<SavedQueryParameter> Parameters { get; init; } = [];

    /// <summary>True when the user approved this exact SQL once, so runs skip the approval.</summary>
    public bool SkipApproval { get; init; }

    /// <summary>SHA-256 of the SQL that was approved. Null when never approved.</summary>
    public byte[]? ApprovedSqlHash { get; init; }

    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
}

public interface ISavedQueryRepository
{
    /// <summary>Raised after Save and Delete.</summary>
    event EventHandler? Changed;

    /// <summary>Ordered by name. Requires an unlocked vault.</summary>
    IReadOnlyList<SavedQuery> List();

    /// <summary>Case-insensitive. Requires an unlocked vault.</summary>
    SavedQuery? Get(string name);

    /// <summary>Insert or update by Id. Throws <see cref="InvalidOperationException"/> when another query has the same name.</summary>
    void Save(SavedQuery query);

    void Delete(Guid id);
}
