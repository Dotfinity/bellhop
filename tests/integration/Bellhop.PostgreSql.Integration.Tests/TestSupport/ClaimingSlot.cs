using Bellhop.PostgreSql.Storage;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>One worker slot: its node's id, its own store, and a random only it uses.</summary>
internal sealed record ClaimingSlot(string Node, PostgreSqlJobStore Store, Random Random);
