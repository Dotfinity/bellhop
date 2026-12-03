namespace Bellhop.Docs.Tests.TestSupport;

/// <summary>
/// The tests that run a snippet written as a console program, reading Console.In and writing Console.Out: those are the
/// process's, so these tests run on their own, after the tests that run in parallel.
/// </summary>
[CollectionDefinition(DisableParallelization = true)]
public sealed class ConsoleRedirection;
