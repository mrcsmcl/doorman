namespace Doorman.Gateway;

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Doorman.Core;

/// <summary>
/// What an approval grant covers, and the one rule that decides whether a request is "parecida" (similar). Two
/// requests have the same scope when all of these are equal:
/// <list type="bullet">
/// <item>the registered client (<see cref="ClientContext.ClientId"/>; anonymous requests never get a grant);</item>
/// <item>the connection name (case-insensitive);</item>
/// <item>the set of required permissions (so a plain read never covers FOR UPDATE, nor one statement a batch);</item>
/// <item>the set of statement shapes, where a shape is the statement kind, its row-locking flag and its set of
/// referenced objects, compared case-insensitively exactly as the analyzer reports them ("T" and "APP.T" differ).
/// Comparing shapes, not the union of kinds and objects, keeps "UPDATE A; DELETE B" from covering
/// "DELETE A; UPDATE B".</item>
/// </list>
/// Only statements whose objects say what they touch can be granted:
/// <list type="bullet">
/// <item>SELECT, plain or with row locking, naming at least one object (all of them are only read);</item>
/// <item>UPDATE and DELETE naming exactly one object, which is then the table written: the analyzer always lists the
/// target (an alias resolved to its table only when certain, a CTE as the tables under it) and refuses a write whose
/// target it cannot read. With more than one object the list does not tell the target from the sources (a CTE,
/// UPDATE ... FROM, a subquery). TOP and ONLY before the target are still refused, as defense in depth.</item>
/// </list>
/// Never granted: INSERT (its list mixes the target with the sources of INSERT ... SELECT), MERGE (its branches may
/// update or delete), DDL, SELECT ... INTO, EXEC, procedural blocks and remote objects. These checks only refuse, so a
/// rough text test is safe.
/// </summary>
public sealed partial class GrantScope : IEquatable<GrantScope>
{
    private readonly string _permissions;
    private readonly HashSet<string> _shapes;

    private GrantScope(
        Guid clientId,
        string connectionName,
        string permissions,
        HashSet<string> shapes,
        IReadOnlyList<StatementKind> operations,
        IReadOnlyList<string> objects)
    {
        ClientId = clientId;
        ConnectionName = connectionName;
        _permissions = permissions;
        _shapes = shapes;
        Operations = operations;
        Objects = objects;
    }

    /// <summary>The registered client the grant belongs to.</summary>
    public Guid ClientId { get; }

    /// <summary>Connection the grant applies to.</summary>
    public string ConnectionName { get; }

    /// <summary>Distinct statement kinds, in order of appearance (for display).</summary>
    public IReadOnlyList<StatementKind> Operations { get; }

    /// <summary>Distinct referenced objects, in order of appearance (for display).</summary>
    public IReadOnlyList<string> Objects { get; }

    /// <summary>True when a grant may be created from <paramref name="request"/>.</summary>
    public static bool Supports(ApprovalRequest request) => For(request) is not null;

    /// <summary>The scope of <paramref name="request"/>, or null when it can never be covered by a grant.</summary>
    public static GrantScope? For(ApprovalRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Client.ClientId is not { } clientId || request.Statements.Count == 0)
        {
            return null;
        }

        var shapes = new HashSet<string>(StringComparer.Ordinal);
        var operations = new List<StatementKind>();
        var objects = new List<string>();
        var seenObjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var statement in request.Statements)
        {
            if (!IsGrantable(statement))
            {
                return null;
            }

            shapes.Add(Shape(statement));
            if (!operations.Contains(statement.Kind))
            {
                operations.Add(statement.Kind);
            }

            foreach (var name in statement.ReferencedObjects)
            {
                if (seenObjects.Add(name))
                {
                    objects.Add(name);
                }
            }
        }

        var permissions = string.Join(
            ",",
            request.Permissions.Distinct().Order().Select(permission => permission.ToString()));
        return new GrantScope(clientId, request.ConnectionName, permissions, shapes, operations, objects);
    }

    /// <inheritdoc />
    public bool Equals(GrantScope? other) =>
        other is not null
        && ClientId == other.ClientId
        && string.Equals(ConnectionName, other.ConnectionName, StringComparison.OrdinalIgnoreCase)
        && string.Equals(_permissions, other._permissions, StringComparison.Ordinal)
        && _shapes.SetEquals(other._shapes);

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as GrantScope);

    /// <inheritdoc />
    public override int GetHashCode() =>
        HashCode.Combine(ClientId, StringComparer.OrdinalIgnoreCase.GetHashCode(ConnectionName), _permissions, _shapes.Count);

    private static bool IsGrantable(SqlStatement statement)
    {
        if (statement.UsesRemoteObjects || statement.IsSelectInto)
        {
            return false;
        }

        return statement.Kind switch
        {
            StatementKind.Select => statement.ReferencedObjects.Count > 0,
            StatementKind.Update or StatementKind.Delete =>
                statement.ReferencedObjects.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1
                && !TargetHidingWords().IsMatch(statement.Text),
            _ => false,
        };
    }

    /// <summary>Words that can come before the target of an UPDATE or DELETE (TOP (n), ONLY): refused as defense in depth.</summary>
    [GeneratedRegex(@"\b(TOP|ONLY)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TargetHidingWords();

    /// <summary>Kind, row locking and the sorted, upper-cased objects, each prefixed by its length so names cannot run together.</summary>
    private static string Shape(SqlStatement statement)
    {
        var builder = new StringBuilder();
        builder.Append(statement.Kind.ToString()).Append('|').Append(statement.HasRowLocking ? 'L' : '-').Append('|');
        foreach (var name in statement.ReferencedObjects
            .Select(name => name.ToUpperInvariant())
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal))
        {
            builder.Append(name.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(name);
        }

        return builder.ToString();
    }
}
