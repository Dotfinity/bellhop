namespace Bellhop.Redis.Reset;

/// <summary>
/// What the node knew of the generation marker when it built a script call's arguments, which
/// <see cref="RedisGeneration.Observe"/> judges the call's reply by: a reply comes back after others the node took in
/// since, and may cross them.
/// </summary>
/// <param name="Sequence">The call's place among the node's stamped calls, from 1.</param>
/// <param name="Seen">The last marker value the node saw, which the call sent; null when it saw none.</param>
/// <param name="Worker">Whether the call was sent as a worker's, which writes the marker.</param>
/// <param name="Turn">How many starts and ends of a reconciliation the node had taken in.</param>
internal readonly record struct RedisGenerationStamp(long Sequence, long? Seen, bool Worker, long Turn);
