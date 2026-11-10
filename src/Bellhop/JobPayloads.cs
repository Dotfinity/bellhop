namespace Bellhop;

/// <summary>
/// The single path between jobs and stored payloads. The type always comes from the registration, and a
/// serializer's result is checked against it, so even a replaced serializer cannot hand back another type.
/// </summary>
/// <remarks>Failures throw <see cref="JobPayloadException"/>; callers log them with the job id they hold.</remarks>
internal sealed class JobPayloads(IJobSerializer serializer)
{
    public string Write(JobRegistration registration, object job)
    {
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentNullException.ThrowIfNull(job);

        if (!registration.JobType.IsInstanceOfType(job))
        {
            throw new ArgumentException(
                $"The job is a {job.GetType().FullName}, not a {registration.JobType.FullName}.", nameof(job));
        }

        string? payload;
        try
        {
            payload = serializer.Serialize(job, registration.JobType);
        }
        catch (Exception exception)
        {
            throw new JobPayloadException(
                registration.Name,
                $"The payload of job \"{registration.Name}\" ({registration.JobType.FullName}) could not be written by {serializer.GetType().FullName}.",
                exception);
        }

        return string.IsNullOrEmpty(payload)
            ? throw new JobPayloadException(
                registration.Name,
                $"{serializer.GetType().FullName} wrote an empty payload for job \"{registration.Name}\" ({registration.JobType.FullName}).",
                null)
            : payload;
    }

    public object Read(JobRegistration registration, string payload)
    {
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentNullException.ThrowIfNull(payload);

        object? job;
        try
        {
            job = serializer.Deserialize(payload, registration.JobType);
        }
        catch (Exception exception)
        {
            throw new JobPayloadException(
                registration.Name,
                $"The stored payload of job \"{registration.Name}\" could not be read as {registration.JobType.FullName}.",
                exception);
        }

        if (!registration.JobType.IsInstanceOfType(job))
        {
            var actual = job is null ? "null" : $"a {job.GetType().FullName}";
            throw new JobPayloadException(
                registration.Name,
                $"{serializer.GetType().FullName} read the payload of job \"{registration.Name}\" as {actual}, not a {registration.JobType.FullName}.",
                null);
        }

        return job;
    }
}
