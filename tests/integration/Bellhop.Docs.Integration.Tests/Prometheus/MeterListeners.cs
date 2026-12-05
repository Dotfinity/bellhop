namespace Bellhop.Docs.Tests.Prometheus;

/// <summary>
/// The tests that listen to the "Bellhop" meters. A listener sees every Bellhop instance in the process, and while
/// parallel tests started and disposed instances of their own, the scrape lost every Bellhop metric of the instance
/// under test; so these tests run on their own, after the tests that run in parallel.
/// </summary>
[CollectionDefinition(DisableParallelization = true)]
public sealed class MeterListeners;
