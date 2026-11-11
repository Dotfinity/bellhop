using Bellhop.Jobs;

namespace Bellhop.Serialization;

/// <summary>
/// Writes and reads job payloads and the values of per-job parameters. Every payload and parameter Bellhop stores or
/// reads goes through the registered serializer; register your own implementation as a singleton
/// <see cref="IJobSerializer"/> to replace <see cref="SystemTextJsonJobSerializer"/>.
/// </summary>
/// <remarks>
/// For a payload, the type is always the one registered for the stored job name; for a parameter, it is the type the
/// caller of <see cref="JobParameters.Set{T}"/> or <see cref="JobParameters.Get{T}"/> names. An implementation must not
/// take a type from the stored text, and should tolerate properties the type no longer has or does not have yet.
/// </remarks>
public interface IJobSerializer
{
    /// <summary>Writes a job as a JSON document.</summary>
    /// <param name="job">The job.</param>
    /// <param name="jobType">The registered job type; <paramref name="job"/> is an instance of it.</param>
    /// <returns>The payload to store.</returns>
    string Serialize(object job, Type jobType);

    /// <summary>Reads a stored payload as the registered job type.</summary>
    /// <param name="payload">The stored payload.</param>
    /// <param name="jobType">The job type registered for the stored job name.</param>
    /// <returns>The job, an instance of <paramref name="jobType"/>.</returns>
    object? Deserialize(string payload, Type jobType);
}
