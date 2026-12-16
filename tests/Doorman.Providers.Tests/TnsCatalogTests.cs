using Doorman.Core;

namespace Doorman.Providers.Tests;

public sealed class TnsCatalogTests : IDisposable
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "fixtures", "tnsnames", name);

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "doorman-tnscat-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        TnsCatalog.RootOverride = null;
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    [Fact]
    public void Multi_alias_file_lists_every_alias_with_host_port_and_service()
    {
        var result = TnsCatalog.ReadFolders([Fixture("multi")]);

        Assert.Equal(["VENDAS_DEV", "ESTOQUE_HML", "ESTOQUE_ALT", "CLIENTES.WORLD"], result.Entries.Select(e => e.Alias));
        var vendas = result.Entries[0];
        Assert.Equal("db1.local", vendas.Host);
        Assert.Equal(1521, vendas.Port);
        Assert.Equal("vendas", vendas.Service);
        Assert.False(vendas.ServiceIsSid);
        Assert.Equal(
            "(DESCRIPTION=(ADDRESS=(PROTOCOL=TCP)(HOST=db1.local)(PORT=1521))(CONNECT_DATA=(SERVER=DEDICATED)(SERVICE_NAME=vendas)))",
            vendas.Descriptor);
        Assert.Equal(0, result.SkippedEntries);
    }

    [Fact]
    public void Sid_is_used_when_there_is_no_service_name_and_aliases_share_the_descriptor()
    {
        var entries = TnsCatalog.ReadFolders([Fixture("multi")]).Entries;

        var estoque = entries.Single(e => e.Alias == "ESTOQUE_ALT");
        Assert.Equal("estq", estoque.Service);
        Assert.True(estoque.ServiceIsSid);
        Assert.Equal(1522, estoque.Port);
        Assert.Equal(entries.Single(e => e.Alias == "ESTOQUE_HML").Descriptor, estoque.Descriptor);
    }

    [Fact]
    public void Several_addresses_show_the_first_and_count_the_others()
    {
        var clientes = TnsCatalog.ReadFolders([Fixture("multi")]).Entries.Single(e => e.Alias == "CLIENTES.WORLD");

        Assert.Equal("rac1.local:1521", clientes.HostAndPort);
        Assert.Equal(3, clientes.AddressCount);
        Assert.Equal(2, clientes.ExtraAddresses);
    }

    [Fact]
    public void Comments_are_ignored()
    {
        var entries = TnsCatalog.ReadFolders([Fixture("multi")]).Entries;

        Assert.DoesNotContain(entries, e => e.Alias == "COMENTADO");
        Assert.DoesNotContain(entries, e => e.Host == "hidden.local");
    }

    [Fact]
    public void Ifile_is_followed_relative_to_the_file_that_includes_it()
    {
        var result = TnsCatalog.ReadFolders([Fixture("ifile")]);

        Assert.Equal(["LOCAL_A", "INCLUDED_C", "LOCAL_B"], result.Entries.Select(e => e.Alias));
        Assert.All(result.Entries, e => Assert.Equal(Fixture("ifile"), e.Folder));
        Assert.Equal(2, result.Files.Count);
    }

    [Fact]
    public void Ifile_cycles_stop()
    {
        var result = TnsCatalog.ReadFolders([Fixture("cycle")]);

        Assert.Equal(["CYCLE_A", "CYCLE_B"], result.Entries.Select(e => e.Alias));
    }

    [Fact]
    public void Ifile_depth_is_limited()
    {
        Directory.CreateDirectory(_temp);
        for (var i = 0; i <= 8; i++)
        {
            var next = i < 8 ? $"IFILE = f{i + 1}.ora\n" : "";
            File.WriteAllText(
                Path.Combine(_temp, i == 0 ? "tnsnames.ora" : $"f{i}.ora"),
                $"L{i} = (DESCRIPTION=(ADDRESS=(HOST=h)(PORT=1))(CONNECT_DATA=(SERVICE_NAME=s)))\n{next}");
        }

        var aliases = TnsCatalog.ReadFolders([_temp]).Entries.Select(e => e.Alias).ToList();

        Assert.Contains("L0", aliases);
        Assert.Contains("L5", aliases);
        Assert.DoesNotContain("L6", aliases);
    }

    [Fact]
    public void Broken_entry_is_skipped_and_the_rest_is_kept()
    {
        var result = TnsCatalog.ReadFolders([Fixture("broken")]);

        Assert.Equal(["BEFORE_OK", "AFTER_OK"], result.Entries.Select(e => e.Alias));
        Assert.True(result.SkippedEntries >= 2);
    }

    [Fact]
    public void Missing_folder_and_unreadable_content_do_not_throw()
    {
        Directory.CreateDirectory(_temp);
        File.WriteAllText(Path.Combine(_temp, "tnsnames.ora"), "((((=)))\n= = =\n)");

        var result = TnsCatalog.ReadFolders([Path.Combine(_temp, "nope"), _temp]);

        Assert.Empty(result.Entries);
    }

    [Fact]
    public void Find_matches_exact_then_domain_and_reads_the_files_again()
    {
        var folders = new[] { Fixture("multi") };

        Assert.Equal("CLIENTES.WORLD", TnsCatalog.Find("clientes", folders)?.Alias);
        Assert.Equal("VENDAS_DEV", TnsCatalog.Find("vendas_dev", folders)?.Alias);
        Assert.Null(TnsCatalog.Find("NOPE", folders));
    }

    [Fact]
    public void Root_override_replaces_the_searched_folders_and_includes_sub_folders()
    {
        TnsCatalog.RootOverride = Path.GetDirectoryName(Fixture("multi"));

        var folders = TnsLocator.CandidateFolders().ToList();

        Assert.Contains(Fixture("multi"), folders);
        Assert.All(folders, f => Assert.StartsWith(TnsCatalog.RootOverride!, f));
        Assert.Contains("VENDAS_DEV", TnsCatalog.ReadAll().Entries.Select(e => e.Alias));
        Assert.Equal(Fixture("multi"), TnsLocator.FindFolder("VENDAS_DEV", folders));
    }

    [Fact]
    public void Descriptor_is_normalized_to_one_line()
    {
        var text = "(DESCRIPTION =\n (ADDRESS = (PROTOCOL = TCP)(HOST = h)(PORT = 1521))\n (CONNECT_DATA = (SERVICE_NAME = s)))";

        Assert.Equal(
            "(DESCRIPTION=(ADDRESS=(PROTOCOL=TCP)(HOST=h)(PORT=1521))(CONNECT_DATA=(SERVICE_NAME=s)))",
            TnsCatalog.NormalizeDescriptor(text));
        Assert.Null(TnsCatalog.NormalizeDescriptor("(DESCRIPTION=(ADDRESS="));
        Assert.Null(TnsCatalog.NormalizeDescriptor("host:1521/svc"));
    }

    [Fact]
    public void Import_marks_the_aliases_already_registered_by_data_source_or_tns_alias()
    {
        var entries = TnsCatalog.ReadFolders([Fixture("multi")]).Entries;
        var vendas = entries.Single(e => e.Alias == "VENDAS_DEV");
        var estoque = entries.Single(e => e.Alias == "ESTOQUE_HML");
        var clientes = entries.Single(e => e.Alias == "CLIENTES.WORLD");
        ConnectionProfile Profile(string name, string source, string? alias = null) =>
            new() { Name = name, Kind = DatabaseKind.Oracle, DataSource = source, TnsAlias = alias };
        var existing = new[]
        {
            Profile("a", "vendas_dev"),
            Profile("b", estoque.Descriptor.Replace("=", " = ")),
            Profile("c", "something", "CLIENTES.WORLD"),
        };

        var plan = TnsImport.Plan(entries, existing);

        Assert.True(plan.Single(c => c.Entry == vendas).AlreadyRegistered);
        Assert.True(plan.Single(c => c.Entry == estoque).AlreadyRegistered);
        Assert.True(plan.Single(c => c.Entry == clientes).AlreadyRegistered);
        Assert.True(plan.Single(c => c.Entry.Alias == "ESTOQUE_ALT").AlreadyRegistered); // same descriptor
        var others = TnsCatalog.ReadFolders([Fixture("ifile")]).Entries;
        Assert.All(TnsImport.Plan(others, existing), c => Assert.False(c.AlreadyRegistered));
    }

    [Fact]
    public void Import_creates_disabled_oracle_connections_without_password_and_never_duplicates_names()
    {
        var entry = TnsCatalog.ReadFolders([Fixture("multi")]).Entries[0];
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "VENDAS_DEV", "VENDAS_DEV (2)" };

        var alias = TnsImport.CreateProfile(entry, EnvironmentKind.Production, false, taken.Contains, DateTimeOffset.UnixEpoch);
        var full = TnsImport.CreateProfile(entry, EnvironmentKind.Development, true, _ => false, DateTimeOffset.UnixEpoch);

        Assert.Equal("VENDAS_DEV (3)", alias.Name);
        Assert.Equal("VENDAS_DEV", alias.DataSource);
        Assert.Null(alias.TnsAlias);
        Assert.False(alias.IsEnabled);
        Assert.Null(alias.EncryptedPassword);
        Assert.Null(alias.Username);
        Assert.Equal(DatabaseKind.Oracle, alias.Kind);
        Assert.True(alias.Rules.RequireApprovalForReads);
        Assert.Equal(entry.Descriptor, full.DataSource);
        Assert.Equal("VENDAS_DEV", full.TnsAlias);
        Assert.Equal(EnvironmentKind.Development, full.Environment);
    }

    [Fact]
    public void Full_address_update_and_return_follow_the_file()
    {
        Directory.CreateDirectory(_temp);
        var file = Path.Combine(_temp, "tnsnames.ora");
        File.WriteAllText(file, "APP = (DESCRIPTION=(ADDRESS=(PROTOCOL=TCP)(HOST=old)(PORT=1521))(CONNECT_DATA=(SERVICE_NAME=s)))");

        var saved = TnsCatalog.Find("APP", [_temp])!;
        File.WriteAllText(file, "APP = (DESCRIPTION=(ADDRESS=(PROTOCOL=TCP)(HOST=new)(PORT=1521))(CONNECT_DATA=(SERVICE_NAME=s)))");
        var refreshed = TnsCatalog.Find(saved.Alias, [_temp])!;

        Assert.Equal("old", saved.Host);
        Assert.Equal("new", refreshed.Host);
        Assert.NotEqual(saved.Descriptor, refreshed.Descriptor);
    }
}
