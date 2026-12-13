using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Bellhop.Http;
using Bellhop.Jobs;

namespace Bellhop.Serialization;

/// <summary>
/// The single path between jobs and stored payloads. The type always comes from the registration, and a
/// serializer's result is checked against it, so even a replaced serializer cannot hand back another type.
/// </summary>
/// <remarks>
/// Failures throw <see cref="JobPayloadException"/>; callers log them with the job id they hold. A job its own rules
/// refuse, such as an HTTP job with credentials, throws <see cref="ArgumentException"/> to the caller. The serializer's
/// exception is described, not attached: its message or JSON path can quote stored values.
/// </remarks>
internal sealed class JobPayloads(IJobSerializer serializer)
{
    private readonly ConcurrentDictionary<Type, bool> _readBack = new();

    public string Write(JobRegistration registration, object job)
    {
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentNullException.ThrowIfNull(job);

        if (!registration.JobType.IsInstanceOfType(job))
        {
            throw new ArgumentException(
                $"The job is a {job.GetType().FullName}, not a {registration.JobType.FullName}.", nameof(job));
        }

        // Every way of creating a job writes its payload here, so an HTTP job is refused before anything is stored.
        if (job is HttpRequestJob http && HttpRequestJobRules.Find(http) is { } problem)
        {
            throw new ArgumentException($"The HTTP job is not valid, so nothing was stored. {problem.Text}", nameof(job));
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

        if (string.IsNullOrEmpty(payload))
        {
            throw new JobPayloadException(
                registration.Name,
                $"{serializer.GetType().FullName} wrote an empty payload for job \"{registration.Name}\" ({registration.JobType.FullName}).");
        }

        // A type the serializer can write but never read (an interface, an ambiguous constructor) would otherwise be
        // enqueued and fail every attempt; the first write per type surfaces it to the caller instead.
        if (!_readBack.ContainsKey(registration.JobType))
        {
            try
            {
                Read(registration, payload);
            }
            catch (JobPayloadException exception)
            {
                throw new JobPayloadException(
                    registration.Name,
                    $"{serializer.GetType().FullName} wrote a payload for job \"{registration.Name}\" that it cannot read back. {exception.Message}");
            }

            _readBack.TryAdd(registration.JobType, true);
        }

        return payload;
    }

    /// <summary>
    /// Writes the payload as <see cref="Write"/> does, for a job about to be stored, and refuses one larger than
    /// <paramref name="hardLimit"/>.
    /// </summary>
    /// <returns>The payload, with its size in UTF-8 bytes.</returns>
    /// <exception cref="JobPayloadTooLargeException">The payload is larger than <paramref name="hardLimit"/>.</exception>
    public (string Payload, long Size) WriteWithin(JobRegistration registration, object job, long hardLimit)
    {
        var payload = Write(registration, job);
        var size = (long)Encoding.UTF8.GetByteCount(payload);
        return size > hardLimit ? throw new JobPayloadTooLargeException(registration.Name, size, hardLimit) : (payload, size);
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

    /// <summary>Reads a job's stored result as <typeparamref name="T"/>, checked as a payload is.</summary>
    /// <exception cref="JobPayloadException">The serializer could not read it, or read it as something that is not a <typeparamref name="T"/>.</exception>
    public T? ReadResult<T>(JobId jobId, string json)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(json);

        object? result;
        try
        {
            result = serializer.Deserialize(json, typeof(T));
        }
        catch (Exception exception)
        {
#pragma warning disable MA0054 // The caught exception's message can carry stored data; Describe keeps only its type and position.
            throw new JobPayloadException(
                $"The stored result of job {jobId} could not be read as {typeof(T).FullName} by {serializer.GetType().FullName}: {Describe(exception)}.");
#pragma warning restore MA0054
        }

        // Null is a T only where T can hold it.
        return result switch
        {
            T value => value,
            null when !typeof(T).IsValueType || Nullable.GetUnderlyingType(typeof(T)) is not null => default,
            _ => throw new JobPayloadException(
                $"{serializer.GetType().FullName} read the stored result of job {jobId} as {(result is null ? "null" : $"a {result.GetType().FullName}")}, " +
                $"not a {typeof(T).FullName}."),
        };
    }

    // Exception types and the position only: a dictionary key in Path or an unknown discriminator in the message
    // would carry stored data, line breaks included, into the logs.
    internal static string Describe(Exception exception)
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
