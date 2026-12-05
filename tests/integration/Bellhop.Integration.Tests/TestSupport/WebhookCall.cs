namespace Bellhop.Tests.TestSupport;

/// <summary>One delivery a <see cref="LifecycleWebhook"/> received: its JSON envelope's fields, and when it arrived.</summary>
/// <param name="At">The nodes' clock when the request arrived.</param>
internal sealed record WebhookCall(
    DateTimeOffset At, long DeliveryId, int Attempt, string Rule, string Subject, bool IsTest, bool IsDigest = false, string Message = "");
