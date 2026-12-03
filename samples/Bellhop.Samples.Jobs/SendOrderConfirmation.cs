using Bellhop.Attributes;
using Bellhop.Jobs;

namespace Bellhop.Samples.Jobs;

/// <summary>Sends the customer the confirmation of an order the application has stored.</summary>
[JobName("send-order-confirmation")]
public sealed record SendOrderConfirmation(Guid OrderId) : IJob;
