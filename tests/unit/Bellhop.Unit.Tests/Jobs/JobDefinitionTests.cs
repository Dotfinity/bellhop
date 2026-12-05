using System.Reflection;
using Bellhop.Jobs;

namespace Bellhop.Tests.Jobs;

public sealed class JobDefinitionTests
{
    [Fact]
    [Trait("Req", "TECH-14")]
    public void Register_PlainJobAndHandler_IsAccepted()
    {
        var registry = new JobRegistry();

        var registration = registry.Register(typeof(PlainJob), typeof(PlainJobHandler));

        registration.JobType.Should().Be<PlainJob>();
        registration.ResultType.Should().BeNull();
        registration.HandlerType.Should().Be<PlainJobHandler>();
        registration.HandlerServiceType.Should().Be<IJobHandler<PlainJob>>();
    }

    [Fact]
    [Trait("Req", "TECH-14")]
    public void Register_ResultJobAndHandler_IsAccepted()
    {
        var registry = new JobRegistry();

        var registration = registry.Register(typeof(SumJob), typeof(SumJobHandler));

        registration.ResultType.Should().Be<int>();
        registration.HandlerServiceType.Should().Be<IJobHandler<SumJob, int>>();
    }

    [Theory]
    [Trait("Req", "TECH-14")]
    [InlineData(typeof(NotAJob), "implements neither IJob nor IJob<TResult>")]
    [InlineData(typeof(BothShapesJob), "more than one of IJob and IJob<TResult>")]
    [InlineData(typeof(TwoResultsJob), "more than one of IJob and IJob<TResult>")]
    [InlineData(typeof(Envelope<>), "open generic")]
    public void Register_TypeThatIsNotExactlyOneJobShape_IsRejected(Type jobType, string reason)
    {
        var registry = new JobRegistry();

        var act = () => registry.Register(jobType, typeof(PlainJobHandler));

        act.Should().Throw<InvalidOperationException>().WithMessage($"*{reason}*");
        registry.Registrations.Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "TECH-15")]
    [InlineData(typeof(PlainJob), typeof(NoopHandler<BareJob>), "does not implement IJobHandler<PlainJob>")]
    [InlineData(typeof(SumJob), typeof(PlainJobHandler), "does not implement IJobHandler<SumJob, Int32>")]
    [InlineData(typeof(PlainJob), typeof(AbstractHandler), "concrete, non-generic class")]
    [InlineData(typeof(PlainJob), typeof(NoopHandler<>), "concrete, non-generic class")]
    public void Register_HandlerOfAnotherShapeOrJob_IsRejected(Type jobType, Type handlerType, string reason)
    {
        var registry = new JobRegistry();

        var act = () => registry.Register(jobType, handlerType);

        act.Should().Throw<InvalidOperationException>().WithMessage($"*{reason}*");
    }

    [Fact]
    [Trait("Req", "TECH-15")]
    public async Task HandleAsync_PlainHandler_IsCalledWithTheJobContextAndToken()
    {
        var handler = new PlainJobHandler();
        var job = new PlainJob("a@example.com", 2);
        var context = JobContext.CreateForTest();
        using var cancellation = new CancellationTokenSource();

        await InvokeThroughContract(handler, job, context, cancellation.Token);

        var call = handler.Calls.Should().ContainSingle().Subject;
        call.Job.Should().BeSameAs(job);
        call.Context.Should().BeSameAs(context);
        call.Token.Should().Be(cancellation.Token);
    }

    [Fact]
    [Trait("Req", "TECH-15")]
    public async Task HandleAsync_ResultHandler_ReturnsTheResult()
    {
        var handler = new SumJobHandler();
        var context = JobContext.CreateForTest();

        var result = await InvokeThroughContract(handler, new SumJob(2, 3), context, TestContext.Current.CancellationToken);

        result.Should().Be(5);
        handler.Calls.Should().ContainSingle().Which.Context.Should().BeSameAs(context);
    }

    private static Task InvokeThroughContract<TJob>(IJobHandler<TJob> handler, TJob job, JobContext context, CancellationToken token)
        where TJob : IJob =>
        handler.HandleAsync(job, context, token);

    private static Task<TResult> InvokeThroughContract<TJob, TResult>(
        IJobHandler<TJob, TResult> handler, TJob job, JobContext context, CancellationToken token)
        where TJob : IJob<TResult> =>
        handler.HandleAsync(job, context, token);

    [Fact]
    [Trait("Req", "TECH-15")]
    public void CoreHandlerContracts_OfferExactlyOneShapeEach()
    {
        var handlerContracts = typeof(IJob).Assembly.GetExportedTypes()
            .Where(t => t.Name.Contains("Handler", StringComparison.Ordinal))
            .ToList();

        handlerContracts.Should().BeEquivalentTo([typeof(IJobHandler<>), typeof(IJobHandler<,>)]);

        var plain = typeof(IJobHandler<>).GetMethods().Should().ContainSingle().Subject;
        plain.Name.Should().Be("HandleAsync");
        plain.ReturnType.Should().Be<Task>();
        ParameterTypes(plain).Should().Equal(typeof(IJobHandler<>).GetGenericArguments()[0], typeof(JobContext), typeof(CancellationToken));

        var withResult = typeof(IJobHandler<,>).GetMethods().Should().ContainSingle().Subject;
        var arguments = typeof(IJobHandler<,>).GetGenericArguments();
        withResult.Name.Should().Be("HandleAsync");
        withResult.ReturnType.Should().Be(typeof(Task<>).MakeGenericType(arguments[1]));
        ParameterTypes(withResult).Should().Equal(arguments[0], typeof(JobContext), typeof(CancellationToken));
    }

    [Fact]
    [Trait("Req", "TECH-14")]
    public void CoreApi_TakesNoExpression()
    {
        var parameters = typeof(IJob).Assembly.GetExportedTypes()
            .SelectMany(t => t.GetMethods().Cast<MethodBase>().Concat(t.GetConstructors()))
            .SelectMany(m => m.GetParameters());

        parameters.Should().NotContain(p => typeof(System.Linq.Expressions.Expression).IsAssignableFrom(p.ParameterType));
    }

    private static Type[] ParameterTypes(MethodInfo method) => method.GetParameters().Select(p => p.ParameterType).ToArray();
}
