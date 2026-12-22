using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Doorman.Core;
using Doorman.Gateway;

namespace Doorman.Assistant;

/// <summary>The text of a request and what went into it.</summary>
internal sealed record AssistantContext(
    string SystemText, string UserText, IReadOnlyList<string> Tables, IReadOnlyList<string> OmittedTables, bool IncludesSample);

/// <summary>
/// Builds what goes to the model: the SQL, the dialect and the structure (names, types, keys) of the tables, and a
/// masked sample when the owner allows it. Table comments, schemas the owner did not write, the connection's name,
/// address, users and passwords stay out, and so do the tables blocked by the connection's rules.
/// </summary>
internal sealed class AssistantContextBuilder(IVault vault, ISqlAnalyzer analyzer, IDatabaseProviderFactory providers, TimeProvider time)
{
    private const int MaximumTables = 20;
    private const int MaximumColumns = 300;
    private const int MaximumSampleRows = 10;
    private const int MaximumSampleColumns = 30;
    private const int MaximumCellLength = 100;
    private const int MaximumDatabaseText = 20_000;

    /// <summary>Total size of the request, about 50 thousand tokens.</summary>
    private const int MaximumLength = 200_000;

    private const SensitiveValueKind AllValueKinds =
        SensitiveValueKind.Cpf | SensitiveValueKind.Cnpj | SensitiveValueKind.Email | SensitiveValueKind.Phone;

    private static readonly TimeSpan StructureTimeout = TimeSpan.FromSeconds(20);

    /// <param name="assistantKey">Kept out of the text like the passwords.</param>
    public async Task<AssistantContext> BuildAsync(
        AssistantRequest request, ConnectionProfile profile, string? assistantKey, bool samplesAllowed, CancellationToken cancellationToken)
    {
        // A huge text is refused before the analysis and the regular expressions run over it.
        if (request.Sql.Length + (request.Instruction?.Length ?? 0) > MaximumLength)
        {
            throw new AssistantException(AssistantError.TooLarge);
        }

        var password = Decrypt(profile.EncryptedPassword);
        var redactor = new TextRedactor(profile, [password, Decrypt(profile.EncryptedWritePassword), assistantKey]);
        var structure = await DescribeAsync(request, profile, password, cancellationToken).ConfigureAwait(false);

        var marker = Convert.ToHexString(RandomNumberGenerator.GetBytes(6));
        var text = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(request.Instruction))
        {
            text.Append("Request: ").Append(redactor.RedactInstruction(request.Instruction.Trim())).Append("\n\n");
        }

        if (request.CursorPosition is { } cursor)
        {
            var (before, after) = RedactAround(redactor, request.Sql, Math.Clamp(cursor, 0, request.Sql.Length));
            AppendBlock(text, marker, "SQL BEFORE CURSOR", before);
            AppendBlock(text, marker, "SQL AFTER CURSOR", after);
        }
        else if (!string.IsNullOrWhiteSpace(request.Sql))
        {
            AppendBlock(text, marker, "SQL", redactor.RedactSql(request.Sql));
        }

        if (structure.Tables.Count > 0)
        {
            AppendBlock(text, marker, "TABLES", redactor.Redact(structure.Text));
        }

        if (!string.IsNullOrWhiteSpace(request.DatabaseText))
        {
            var databaseText = Cut(request.DatabaseText.Trim(), MaximumDatabaseText);
            databaseText = ContentMasker.MaskText(databaseText, AllValueKinds) ?? databaseText;
            AppendBlock(text, marker, "DATABASE OUTPUT", redactor.RedactDatabaseText(databaseText));
        }

        // The masks need a readable SQL: a sample that may come from a blocked table does not go.
        var includesSample = samplesAllowed && structure.SampleAllowed && request.Sample is { Columns.Count: > 0, Rows.Count: > 0 };
        if (includesSample)
        {
            AppendBlock(text, marker, "RESULT SAMPLE", redactor.RedactDatabaseText(FormatSample(request.Sample!, profile.Rules)));
        }

        var systemText = AssistantPrompts.SystemText(request.Task, profile.Kind, marker);
        var userText = text.ToString().TrimEnd();
        return userText.Length + systemText.Length > MaximumLength
            ? throw new AssistantException(AssistantError.TooLarge)
            : new AssistantContext(systemText, userText, structure.Tables, structure.Omitted, includesSample);
    }

    /// <summary>With the cursor inside something that must be removed, neither half would match: the cursor moves to the end.</summary>
    private static (string Before, string After) RedactAround(TextRedactor redactor, string sql, int cursor)
    {
        var whole = redactor.RedactSql(sql);
        var before = redactor.RedactSql(sql[..cursor]);
        var after = redactor.RedactSql(sql[cursor..]);
        return before + after == whole ? (before, after) : (whole, "");
    }

    private static void AppendBlock(StringBuilder text, string marker, string name, string content) =>
        text.Append("<<<").Append(marker).Append(' ').Append(name).Append(">>>\n")
            .Append(content).Append("\n<<<").Append(marker).Append(" END>>>\n\n");

    private async Task<Structure> DescribeAsync(
        AssistantRequest request, ConnectionProfile profile, string? password, CancellationToken cancellationToken)
    {
        var analysis = string.IsNullOrWhiteSpace(request.Sql) ? new Core.SqlAnalysis() : analyzer.Analyze(request.Sql, profile.Kind);
        var fromSql = analysis.Statements.SelectMany(statement => statement.ReferencedObjects).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var names = fromSql.Concat(request.Tables).Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var text = new StringBuilder();
        var described = new List<string>();
        var omitted = new List<string>();
        var hasRules = profile.Rules.BlockedTables.Count > 0 || profile.Rules.AllowedSchemas.Count > 0;
        var sampleAllowed = analysis.IsValid && analysis.Statements.Count > 0;
        if (names.Count == 0)
        {
            return new Structure("", described, omitted, sampleAllowed);
        }

        var provider = providers.Get(profile.Kind);
        var reader = ConnectionCredentials.ForReads(profile);
        using var timeout = new CancellationTokenSource(StructureTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        foreach (var name in names)
        {
            var isBlocked = ObjectRules.Check(profile.Rules, name) is not null;
            var table = isBlocked || described.Count >= MaximumTables
                ? null
                : await TryDescribeAsync(provider, reader, password, name, linked.Token, cancellationToken).ConfigureAwait(false);

            // A name without a schema only meets the schema rules once the database tells where the table lives.
            if (table is not null && ObjectRules.Check(profile.Rules, $"{table.Schema}.{table.Name}") is not null)
            {
                isBlocked = true;
                table = null;
            }

            if (table is null)
            {
                omitted.Add(name);
                sampleAllowed &= !(isBlocked || hasRules) || !fromSql.Contains(name);
                continue;
            }

            described.Add(name);
            AppendTable(text, fromSql.Contains(name) ? name : WithoutOwnSchema(name, "", profile), table, profile);
        }

        return new Structure(text.ToString().TrimEnd(), described, omitted, sampleAllowed);
    }

    /// <summary>Null when the table does not exist or cannot be read: the request goes on without it.</summary>
    private static async Task<TableDescription?> TryDescribeAsync(
        IDatabaseProvider provider, ConnectionProfile profile, string? password, string name,
        CancellationToken token, CancellationToken callerToken)
    {
        if (token.IsCancellationRequested && !callerToken.IsCancellationRequested)
        {
            return null;
        }

        try
        {
            return await provider.DescribeTableAsync(profile, password, name, token).ConfigureAwait(false);
        }
        catch (Exception) when (!callerToken.IsCancellationRequested)
        {
            // Database errors, and this method's own timeout. The message can name the server, so it goes nowhere.
            return null;
        }
    }

    private static void AppendTable(StringBuilder text, string label, TableDescription table, ConnectionProfile profile)
    {
        text.Append(OneLine(table.Type)).Append(' ').Append(OneLine(label)).Append('\n');
        foreach (var column in table.Columns.Take(MaximumColumns))
        {
            text.Append("  ").Append(OneLine(column.Name)).Append(' ').Append(TypeName(column));
            if (!column.IsNullable)
            {
                text.Append(" NOT NULL");
            }

            text.Append('\n');
        }

        if (table.Columns.Count > MaximumColumns)
        {
            text.Append(CultureInfo.InvariantCulture, $"  ({table.Columns.Count - MaximumColumns} more columns)\n");
        }

        if (table.PrimaryKey.Count > 0)
        {
            text.Append("  PRIMARY KEY (").Append(Names(table.PrimaryKey)).Append(")\n");
        }

        foreach (var key in table.ForeignKeys)
        {
            if (ObjectRules.Check(profile.Rules, key.ReferencedTable) is not null)
            {
                continue;
            }

            text.Append("  FOREIGN KEY (").Append(Names(key.Columns)).Append(") REFERENCES ")
                .Append(OneLine(WithoutOwnSchema(key.ReferencedTable, table.Schema, profile)))
                .Append(" (").Append(Names(key.ReferencedColumns)).Append(")\n");
        }
    }

    /// <summary>The schema is often the user of the connection: it is shown only when it is another one.</summary>
    private static string WithoutOwnSchema(string name, string schema, ConnectionProfile profile)
    {
        var dot = name.IndexOf('.');
        if (dot <= 0)
        {
            return name;
        }

        var prefix = name[..dot];
        return Same(prefix, schema) || Same(prefix, profile.Username) || Same(prefix, profile.WriteUsername) ? name[(dot + 1)..] : name;

        static bool Same(string a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    private static string TypeName(ColumnDescription column)
    {
        var name = OneLine(column.DataType);
        if (name.Contains('('))
        {
            return name;
        }

        var size = column switch
        {
            { Precision: { } precision, Scale: { } scale and > 0 } => string.Create(CultureInfo.InvariantCulture, $"({precision},{scale})"),
            { Precision: { } precision and > 0 } => string.Create(CultureInfo.InvariantCulture, $"({precision})"),
            { Length: { } length and > 0 } => string.Create(CultureInfo.InvariantCulture, $"({length})"),
            _ => "",
        };
        return name + size;
    }

    /// <summary>
    /// Masks again whatever the screen shows revealed, with the connection's patterns plus the default ones and every
    /// kind of sensitive value.
    /// </summary>
    private static string FormatSample(QueryResult sample, ConnectionRules rules)
    {
        var patterns = rules.MaskedColumnPatterns.Union(ConnectionRules.DefaultMaskedColumnPatterns, StringComparer.OrdinalIgnoreCase).ToList();
        var masked = ColumnMasker.Apply(sample with { Rows = sample.Rows.Take(MaximumSampleRows).ToList() }, patterns, AllValueKinds);
        var text = new StringBuilder();
        text.AppendJoin(" | ", masked.Columns.Take(MaximumSampleColumns).Select(column => OneLine(column.Name)));
        foreach (var row in masked.Rows)
        {
            text.Append('\n').AppendJoin(" | ", row.Take(MaximumSampleColumns).Select(Cell));
        }

        return text.ToString();
    }

    private static string Cell(object? value) => value switch
    {
        null or DBNull => "NULL",
        byte[] => "(binary)",
        _ => Cut(OneLine(Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""), MaximumCellLength),
    };

    private static string Names(IEnumerable<string> names) => string.Join(", ", names.Select(OneLine));

    private static string OneLine(string text) =>
        text.Any(char.IsControl) ? string.Concat(text.Select(c => char.IsControl(c) ? ' ' : c)) : text;

    private static string Cut(string text, int length) => text.Length <= length ? text : text[..length] + "...";

    private string? Decrypt(byte[]? encrypted)
    {
        if (encrypted is null)
        {
            return null;
        }

        try
        {
            return vault.Decrypt(encrypted);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private sealed record Structure(string Text, IReadOnlyList<string> Tables, IReadOnlyList<string> Omitted, bool SampleAllowed);
}
