namespace Bellhop.Attributes;

/// <summary>
/// Marks a payload member whose value Bellhop masks wherever it shows the job: the dashboard (the payload, and any other
/// text of the job's detail that holds the value), the job's captured log lines and its traces. The handler still
/// receives the value as it was enqueued.
/// </summary>
/// <remarks>
/// <para>
/// The masked value is replaced with <c>***</c>, whatever its JSON type; a null value stays null. Members of nested
/// types, of collection elements, of dictionary values and of the derived types a polymorphic member declares are
/// covered too. Elsewhere than in the payload (a log message, an exception message, a parameter) the value is recognised
/// by its text as stored in the payload: a value the handler formats or transforms otherwise is not.
/// </para>
/// <para>
/// Which members are marked is read from the System.Text.Json metadata of the job type, so it needs the
/// <see cref="Serialization.SystemTextJsonJobSerializer"/>, or reflection-based System.Text.Json enabled for another
/// serializer. On a positional record parameter it works with or without the <c>property:</c> target.
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter, AllowMultiple = false, Inherited = true)]
public sealed class SensitiveAttribute : Attribute;
