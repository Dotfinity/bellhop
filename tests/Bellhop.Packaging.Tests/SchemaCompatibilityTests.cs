namespace Bellhop.Packaging.Tests;

/// <summary>
/// The schema diff's rule over literal snapshot lines: within a major version the build's schema may add objects and
/// widen them, and every drop, narrowing or change of the baseline's objects is reported by name.
/// </summary>
public sealed class SchemaCompatibilityTests
{
    private static readonly string[] Baseline =
    [
        "table jobs",
        "column jobs.id | bigint | not null | no default | identity always",
        "column jobs.name | character varying(200) | not null | no default",
        "column jobs.queue | nvarchar(100) | not null | default ('default')",
        "column jobs.priority | integer | not null | default 0",
        "column jobs.parent_id | text | null | no default",
        "column jobs.payload | nvarchar(max) | not null | no default",
        "column jobs.amount | numeric(10,2) | null | no default",
        "column jobs.created_at | datetime2(3) | not null | no default",
        "index jobs.jobs_pkey | unique | id | using btree",
        "index jobs.jobs_unique_key | unique | name | using btree where (parent_id IS NOT NULL)",
        "index jobs.jobs_enqueued | non-unique | queue, priority DESC | using btree",
        "constraint jobs.jobs_priority_check | priority | CHECK ((priority >= 0))",
        "sequence enqueue_order | bigint start 1 min 1 max 9223372036854775807 increment 1 cycle false",
        "version 3",
    ];

    [Fact]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-127")]
    public void TheSameSchema_IsCompatible() =>
        SchemaCompatibility.Violations(Baseline, Baseline).Should().BeEmpty();

    [Theory]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-127")]
    [InlineData("an added table with its own columns, index and constraint",
        "", "table tags\ncolumn tags.job_id | bigint | not null | no default\ncolumn tags.tag | text | not null | no default\nindex tags.tags_pkey | unique | job_id, tag | using btree\nconstraint tags.tags_job_fkey | job_id | FOREIGN KEY (job_id) REFERENCES jobs(id)")]
    [InlineData("an added nullable column", "", "column jobs.tenant | text | null | no default")]
    [InlineData("an added NOT NULL column with a default", "", "column jobs.weight | integer | not null | default 1")]
    [InlineData("an added NOT NULL identity column", "", "column jobs.serial | bigint | not null | no default | identity always")]
    [InlineData("an added index", "", "index jobs.jobs_by_name | non-unique | name, id | using btree")]
    [InlineData("an added unique index over an added column", "", "column jobs.tenant_key | text | null | no default\nindex jobs.jobs_tenant_key | unique | tenant_key | using btree")]
    [InlineData("an added constraint over an added column", "", "column jobs.weight | integer | not null | default 1\nconstraint jobs.jobs_weight_check | weight | CHECK ((weight > 0))")]
    [InlineData("an added sequence", "", "sequence batch_ids | bigint start 1 min 1 max 9223372036854775807 increment 1 cycle false")]
    [InlineData("an integer widened to bigint", "column jobs.priority | integer | not null | default 0", "column jobs.priority | bigint | not null | default 0")]
    [InlineData("a varchar lengthened", "column jobs.name | character varying(200) | not null | no default", "column jobs.name | character varying(400) | not null | no default")]
    [InlineData("a varchar made text", "column jobs.name | character varying(200) | not null | no default", "column jobs.name | text | not null | no default")]
    [InlineData("an nvarchar made max", "column jobs.queue | nvarchar(100) | not null | default ('default')", "column jobs.queue | nvarchar(max) | not null | default ('default')")]
    [InlineData("a numeric given more digits", "column jobs.amount | numeric(10,2) | null | no default", "column jobs.amount | numeric(14,4) | null | no default")]
    [InlineData("a datetime2 given more fractional digits", "column jobs.created_at | datetime2(3) | not null | no default", "column jobs.created_at | datetime2(7) | not null | no default")]
    [InlineData("a NOT NULL column made nullable", "column jobs.payload | nvarchar(max) | not null | no default", "column jobs.payload | nvarchar(max) | null | no default")]
    [InlineData("a default given to a column without one", "column jobs.parent_id | text | null | no default", "column jobs.parent_id | text | null | default ''::text")]
    [InlineData("a unique index extended by an added column",
        "index jobs.jobs_unique_key | unique | name | using btree where (parent_id IS NOT NULL)",
        "column jobs.namespace | text | not null | default ''::text\nindex jobs.jobs_unique_key | unique | name, namespace | using btree where (parent_id IS NOT NULL)")]
    [InlineData("a higher schema version", "version 3", "version 4")]
    public void TheBuild_AddingOrWidening_IsCompatible(string what, string replaced, string replacement) =>
        SchemaCompatibility.Violations(Baseline, Build(replaced, replacement)).Should().BeEmpty("{0} only adds or widens", what);

    [Theory]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-127")]
    [InlineData("column jobs.parent_id | text | null | no default", "", "drops column jobs.parent_id")]
    [InlineData("index jobs.jobs_enqueued | non-unique | queue, priority DESC | using btree", "", "drops index jobs.jobs_enqueued")]
    [InlineData("constraint jobs.jobs_priority_check | priority | CHECK ((priority >= 0))", "", "drops constraint jobs.jobs_priority_check")]
    [InlineData("sequence enqueue_order | bigint start 1 min 1 max 9223372036854775807 increment 1 cycle false", "", "drops sequence enqueue_order")]
    [InlineData("column jobs.priority | integer | not null | default 0", "column jobs.priority | smallint | not null | default 0", "column jobs.priority from integer to smallint")]
    [InlineData("column jobs.name | character varying(200) | not null | no default", "column jobs.name | character varying(50) | not null | no default", "column jobs.name from character varying(200) to character varying(50)")]
    [InlineData("column jobs.parent_id | text | null | no default", "column jobs.parent_id | character varying(50) | null | no default", "column jobs.parent_id from text to character varying(50)")]
    [InlineData("column jobs.payload | nvarchar(max) | not null | no default", "column jobs.payload | nvarchar(4000) | not null | no default", "column jobs.payload from nvarchar(max) to nvarchar(4000)")]
    [InlineData("column jobs.queue | nvarchar(100) | not null | default ('default')", "column jobs.queue | varchar(100) | not null | default ('default')", "column jobs.queue from nvarchar(100) to varchar(100)")]
    [InlineData("column jobs.amount | numeric(10,2) | null | no default", "column jobs.amount | numeric(9,2) | null | no default", "column jobs.amount from numeric(10,2) to numeric(9,2)")]
    [InlineData("column jobs.priority | integer | not null | default 0", "column jobs.priority | text | not null | default 0", "column jobs.priority from integer to text")]
    [InlineData("column jobs.parent_id | text | null | no default", "column jobs.parent_id | text | not null | no default", "makes column jobs.parent_id NOT NULL")]
    [InlineData("column jobs.priority | integer | not null | default 0", "column jobs.priority | integer | not null | no default", "removes the default 0 of column jobs.priority")]
    [InlineData("column jobs.priority | integer | not null | default 0", "column jobs.priority | integer | not null | default 5", "changes the default 0 of column jobs.priority to default 5")]
    [InlineData("column jobs.id | bigint | not null | no default | identity always", "column jobs.id | bigint | not null | no default", "other properties of column jobs.id")]
    [InlineData("index jobs.jobs_enqueued | non-unique | queue, priority DESC | using btree", "index jobs.jobs_enqueued | non-unique | queue, priority | using btree", "changes index jobs.jobs_enqueued")]
    [InlineData("index jobs.jobs_unique_key | unique | name | using btree where (parent_id IS NOT NULL)", "index jobs.jobs_unique_key | non-unique | name | using btree where (parent_id IS NOT NULL)", "changes index jobs.jobs_unique_key")]
    [InlineData("index jobs.jobs_unique_key | unique | name | using btree where (parent_id IS NOT NULL)", "index jobs.jobs_unique_key | unique | name, queue | using btree where (parent_id IS NOT NULL)", "changes index jobs.jobs_unique_key")]
    [InlineData("index jobs.jobs_unique_key | unique | name | using btree where (parent_id IS NOT NULL)", "index jobs.jobs_unique_key | unique | name | using btree", "changes index jobs.jobs_unique_key")]
    [InlineData("constraint jobs.jobs_priority_check | priority | CHECK ((priority >= 0))", "constraint jobs.jobs_priority_check | priority | CHECK ((priority >= -1))", "changes constraint jobs.jobs_priority_check")]
    [InlineData("sequence enqueue_order | bigint start 1 min 1 max 9223372036854775807 increment 1 cycle false", "sequence enqueue_order | bigint start 1 min 1 max 9223372036854775807 increment 1 cycle true", "changes sequence enqueue_order")]
    [InlineData("index jobs.jobs_unique_key | unique | name | using btree where (parent_id IS NOT NULL)", "column jobs.tenant | text | null | no default\nindex jobs.jobs_unique_key | unique | name, tenant | using btree where (parent_id IS NOT NULL)", "changes index jobs.jobs_unique_key")]
    [InlineData("", "column jobs.tenant | text | not null | no default", "adds column jobs.tenant as NOT NULL without a default")]
    [InlineData("", "index jobs.jobs_name | unique | name | using btree", "adds unique index jobs.jobs_name over columns the baseline writes (name)")]
    [InlineData("", "column jobs.tenant | text | null | no default\nindex jobs.jobs_name_tenant | unique | name, tenant | using btree", "adds unique index jobs.jobs_name_tenant")]
    [InlineData("", "constraint jobs.jobs_name_check | name | CHECK ((name <> ''::text))", "adds constraint jobs.jobs_name_check over columns the baseline writes (name)")]
    [InlineData("", "constraint jobs.jobs_table_check |  | CHECK ((1 = 1))", "adds constraint jobs.jobs_table_check")]
    [InlineData("version 3", "version 2", "lowers the schema version from 3 to 2")]
    public void TheBuild_DroppingNarrowingOrChanging_IsReported_ByName(string replaced, string replacement, string expected) =>
        SchemaCompatibility.Violations(Baseline, Build(replaced, replacement)).Should().ContainSingle()
            .Which.Should().Contain(expected);

    [Fact]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-127")]
    public void ADroppedTable_IsOneViolation_NotOneForEachOfItsParts()
    {
        var build = Baseline.Where(l => l == "version 3" || l.StartsWith("sequence ", StringComparison.Ordinal));

        SchemaCompatibility.Violations(Baseline, build).Should().Equal("drops table jobs");
    }

    [Fact]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-127")]
    public void SeveralBreakingChanges_AreEachReported()
    {
        var build = Build("column jobs.parent_id | text | null | no default", "")
            .Select(l => l.Replace("character varying(200)", "character varying(20)", StringComparison.Ordinal))
            .Where(l => !l.StartsWith("index jobs.jobs_enqueued ", StringComparison.Ordinal));

        SchemaCompatibility.Violations(Baseline, build).Should().HaveCount(3)
            .And.Contain(v => v.Contains("column jobs.parent_id", StringComparison.Ordinal))
            .And.Contain(v => v.Contains("column jobs.name", StringComparison.Ordinal))
            .And.Contain(v => v.Contains("index jobs.jobs_enqueued", StringComparison.Ordinal));
    }

    [Theory]
    [Trait("Req", "NFR-20")]
    [InlineData("jobs")]
    [InlineData("column jobs.name | text")]
    [InlineData("column name | text | null | no default")]
    [InlineData("index jobs.jobs_x | unique | id")]
    [InlineData("constraint jobs.jobs_x | id")]
    public void AMalformedLine_IsRefused(string line) =>
        FluentActions.Invoking(() => SchemaCompatibility.Violations([line], [])).Should().Throw<InvalidDataException>();

    [Fact]
    [Trait("Req", "NFR-20")]
    public void TwoLinesForOneObject_AreRefused() =>
        FluentActions.Invoking(() => SchemaCompatibility.Violations(["table jobs", "table jobs"], []))
            .Should().Throw<InvalidDataException>().WithMessage("*two lines for table jobs*");

    [Theory]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-127")]
    [InlineData("tinyint", "smallint", true)]
    [InlineData("smallint", "int", true)]
    [InlineData("int", "bigint", true)]
    [InlineData("INTEGER", "BIGINT", true)]
    [InlineData("bigint", "int", false)]
    [InlineData("varchar(10)", "varchar(10)", true)]
    [InlineData("varchar(10)", "varchar(max)", true)]
    [InlineData("varchar(max)", "varchar(8000)", false)]
    [InlineData("varbinary(16)", "varbinary(32)", true)]
    [InlineData("varbinary(32)", "varbinary(16)", false)]
    [InlineData("character varying(10)", "character varying", true)]
    [InlineData("character varying", "character varying(10)", false)]
    [InlineData("nvarchar(10)", "nchar(10)", false)]
    [InlineData("char(10)", "char(20)", false)]
    [InlineData("text", "integer", false)]
    [InlineData("numeric(10,2)", "numeric(11,2)", true)]
    [InlineData("numeric(10,2)", "numeric(10,3)", false)]
    [InlineData("datetime2(7)", "datetime2(3)", false)]
    [InlineData("time(3)", "time(7)", true)]
    [InlineData("timestamp with time zone", "timestamp without time zone", false)]
    public void Widens_AcceptsOnlyTypesThatHoldEveryValueOfTheOldOne(string from, string to, bool widens) =>
        SchemaCompatibility.Widens(from, to).Should().Be(widens);

    // The baseline with one line replaced by others (an empty line removes it), or with lines added when none is replaced.
    private static IEnumerable<string> Build(string replaced, string replacement)
    {
        var added = replacement.Length == 0 ? [] : replacement.Split('\n');
        if (replaced.Length == 0)
        {
            return [.. Baseline, .. added];
        }

        Baseline.Should().Contain(replaced, "the case replaces a line of the baseline");
        return Baseline.SelectMany(l => l == replaced ? added : [l]);
    }
}
