using System.Collections.Frozen;
using System.Data;
using System.Data.Common;
using Bellhop.Jobs;
using Bellhop.Notifications;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The row mappers the SQL stores share: each reads its columns at the ordinals the stores' SQL lists them at, and
/// reads the columns whose types differ between databases through the store's dialect.
/// </summary>
public sealed class StoreRowsTests
{
    private static readonly DateTimeOffset _at = new(2026, 12, 13, 9, 30, 0, TimeSpan.Zero);

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "TECH-40")]
    [Trait("Req", "TECH-42")]
    public void ReadJob_ReadsEveryColumnFromTheFirstOne_SkippingTheTwoItDoesNotMap()
    {
        // A leading column the mapper must skip, then the 31 job columns and the progress after them.
        object?[] row =
        [
            "ignored", 42L, "send-receipt", "emails", 5, (int)JobState.Processing, "{}", _at, _at.AddMinutes(1), null, 2, 7,
            new long[] { 10, 20 }, 300L, "node-a", _at.AddMinutes(5), "0000000000000000001", "00-trace", "state",
            new Dictionary<string, string> { ["region"] = "eu" }, true, "not mapped", "key-1", "not mapped",
            (int)ContinuationCondition.OnSuccess, "tenant-7", null, true, 3L, new[] { "vip" }, "order-17",
            0.5, "halfway", 2, _at.AddMinutes(2),
        ];

        var job = Read(row, static reader => StoreRows.ReadJob<TestRows>(reader, 1));

        job.Should().BeEquivalentTo(new
        {
            Id = new JobId("0000000000000000042"),
            Name = "send-receipt",
            Queue = "emails",
            Priority = 5,
            State = JobState.Processing,
            Payload = "{}",
            CreatedAt = _at,
            ScheduledAt = (DateTimeOffset?)_at.AddMinutes(1),
            RetryAt = (DateTimeOffset?)null,
            Attempt = 2,
            MaxAttempts = 7,
            RetryDelays = new[] { TimeSpan.FromTicks(10), TimeSpan.FromTicks(20) },
            Timeout = TimeSpan.FromTicks(300),
            LeaseOwner = "node-a",
            LeaseExpiresAt = (DateTimeOffset?)_at.AddMinutes(5),
            ParentId = (JobId?)new JobId("0000000000000000001"),
            TraceParent = "00-trace",
            TraceState = "state",
            CancellationRequested = true,
            UniqueKey = "key-1",
            ContinuationCondition = (ContinuationCondition?)ContinuationCondition.OnSuccess,
            ConcurrencyKey = "tenant-7",
            RateLimitKey = (string?)null,
            IsLongRunning = true,
            BatchId = "0000000000000000003",
            CorrelationId = "order-17",
        });
        job.Tags.Should().Equal("vip");
        job.Parameters.Should().BeEquivalentTo(new Dictionary<string, string> { ["region"] = "eu" });
        job.Progress.Should().BeEquivalentTo(new JobProgress { Fraction = 0.5, Message = "halfway", Attempt = 2, ReportedAt = _at.AddMinutes(2) });
    }

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "TECH-40")]
    [Trait("Req", "TECH-42")]
    public void AJobWithNoParametersTagsOrProgress_ReadsTheSharedEmptyOnes()
    {
        object?[] row =
        [
            42L, "send-receipt", "emails", 0, (int)JobState.Enqueued, "{}", _at, null, null, 0, 1, Array.Empty<long>(), 300L,
            null, null, null, null, null, new Dictionary<string, string>(), false, null, null, null, null, null, null, false,
            null, Array.Empty<string>(), null, null, null, null, null,
        ];

        var job = Read(row, static reader => StoreRows.ReadJob<TestRows>(reader, 0));

        job.Parameters.Should().BeSameAs(JobParameters.None);
        job.Tags.Should().BeSameAs(JobTags.None);
        job.BatchId.Should().BeNull();
        job.Progress.Should().BeNull();
        job.ContinuationCondition.Should().BeNull();
    }

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "TECH-40")]
    [Trait("Req", "TECH-42")]
    public void ReadLogLine_PairsThePropertyKeysWithTheirValues_AndReadsTheLevelAsASmallint()
    {
        object?[] row =
        [
            1L, 42L, 3, _at, (short)LogLevel.Warning, "Billing", "Charged", new[] { "amount", "note" }, new[] { "12", null }, null,
        ];

        var line = Read(row, StoreRows.ReadLogLine<TestRows>);

        line.Should().BeEquivalentTo(new
        {
            Attempt = 3,
            At = _at,
            Level = LogLevel.Warning,
            Category = "Billing",
            Message = "Charged",
            Exception = (string?)null,
        });
        line.Properties.Should().Equal(new KeyValuePair<string, string?>("amount", "12"), new KeyValuePair<string, string?>("note", null));
    }

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "TECH-40")]
    [Trait("Req", "TECH-42")]
    public void ReadDelivery_ReadsADigestOnlyForADigestDelivery()
    {
        object?[] digest =
        [
            7L, "dead-letters", "billing", (int)NotificationDeliveryState.Sent, false, true, 1, _at, _at, "node-a", _at, null,
            false, 4, 2, new[] { "billing", "emails" },
        ];
        object?[] single = [.. digest[..5], false, .. digest[6..]];

        Read(digest, StoreRows.ReadDelivery<TestRows>).Digest.Should().BeEquivalentTo(
            new NotificationDigest { SuppressedDeliveries = 4, SuppressedSubjects = 2, Subjects = ["billing", "emails"] });
        Read(single, StoreRows.ReadDelivery<TestRows>).Digest.Should().BeNull();
    }

    private static T Read<T>(object?[] row, Func<DbDataReader, T> read)
    {
        using var table = new DataTable();
        foreach (var value in row)
        {
            table.Columns.Add(new DataColumn { DataType = value?.GetType() ?? typeof(string), AllowDBNull = true });
        }

        table.Rows.Add(Array.ConvertAll(row, static value => value ?? DBNull.Value));
        using var reader = table.CreateDataReader();
        reader.Read().Should().BeTrue();
        return read(reader);
    }

    /// <summary>A dialect that keeps every column as its .NET value, as a <see cref="DataTable"/> holds it.</summary>
    private readonly struct TestRows : IStoreRows
    {
        public static DateTimeOffset Time(DbDataReader reader, int ordinal) => reader.GetFieldValue<DateTimeOffset>(ordinal);

        public static TimeSpan[] Ticks(DbDataReader reader, int ordinal) =>
            Array.ConvertAll(reader.GetFieldValue<long[]>(ordinal), TimeSpan.FromTicks);

        public static string[] Strings(DbDataReader reader, int ordinal) => reader.GetFieldValue<string[]>(ordinal);

        public static string?[] NullableStrings(DbDataReader reader, int ordinal) => reader.GetFieldValue<string?[]>(ordinal);

        public static FrozenDictionary<string, string> Map(DbDataReader reader, int ordinal) =>
            reader.GetFieldValue<Dictionary<string, string>>(ordinal).ToFrozenDictionary(StringComparer.Ordinal);
    }
}
