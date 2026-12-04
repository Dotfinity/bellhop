using static Bellhop.Storage.Conformance.Checks.PagedReadStoreChecks;

namespace Bellhop.Storage.Conformance;

/// <summary>
/// The paged reads the dashboard's lists use: nodes, recurring jobs, dashboard API keys and queues, each read a page at a
/// time after a cursor, ascending by name in one order for every page, so walking the pages gives every record once as
/// the unpaged read gives it; and the samples and last outcomes of one page's nodes and recurring jobs, read for the
/// names given alone.
/// </summary>
public abstract class PagedReadConformance : StoreConformance
{
    /// <summary>
    /// Nodes are paged by node id, ordinally or by code point, every page size giving each node once in one order, as
    /// GetNodesAsync reads it; a cursor need not be a node's id.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-313")]
    public Task Nodes_ArePagedByNode_EachOnce_InOneOrder_AsTheUnpagedReadGivesThem() =>
        StoreCheckAsync(s => Nodes_ArePagedByNode_EachOnce_InOneOrder_AsTheUnpagedReadGivesThemAsync(s.Store));

    /// <summary>
    /// The nodes seen since a time are paged by node id, in the order the nodes' page reads them: those whose record holds
    /// a heartbeat in the window and those with a sample in it, each once, a worker node with its record and a node without
    /// the worker with none; samples are not judged when no time is given for them.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-313")]
    public Task SeenNodes_ArePagedByNode_ThoseWithAHeartbeatOrASampleInTheWindow_EachOnce_WithTheirRecords() =>
        StoreCheckAsync(s => SeenNodes_ArePagedByNode_ThoseWithAHeartbeatOrASampleInTheWindow_EachOnce_WithTheirRecordsAsync(s.Store));

    /// <summary>
    /// The latest heartbeat is the newest of the records GetNodesAsync reads, a stopped node's included; a node's samples
    /// are no heartbeat; null while no node has sent one.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-307")]
    public Task LatestHeartbeat_IsTheLatestOfTheRecordsTheNodesReadGives_StoppedOnesIncluded() =>
        StoreCheckAsync(s => LatestHeartbeat_IsTheLatestOfTheRecordsTheNodesReadGives_StoppedOnesIncludedAsync(s.Store));

    /// <summary>
    /// Recurring jobs are paged by name, ordinally or by code point, every page size giving each stored job once in its
    /// current version, as GetRecurringJobsAsync reads it, and none removed; a cursor need not be a job's name.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-310")]
    public Task RecurringJobs_ArePagedByName_EachOnce_InOneOrder_AsTheUnpagedReadGivesThem() =>
        StoreCheckAsync(s => RecurringJobs_ArePagedByName_EachOnce_InOneOrder_AsTheUnpagedReadGivesThemAsync(s.Store));

    /// <summary>
    /// Dashboard API keys are paged by name ordinally, in every state, every page size giving each key once as
    /// GetApiKeysAsync reads it; a cursor need not be a key's name.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-337")]
    public Task ApiKeys_ArePagedByName_EachOnce_Ordinally_AsTheUnpagedReadGivesThem() =>
        StoreCheckAsync(s => ApiKeys_ArePagedByName_EachOnce_Ordinally_AsTheUnpagedReadGivesThemAsync(s.Store));

    /// <summary>
    /// A dashboard's page of API keys holds its own keys alone, compared exactly, however the others' names interleave
    /// with them, so neither a page nor its last name reveals another dashboard's key; a key is read by its name alone.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-337")]
    public Task ApiKeys_ArePagedPerDashboard_AndNoPageOrCursorHoldsAnotherDashboardsKey() =>
        StoreCheckAsync(s => ApiKeys_ArePagedPerDashboard_AndNoPageOrCursorHoldsAnotherDashboardsKeyAsync(s.Store));

    /// <summary>
    /// Queues are paged by name, those with an enqueued job of the namespace or a setting alone, each with the depth
    /// GetQueueDepthsAsync counts and the settings GetProcessingControlsAsync reads; a queue whose jobs are scheduled,
    /// processing or finished, or whose setting was removed, is not listed.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-312")]
    public Task Queues_ArePagedByName_WithTheirDepthsAndSettings_ThoseWithAnEnqueuedJobOrASettingAlone() =>
        StoreCheckAsync(s => Queues_ArePagedByName_WithTheirDepthsAndSettings_ThoseWithAnEnqueuedJobOrASettingAloneAsync(s.Store));

    /// <summary>
    /// The samples of the nodes named are GetNodeSamplesAsync's samples of those nodes, in its order, each once however
    /// often its node is named; an unknown node adds none, and a read of the most nodes it takes reads every one's.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-314")]
    public Task SamplesOfNodes_AreTheUnpagedReadsSamplesOfTheNodesNamed_InItsOrder() =>
        StoreCheckAsync(s => SamplesOfNodes_AreTheUnpagedReadsSamplesOfTheNodesNamed_InItsOrderAsync(s.Store));

    /// <summary>
    /// The last outcomes of the names given are those GetLastOutcomeAsync reads one at a time, a removed job's included;
    /// a name with none has no entry.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-310")]
    public Task LastOutcomes_AreTheOutcomesOfTheNamesGiven_AsTheSingleReadGivesEach() =>
        StoreCheckAsync(s => LastOutcomes_AreTheOutcomesOfTheNamesGiven_AsTheSingleReadGivesEachAsync(s.Store));

    /// <summary>
    /// Each namespace pages its own nodes, recurring jobs, keys and queues and reads its own samples, while a queue's
    /// settings, which every namespace shares, list it in each.
    /// </summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "INV-125")]
    [MemberData(nameof(NamespaceConformance.Pairs), MemberType = typeof(NamespaceConformance))]
    public Task EachNamespace_PagesItsOwnRecords_AndTheSettingsEveryNamespaceShares(string a, string b) =>
        StoreCheckAsync(
            async s => await EachNamespace_PagesItsOwnRecords_AndTheSettingsEveryNamespaceSharesAsync(await s.ForNamespaceAsync(a, Ct), await s.ForNamespaceAsync(b, Ct)),
            StoreCapabilities.Namespaces);

    /// <summary>
    /// Counts outside 1 to 1000, cursors no store can keep, lists of names that are null, too long or hold an invalid
    /// name, and cancelled calls are refused with the documented exception, and change nothing.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "NFR-16")]
    public Task InvalidArguments_AndCancelledCalls_AreRefusedWithTheDocumentedException_AndChangeNothing() =>
        StoreCheckAsync(s => InvalidArguments_AndCancelledCalls_AreRefusedWithTheDocumentedException_AndChangeNothingAsync(s.Store));
}
