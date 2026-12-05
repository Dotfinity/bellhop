using Bellhop.Attributes;
using Bellhop.Jobs;
using Bellhop.Serialization;
using WelcomeMessage = Bellhop.Tests.Jobs.Renamed.WelcomeMessage;

namespace Bellhop.Tests.Jobs;

public sealed class JobNameTests
{
    [Fact]
    [Trait("Req", "REQ-101")]
    public void Register_WithoutJobName_UsesTheSimpleTypeName()
    {
        var registration = new JobRegistry().Register(typeof(PlainJob), typeof(PlainJobHandler));

        registration.Name.Should().Be("PlainJob");
        registration.Aliases.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-101")]
    public void Register_NestedTypeWithoutJobName_UsesItsOwnSimpleName()
    {
        var registration = new JobRegistry().Register(typeof(Outer.NestedJob), typeof(NoopHandler<Outer.NestedJob>));

        registration.Name.Should().Be("NestedJob");
    }

    [Fact]
    [Trait("Req", "REQ-101")]
    public void Register_ClosedGenericWithoutJobName_IsRejected()
    {
        var act = () => new JobRegistry().Register(typeof(Envelope<int>), typeof(NoopHandler<Envelope<int>>));

        act.Should().Throw<InvalidOperationException>().WithMessage("*needs a [JobName]*");
    }

    [Fact]
    [Trait("Req", "REQ-101")]
    public void Register_ClosedGenericWithJobName_UsesThatName()
    {
        var registration = new JobRegistry().Register(typeof(NamedEnvelope<int>), typeof(NoopHandler<NamedEnvelope<int>>));

        registration.Name.Should().Be("named-envelope");
    }

    [Fact]
    [Trait("Req", "REQ-101")]
    [Trait("Req", "TECH-18")]
    public void Register_WithJobName_StoresThatNameWhateverTheTypeIsCalled()
    {
        var registration = new JobRegistry().Register(typeof(SendWelcomeEmail), typeof(NoopHandler<SendWelcomeEmail>));

        registration.Name.Should().Be("send-welcome-email");
        registration.Aliases.Should().Equal("welcome-email", "SendWelcome");
    }

    [Fact]
    [Trait("Req", "REQ-101")]
    public void StoredJob_AfterTheTypeIsRenamedAndMoved_ResolvesToTheNewType()
    {
        var before = new JobRegistry();
        var written = before.Register(typeof(SendWelcomeEmail), typeof(NoopHandler<SendWelcomeEmail>));
        var payload = new JobPayloads(new SystemTextJsonJobSerializer()).Write(written, new SendWelcomeEmail("a@example.com"));

        var after = new JobRegistry();
        after.Register(typeof(WelcomeMessage), typeof(NoopHandler<WelcomeMessage>));

        after.TryResolve(written.Name, out var resolved).Should().BeTrue();
        resolved!.JobType.Should().Be<WelcomeMessage>();
        new JobPayloads(new SystemTextJsonJobSerializer()).Read(resolved, payload)
            .Should().Be(new WelcomeMessage("a@example.com"));
    }

    [Theory]
    [Trait("Req", "REQ-101")]
    [Trait("Req", "TECH-18")]
    [InlineData("send-welcome-email")]
    [InlineData("welcome-email")]
    [InlineData("SendWelcome")]
    public void TryResolve_NameOrAlias_GivesTheSameRegistration(string storedName)
    {
        var registry = new JobRegistry();
        var registration = registry.Register(typeof(SendWelcomeEmail), typeof(NoopHandler<SendWelcomeEmail>));

        registry.TryResolve(storedName, out var resolved).Should().BeTrue();

        resolved.Should().BeSameAs(registration);
        resolved!.HandlerType.Should().Be<NoopHandler<SendWelcomeEmail>>();
    }

    [Fact]
    [Trait("Req", "REQ-101")]
    public void NewJob_OfATypeWithAliases_IsStoredUnderItsName()
    {
        var registry = new JobRegistry();
        registry.Register(typeof(SendWelcomeEmail), typeof(NoopHandler<SendWelcomeEmail>));

        registry.TryGet(typeof(SendWelcomeEmail), out var registration).Should().BeTrue();

        registration!.Name.Should().Be("send-welcome-email");
    }

    [Theory]
    [Trait("Req", "REQ-101")]
    [InlineData("send-welcome-emails")]
    [InlineData("Send-Welcome-Email")]
    [InlineData("SendWelcomeEmail")]
    [InlineData("Send the welcome email")]
    [InlineData("")]
    [InlineData(null)]
    public void TryResolve_NameThatIsNeitherNameNorAlias_ResolvesNothing(string? storedName)
    {
        var registry = new JobRegistry();
        registry.Register(typeof(SendWelcomeEmail), typeof(NoopHandler<SendWelcomeEmail>));

        registry.TryResolve(storedName, out var resolved).Should().BeFalse();
        resolved.Should().BeNull();
    }

    [Fact]
    [Trait("Req", "TECH-18")]
    public void JobNameAttribute_TakesTheNameAndHasAliasesAndDisplay()
    {
        var attribute = new JobNameAttribute("n") { Aliases = ["a"], Display = "D" };

        attribute.Name.Should().Be("n");
        attribute.Aliases.Should().Equal("a");
        attribute.Display.Should().Be("D");
        new JobNameAttribute("n").Aliases.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-18")]
    public void Display_DoesNotChangeTheJobsIdentity()
    {
        var registry = new JobRegistry();
        var registration = registry.Register(typeof(SendWelcomeEmail), typeof(NoopHandler<SendWelcomeEmail>));

        registration.Display.Should().Be("Send the welcome email");
        registration.Name.Should().Be("send-welcome-email");
        registry.TryResolve("Send the welcome email", out _).Should().BeFalse();
    }

    [Theory]
    [Trait("Req", "REQ-101")]
    [Trait("Req", "TECH-18")]
    [InlineData(typeof(BlankNameJob), "invalid name \"\"")]
    [InlineData(typeof(PaddedNameJob), "invalid name \" padded\"")]
    [InlineData(typeof(AliasRepeatsNameJob), "\"self\" more than once")]
    [InlineData(typeof(RepeatedAliasJob), "\"again\" more than once")]
    public void Register_InvalidJobName_IsRejected(Type jobType, string reason)
    {
        var act = () => new JobRegistry().Register(jobType, Handlers.Noop(jobType));

        act.Should().Throw<InvalidOperationException>().WithMessage($"*{reason}*");
    }

    [Fact]
    [Trait("Req", "REQ-101")]
    public void Register_TwoTypesWithTheSameSimpleName_FailsNamingBoth()
    {
        var registry = new JobRegistry();
        registry.Register(typeof(PlainJob), typeof(PlainJobHandler));

        var act = () => registry.Register(typeof(Renamed.PlainJob), typeof(NoopHandler<Renamed.PlainJob>));

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*\"PlainJob\"*Bellhop.Tests.Jobs.Renamed.PlainJob*Bellhop.Tests.TestSupport.PlainJob*");
        registry.TryResolve("PlainJob", out var resolved).Should().BeTrue();
        resolved!.JobType.Should().Be<PlainJob>();
    }

    [Theory]
    [Trait("Req", "REQ-101")]
    [InlineData(typeof(ClaimsAnotherAliasJob))]
    [InlineData(typeof(NameIsAnotherAliasJob))]
    public void Register_NameOrAliasAlreadyUsedByAnotherJob_FailsAndAddsNothing(Type jobType)
    {
        var registry = new JobRegistry();
        registry.Register(typeof(SendWelcomeEmail), typeof(NoopHandler<SendWelcomeEmail>));

        var act = () => registry.Register(jobType, Handlers.Noop(jobType));

        act.Should().Throw<InvalidOperationException>().WithMessage("*\"welcome-email\"*SendWelcomeEmail (as its alias)*");
        registry.Registrations.Should().ContainSingle();
        registry.TryResolve("welcome-email", out var resolved).Should().BeTrue();
        resolved!.JobType.Should().Be<SendWelcomeEmail>();
    }

    [Fact]
    [Trait("Req", "REQ-101")]
    public void Register_ClaimingAnotherJobsName_SaysItIsTheName()
    {
        var registry = new JobRegistry();
        registry.Register(typeof(SendWelcomeEmail), typeof(NoopHandler<SendWelcomeEmail>));

        var act = () => registry.Register(typeof(WelcomeMessage), typeof(NoopHandler<WelcomeMessage>));

        act.Should().Throw<InvalidOperationException>().WithMessage("*\"send-welcome-email\"*(as its name)*");
    }

    [Fact]
    [Trait("Req", "REQ-101")]
    public void Register_SameJobAndHandlerTwice_IsANoOp()
    {
        var registry = new JobRegistry();
        var first = registry.Register(typeof(PlainJob), typeof(PlainJobHandler));

        var second = registry.Register(typeof(PlainJob), typeof(PlainJobHandler));

        second.Should().BeSameAs(first);
        registry.Registrations.Should().ContainSingle();
    }

    [Fact]
    [Trait("Req", "REQ-101")]
    public void Register_SecondHandlerForAJob_Fails()
    {
        var registry = new JobRegistry();
        registry.Register(typeof(PlainJob), typeof(PlainJobHandler));

        var act = () => registry.Register(typeof(PlainJob), typeof(NoopHandler<PlainJob>));

        act.Should().Throw<InvalidOperationException>().WithMessage("*exactly one handler*");
        registry.TryGet(typeof(PlainJob), out var registration).Should().BeTrue();
        registration!.HandlerType.Should().Be<PlainJobHandler>();
    }

    [Fact]
    [Trait("Req", "REQ-101")]
    public async Task Register_ConcurrentlyForOneName_ExactlyOneWins()
    {
        var registry = new JobRegistry();
        using var start = new ManualResetEventSlim();

        var attempts = new[] { typeof(PlainJob), typeof(Renamed.PlainJob) }
            .Select(type => Task.Run(
                () =>
                {
                    start.Wait(TestContext.Current.CancellationToken);
                    return registry.Register(type, type == typeof(PlainJob) ? typeof(PlainJobHandler) : typeof(NoopHandler<Renamed.PlainJob>));
                },
                TestContext.Current.CancellationToken))
            .ToList();
        start.Set();

        var outcomes = await Task.WhenAll(attempts.Select(async a =>
        {
            try
            {
                return await a;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }));

        var winner = outcomes.Should().ContainSingle(o => o != null).Subject!;
        registry.TryResolve("PlainJob", out var resolved).Should().BeTrue();
        resolved.Should().BeSameAs(winner);
    }
}
