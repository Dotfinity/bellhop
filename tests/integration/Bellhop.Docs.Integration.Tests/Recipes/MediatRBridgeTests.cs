using Bellhop.Docs.Snippets.Recipes;
using Bellhop.Docs.Tests.TestSupport;
using Bellhop.Jobs;
using Bellhop.Testing;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Docs.Tests.Recipes;

/// <summary>
/// The MediatR recipe: a request enqueued as a job is sent through MediatR by the bridge middleware, so its MediatR
/// handler does the work and the job succeeds; without the bridge the guard handler fails it, and an exception from the
/// MediatR handler fails the attempt like any handler's.
/// </summary>
public sealed class MediatRBridgeTests
{
    private readonly RecordingInvoiceMailer _mailer = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The recipe's Bellhop registration, less the worker the harness stands in for; the recipe registers it through a
    // WebApplicationBuilder, which TheRecipesRegistration_RunsARequestEnqueuedAsAJob_ThroughItsMediatRHandler runs.
    private Task<BellhopTestHarness> StartAsync(bool bridged = true) =>
        BellhopTestHarness.StartAsync(
            bellhop =>
            {
                bellhop.AddJob<SendInvoice, SentThroughMediatR<SendInvoice>>();
                if (bridged)
                {
                    bellhop.UseMiddleware<MediatRBridge>(jobType => typeof(IBaseRequest).IsAssignableFrom(jobType));
                }
            },
            services => services
                .AddMediatR(mediatr => mediatr.RegisterServicesFromAssemblyContaining<SendInvoice>())
                .AddSingleton<IInvoiceMailer>(_mailer),
            ct: Ct);

    [Fact]
    [Trait("Req", "NFR-29")]
    [Trait("Req", "TECH-28")]
    public async Task ARequestEnqueuedAsAJob_IsHandledByItsMediatRHandler_AndTheJobSucceeds()
    {
        await using var harness = await StartAsync();
        var invoice = Guid.NewGuid();

        await harness.Client.EnqueueAsync(new SendInvoice(invoice), ct: Ct);
        await harness.RunPendingAsync(Ct);

        _mailer.Sent.Should().Equal(invoice);
        harness.Jobs<SendInvoice>().Should().ContainSingle().Which.State.Should().Be(JobState.Succeeded);
    }

    [Fact]
    [Trait("Req", "NFR-29")]
    [Trait("Req", "TECH-28")]
    public async Task WithoutTheBridge_TheGuardHandlerFailsTheJob_SayingWhatIsMissing()
    {
        await using var harness = await StartAsync(bridged: false);

        var id = (await harness.Client.EnqueueAsync(new SendInvoice(Guid.NewGuid()), ct: Ct)).JobId;
        await harness.RunPendingAsync(Ct);

        _mailer.Sent.Should().BeEmpty();
        harness.Jobs<SendInvoice>().Should().ContainSingle().Which.State.Should().Be(JobState.Failed);
        var failure = (await harness.Store.GetJobHistoryAsync(id, Ct))!.Last(t => t.To == JobState.Failed).Failure!;
        failure.ExceptionType.Should().Be(typeof(InvalidOperationException).FullName);
        failure.Message.Should().Be("SendInvoice is sent through MediatR; add the MediatRBridge middleware for it.");
    }

    [Fact]
    [Trait("Req", "NFR-29")]
    [Trait("Req", "TECH-28")]
    public async Task AMediatRHandlerThatThrows_FailsTheAttempt_AndTheJobIsRetried()
    {
        await using var harness = await StartAsync();
        _mailer.FailWith = new InvalidOperationException("The mail server refused the invoice.");

        var id = (await harness.Client.EnqueueAsync(new SendInvoice(Guid.NewGuid()), ct: Ct)).JobId;
        await harness.RunPendingAsync(Ct);

        harness.Jobs<SendInvoice>().Should().ContainSingle().Which.Should().Match<JobInfo>(job => job.State == JobState.Failed && job.RetryAt != null);
        (await harness.Store.GetJobHistoryAsync(id, Ct))!.Last(t => t.To == JobState.Failed).Failure!.Message
            .Should().Be("The mail server refused the invoice.");

        _mailer.FailWith = null;
        await harness.AdvanceTimeAsync(TimeSpan.FromMinutes(1), Ct);

        harness.Jobs<SendInvoice>().Should().ContainSingle().Which.State.Should().Be(JobState.Succeeded);
        _mailer.Sent.Should().HaveCount(1);
    }

    [Fact]
    [Trait("Req", "NFR-29")]
    [Trait("Req", "TECH-28")]
    public async Task TheRecipesRegistration_RunsARequestEnqueuedAsAJob_ThroughItsMediatRHandler()
    {
        var host = TestWebHost.Create();
        host.Builder.Services.AddSingleton<IInvoiceMailer>(_mailer);
        MediatRRegistration.Register(host.Builder);
        await using var app = host.Builder.Build();
        await app.StartAsync(Ct);
        var invoice = Guid.NewGuid();

        var id = (await app.Services.GetRequiredService<IJobClient>().EnqueueAsync(new SendInvoice(invoice), ct: Ct)).JobId;
        await host.RunUntilAsync(() => host.State(id) == JobState.Succeeded, "the request's job has succeeded");

        _mailer.Sent.Should().Equal(invoice);
        await app.StopAsync(Ct);
    }
}

/// <summary>Records the invoices mailed, or fails each send with <see cref="FailWith"/> while it is set.</summary>
public sealed class RecordingInvoiceMailer : IInvoiceMailer
{
    private readonly List<Guid> _sent = [];

    public Exception? FailWith { get; set; }

    public IReadOnlyList<Guid> Sent
    {
        get
        {
            lock (_sent)
            {
                return [.. _sent];
            }
        }
    }

    public Task SendAsync(Guid invoiceId, CancellationToken ct)
    {
        if (FailWith is { } failure)
        {
            return Task.FromException(failure);
        }

        lock (_sent)
        {
            _sent.Add(invoiceId);
        }

        return Task.CompletedTask;
    }
}
