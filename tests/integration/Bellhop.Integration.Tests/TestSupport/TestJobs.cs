using System.Text.Json.Serialization;
using Bellhop.Attributes;
using Bellhop.Jobs;

namespace Bellhop.Tests.TestSupport;

public sealed record PlainJob(string To, int Count) : IJob;

public sealed class PlainJobHandler : IJobHandler<PlainJob>
{
    public List<(PlainJob Job, JobContext Context, CancellationToken Token)> Calls { get; } = [];

    public Task HandleAsync(PlainJob job, JobContext ctx, CancellationToken ct)
    {
        Calls.Add((job, ctx, ct));
        return Task.CompletedTask;
    }
}

public sealed record SumJob(int A, int B) : IJob<int>;

public sealed class SumJobHandler : IJobHandler<SumJob, int>
{
    public List<(SumJob Job, JobContext Context, CancellationToken Token)> Calls { get; } = [];

    public Task<int> HandleAsync(SumJob job, JobContext ctx, CancellationToken ct)
    {
        Calls.Add((job, ctx, ct));
        return Task.FromResult(job.A + job.B);
    }
}

public sealed class NoopHandler<TJob> : IJobHandler<TJob>
    where TJob : IJob
{
    public Task HandleAsync(TJob job, JobContext ctx, CancellationToken ct) => Task.CompletedTask;
}

public static class Handlers
{
    public static Type Noop(Type jobType) => typeof(NoopHandler<>).MakeGenericType(jobType);
}

[JobName("send-welcome-email", Aliases = ["welcome-email", "SendWelcome"], Display = "Send the welcome email")]
public sealed record SendWelcomeEmail(string Email) : IJob;

public sealed class NotAJob
{
    public string? Value { get; set; }
}

public sealed record BothShapesJob : IJob, IJob<int>;

public sealed record TwoResultsJob : IJob<int>, IJob<string>;

public sealed record Envelope<T>(T Value) : IJob;

[JobName("named-envelope")]
public sealed record NamedEnvelope<T>(T Value) : IJob;

public static class Outer
{
    public sealed record NestedJob(int Value) : IJob;
}

public abstract class AbstractHandler : IJobHandler<PlainJob>
{
    public abstract Task HandleAsync(PlainJob job, JobContext ctx, CancellationToken ct);
}

[Queue("attribute-queue")]
[Priority(7)]
[Retry(3)]
[Timeout(30)]
[Unique(Policy = DuplicatePolicy.Error)]
[Concurrency("smtp")]
[Recurring("nightly", "0 3 * * *")]
[Recurring("hourly", "0 * * * *")]
public sealed record AttributedJob : IJob;

public sealed record BareJob : IJob;

[Queue("")]
public sealed record BlankQueueJob : IJob;

[Retry(0)]
public sealed record ZeroRetryJob : IJob;

[Timeout(-5)]
public sealed record NegativeTimeoutJob : IJob;

[Unique(Policy = (DuplicatePolicy)42)]
public sealed record UndefinedPolicyJob : IJob;

[Concurrency(" padded")]
public sealed record PaddedConcurrencyJob : IJob;

[Recurring("twice", "0 1 * * *")]
[Recurring("twice", "0 2 * * *")]
public sealed record DuplicateRecurringJob : IJob;

[Recurring("no-schedule", " ")]
public sealed record BlankScheduleJob : IJob;

[Recurring("four-fields", "0 3 * *")]
public sealed record FourFieldScheduleJob : IJob;

[Recurring("nightly", "30 0 3 * * *")]
[Recurring("quarter-hourly", "@every 00:15:00")]
public sealed record ScheduleFormsJob : IJob;

[JobName("")]
public sealed record BlankNameJob : IJob;

[JobName(" padded")]
public sealed record PaddedNameJob : IJob;

[JobName("self", Aliases = ["self"])]
public sealed record AliasRepeatsNameJob : IJob;

[JobName("repeat", Aliases = ["again", "again"])]
public sealed record RepeatedAliasJob : IJob;

[JobName("claims-welcome-alias", Aliases = ["welcome-email"])]
public sealed record ClaimsAnotherAliasJob : IJob;

[JobName("welcome-email")]
public sealed record NameIsAnotherAliasJob : IJob;

/// <summary>Counts constructions, so a test can show no payload ever made one.</summary>
public sealed class Tripwire : IJob
{
    private static int _constructed;

    public Tripwire() => Interlocked.Increment(ref _constructed);

    public static int Constructed => Volatile.Read(ref _constructed);
}

public sealed record PetJob(Animal Pet) : IJob;

public record Animal(string Name);

public sealed record Dog(string Name, string Breed) : Animal(Name);

public sealed record NotifyJob(Channel Channel) : IJob;

[JsonDerivedType(typeof(EmailChannel), "email")]
[JsonDerivedType(typeof(SmsChannel), "sms")]
public abstract record Channel;

public sealed record EmailChannel(string Address) : Channel;

public sealed record SmsChannel(string Number) : Channel;

/// <summary>A job type registered as a polymorphic base; it declares only <see cref="CardPayment"/>.</summary>
[JsonDerivedType(typeof(CardPayment), "card")]
public abstract record PaymentJob : IJob;

public sealed record CardPayment(string Last4) : PaymentJob;

public sealed record CashPayment(int Amount) : PaymentJob;

public sealed record ContextJob(string RecipientAddress, int RetryCount) : IJob;

/// <summary>A job whose handler waits until its token is signalled, then throws OperationCanceledException.</summary>
public sealed record TokenJob : IJob;

public sealed class TokenJobHandler : IJobHandler<TokenJob>
{
    public async Task HandleAsync(TokenJob job, JobContext ctx, CancellationToken ct) => await Task.Delay(Timeout.Infinite, ct);
}

/// <summary>A job whose payload size a test sets through its data.</summary>
public sealed record BlobJob(string Data) : IJob;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(ContextJob))]
internal sealed partial class TestJsonContext : JsonSerializerContext;
