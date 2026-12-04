using System.Collections.Concurrent;

namespace Bellhop.Testing.Tests.TestSupport;

/// <summary>A hand-written fake of the application's email sender: it records each welcome email instead of sending it.</summary>
public sealed class RecordingEmailSender : IEmailSender
{
    private readonly ConcurrentQueue<Guid> _sent = new();

    public IReadOnlyList<Guid> Sent => [.. _sent];

    public Task SendWelcomeAsync(Guid userId, CancellationToken ct)
    {
        _sent.Enqueue(userId);
        return Task.CompletedTask;
    }
}
