namespace Doorman.Gateway;

using Doorman.Core;

// find_columns and get_source: same path as list_tables and describe_table (docs/PLAN.md section 8).
public sealed partial class QueryGateway
{
    /// <summary>MCP tool name for find_columns.</summary>
    internal const string FindColumnsTool = "find_columns";

    /// <summary>MCP tool name for get_source.</summary>
    internal const string GetSourceTool = "get_source";

    /// <summary>Maximum columns returned by find_columns.</summary>
    internal const int MaxFoundColumns = 200;

    /// <summary>Minimum length of a find_columns pattern, not counting the '%' wildcards.</summary>
    internal const int MinColumnPatternLength = 3;

    /// <summary>Maximum source lines returned by one get_source call.</summary>
    internal const int MaxSourceLinesPerCall = 400;

    /// <summary>
    /// Matches asked from the provider by find_columns. Larger than the result limit because schema and table rules
    /// remove matches after the query, and blocked ones must not take the place of visible ones.
    /// </summary>
    private const int ColumnSearchFetchLimit = 1000;

    /// <inheritdoc />
    public Task<GatewayResult<IReadOnlyList<ColumnMatch>>> FindColumnsAsync(
        ClientContext client, string connection, string pattern, string? schema, CancellationToken cancellationToken) =>
        RunToolAsync<IReadOnlyList<ColumnMatch>>(FindColumnsTool, client, cancellationToken, async trace =>
        {
            var denial = CheckConnection(trace, client, connection, out var profile);
            if (denial is not null || profile is null)
            {
                return Fail<IReadOnlyList<ColumnMatch>>(trace, denial ?? InternalFailure());
            }

            if (!IsSearchablePattern(pattern))
            {
                return Fail<IReadOnlyList<ColumnMatch>>(trace, new Denial(
                    RequestOutcome.Blocked,
                    BlockReason.ParseError,
                    GatewayMessages.ColumnPatternTooShort(MinColumnPatternLength)));
            }

            var reader = ConnectionCredentials.ForReads(profile);
            var password = DecryptPassword(reader);
            var provider = _providers.Get(profile.Kind);
            var (matches, failure) = await RunMetadataAsync(
                profile,
                ct => provider.FindColumnsAsync(reader, password, pattern.Trim(), schema, ColumnSearchFetchLimit, ct),
                cancellationToken).ConfigureAwait(false);
            if (failure is not null)
            {
                return Fail<IReadOnlyList<ColumnMatch>>(trace, failure);
            }

            var visible = (matches ?? Array.Empty<ColumnMatch>())
                .Where(match => ObjectRules.Check(profile.Rules, QualifiedName(match.Schema, match.Table)) is null)
                .Take(MaxFoundColumns)
                .ToArray();

            return Succeed<IReadOnlyList<ColumnMatch>>(trace, visible, visible.Length, null);
        });

    /// <inheritdoc />
    public Task<GatewayResult<ObjectSource>> GetSourceAsync(
        ClientContext client, string connection, string objectName, int startLine, int maxLines,
        CancellationToken cancellationToken) =>
        RunToolAsync<ObjectSource>(GetSourceTool, client, cancellationToken, async trace =>
        {
            var denial = CheckConnection(trace, client, connection, out var profile);
            if (denial is not null || profile is null)
            {
                return Fail<ObjectSource>(trace, denial ?? InternalFailure());
            }

            if (string.IsNullOrWhiteSpace(objectName))
            {
                return Fail<ObjectSource>(trace, new Denial(
                    RequestOutcome.Blocked, BlockReason.ParseError, GatewayMessages.ObjectNameRequired));
            }

            var preCheck = ObjectRules.CheckBeforeLookup(profile.Rules, objectName);
            if (preCheck is not null)
            {
                return Fail<ObjectSource>(trace, BlockedObjectDenial(profile.Name, objectName, preCheck.Value, objectName));
            }

            var reader = ConnectionCredentials.ForReads(profile);
            var password = DecryptPassword(reader);
            var provider = _providers.Get(profile.Kind);
            var (source, failure) = await RunMetadataAsync(
                profile,
                ct => provider.GetSourceAsync(reader, password, objectName, ct),
                cancellationToken).ConfigureAwait(false);
            if (failure is not null)
            {
                return Fail<ObjectSource>(trace, failure);
            }

            if (source is null)
            {
                return Fail<ObjectSource>(trace, new Denial(
                    RequestOutcome.Failed, BlockReason.DatabaseError, GatewayMessages.ObjectNotFound(objectName)));
            }

            // The name written by the AI may omit the schema; the check uses the schema the database returned.
            var resolvedName = QualifiedName(source.Schema, source.Name);
            var postCheck = ObjectRules.Check(profile.Rules, resolvedName);
            if (postCheck is not null)
            {
                return Fail<ObjectSource>(trace, BlockedObjectDenial(profile.Name, resolvedName, postCheck.Value, resolvedName));
            }

            var first = Math.Max(1, startLine);
            var count = Math.Clamp(maxLines, 1, MaxSourceLinesPerCall);
            var page = source.Lines.Skip(first - 1).Take(count).ToArray();
            var sliced = source with { Lines = page, StartLine = first, TotalLines = source.Lines.Count };

            return Succeed(trace, sliced, page.Length, null);
        });

    /// <summary>True when the pattern has at least <see cref="MinColumnPatternLength"/> characters besides '%'.</summary>
    private static bool IsSearchablePattern(string? pattern) =>
        pattern is not null && pattern.Count(c => c != '%' && !char.IsWhiteSpace(c)) >= MinColumnPatternLength;
}