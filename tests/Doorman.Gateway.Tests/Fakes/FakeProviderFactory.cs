namespace Doorman.Gateway.Tests.Fakes;

using Doorman.Core;

/// <summary>Returns one fake provider for every engine.</summary>
internal sealed class FakeProviderFactory(IDatabaseProvider provider) : IDatabaseProviderFactory
{
    public IReadOnlyCollection<DatabaseKind> SupportedKinds { get; } = [DatabaseKind.Oracle, DatabaseKind.SqlServer];

    public IDatabaseProvider Get(DatabaseKind kind) => provider;
}
