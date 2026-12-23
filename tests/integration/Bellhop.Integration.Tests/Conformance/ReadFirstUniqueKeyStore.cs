using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.Conformance;

/// <summary>
/// A store that checks a unique key by reading first: it looks the key up in an index of its own, creates the job without
/// the key, and files the key after. Two creates that meet between the read and the filing both store a job. The meeting
/// is made certain: creates run one at a time, and the key a create files lands only once the next create has read.
/// </summary>
[SuppressMessage("Design", "CA1001", Justification = "A test's store lives as long as the test; the gate holds no unmanaged resource.")]
internal sealed class ReadFirstUniqueKeyStore(IJobStore inner) : ForwardingJobStore(inner)
{
    private const string _keyIndex = "unique-key";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private (JobId Job, string Key)? _unfiled;

    public override async Task<JobCreation> CreateJobAsync(NewJob job, DbTransaction? transaction, string node, CancellationToken ct)
    {
        if (job.UniqueKey is not { } key)
        {
            return await base.CreateJobAsync(job, transaction, node, ct);
        }

        await _gate.WaitAsync(ct);
        try
        {
            var holders = await Inner.QueryAsync(_keyIndex, key, new JobIndexPage(1), ct);
            if (_unfiled is { } unfiled)
            {
                await Inner.AddAsync(unfiled.Job, _keyIndex, unfiled.Key, ct);
                _unfiled = null;
            }

            if (holders.Count > 0)
            {
                return new JobCreation(holders[0], JobCreationOutcome.Duplicate);
            }

            var created = await base.CreateJobAsync(NewJobCopy.With(job, uniqueKey: null, job.Parameters), transaction, node, ct);
            _unfiled = (created.JobId, key);
            return created;
        }
        finally
        {
            _gate.Release();
        }
    }
}
