using System.Collections.Immutable;
using System.Text;
using Bellhop.Dashboard.Endpoints;

namespace Bellhop.Dashboard.Tests.Endpoints;

/// <summary>
/// A body whose properties include one of any JSON value, as a launch's payload is: the value is kept as its JSON text,
/// null is not given, and the other properties are read and refused as an action's are, the problem naming what the
/// body is of.
/// </summary>
public sealed class DashboardRequestBodyTests
{
    private static readonly ImmutableArray<string> _properties = ["name", "payload"];

    [Theory]
    [InlineData("""{"payload":{"a":[1, {"b":null}]},"name":"n"}""", """{"a":[1, {"b":null}]}""")]
    [InlineData("""{"name":"n", "payload" :  [ 1 ,2 ] }""", "[ 1 ,2 ]")]
    [InlineData("""{"payload":"text \u00e9"}""", "\"text \\u00e9\"")]
    [InlineData("""{"payload":7.50}""", "7.50")]
    [InlineData("""{"payload":true}""", "true")]
    [Trait("Req", "REQ-319")]
    public void ARawJsonValue_IsKeptAsItsJsonText(string body, string text)
    {
        Find(body, out var values, out _).Should().BeNull();

        values["payload"].Should().Be(text);
    }

    [Fact]
    [Trait("Req", "REQ-319")]
    public void ANullRawJsonValue_IsGiven_ButHasNoValue()
    {
        Find("""{"payload":null}""", out var values, out var given).Should().BeNull();

        values.Should().BeEmpty();
        given.Should().Equal("payload");
    }

    [Theory]
    [InlineData("""{"payload":{},"name":7}""", "The body's name is not a string.")]
    [InlineData("""{"payload":{},"payload":{}}""", "The body gives payload more than once; give it at most once.")]
    [InlineData("""{"payload":{},"other":"x"}""", "The body has a property a widget does not take; it takes only name, payload.")]
    [InlineData("""{"payload":{"a":}}""", "The body is not a JSON object of a widget's properties: name, payload.")]
    [InlineData("""{"payload":[1]""", "The body is not a JSON object of a widget's properties: name, payload.")]
    [InlineData("""[{"payload":{}}]""", "The body is not a JSON object of a widget's properties: name, payload.")]
    [InlineData("""{"\ud800":"x"}""", "The body is not a JSON object of a widget's properties: name, payload.")]
    [Trait("Req", "REQ-319")]
    [Trait("Req", "TECH-92")]
    public void ABodyThatIsRefused_NamesItsSubject_AndWhy(string body, string problem) =>
        Find(body, out _, out _).Should().Be(problem);

    private static string? Find(string body, out Dictionary<string, string> values, out HashSet<string> given) =>
        DashboardRequestBody.FindProblem(Encoding.UTF8.GetBytes(body), "a widget", _properties, [], ["payload"], out values, out given);
}
