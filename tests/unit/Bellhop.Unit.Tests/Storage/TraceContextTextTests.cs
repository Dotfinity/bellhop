using Bellhop.Storage;

namespace Bellhop.Tests.Storage;

/// <summary>The trace id of a stored traceparent, which the job detail page shows: null for any traceparent that is not valid.</summary>
public sealed class TraceContextTextTests
{
    private const string _traceId = "0af7651916cd43dd8448eb211c80319c";

    [Theory]
    [InlineData("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01")]
    [InlineData("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-00")]
    // .NET 11 sets the W3C random flag, so a .NET 10 node of a mixed cluster reads 03 from its jobs.
    [InlineData("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-03")]
    [Trait("Req", "REQ-154")]
    public void FindTraceId_IsTheTraceIdOfAValidTraceparent_WhateverItsFlags(string traceParent) =>
        TraceContextText.FindTraceId(traceParent).Should().Be(_traceId);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-traceparent")]
    [InlineData("ff-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01")]
    [InlineData("00-00000000000000000000000000000000-b7ad6b7169203331-01")]
    [InlineData("00-0af7651916cd43dd8448eb211c80319c-0000000000000000-01")]
    [InlineData("00-0AF7651916CD43DD8448EB211C80319C-b7ad6b7169203331-01")]
    [InlineData("00-0af7651916cd43dd8448eb211c80319c-B7AD6B7169203331-01")]
    [InlineData("00-0af7651916cd43dd8448eb211c80319-b7ad6b7169203331-01")]
    [InlineData("00-0af7651916cd43dd8448eb211c80319c0-b7ad6b7169203331-01")]
    [InlineData("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-1")]
    [InlineData("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01-")]
    [InlineData(" 00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01")]
    [InlineData("00-0af7651916cd43dd8448eb211c80319c\nb7ad6b7169203331-01")]
    [InlineData("00_0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01")]
    [InlineData("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331X01")]
    [InlineData("00-0af7651916cd43dd8448eb211c8031zz-b7ad6b7169203331-01")]
    [Trait("Req", "REQ-154")]
    public void FindTraceId_IsNull_ForNoTraceparentOrOneThatIsNotValid(string? traceParent) =>
        TraceContextText.FindTraceId(traceParent).Should().BeNull();
}
