namespace Bellhop.Dashboard.Tests.Network;

/// <summary>
/// The tests that listen to the runtime's networking events. A listener hears the whole process, so these tests run on
/// their own, after the tests that run in parallel, and hear no other test's connections.
/// </summary>
[CollectionDefinition(DisableParallelization = true)]
public sealed class NetworkListeners;
