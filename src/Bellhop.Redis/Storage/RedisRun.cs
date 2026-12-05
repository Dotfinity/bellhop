using Bellhop.Redis.Reset;

namespace Bellhop.Redis.Storage;

/// <summary>
/// A run this node claimed, as the store remembers it until an end of the run gets a reply: what tells, after a reset
/// erased the job's record, whether the store was reset since the claim and what the record held.
/// </summary>
/// <param name="Claim">The job's hash as the claim script left it, Processing under the run's lease token.</param>
/// <param name="ClaimMarker">The generation marker the claim script read; null when it read none.</param>
/// <param name="ClaimLastReset">The marker's last-reset value the claim script read; null when it read none.</param>
/// <param name="Epoch">
/// The node's <see cref="RedisGeneration.Epoch"/> once the claim's reply was taken in: a larger one tells that the node
/// detected, joined or initialised a reconciliation since the claim.
/// </param>
/// <param name="LeaseExpiresAt">The run's lease deadline, in microseconds by the server's clock, as last renewed.</param>
internal sealed record RedisRun(RedisJobRecord Claim, long? ClaimMarker, long? ClaimLastReset, long Epoch, long LeaseExpiresAt)
{
    /// <summary>The claimed job's id.</summary>
    public string JobId => Claim.Id;
}
