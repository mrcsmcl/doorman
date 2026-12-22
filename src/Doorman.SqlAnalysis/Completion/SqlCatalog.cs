using Doorman.Core;

namespace Doorman.SqlAnalysis.Completion;

/// <summary>What a relation of the catalog is.</summary>
public enum SqlRelationKind
{
    Table,
    View,
    Synonym,
}

/// <summary>What a routine of the catalog is.</summary>
public enum SqlRoutineKind
{
    Procedure,
    Function,

    /// <summary>A function that is read like a table (FROM f(...)).</summary>
    TableFunction,

    /// <summary>An Oracle package; its members have <see cref="SqlRoutine.Package"/>.</summary>
    Package,
}

/// <summary>A column: name and type only, never a value.</summary>
public sealed record SqlColumn(string Name, string Type, bool IsKey = false);

/// <summary>A foreign key of a table: its columns and the ones they point at, in the same order.</summary>
public sealed record SqlForeignKey(
    IReadOnlyList<string> Columns, string ReferencedSchema, string ReferencedTable, IReadOnlyList<string> ReferencedColumns);

/// <summary>What is loaded on demand about a table.</summary>
public sealed record SqlTableShape(IReadOnlyList<SqlColumn> Columns, IReadOnlyList<SqlForeignKey> ForeignKeys);

/// <summary>A procedure, function or package. <paramref name="Package"/> is set for the members of a package.</summary>
public sealed record SqlRoutine(string Schema, string Name, SqlRoutineKind Kind, string? Package = null);

/// <summary>A table, view or synonym. Its columns and foreign keys arrive later (<see cref="Shape"/>).</summary>
public sealed class SqlRelation(
    string schema, string name, SqlRelationKind kind, string? targetSchema = null, string? targetName = null)
{
    private volatile SqlTableShape? _shape;

    public string Schema { get; } = schema;

    public string Name { get; } = name;

    public SqlRelationKind Kind { get; } = kind;

    /// <summary>Schema a synonym points at; null for a remote target (and for anything that is not a synonym).</summary>
    public string? TargetSchema { get; } = targetSchema;

    public string? TargetName { get; } = targetName;

    /// <summary>Columns and foreign keys; null until they are loaded.</summary>
    public SqlTableShape? Shape
    {
        get => _shape;
        set => _shape = value;
    }
}

/// <summary>What the catalog can say about a name.</summary>
public enum SqlNameVerdict
{
    /// <summary>It exists.</summary>
    Known,

    /// <summary>It is not there, and the schemas where it could be are completely loaded.</summary>
    Missing,

    /// <summary>Not enough is loaded to tell.</summary>
    Uncertain,
}

/// <summary>
/// The names of one database, as far as they are loaded. Immutable, except for the shapes of its relations, which are filled
/// in as they arrive. Lookups ignore case and prefer the exact spelling: a name that only differs in case is never
/// reported as missing.
/// </summary>
public sealed class SqlCatalog
{
    private readonly Dictionary<string, List<SqlRelation>> _byName;
    private readonly Dictionary<string, int> _path;
    private readonly HashSet<string> _complete;
    private readonly HashSet<string> _schemas;

    /// <param name="path">Schemas where an unqualified name is looked for, in order.</param>
    /// <param name="schemas">Schemas to offer.</param>
    /// <param name="completeSchemas">Schemas whose relations are all in <paramref name="relations"/>.</param>
    public SqlCatalog(
        IEnumerable<string> path,
        IEnumerable<string> schemas,
        IEnumerable<SqlRelation> relations,
        IEnumerable<SqlRoutine> routines,
        IEnumerable<string> completeSchemas)
    {
        Path = path.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        _path = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < Path.Count; i++)
        {
            _path[Path[i]] = i;
        }

        Schemas = schemas.Distinct(StringComparer.Ordinal).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        _schemas = new HashSet<string>(Schemas, StringComparer.OrdinalIgnoreCase);
        _complete = new HashSet<string>(completeSchemas, StringComparer.OrdinalIgnoreCase);

        // Path first, then by name: a completion takes the first ones that match, without sorting again.
        Relations = relations
            .DistinctBy(relation => (relation.Schema, relation.Name))
            .OrderBy(relation => PathIndex(relation.Schema))
            .ThenBy(relation => relation.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        Routines = routines
            .Distinct()
            .OrderBy(routine => PathIndex(routine.Schema))
            .ThenBy(routine => routine.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        _byName = new Dictionary<string, List<SqlRelation>>(StringComparer.OrdinalIgnoreCase);
        foreach (var relation in Relations)
        {
            if (!_byName.TryGetValue(relation.Name, out var same))
            {
                same = new List<SqlRelation>(1);
                _byName[relation.Name] = same;
            }

            same.Add(relation);
        }
    }

    public IReadOnlyList<string> Path { get; }

    public IReadOnlyList<string> Schemas { get; }

    /// <summary>Path schemas first, then by name.</summary>
    public IReadOnlyList<SqlRelation> Relations { get; }

    /// <summary>Path schemas first, then by name.</summary>
    public IReadOnlyList<SqlRoutine> Routines { get; }

    public IReadOnlyCollection<string> CompleteSchemas => _complete;

    /// <summary>True when a name of <paramref name="schema"/> can be written without it.</summary>
    public bool IsInPath(string schema) => _path.ContainsKey(schema);

    public bool HasSchema(string name) => _schemas.Contains(name);

    public bool IsComplete(string schema) => _complete.Contains(schema);

    /// <summary>The relation a name of one part (through the path) or two (schema.name) stands for; null when not found.</summary>
    public SqlRelation? Find(IReadOnlyList<string> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        if (parts.Count is not (1 or 2) || !_byName.TryGetValue(parts[^1], out var same))
        {
            return null;
        }

        SqlRelation? best = null;
        var bestRank = int.MaxValue;
        foreach (var relation in same)
        {
            int rank;
            if (parts.Count == 2)
            {
                if (!string.Equals(relation.Schema, parts[0], StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                rank = string.Equals(relation.Schema, parts[0], StringComparison.Ordinal) ? 0 : 2;
            }
            else if (_path.TryGetValue(relation.Schema, out var index))
            {
                rank = index * 2;
            }
            else
            {
                continue;
            }

            if (!string.Equals(relation.Name, parts[^1], StringComparison.Ordinal))
            {
                rank++;
            }

            if (rank < bestRank)
            {
                best = relation;
                bestRank = rank;
            }
        }

        return best;
    }

    /// <summary>The table or view behind a relation: itself, or the target of a synonym; null when it is not in the catalog.</summary>
    public SqlRelation? Follow(SqlRelation relation)
    {
        ArgumentNullException.ThrowIfNull(relation);
        for (var hops = 0; hops < 4; hops++)
        {
            if (relation.Kind != SqlRelationKind.Synonym)
            {
                return relation;
            }

            if (relation.TargetSchema is null || relation.TargetName is null
                || Find([relation.TargetSchema, relation.TargetName]) is not { } target)
            {
                return null;
            }

            relation = target;
        }

        return null;
    }

    /// <summary>Whether the relation exists, as far as this catalog can tell.</summary>
    public SqlNameVerdict Judge(IReadOnlyList<string> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        if (parts.Count is not (1 or 2))
        {
            return SqlNameVerdict.Uncertain;
        }

        if (Find(parts) is not null)
        {
            return SqlNameVerdict.Known;
        }

        var complete = parts.Count == 2 ? _complete.Contains(parts[0]) : Path.Count > 0 && Path.All(_complete.Contains);
        return complete ? SqlNameVerdict.Missing : SqlNameVerdict.Uncertain;
    }

    private int PathIndex(string schema) => _path.TryGetValue(schema, out var index) ? index : int.MaxValue;
}
