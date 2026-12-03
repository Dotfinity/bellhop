using Bellhop.Attributes;
using Bellhop.Jobs;

namespace Bellhop.Samples.TransactionalEnqueue;

/// <summary>Ships an order; enqueued in the transaction that stores the order.</summary>
[JobName("ship-order")]
public sealed record ShipOrder(Guid OrderId) : IJob;
