using Bellhop.Storage;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The argument checks every store makes: each refuses a value no store can keep with the message and parameter name
/// the store contract gives, and passes a valid one.
/// </summary>
public sealed class StoreArgumentsTests
{
    [Fact]
    [Trait("Req", "TECH-31")]
    public void RequireQueue_PassesAValidQueue_AndRefusesNullOrAnInvalidOne_NamingTheQueue()
    {
        StoreArguments.RequireQueue("emails");

        FluentActions.Invoking(static () => StoreArguments.RequireQueue(null!))
            .Should().Throw<ArgumentNullException>().WithParameterName("queue");
        FluentActions.Invoking(static () => StoreArguments.RequireQueue(" emails"))
            .Should().Throw<ArgumentException>().WithParameterName("queue").WithMessage("The queue is not valid. *");
        FluentActions.Invoking(static () => StoreArguments.RequireQueue(new string('q', NewJob.MaxQueueLength + 1)))
            .Should().Throw<ArgumentException>().WithParameterName("queue").WithMessage("The queue is not valid. *");
    }

    [Fact]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "REQ-327")]
    public void RequireThrottleKey_PassesAValidKey_AndRefusesNullOrAnInvalidOne_NamingTheKey()
    {
        StoreArguments.RequireThrottleKey("tenant-7");

        FluentActions.Invoking(static () => StoreArguments.RequireThrottleKey(null!))
            .Should().Throw<ArgumentNullException>().WithParameterName("key");
        FluentActions.Invoking(static () => StoreArguments.RequireThrottleKey("tenant\u00017"))
            .Should().Throw<ArgumentException>().WithParameterName("key").WithMessage("The key is not valid. *");
        FluentActions.Invoking(static () => StoreArguments.RequireThrottleKey(new string('k', NewJob.MaxThrottleKeyLength + 1)))
            .Should().Throw<ArgumentException>().WithParameterName("key").WithMessage("The key is not valid. *");
    }

    [Fact]
    [Trait("Req", "TECH-32")]
    public void ValidateEntry_PassesAValidEntry_AndABlankValue_AndRefusesABlankIndexOrTooLongText()
    {
        StoreArguments.ValidateEntry("order", "A-17");
        StoreArguments.ValidateEntry("order", " ");

        FluentActions.Invoking(static () => StoreArguments.ValidateEntry(null!, "A-17"))
            .Should().Throw<ArgumentNullException>().WithParameterName("index");
        FluentActions.Invoking(static () => StoreArguments.ValidateEntry(" ", "A-17"))
            .Should().Throw<ArgumentException>().WithParameterName("index");
        FluentActions.Invoking(static () => StoreArguments.ValidateEntry(new string('i', IJobIndex.MaxIndexLength + 1), "A-17"))
            .Should().Throw<ArgumentException>().WithParameterName("index");
        FluentActions.Invoking(static () => StoreArguments.ValidateEntry("order", null!))
            .Should().Throw<ArgumentNullException>().WithParameterName("value");
        FluentActions.Invoking(static () => StoreArguments.ValidateEntry("order", ""))
            .Should().Throw<ArgumentException>().WithParameterName("value");
        FluentActions.Invoking(static () => StoreArguments.ValidateEntry("order", new string('v', IJobIndex.MaxValueLength + 1)))
            .Should().Throw<ArgumentException>().WithParameterName("value");
    }

    [Fact]
    [Trait("Req", "TECH-30")]
    public void RequireParameters_PassesNoneOrValidOnes_AndRefusesAnyThatCannotBeStored_UnderTheGivenName()
    {
        StoreArguments.RequireParameters(null, "outcome");
        StoreArguments.RequireParameters(new Dictionary<string, string>(), "outcome");
        StoreArguments.RequireParameters(new Dictionary<string, string> { ["region"] = "eu", ["attempt"] = "2" }, "outcome");

        FluentActions.Invoking(static () => StoreArguments.RequireParameters(new Dictionary<string, string> { [" region"] = "eu" }, "outcome"))
            .Should().Throw<ArgumentException>().WithParameterName("outcome").WithMessage("A parameter cannot be stored. *");
        FluentActions.Invoking(static () => StoreArguments.RequireParameters(new Dictionary<string, string> { ["region"] = "" }, "outcome"))
            .Should().Throw<ArgumentException>().WithParameterName("outcome").WithMessage("A parameter cannot be stored. *");
        FluentActions.Invoking(static () => StoreArguments.RequireParameters(new Dictionary<string, string> { ["region"] = null! }, "outcome"))
            .Should().Throw<ArgumentNullException>().WithParameterName("outcome");
    }

    [Fact]
    [Trait("Req", "TECH-31")]
    public void LeasePastLatestTime_NamesTheParameterAndTheDuration()
    {
        var error = StoreArguments.LeasePastLatestTime("leaseDuration", TimeSpan.FromMinutes(5));

        error.ParamName.Should().Be("leaseDuration");
        error.ActualValue.Should().Be(TimeSpan.FromMinutes(5));
        error.Message.Should().StartWith("The store's time plus the lease duration is not a representable time.");
    }
}
