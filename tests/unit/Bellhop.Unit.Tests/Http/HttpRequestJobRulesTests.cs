using Bellhop.Http;

namespace Bellhop.Tests.Http;

/// <summary>
/// What makes an HttpRequestJob one Bellhop sends: no credential header in any letter case and no URL user information,
/// each refused as a credential with advice that points to named HttpClient registrations; no header, method, scheme or
/// limit that would change what the request is; and no problem that quotes a value from the payload.
/// </summary>
public sealed class HttpRequestJobRulesTests
{
    private const string _secret = "sekret-77d0";

    private static readonly Uri _url = new("https://api.example.com/orders");

    private static HttpRequestJob WithHeader(string name, string value = _secret) =>
        new() { Url = _url, Headers = new Dictionary<string, string> { [name] = value } };

    public static TheoryData<string> CredentialHeaders => new(
        "Authorization", "authorization", "AUTHORIZATION", "aUtHoRiZaTiOn",
        "Proxy-Authorization", "proxy-authorization", "PROXY-AUTHORIZATION",
        "Cookie", "cookie", "COOKIE", "cOoKiE");

    public static TheoryData<string> UrlsWithUserInformation => new(
        "https://alice:pw9x@api.example.com/", "https://alice@api.example.com/", "https://:pw9x@api.example.com/",
        "http://al%40ice:pw%3A9x@api.example.com/x", "https://alice:pw9x@127.0.0.1/");

    public static TheoryData<string, HttpRequestJob, string> OtherProblems => new()
    {
        { "Host", WithHeader("Host", "internal.example"), "Host" },
        { "host", WithHeader("host", "internal.example"), "Host" },
        { "Content-Length", WithHeader("Content-Length", "5"), "Content-Length" },
        { "Transfer-Encoding", WithHeader("transfer-encoding", "chunked"), "Transfer-Encoding" },
        { "Connection", WithHeader("Connection", "upgrade"), "Connection" },
        { "Upgrade", WithHeader("Upgrade", "websocket"), "Upgrade" },
        { "Content-Type", WithHeader("content-type", "text/plain"), "ContentType instead" },
        { "CR in a value", WithHeader("X-Note", _secret + "\r\nX-Injected: 1"), "line break" },
        { "LF in a value", WithHeader("X-Note", _secret + "\nX-Injected: 1"), "line break" },
        { "NUL in a value", WithHeader("X-Note", _secret + "\0"), "NUL" },
        { "a space in a name", WithHeader("X Note"), "not a valid HTTP header name" },
        { "a colon in a name", WithHeader("X-Note:"), "not a valid HTTP header name" },
        { "an empty name", WithHeader(""), "not a valid HTTP header name" },
        { "a non-ASCII name", WithHeader("X-Nöte"), "not a valid HTTP header name" },
        { "a body header without a body", WithHeader("Content-Encoding", "gzip"), "describes a body" },
        { "CONNECT", new HttpRequestJob { Url = _url, Method = "CONNECT" }, "Method" },
        { "TRACE", new HttpRequestJob { Url = _url, Method = "TRACE" }, "Method" },
        { "an unknown method", new HttpRequestJob { Url = _url, Method = "PURGE" }, "Method" },
        { "a padded method", new HttpRequestJob { Url = _url, Method = "GET " }, "Method" },
        { "file:", new HttpRequestJob { Url = new Uri("file:///etc/passwd") }, "absolute http or https" },
        { "ftp:", new HttpRequestJob { Url = new Uri("ftp://files.example.com/a") }, "absolute http or https" },
        { "gopher:", new HttpRequestJob { Url = new Uri("gopher://127.0.0.1:6379/_FLUSHALL") }, "absolute http or https" },
        { "ws:", new HttpRequestJob { Url = new Uri("ws://api.example.com/") }, "absolute http or https" },
        { "a relative URL", new HttpRequestJob { Url = new Uri("/orders", UriKind.Relative) }, "absolute http or https" },
        { "no URL", new HttpRequestJob { Url = null! }, "Url is not set" },
        { "a zero timeout", new HttpRequestJob { Url = _url, Timeout = TimeSpan.Zero }, "Timeout" },
        { "a negative timeout", new HttpRequestJob { Url = _url, Timeout = TimeSpan.FromSeconds(-1) }, "Timeout" },
        { "a timeout over a day", new HttpRequestJob { Url = _url, Timeout = TimeSpan.FromDays(1) + TimeSpan.FromTicks(1) }, "Timeout" },
        { "status 99", new HttpRequestJob { Url = _url, AcceptedStatusCodes = [200, 99] }, "AcceptedStatusCodes" },
        { "status 600", new HttpRequestJob { Url = _url, AcceptedStatusCodes = [600] }, "AcceptedStatusCodes" },
        { "a capture limit below 0", new HttpRequestJob { Url = _url, ResponseCaptureLimit = -1 }, "ResponseCaptureLimit" },
        { "a capture limit over 1 MiB", new HttpRequestJob { Url = _url, ResponseCaptureLimit = HttpRequestJob.MaxResponseBodySize + 1 }, "ResponseCaptureLimit" },
        { "a content type without a body", new HttpRequestJob { Url = _url, ContentType = "application/json" }, "no Body" },
        { "a content type that is not one", new HttpRequestJob { Url = _url, Body = "x", ContentType = _secret + "\r\n" }, "media type" },
        { "an empty client name", new HttpRequestJob { Url = _url, ClientName = "" }, "ClientName" },
        { "a padded client name", new HttpRequestJob { Url = _url, ClientName = " rec" }, "ClientName" },
        { "null headers", new HttpRequestJob { Url = _url, Headers = null! }, "Headers or SensitiveHeaders is null" },
        { "null sensitive headers", new HttpRequestJob { Url = _url, SensitiveHeaders = null! }, "Headers or SensitiveHeaders is null" },
        { "a sensitive name that is not a header name", new HttpRequestJob { Url = _url, SensitiveHeaders = ["X Key"] }, "SensitiveHeaders" },
        { "null accepted statuses", new HttpRequestJob { Url = _url, AcceptedStatusCodes = null! }, "AcceptedStatusCodes" },
        { "an invalid predicate", new HttpRequestJob { Url = _url, SuccessPredicate = new HttpSuccessPredicate { Path = "$..x", EqualTo = "ok" } }, "success predicate" },
    };

    [Theory]
    [Trait("Req", "INV-404")]
    [Trait("Req", "INV-408")]
    [MemberData(nameof(CredentialHeaders))]
    public void ACredentialHeader_InAnyLetterCase_IsRefusedAsACredential_PointingToNamedRegistrations(string header)
    {
        var problem = HttpRequestJobRules.Find(WithHeader(header));

        problem.Should().NotBeNull();
        problem!.IsCredential.Should().BeTrue();
        problem.Text.Should().Contain("carries credentials").And.Contain("named HttpClient registration")
            .And.Contain("AddHttpClient(name)").And.Contain("UseForBellhopHttpJobs()").And.Contain("ClientName")
            .And.NotContain(_secret);
    }

    [Theory]
    [Trait("Req", "INV-404")]
    [Trait("Req", "INV-408")]
    [MemberData(nameof(UrlsWithUserInformation))]
    public void AUrlWithUserInformation_IsRefusedAsACredential_WithoutQuotingIt(string url)
    {
        var problem = HttpRequestJobRules.Find(new HttpRequestJob { Url = new Uri(url) });

        problem.Should().NotBeNull(url);
        problem!.IsCredential.Should().BeTrue();
        problem.Text.Should().Contain("user information").And.Contain("named HttpClient registration")
            .And.NotContain("alice").And.NotContain("pw9x");
    }

    [Fact]
    [Trait("Req", "INV-404")]
    public void ACredential_IsReportedAsSuch_WhateverElseIsWrongWithTheJob()
    {
        var job = new HttpRequestJob
        {
            Url = new Uri("ftp://user:pw@files.example.com/"),
            Method = "TRACE",
            Headers = new Dictionary<string, string> { ["Host"] = "x", ["Cookie"] = _secret },
        };

        HttpRequestJobRules.Find(job)!.IsCredential.Should().BeTrue();
    }

    [Theory]
    [Trait("Req", "INV-408")]
    [MemberData(nameof(OtherProblems))]
    public void AJobThatWouldChangeWhatTheRequestIs_IsRefused_WithoutQuotingAValue(string what, HttpRequestJob job, string says)
    {
        var problem = HttpRequestJobRules.Find(job);

        problem.Should().NotBeNull(what);
        problem!.IsCredential.Should().BeFalse(what);
        problem.Text.Should().Contain(says, what).And.NotContain(_secret, what);
    }

    [Fact]
    [Trait("Req", "INV-408")]
    [Trait("Req", "TECH-114")]
    public void AJobWithOtherHeadersOnly_AndEveryLimitAtItsEdge_IsAccepted()
    {
        var job = new HttpRequestJob
        {
            Method = "patch",
            Url = new Uri("http://api.example.com:8080/a?b=c"),
            Headers = new Dictionary<string, string> { ["X-Api-Key"] = _secret, ["Accept"] = "application/json", ["Content-Encoding"] = "identity", ["X-Empty"] = "" },
            SensitiveHeaders = ["X-Api-Key"],
            Body = "{}",
            ContentType = "application/json; charset=utf-8",
            ClientName = new string('c', HttpRequestJobRules.MaxClientNameLength),
            Timeout = TimeSpan.FromDays(1),
            AcceptedStatusCodes = [100, 302, 599],
            SuccessPredicate = new HttpSuccessPredicate { Path = "$.ok", Exists = true },
            ResponseCaptureLimit = HttpRequestJob.MaxResponseBodySize,
        };

        HttpRequestJobRules.Find(job).Should().BeNull();
        HttpRequestJobRules.Find(new HttpRequestJob { Url = _url, ResponseCaptureLimit = 0 }).Should().BeNull();
        HttpRequestJobRules.Find(new HttpRequestJob { Url = _url, ClientName = new string('c', HttpRequestJobRules.MaxClientNameLength + 1) })
            .Should().NotBeNull("a longer client name is refused");
    }

    [Fact]
    [Trait("Req", "TECH-114")]
    public void NothingSet_ButTheUrl_IsAGetThroughTheDefaultClient_AcceptingAny2xx_WithinThirtySeconds_Capturing64KiB()
    {
        var job = new HttpRequestJob { Url = _url };

        (job.Method, job.ClientName, job.Timeout, job.ResponseCaptureLimit).Should().Be(("GET", "Bellhop", TimeSpan.FromSeconds(30), 64 * 1024));
        job.Headers.Should().BeEmpty();
        job.SensitiveHeaders.Should().BeEmpty();
        job.AcceptedStatusCodes.Should().BeEmpty();
        (job.Body, job.ContentType, job.SuccessPredicate).Should().Be((null, null, null));
        HttpRequestJobRules.Find(job).Should().BeNull();
    }
}
