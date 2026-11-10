namespace Bellhop;

/// <summary>
/// Writes and reads job payloads. Every payload Bellhop stores or reads goes through the registered serializer;
/// register your own implementation as a singleton <see cref="IJobSerializer"/> to replace
/// <see cref="SystemTextJsonJobSerializer"/>.
/// </summary>
/// <remarks>
/// The job type is always the one registered for the stored job name. An implementation must not take a type from
/// the payload, and should tolerate properties the type no longer has or does not have yet.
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
