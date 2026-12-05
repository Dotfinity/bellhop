using System.Globalization;
using System.Reflection;
using Bellhop.Execution;
using Bellhop.Hosting;
using Bellhop.Http;
using Bellhop.Jobs;
using Bellhop.Notifications;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Bellhop.Throttling;

namespace Bellhop.Tests;

/// <summary>
/// Stores keep enum values as numbers, and logs, configuration and code use the names, so neither may change. A
/// failure here is a breaking change: add a member with a new value instead of renaming or renumbering one.
/// </summary>
public sealed class EnumValuesTests
{
    private static readonly Dictionary<Type, string> _pinned = new()
    {
        [typeof(ApiKeyRevocationOutcome)] = "Revoked=0 NotActive=1 NotFound=2",
        [typeof(ApiKeyScope)] = "View=0 Operate=1",
        [typeof(ApiKeyState)] = "Active=0 Revoked=1 Expired=2",
        [typeof(AttemptDetachment)] = "Abandoned=0 LeaseLost=1",
        [typeof(BatchState)] = "Open=0 Succeeded=1 Completed=2",
        [typeof(ContinuationCondition)] = "OnSuccess=0 OnFailure=1 OnCompletion=2 OnBatchSucceeded=3 OnBatchCompleted=4",
        [typeof(DuplicatePolicy)] = "Ignore=0 Error=1 ReplaceSchedule=2",
        [typeof(JobClaimByIdOutcome)] = "Claimed=0 NotEnqueued=1 ProcessingControls=2 ConcurrencyKeyHeld=3 RateLimitReached=4",
        [typeof(JobCreationOutcome)] = "Created=0 Duplicate=1 Rescheduled=2",
        [typeof(JobLogAppendOutcome)] = "Appended=0 Truncated=1 NotHeld=2",
        [typeof(JobState)] = "Scheduled=0 Enqueued=1 Processing=2 Succeeded=3 Failed=4 DeadLettered=5 Cancelled=6 Awaiting=7 Unroutable=8",
        [typeof(JobTransitionReason)] =
            "Created=0 Promoted=1 Claimed=2 Succeeded=3 Unroutable=4 HandlerRegistered=5 Failed=6 AttemptsExhausted=7 RetryDeclined=8 PermanentFailure=9 Interrupted=10 Timeout=11 Shutdown=12 Cancelled=13 Requeued=14 Superseded=15 InlineFailure=16 ConditionNotMet=17 ParentCancelled=18 ParentSucceeded=19 ParentDeadLettered=20 ParentRemoved=21 BatchSucceeded=22 BatchCompleted=23 BatchRemoved=24 DuplicateAfterReset=25 RecreatedAfterReset=26",
        [typeof(JobRequeueOutcome)] = "Requeued=0 StateRefused=1 KeyHeld=2",
        [typeof(LaunchKind)] = "RunNow=0 Schedule=1 Recurring=2",
        [typeof(MisfirePolicy)] = "RunOnce=0 Skip=1 RunAll=2",
        [typeof(NodeStartupStage)] = "NeedsNoStore=0 ReadsStoredData=1 Reconcile=2",
        [typeof(NodeState)] = "NotStarted=0 Starting=1 Running=2 StartupFailed=3 Stopped=4 Draining=5",
        [typeof(NotificationChannelType)] = "Webhook=0 Slack=1 Teams=2 Logger=3",
        [typeof(NotificationDeliveryState)] = "Pending=0 Sent=1 Suppressed=2 Failed=3",
        [typeof(NotificationRuleOrigin)] = "Code=0 Configuration=1",
        [typeof(NotificationTrigger)] = "DeadLettered=0 RepeatedFailures=1 FailureRate=2 RecurringLate=3 NodeLost=4 QueueDepth=5 ThrottleStarved=6",
        [typeof(OrphanPolicy)] = "Orphan=0 Delete=1",
        [typeof(OutboundRule)] = "DestinationAllowlist=0 PrivateAddress=1 PayloadCredentials=2",
        [typeof(OverlapPolicy)] = "Skip=0 Queue=1 Allow=2 CancelPrevious=3",
        [typeof(RateLimitWindow)] = "Fixed=0 Sliding=1",
        [typeof(RecurringJobOrigin)] = "Code=0 Runtime=1 Configuration=2",
        [typeof(RecurringJobOutcomeKind)] = "Succeeded=0 DeadLettered=1 Cancelled=2 Skipped=3",
        [typeof(RecurringJobRejection)] = "NameTaken=0 DefinedInCode=1 DefinedInConfiguration=2 WouldBeRecreated=3 NotFound=4 Orphaned=5 Changed=6",
        [typeof(RecurringJobState)] = "Active=0 Paused=1 Orphaned=2",
        [typeof(RecurringMissDropReason)] = "MisfirePolicy=0 ScheduleChange=1 Paused=2 Orphaned=3 Removed=4",
        [typeof(RecurringOccurrenceSkipReason)] = "Overlap=0 QueueFull=1 Paused=2 Orphaned=3 Removed=4",
        [typeof(RecurringOccurrenceState)] = "Waiting=0 Started=1 Skipped=2",
        [typeof(StoreCapabilities)] = "None=0 TransactionalEnqueue=1 PushNotifications=2 ResultStorage=4 Namespaces=8",
        [typeof(StoreResetAcknowledgementOutcome)] = "Acknowledged=0 AlreadyAcknowledged=1 NoneRecorded=2 AnotherRecorded=3",
        [typeof(TimeMode)] = "Utc=0 Local=1",
        [typeof(WriteRenewal)] = "Refused=0 Renewed=1 Unknown=2",
    };

    [Fact]
    [Trait("Req", "NFR-20")]
    public void EveryEnumInTheCore_IsPinned() =>
        typeof(JobState).Assembly.GetTypes().Where(type => type.IsEnum).Select(type => type.FullName).Should().BeEquivalentTo(_pinned.Keys.Select(type => type.FullName));

    [Fact]
    [Trait("Req", "NFR-20")]
    public void EnumNamesAndValues_NeverChange()
    {
        foreach (var (type, expected) in _pinned)
        {
            Describe(type).Should().Be(expected, $"{type.Name}'s names and values are a contract");
        }
    }

    private static string Describe(Type type) =>
        string.Join(
            " ",
            type.GetFields(BindingFlags.Public | BindingFlags.Static)
                .Select(field => (field.Name, Value: Convert.ToInt64(field.GetRawConstantValue(), CultureInfo.InvariantCulture)))
                .OrderBy(member => member.Value)
                .ThenBy(member => member.Name, StringComparer.Ordinal)
                .Select(member => string.Create(CultureInfo.InvariantCulture, $"{member.Name}={member.Value}")));
}
