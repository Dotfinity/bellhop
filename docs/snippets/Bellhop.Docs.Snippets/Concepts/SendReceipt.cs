using Bellhop.Attributes;
using Bellhop.Jobs;

namespace Bellhop.Docs.Snippets.Concepts;

/// <summary>Sends the receipt of an order, as the continuation snippet's job.</summary>
/// <param name="OrderId">The order whose receipt is sent.</param>
[JobName("send-receipt")]
public sealed record SendReceipt(Guid OrderId) : IJob;
