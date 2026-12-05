using Bellhop.Jobs;
using Bellhop.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Docs.Tests;

/// <summary>
/// The testing page's example, a test as an application would write it against the getting-started page's jobs: the
/// page shows its region.
/// </summary>
public sealed class TestingPageTests
{
    [Trait("Req", "NFR-28")]
    #region harness-test
    [Fact]
    public async Task RegisteringAUser_SendsTheWelcomeEmail_AndTheFollowUpThreeDaysLater()
    {
        var ct = TestContext.Current.CancellationToken;
        var email = new RecordingEmailSender();
        await using var harness = await BellhopTestHarness.StartAsync(
            bellhop => bellhop
                .AddJob<SendWelcomeEmail, SendWelcomeEmailHandler>()
                .AddJob<SendFollowUpEmail, SendFollowUpEmailHandler>(),
            services => services.AddSingleton<IEmailSender>(email),
            ct: ct);
        var userId = Guid.NewGuid();

        await new RegisterUser(harness.Client).RegisterAsync(new User(userId));
        await harness.RunPendingAsync(ct);

        email.Welcomed.Should().Equal(userId);
        harness.Jobs<SendFollowUpEmail>().Should().ContainSingle().Which.State.Should().Be(JobState.Scheduled);

        await harness.AdvanceTimeAsync(TimeSpan.FromDays(3), ct);

        harness.Jobs<SendFollowUpEmail>().Should().ContainSingle().Which.State.Should().Be(JobState.Succeeded);
    }
    #endregion
}

/// <summary>The test's email sender: it records whom it welcomed.</summary>
public sealed class RecordingEmailSender : IEmailSender
{
    private readonly List<Guid> _welcomed = [];

    public IReadOnlyList<Guid> Welcomed => _welcomed;

    public Task SendWelcomeAsync(Guid userId, CancellationToken ct)
    {
        _welcomed.Add(userId);
        return Task.CompletedTask;
    }

    public Task SendFollowUpAsync(Guid userId, CancellationToken ct) => Task.CompletedTask;
}
