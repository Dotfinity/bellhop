using Bellhop.Jobs;

namespace Bellhop.Serialization;

/// <summary>
/// Writes and reads job payloads, the values of per-job parameters and job results. Every payload, parameter and result
/// Bellhop stores or reads goes through the registered serializer; register your own implementation as a singleton
/// <see cref="IJobSerializer"/> to replace <see cref="SystemTextJsonJobSerializer"/>.
/// </summary>
/// <remarks>
/// <para>
/// The type is always Bellhop's, never the stored text's. For a payload, it is the one registered for the stored job
/// name; for a parameter, the type the caller of <see cref="JobParameters.Set{T}"/> or <see cref="JobParameters.Get{T}"/>
/// names; for a result, the TResult of the job's <see cref="IJob{TResult}"/> when it is written, and the type
/// <see cref="IJobClient.GetResultAsync{T}"/> asks for when it is read. An implementation must not take a type from the
/// stored text, and should tolerate properties the type no longer has or does not have yet.
/// </para>
/// <para>
/// A null result is stored as the JSON <c>null</c> without calling <see cref="Serialize"/>, and read back by
/// <see cref="Deserialize"/> with <c>"null"</c> like any other. What <see cref="Serialize"/> writes must be text a store
/// can keep: a result with a NUL character or an unpaired surrogate is not stored.
/// </para>
/// <para>
/// The payload members marked <see cref="Attributes.SensitiveAttribute"/> are found from System.Text.Json metadata: that
/// of <see cref="SystemTextJsonJobSerializer"/>, or, for another implementation, reflection-based metadata when the
/// application has reflection-based System.Text.Json enabled, matched to the stored JSON by member name in any letter
/// case. Without either, nothing is masked.
/// </para>
/// </remarks>
public interface IJobSerializer
{
    /// <summary>Writes a job, a parameter's value or a job's result as a JSON document.</summary>
    /// <param name="job">The job, value or result; never null.</param>
    /// <param name="jobType">
    /// The type to write it as: the registered job type, the parameter's type or the job's TResult; <paramref name="job"/>
    /// is an instance of it.
    /// </param>
    /// <returns>The text to store.</returns>
    string Serialize(object job, Type jobType);

    /// <summary>Reads a stored payload, parameter value or result as the type Bellhop asks for.</summary>
    /// <param name="payload">The stored text.</param>
    /// <param name="jobType">
    /// The type to read it as: the job type registered for the stored job name, the parameter's type, or the type a caller
    /// reads a result as.
    /// </param>
    /// <returns>An instance of <paramref name="jobType"/>; null for the JSON <c>null</c> where the type can hold it.</returns>
    object? Deserialize(string payload, Type jobType);
}
