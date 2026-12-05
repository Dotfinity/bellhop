using Microsoft.Extensions.Options;

namespace Bellhop.Sqlite.Tests.Schema;

/// <summary>
/// The prefix SQLite's tables carry in place of the PostgreSQL store's schema (<see cref="SqliteStoreOptions.TablePrefix"/>):
/// checked when the store is created, before the file is touched.
/// </summary>
public sealed class TablePrefixTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "TECH-46")]
    [InlineData("")]
    [InlineData("sqlite")]
    [InlineData("sqlite_x")]
    [InlineData("sqlite_")]
    [InlineData("Bellhop")]
    [InlineData("bellHop")]
    [InlineData("bell-hop")]
    [InlineData("bell hop")]
    [InlineData("1bellhop")]
    [InlineData("bellhop\"; DROP TABLE x; --")]
    [InlineData("bellhöp")]
    [InlineData("a234567890123456789012345678901234567890123456789012345678901234")]
    public async Task InvalidPrefix_StoreCreation_ThrowsOptionsValidationExceptionNamingTheOption_AndCreatesNoFile(string prefix)
    {
        await using var db = SqliteTestDatabase.Create();

        var refusal = FluentActions.Invoking(() => db.CreateStore(o => o.TablePrefix = prefix))
            .Should().Throw<OptionsValidationException>().Which;

        refusal.OptionsType.Should().Be<SqliteStoreOptions>();
        refusal.Message.Should().StartWith($"SqliteStoreOptions.TablePrefix is \"{prefix}\"; it must be 1 to 63 lowercase letters")
            .And.Contain("not be sqlite or start with sqlite_")
            .And.Contain("Set it in UseSqlite");
        File.Exists(db.FilePath).Should().BeFalse("nothing is opened with a prefix that is not valid");
    }

    [Fact]
    [Trait("Req", "TECH-46")]
    public async Task NullPrefix_StoreCreation_ThrowsOptionsValidationExceptionNamingTheOption()
    {
        await using var db = SqliteTestDatabase.Create();

        FluentActions.Invoking(() => db.CreateStore(o => o.TablePrefix = null!))
            .Should().Throw<OptionsValidationException>()
            .Which.Message.Should().StartWith("SqliteStoreOptions.TablePrefix is null;");
    }

    [Fact]
    [Trait("Req", "TECH-46")]
    public void DefaultPrefix_IsBellhop() =>
        new SqliteStoreOptions().TablePrefix.Should().Be("bellhop");

    [Theory]
    [Trait("Req", "TECH-46")]
    [InlineData("a")]
    [InlineData("_private")]
    [InlineData("orders_jobs")]
    [InlineData("sqlitex")]
    [InlineData("my_sqlite")]
    [InlineData("table")]
    [InlineData("j0bs_2")]
    [InlineData("a23456789012345678901234567890123456789012345678901234567890123")]
    public async Task ValidPrefix_Migrates_EveryTableAndIndexUnderThatPrefix(string prefix)
    {
        await using var db = SqliteTestDatabase.Create();
        var store = db.CreateStore(o => o.TablePrefix = prefix);

        var applied = await store.MigrateAsync(Ct);

        applied.Select(m => m.Version).Should().Equal(1, 2, 3, 4, 5);
        (await store.GetSchemaAsync(Ct)).StoredVersion.Should().Be(5);
        var names = await db.ObjectNamesAsync();
        names.Should().NotBeEmpty().And.OnlyContain(n => n.StartsWith(prefix + "_", StringComparison.Ordinal));
        names.Should().Contain($"{prefix}_jobs");
    }
}
