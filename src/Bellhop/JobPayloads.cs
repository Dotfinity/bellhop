using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Bellhop;

/// <summary>
/// The single path between jobs and stored payloads. The type always comes from the registration, and a
/// serializer's result is checked against it, so even a replaced serializer cannot hand back another type.
/// </summary>
/// <remarks>
/// Failures throw <see cref="JobPayloadException"/>; callers log them with the job id they hold. The serializer's
/// exception is described, not attached: its message or JSON path can quote stored values.
/// </remarks>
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
                $"The payload of job \"{registration.Name}\" ({registration.JobType.FullName}) could not be written by {serializer.GetType().FullName}: {Describe(exception)}.");
        }

        return string.IsNullOrEmpty(payload)
            ? throw new JobPayloadException(
                registration.Name,
                $"{serializer.GetType().FullName} wrote an empty payload for job \"{registration.Name}\" ({registration.JobType.FullName}).")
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
                $"The stored payload of job \"{registration.Name}\" could not be read as {registration.JobType.FullName}: {Describe(exception)}.");
        }

        if (!registration.JobType.IsInstanceOfType(job))
        {
            var actual = job is null ? "null" : $"a {job.GetType().FullName}";
            throw new JobPayloadException(
                registration.Name,
                $"{serializer.GetType().FullName} read the payload of job \"{registration.Name}\" as {actual}, not a {registration.JobType.FullName}.");
        }

        return job;
    }

    // Exception types and the position only: a dictionary key in Path or an unknown discriminator in the message
    // would carry stored data, line breaks included, into the logs.
    private static string Describe(Exception exception)
    {
        var description = new StringBuilder(exception.GetType().FullName);
        if (exception is JsonException { LineNumber: { } line, BytePositionInLine: { } position })
        {
            description.Append(CultureInfo.InvariantCulture, $" at LineNumber {line}, BytePositionInLine {position}");
        }

        for (var inner = exception.InnerException; inner is not null; inner = inner.InnerException)
        {
            description.Append(" from ").Append(inner.GetType().FullName);
        }

        return description.ToString();
    }
}
