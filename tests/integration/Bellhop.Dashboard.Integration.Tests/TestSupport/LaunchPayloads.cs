using System.Collections;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using Bellhop.Attributes;
using Bellhop.Jobs;
using Bellhop.Serialization;
using Bellhop.Tests.TestSupport;

namespace Bellhop.Dashboard.Tests.TestSupport;

/// <summary>How often a report is sent; written as a number.</summary>
public enum ReportFrequency
{
    Daily = 0,
    Weekly = 1,
    Monthly = 5,
}

/// <summary>A report's file format; written as its name.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ReportFormat>))]
public enum ReportFormat
{
    Pdf,
    Csv,
}

/// <summary>A nested record whose rules sit on its positional parameters.</summary>
public sealed record ReportRecipient(
    [Display(Name = "Recipient email")][Required][EmailAddress] string Email,
    [StringLength(40)] string? Name);

/// <summary>A collection item whose rules sit on its properties.</summary>
public sealed record ReportLine
{
    [Required]
    [StringLength(20, MinimumLength = 2)]
    public string Label { get; init; } = string.Empty;

    [Range(1, 100)]
    public int Quantity { get; init; }
}

/// <summary>
/// The launch form conformance record: every annotation the form reads, on positional parameters and on properties, an
/// enum written as a number and one written as text, a DateTimeOffset, a DateTime and nullable fields, a nested record,
/// a collection of records, a dictionary and a [Sensitive] member.
/// </summary>
[JobName(StoredName)]
public sealed record LaunchForm(
    [Display(Name = "Report title", Description = "Shown on the cover.")][Required][StringLength(80, MinimumLength = 3)] string Title,
    [Range(1, 31)] int Day,
    ReportFrequency Frequency,
    ReportFormat Format,
    DateTimeOffset SendAt,
    DateTime CutOff,
    DateTimeOffset? NotBefore,
    int? Copies,
    ReportRecipient Recipient,
    IReadOnlyList<ReportLine> Lines,
    Dictionary<string, ReportLine> Extras,
    [Sensitive][Required][DataType(DataType.Password)] string ApiToken) : IJob
{
    public const string StoredName = "reports.launch-form";

    [Display(Name = "Notes", Description = "Kept with the report.")]
    [DataType(DataType.MultilineText)]
    [MaxLength(500)]
    public string? Notes { get; init; }

    [Required]
    [MinLength(1)]
    [MaxLength(3)]
    public IReadOnlyList<string> Channels { get; init; } = [];

    [Url]
    public string? Link { get; init; }

    [Range(0.5, 99.5)]
    public double Ratio { get; init; } = 1;

    [DataType(DataType.Date)]
    public DateTime? Until { get; init; }

    [DataType(DataType.Time)]
    public string? At { get; init; }

    /// <summary>A form that passes every rule, with the canary password as its [Sensitive] value.</summary>
    public static string ValidJson => $$"""
        {
          "title": "Monthly sales",
          "day": 12,
          "frequency": 5,
          "format": "Csv",
          "sendAt": "2026-12-24T09:00:00+01:00",
          "cutOff": "2026-12-23T18:30:00",
          "notBefore": null,
          "copies": 2,
          "recipient": { "email": "olga@example.com", "name": "Olga" },
          "lines": [ { "label": "North", "quantity": 3 }, { "label": "South", "quantity": 4 } ],
          "extras": { "east": { "label": "East", "quantity": 1 } },
          "apiToken": "{{SecretScan.CanaryPassword}}",
          "notes": "First line\nSecond line",
          "channels": [ "email" ],
          "link": "https://reports.example/sales",
          "ratio": 2.5,
          "until": "2027-01-31",
          "at": "09:00"
        }
        """;
}

/// <summary>A job of one instant, which the form takes as a date, a time and a time zone.</summary>
[JobName(Name)]
public sealed record ZonedReport(DateTimeOffset At) : IJob
{
    public const string Name = "reports.zoned";
}

/// <summary>A job whose [Sensitive] member and open member both carry a rule that quotes the value it refuses.</summary>
public sealed record QuotedSecret([Sensitive][Quoting] string Token, [Quoting] string Open) : IJob;

/// <summary>A job whose [Sensitive] constructor parameter and open one both have a default value.</summary>
public sealed record DefaultedSecret([Sensitive] string Token = SecretScan.CanaryPassword, string Open = "shown") : IJob;

/// <summary>A job whose rule throws, and whose getter throws.</summary>
public sealed record Faulty([Throwing] string Ruled) : IJob
{
#pragma warning disable RCS1215 // A getter that throws on purpose; the condition keeps a path that returns.
    public string Broken => Ruled.Length >= 0 ? throw new InvalidOperationException("The getter of a payload member failed.") : Ruled;
#pragma warning restore RCS1215
}

/// <summary>A job whose rule cannot even be made: its attribute's constructor throws.</summary>
[JobName(StoredName)]
public sealed record ExplodingRule([Exploding] string Name) : IJob
{
    public const string StoredName = "reports.exploding-rule";
}

/// <summary>A link of a chain as long as a test makes it.</summary>
public sealed class ChainLink
{
    public ChainLink? Next { get; set; }
}

/// <summary>A link whose next link is a new one on every read, so the chain never ends.</summary>
public sealed class EndlessLink
{
    // Kept private, so the link has one member for the validator to walk.
    private readonly int _depth;

    public EndlessLink()
    {
    }

    private EndlessLink(int depth) => _depth = depth;

    public EndlessLink Next => new(_depth + 1);
}

/// <summary>An object that may refer to itself, with a rule of its own.</summary>
public sealed class SelfLink
{
    public SelfLink? Self { get; set; }

    [Range(1, 10)]
    public int Count { get; set; }
}

/// <summary>A payload whose dictionary may be one that is not a non-generic IDictionary.</summary>
public sealed record LineHolder(IReadOnlyDictionary<string, ReportLine> Lines);

/// <summary>A read-only dictionary of lines that implements no non-generic IDictionary.</summary>
public sealed class LineDictionary(Dictionary<string, ReportLine> lines) : IReadOnlyDictionary<string, ReportLine>
{
    public int Count => lines.Count;

    public IEnumerable<string> Keys => lines.Keys;

    public IEnumerable<ReportLine> Values => lines.Values;

    public ReportLine this[string key] => lines[key];

    public bool ContainsKey(string key) => lines.ContainsKey(key);

    public bool TryGetValue(string key, [MaybeNullWhen(false)] out ReportLine value) => lines.TryGetValue(key, out value);

    public IEnumerator<KeyValuePair<string, ReportLine>> GetEnumerator() => lines.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>Refuses a value that starts with "bad", quoting it in its own message.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class QuotingAttribute : ValidationAttribute
{
    public QuotingAttribute()
        : base("The {0} field is refused by the quoting rule.")
    {
    }

    protected override ValidationResult? IsValid(object? value, ValidationContext validationContext) =>
        value is string text && text.StartsWith("bad", StringComparison.Ordinal)
            ? new ValidationResult($"'{text}' is not allowed.")
            : ValidationResult.Success;
}

/// <summary>A rule whose constructor throws, so reading the attributes of its member throws.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class ExplodingAttribute : ValidationAttribute
{
    public ExplodingAttribute() => throw new InvalidOperationException("The rule could not be made.");
}

/// <summary>A rule that fails to run.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class ThrowingAttribute : ValidationAttribute
{
    public override bool IsValid(object? value) => throw new InvalidOperationException("The rule failed.");
}

/// <summary>The conformance records under source-generated metadata, written in camel case as the reflection run is.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(LaunchForm))]
[JsonSerializable(typeof(QuotedSecret))]
[JsonSerializable(typeof(DefaultedSecret))]
[JsonSerializable(typeof(ChainLink))]
[JsonSerializable(typeof(EndlessLink))]
[JsonSerializable(typeof(SelfLink))]
[JsonSerializable(typeof(LineHolder))]
[JsonSerializable(typeof(Faulty))]
[JsonSerializable(typeof(string))]
internal sealed partial class LaunchPayloadContext : JsonSerializerContext;

/// <summary>The two ways a node's serializer gets its metadata: reflection and a source-generated context.</summary>
internal static class LaunchMetadata
{
    public const string Reflection = "reflection";
    public const string SourceGenerated = "source-generated";

    public static TheoryData<string> Kinds => [Reflection, SourceGenerated];

    public static SystemTextJsonJobSerializer Serializer(string kind) => kind switch
    {
        Reflection => new SystemTextJsonJobSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web)),
        SourceGenerated => new SystemTextJsonJobSerializer(LaunchPayloadContext.Default),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not a metadata kind."),
    };

    /// <summary>The metadata the dashboard reads for <paramref name="kind"/>, as it chooses it.</summary>
    public static JsonSerializerOptions Options(string kind) => PayloadMetadata.OptionsFor(Serializer(kind))!;
}

/// <summary>A job of numbers only, so a context of it alone has no string metadata.</summary>
public sealed record CountJob([Range(1, 10)] int Count) : IJob;

/// <summary>A context of <see cref="CountJob"/> alone, so the launcher's name cannot be written as a parameter.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(CountJob))]
internal sealed partial class CountOnlyContext : JsonSerializerContext;
