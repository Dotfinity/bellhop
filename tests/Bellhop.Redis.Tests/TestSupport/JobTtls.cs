namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// The PTTL, in milliseconds, of a job's hash, history, captured log and result, read at one moment: -2 for a key that
/// does not exist, -1 for one with no expiry.
/// </summary>
internal sealed record JobTtls(long Hash, long History, long Log, long Result)
{
    /// <summary>
    /// What breaks the rule that the job's history, log and result live exactly as long as its hash: none while the hash
    /// has no expiry, the same one once it has, and gone once the hash is gone; empty when the rule holds.
    /// </summary>
    public IEnumerable<string> Violations(string id)
    {
        foreach (var (what, ttl) in new[] { ("history", History), ("log", Log), ("result", Result) })
        {
            if (Hash == -2 ? ttl != -2 : ttl != -2 && ttl != Hash)
            {
                yield return $"Job {id}: its {what}'s PTTL is {ttl} ms, its hash's {Hash} ms.";
            }
        }
    }
}
