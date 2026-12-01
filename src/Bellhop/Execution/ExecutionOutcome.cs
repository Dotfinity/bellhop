using Bellhop.Serialization;
using Bellhop.Storage;

namespace Bellhop.Execution;

/// <summary>
/// How an execution ended: why it failed, or null when it returned; the parameters it set, or null; for a job type with
/// a result whose handler returned, the result as a store keeps it, or null when there is none to keep; and the masker
/// of the payload's [Sensitive] values, which the failure's texts are masked by before they are stored, or null when
/// there is none.
/// </summary>
internal readonly record struct ExecutionOutcome(
    Exception? Failure, IReadOnlyDictionary<string, string>? Parameters, StoredResult? Result = null, SensitiveValueMasker? Masker = null);
