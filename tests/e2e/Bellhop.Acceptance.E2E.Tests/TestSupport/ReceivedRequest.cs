namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>A request the test's loopback HTTP server received: its method, its path and query, and its body.</summary>
internal sealed record ReceivedRequest(string Method, string Target, string Body);
