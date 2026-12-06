# The dashboard

## The dashboard's lists

Every list the dashboard shows is read a page at a time, so a page costs the same however many jobs, queues, nodes or keys the store holds. A client cannot ask for a larger page than these:

| List | JSON API | One page |
|---|---|---|
| Jobs and dead letters | `GET /jobs/api/jobs` | `limit`, 1 to 100, 50 by default |
| Recurring jobs | `GET /jobs/api/recurring` | 100 |
| A recurring job's occurrences | `GET /jobs/api/recurring/history` | the newest 50, not paged further |
| Queues | `GET /jobs/api/queues` | 100 |
| Nodes | `GET /jobs/api/nodes` and its stream, `GET /jobs/api/nodes/events` | 25 |
| Worker nodes on the overview | `GET /jobs/api/overview` | the first 25 by id of those with a heartbeat in the last 24 hours |
| Tags | `GET /jobs/api/tags` | 100 |
| Throttles | `GET /jobs/api/throttles` | 100 |
| API keys | `GET /jobs/api/keys` | 100 |
| Launches | `GET /jobs/api/launches` | the newest 100, not paged further |
| Notification deliveries | `GET /jobs/api/notifications` | the newest 50, and the newest 50 failed |

A paged answer carries `next`; pass it as `after` to read the following page, and it is `null` on the last one. The pages have **First page** and **Next page** links, and the page's `after` in their address. A record kept while a client pages through is listed once; one added or removed meanwhile may or may not be. The API keys page reads only the keys created on its own dashboard, so no page or `next` names another dashboard's key. The nodes page reads only the nodes seen in its 24 hours, so a page is never short while more follow.

A page of the jobs list walks the index of one filter it gives and stops once the page is full, except for a creation time range given alone. On PostgreSQL, SQL Server and SQLite such a page reads every job created in the range, below the page's `after`, and sorts them, however few it shows: a day's range reads that day's jobs, and a broad one, such as everything created before yesterday, nearly the whole table, again for each page. Add a state, name, queue or parent to the range, and the page walks that filter's jobs instead.

## The job page

A job's page stays live while it is open. It reads the job over a Server-Sent Events stream of its own, `GET {path}/api/jobs/{id}/events`, which the server reads from the store once per `PollInterval` (1 second by default), so a captured line or a progress report shows within one interval of being stored, also when the job runs on another node. Where the browser has no EventSource, a proxy refuses or buffers the stream, or nothing arrives within 10 seconds, the page reads `GET {path}/api/jobs/{id}` every 2 seconds instead. When the job is deleted or removed by retention, the page says the job is not found.

The search box above the captured log shows only the lines that contain its text, in any letter case, in their message, category, property names and values, or exception. It runs in the page, over every captured line of the job, which the page holds whole (a log is at most `CapturedLogLimit`, 256 KB by default), including the lines that arrive while it is open. Lines are masked before they leave the server, so searching for a `[Sensitive]` value finds nothing.

The jobs list shows each job's progress as a bar with its percentage, and reads its page again every 2 seconds while it shows a processing job. A list shows only the fraction; the progress message is on the job's page, masked with the job's own values.

The Relations section shows the job's direct relations: its parent, and whether the job continues it (on success, on failure or on completion) or was created by it; its batch, as one node with its name, state and member count, however many members it has; and its first 50 children, with a link to the jobs list filtered by parent for the rest. Each job shows its state, which updates while the page is open. A parent or batch that is no longer stored shows its id. The rest of a chain is a link away, on the parent's or a child's page.

### Links to the application

`AddJobLink<TJob>(text, url)` puts a link on the page of each job of a type, to a page of the application's own. The function computes the URL from the job, read from its payload. Here each order review links to its order:

<!-- snippet: docs/snippets/Bellhop.Docs.Snippets/Operations/ReviewOrder.cs#job-link-job -->
```csharp
[JobName("review-order")]
public sealed record ReviewOrder(Guid OrderId, [Sensitive] string CardToken) : IJob;

public sealed class ReviewOrderHandler : IJobHandler<ReviewOrder>
{
    public Task HandleAsync(ReviewOrder job, JobContext ctx, CancellationToken ct) => Task.CompletedTask;
}
```

<!-- snippet: docs/snippets/Bellhop.Docs.Snippets/Operations/JobLinks.cs#job-link -->
```csharp
builder.Services.AddBellhop(bellhop => bellhop.AddJob<ReviewOrder, ReviewOrderHandler>());

var app = builder.Build();
app.MapBellhopDashboard("/jobs")
    .RequireAuthorization("Operators")
    .AddJobLink<ReviewOrder>("Open the order", job => new Uri($"https://shop.example/orders/{job.OrderId}"));
```

- **Only an absolute http or https URL is shown.** A function that returns null shows no link.
- **A function that throws, or a payload that cannot be read**, shows no link and logs event 3017. A URL that is not http or https, that depends on a `[Sensitive]` member, or that contains text equal to the value of one, shows no link and logs event 3018, which never quotes the URL. The rest of the page is shown either way. A link is computed on every view of a job's page, so each event is a warning the first time for a job type and cause, and again at most once a minute, and at Debug in between.
- **Lists show no links**, and HTTP jobs get none.
- **The node that serves the dashboard reads the payload**, so it must register the job type with `AddBellhop`, also when it runs no worker. `AddJobLink` throws for a type the node does not register, for the built-in HTTP job, for a second link to one type on one dashboard, and once the host has started.

For a job type with `[Sensitive]` members, such as `ReviewOrder`'s `CardToken`, the function runs twice: with the job as stored, and with those members at their defaults, null even where the type does not allow it. The link is shown only when both calls give the same URL, so no `[Sensitive]` value reaches a link, in any encoding. This fails closed:

- A function that reads a `[Sensitive]` member for anything, even its length in a guard, shows no link (event 3018).
- A URL that changes from call to call, such as one with a nonce or a timestamp, is never shown.
- Side effects of the function run twice.
- When the function throws, event 3017 logs only the exception's type, as its message could quote a `[Sensitive]` value.
- A job that cannot be read without its `[Sensitive]` members, such as one whose member is `required`, shows no link (event 3018).
- The URL is also searched for the text of each `[Sensitive]` value, so a short value, such as a two-digit number, refuses a URL that holds the same digits by chance.
- Where the function branches on a `[Sensitive]` member, whether a link shows can tell a viewer whether that member holds its default.

So compute the URL from the job's other members, the same way on every call, and without side effects.

Proved by `JobEventsTests.ALineAHandlerWritesOnAWorkerNode_ReachesADashboardOnlyNodesStream_OnePollIntervalAfterTheStoreHoldsIt`, `JobEventsTests.AStreamThatCannotOpen_AnswersExactlyAsTheJobsDetail_BeforeAnyStreamByte`, `JobPageBrowserTests.WhileThePageIsOpen_ALineWrittenAndAProgressReported_ShowWithoutAReload`, `JobPageBrowserTests.TheSearch_ShowsOnlyTheLinesContainingTheText_WithoutCase_InTheirMessageCategoryPropertiesOrException_AndSaysHowMany`, `JobPageBrowserTests.SearchingForAnUnmaskedSensitiveValue_FindsNothing_WhileTheLineShowsTheMaskInItsPlace`, `JobsPageBrowserTests.AJobWithProgress_ShowsABarAtItsFractionWithThePercentage_AndAJobWithoutShowsNone`, `DashboardJobsTests.EverySummary_ShowsOnlyTheProgressFraction_AndNullWithout_WhileTheDetailShowsItsWholeReportOnce`, `DashboardJobsTests.TheDetail_ShowsEachJobsConditionParentAndBatch_AndNoJobItIsNotRelatedTo`, `JobPageBrowserTests.TheRelations_ShowTheParentAndBatchAboveTheJob_AndItsChildrenBelow_EachWithItsState_AndNoOtherJob`, `JobPageBrowserTests.ARelatedJobsStateChange_ShowsInTheGraphWithoutAReload`, `JobLinkTests.JobsOfALinkedType_LinkWhereEachComputes_UnderItsNameOrAnAlias_WhileOtherTypesHttpJobsAndListsShowNone`, `JobLinkTests.AUrlThatIsNotAnAbsoluteHttpOrHttpsUrl_ShowsNoLink_AndIsRefusedWithAReason_ThatNeverQuotesIt`, `JobLinkTests.AUrlThatDependsOnASensitiveValue_InAnyForm_OrChangesFromCallToCall_ShowsNoLink_AndIsRefused_WithoutLoggingTheFunctionsException` and `JobLinkTests.AFunctionThatThrowsQuotingASensitiveValue_ForATypeWithMarkedMembers_IsWarnedOfWithItsTypeOnly_AndTheValueIsLoggedNowhere`.

## The nodes page

The nodes page lists the nodes of the application's namespace that sent a heartbeat or took a metrics sample in the last 24 hours, 25 a page by node id, with their latest figures and a chart of each over those 24 hours, in five-minute steps. A node id is new at each start, so a node that stopped drops off the page a day later. A page is found without reading the samples: one probe of the store per node that holds samples, up to the page's last, and the nodes whose heartbeat is within the 24 hours; then the page's own nodes' samples are read.

- **Samples.** Every running node, with or without the worker, takes a sample of itself every `NodeSampleInterval` (15 seconds by default) and writes it in one store write: the share of the machine's processor time its process used over the interval, its working set, its GC heap after the latest collection and the thread pool's queue length; on a node with the worker also its jobs in flight, its concurrency, and its utilisation, the share of its slots that held a job over the interval. A node writes samples whether or not anyone views the dashboard, and whether or not it maps one, from when it is running until it starts to stop. A sample whose write fails is dropped and logged (`NodeSampleWriteFailed`, 1149); the chart shows the gap.
- **Heartbeats.** Only nodes with the worker send heartbeats, so a node with a heartbeat is shown alive, lost (no heartbeat for `NodeLostAfter`) or stopped, with its concurrency and utilisation. A client-only or dashboard-only node is listed from its samples alone, as "No worker".
- **Live.** The page reads the nodes over a stream of its own, `GET {path}/api/nodes/events`, which the server reads from the store once per `NodeSampleInterval`; where streams do not work it reads `GET {path}/api/nodes` as often instead. Each update reads the page's nodes' whole day of samples, about 5,760 per node at the default interval, for each open page, so keep the page closed when you are not using it, and do not lower `NodeSampleInterval` for the page alone.
- **Retention.** Worker nodes remove samples taken more than `NodeSampleRetention` ago (7 days by default) with retention cleanup, about once a minute. While no worker node runs, no sample is removed. Sample times are each node's own clock. At the defaults the store keeps about 40,000 samples per node, a row each on the SQL stores and an entry in one hash and one sorted set per namespace on Redis; a 1-second interval keeps fifteen times as many. An application whose nodes all run without the worker, such as one on the in-memory store, never removes its samples.

## The tags and throttles pages

The **Tags** page lists each tag a stored job carries, 100 at a time, with how many jobs carry it, how many of those succeeded and how many failed, meaning were dead-lettered; a job awaiting a retry, a cancelled job and a job in any other state count in neither. The counts are read when the page opens, after each of its actions and on **Refresh**, not live as jobs change, since a read counts the outcomes of every job of the page's tags; they are over the jobs still stored, so deleting jobs and retention lower them, and a `key:value` tag is one tag. Selecting a tag opens the jobs list filtered by it.

- **Bulk actions.** An operator requeues, cancels or deletes the jobs with a tag, as `IJobClient` does for one job: a requeue takes succeeded, dead-lettered and cancelled jobs; a cancel takes every job that has not finished, and asks a processing one to stop; a delete takes every job that is not processing. One run reads the tag's jobs once, at most 1000 of them, and gives each its own atomic step, so a job tagged after the run starts is not touched, and one whose state changed meanwhile is skipped. The answer says how many jobs were changed and how many skipped, and how many of those a requeue left because another active job holds the unique key. With more than 1000, the page offers to go on with the rest. A run cut off midway leaves each job whole or untouched and is logged: a store failure as `TaggedJobsActionFailed` (2487, Error), a client that went away or the host stopping as `TaggedJobsActionStopped` (2488, Warning); running it again is safe. The JSON API does the same with `POST /jobs/api/tags/requeue`, `cancel` and `delete`.
- **Throttles.** The **Throttles** page lists each key with a concurrency Max or a rate limit, and each concurrency key a processing job holds, 100 at a time: its Max, its rate limit, how many jobs of every namespace on the store hold it, this namespace's holders (up to 20) and waiting jobs, and when the longest-waiting of them started waiting. No history of past waits is kept. The page follows the jobs live at most every 15 seconds, as each read counts every listed key's holders and waiting jobs; a limit changed from it shows at once. A concurrency key with no setting and no holder is not listed, however many jobs wait for it: set its Max from the form below the list. On Redis, the page reads sets the store keeps per key, never the jobs themselves. On SQL Server, the read passes over the jobs other sessions lock at that moment (`READPAST`), so a key held only by a job whose row is locked then can be missing from one read, and its running count can be lower than the jobs that hold it.
- **Changing a limit.** An operator sets or removes a key's Max or rate limit, which `IThrottleManager` stores, so it holds for the next claim on every node and through restarts and redeploys until it is changed again; an application that sets the limit in code when it starts overwrites it, and on Redis a store reset loses it. Jobs already running are never stopped by a lower limit. The JSON API takes `POST /jobs/api/throttles/max` with `{ "key": "reports", "max": 3 }` (`null` removes it) and `POST /jobs/api/throttles/rate` with `{ "key": "mail", "limit": 100, "window": "00:01:00", "kind": "sliding" }` (only the key removes it).

## Launching jobs

The dashboard's **Launch** page creates a job of any type the node serving the dashboard registers with `AddBellhop` (`AddJob`, `AddJobsFromAssemblyContaining` or `AddHttpJobs`): every registered type is offered, with no attribute or switch to opt in. Launching is an operate action: a viewer sees the page but cannot launch, and a `.ReadOnly()` dashboard refuses every launch. A node that maps only the dashboard launches too, since the dashboard writes through the store and a worker on the same store runs the job; it must still register the job type, as the form is built from it.

The form comes from the payload record and its DataAnnotations:

<!-- snippet: docs/snippets/Bellhop.Docs.Snippets/Operations/SendReport.cs#launch-job -->
```csharp
public enum ReportFormat
{
    Pdf,
    Csv,
}

[JobName("send-report")]
public sealed record SendReport(
    [Display(Name = "Report title")][Required][StringLength(80)] string Title,
    [Display(Name = "Send to")][Required][EmailAddress] string Recipient,
    [Range(1, 10)] int Copies,
    ReportFormat Format,
    DateTimeOffset? NotBefore,
    [Sensitive] string? ShareToken) : IJob;
```

- **Labels and rules**: `[Display]` gives a field its label and description; `[Required]`, `[Range]`, `[StringLength]`, `[MinLength]`, `[MaxLength]` and `[Length]` its rules; `[DataType]`, `[EmailAddress]` and `[Url]` the kind of input (date, time, email, URL, password or multi-line text); `[Sensitive]` a password input. Attributes on a positional record's parameters count as on its properties.
- **Shapes**: an enum is a choice of its values; a `DateTimeOffset` is a date, a time and a time zone, sent with that zone's offset; a `DateTime` is sent without an offset; a nullable field can be left empty; a nested record is a group of fields; a collection has items to add and remove. A dictionary, or a shape the form cannot show, is a JSON field.
- **The schema** is the type's JSON schema (draft 2020-12), from the System.Text.Json metadata of the node's serializer, at `GET /jobs/api/launch`. With a `JsonSerializerContext`, include every job type in it: a type it leaves out is launched from JSON text (Debug event 3019).

An operator chooses how to launch:

- **Run now** enqueues the job.
- **Schedule for** schedules it for a date and a time in an IANA time zone, such as `Europe/Berlin`, or `UTC`. A time the zone skips at a daylight-saving change runs at the end of the gap, and a time it repeats at its first instance, as recurring jobs read them. A time that is not later than now is refused: choose Run now instead.
- **Make recurring** adds a runtime-defined recurring job with a name, a schedule (a cron expression, or `@every` and an interval), and UTC or local time in a zone. Every policy takes its default, and the next run is computed from now; the schedule's next five runs show while it is typed (see [the schedule preview](#recurring-jobs-in-the-dashboard)). A name already used in code, configuration or at runtime is refused, and nothing changes; edit, pause and trigger it from the recurring page.

The server decides. It reads the payload with the node's serializer and checks every DataAnnotations rule, on each field, in nested records, in the items of collections and in the values of dictionaries, before anything is created, so a script that posts to `POST /jobs/api/launch` directly gets the same answer as the page: 400 with `errors`, each refused field's path with why, and nothing created. Rules on a type rather than a field, and `IValidatableObject`, are not run. A value the check cannot reach is refused rather than accepted unchecked: one nested deeper than 64 levels, or in a dictionary that is not a non-generic `IDictionary`. Where a rule, a label or a collection throws while the payload is checked, the answer is 400 with a fixed text, logged as warning 3021. No answer or log message quotes a value of the payload: a field's error, `[Sensitive]` or not, is the rule's error message template filled with the field's name and the rule's own settings, and the audit log names the job type and what was created. A custom rule that builds its message from the value in `IsValid` is shown with its template instead, since that message could quote the value. Where the node's serializer throws over a payload, the answer is 400 with a fixed text, warning 3021 names the exception's type, and Debug event 3022 carries the exception, whose message could quote the payload; a refusal by the core or the application's enqueue middleware (`NotValid`) is logged the same way, as its message could also quote a value. An HTTP job that carries credentials, in an `Authorization`, `Proxy-Authorization` or `Cookie` header or in its URL, is refused like one created in code; put them on a named HttpClient registration. A payload larger than `PayloadHardLimit` is refused with 413.

A script launches with an operate API key:

```json
{ "jobName": "send-report", "mode": "schedule", "date": "2026-12-24", "time": "09:00", "timeZone": "Europe/Berlin",
  "payload": { "Title": "Year end", "Recipient": "finance@example.com", "Copies": 1, "Format": 0 } }
```

The payload's property names are the ones the node's serializer writes, as the schema gives them.

**Who launched what.** A job launched from the dashboard carries the parameter `Bellhop.LaunchedBy` (`JobParameters.LaunchedByKey`), the launcher's principal name as a JSON string: the signed-in user's name, `apikey:` and the key's name, or `anonymous` on an open Development dashboard. Enqueue middleware sees it in `ctx.Parameters`, and the job's page shows it with the other parameters. A recurring job has no parameters, so its runs do not carry it; its launch record keeps the name. The page lists the newest 100 launches, with who launched which job or recurring job, and when, from every node and dashboard over the store; the store keeps the newest 1000 of each namespace. A launch stays listed after its job is deleted or removed by retention, and a refused launch is never listed. When the store cannot record a launch, the launch is made all the same, the answer says it was not recorded, and the node logs warning 3020.

**A replaced client or manager.** Launches, and the tags page's requeue, cancel and delete, always go through Bellhop's own client and recurring job manager: an application that registers its own `IJobClient` or `IRecurringJobManager`, such as a decorator that applies a policy, is not called for a launch or a bulk action by tag. Put such a policy in enqueue middleware, which Run now and Schedule for run, or in the payload's validation rules. The dashboard's other actions use the application's replacement where it registers one: requeueing dead-lettered jobs goes through its `IJobClient`; triggering, pausing and resuming a recurring job go through its `IRecurringJobManager`, and editing a recurring job's schedule is refused while it is replaced; changing a limit on the throttles page goes through its `IThrottleManager`.

### Custom launch editors

Where the generated form does not suit a type, `AddLaunchEditor<TJob>(modulePath)` replaces it with an editor of the application's own, a JavaScript module the application serves on the dashboard's origin:

<!-- snippet: docs/snippets/Bellhop.Docs.Snippets/Operations/LaunchEditors.cs#launch-editor -->
```csharp
builder.Services.AddBellhop(bellhop => bellhop.AddJob<SendReport, SendReportHandler>());

var app = builder.Build();
app.UseStaticFiles();
app.MapBellhopDashboard("/jobs")
    .RequireAuthorization("Operators")
    .AddLaunchEditor<SendReport>("/js/send-report-editor.js");
```

- **The module** default-exports `mount(element, context)`. The page calls it with the element to render into and a context of `jobName`, `schema` (the payload's JSON schema, or null), `value` (the payload so far), `setValue(value)`, which the editor calls with the payload whenever it changes, and `disabled`, true when the request may not launch. `mount` may return a function the page calls to clean up. Where the module fails to load, the page says so and shows the generated form.
- **The path** is on the dashboard's origin: it starts with `/`, not `//`, and holds no white space. The dashboard's content security policy runs scripts from its own origin only, and the module runs with the operator's rights, so serve it from the application, never from a place users can upload to.
- **The rules still hold**: the editor's payload goes through the same `POST /jobs/api/launch`, which the server checks as any other.
- **Other types** keep the generated form. `AddLaunchEditor` throws for a type the node does not register, for a second editor of one type on one dashboard, and once the host has started.

Proved by `DashboardLaunchTests.TheLaunchPage_OffersEveryRegisteredJobType_ByName_WithTheSchemaOfItsPayload`, `DashboardLaunchTests.Olga_LaunchesSendReportWithRunNow_AndOneJobIsEnqueuedWithHerNameAndTheValues_ListedInRecentLaunches`, `DashboardLaunchTests.ScheduleFor_SchedulesTheJobForTheInstant_WithTheOperatorsName_AndListsTheLaunch`, `DashboardLaunchTests.ScheduleFor_OneInstantEnteredAsTheWallClockOfAnyZone_SchedulesTheJobForThatInstant`, `DashboardLaunchTests.ScheduleFor_ATimeTheZoneSkips_RunsAtTheGapsEnd_AndOneNotInTheFuture_Is400CreatingNothing`, `DashboardLaunchTests.MakeRecurring_AddsARuntimeRecurringJobWithThePayload_RunningFromNow_AndListsWhoLaunchedIt`, `DashboardLaunchTests.ValuesThatBreakThePayloadsRules_Are400WithTheErrorsAtTheirFields_AndNothingIsCreated`, `DashboardLaunchTests.AnHttpJobWithCredentials_IsRejectedPointingToNamedClients_AndNothingIsStored`, `DashboardLaunchTests.AViewer_AReadOnlyDashboard_AndAnAnonymousViewerOutsideDevelopment_CannotLaunch`, `DashboardLaunchTests.LaunchesByAUserAKeyAndAnAnonymousDevelopmentRequest_InEveryMode_AreListedOnBothNodes_WithThePrincipalWhatWasCreatedAndWhen`, `DashboardLaunchTests.ALaunchTheStoreFailsToRecord_IsStillMade_Answers200NotRecorded_AndLogsAWarning`, `LaunchSchemaTests.EachField_CarriesTheLabelAndRulesOfItsAnnotations_OnAPositionalParameterOrAProperty`, `LaunchPayloadValidatorTests.ARuleThatQuotesTheValue_IsShownAsItsTemplate_NeverEchoingTheValue_OfASensitiveMemberOrAnother` and `DashboardLaunchEditorTests.ARegisteredEditor_IsNamedForItsJobTypeOnly_AndEveryOtherTypeKeepsTheGeneratedForm`.

## Recurring jobs in the dashboard

The **Recurring** page lists the recurring jobs, 100 at a time by name, each with its schedule and time zone, its next five runs in that zone, its last outcome, and its misfire policy, overlap policy and validity window. Operators trigger, pause, resume and edit a job from it. Each job's name links to the job's own page, which reads the job by its name alone.

**The schedule preview.** While an operator types a schedule into a job's edit form, or into Make recurring on the Launch page, its next five runs show under the fields, in the chosen zone with that zone's offset at each run, so a daylight-saving change shows. The server computes them once the form has not changed for 300 ms, the way adding or editing the job computes its next run, so the preview is what saving a new or changed schedule would store; an edit that keeps the schedule keeps the stored next run instead:

- **Now** is the store's clock, the one saving reads, not the browser's.
- **The validity window** of the job being edited trims the preview, as the scheduler creates no occurrence outside it. Make recurring adds a job without a window, so its preview has none.
- **A refused schedule**, an expression that does not read or local time without a valid IANA zone, shows the explanation saving would answer with, and no run. The preview never stops a save: the server checks what is saved again.
- **Fewer runs** show when the schedule or the window has fewer left, and "The schedule has no further run." when it has none.

**A recurring job's page** (`#/recurring/` and the job's name) shows its settings: the schedule and zone, the misfire policy (RunOnce, Skip, or RunAll with its maximum), the overlap policy (Skip, Queue with how many occurrences may wait, Allow or CancelPrevious) and the validity window, From and Until, or None. A job that sets no policy shows RunOnce and Skip. Below them are its last 50 occurrences, newest first, each with the time it was for in the job's zone, its outcome, its job and its duration:

- **Outcome.** A started occurrence shows its job's result, succeeded, dead-lettered or cancelled, or the job's state while it has not finished. A skipped one says why (an overlap, a full queue, or a job paused, orphaned or removed while it waited), and a waiting one that it waits for the earlier occurrences to finish.
- **Duration** is the run time of the job's latest attempt that ran: from when it entered Processing to when it left it. A retried job's earlier attempts and its waits between them are not counted. It shows once the job has finished.
- **What is kept.** Occurrences are kept under the job's name and never removed, on every store, while retention removes finished jobs (after `RetentionSucceeded`, `RetentionCancelled` or `RetentionDeadLettered`). An occurrence whose job retention or a delete removed stays listed as "Job no longer stored", without an outcome or a duration. A removed recurring job's page says it is no longer stored and still lists its occurrences, in UTC. On Redis each refresh of the page reads only the newest 50 occurrences, through an index of their ids; the occurrences themselves still grow by one with every run, about 525,000 a year for a job that runs every minute, as on every store.

Both pages read the store again as the overview changes. The JSON API behind them, which a script can call with a view API key:

- `GET /jobs/api/recurring/preview?schedule=…&timeMode=utc|local&timeZone=…&name=…` answers `timeZone` and up to five `occurrences` in that zone's offset. A refused query or schedule is 400 with the explanation in `detail`; `name`, optional, names the stored job whose window trims the runs, and is 404 when no such job is stored.
- `GET /jobs/api/recurring/job?name=…` answers one job as the list shows each, read by its name alone, and 404 when no job with the name is stored.
- `GET /jobs/api/recurring/history?name=…` answers the job's last 50 occurrences, newest first, each with its `state`, `scheduledFor`, `jobId`, `skipReason`, its job's `jobState`, an `outcome` (`succeeded`, `deadLettered`, `cancelled`, `unfinished`, `jobRemoved`, `waiting` or `skipped`), the attempt's `startedAt` and `endedAt`, and `durationSeconds`. The job need not be stored any more.
- `GET /jobs/api/recurring?after=…` answers a page of 100 jobs and the `next` page's `after`, and gives each job's `misfirePolicy`, `maxRunAllOccurrences`, `overlapPolicy`, `maxQueuedOccurrences`, `activeFrom` and `activeUntil` too.

The OpenAPI document at `/jobs/api/openapi.json` describes each.

Proved by `DashboardSchedulePreviewTests.ACronScheduleInBerlin_PreviewsTheNextFiveAfterTheStoresNow_InBerlinsOffset_AsTheEditAndMakeRecurringThenStoreIt`, `DashboardSchedulePreviewTests.ThePreview_FollowsTheExpressionAndTheZone_WithNothingSaved`, `DashboardSchedulePreviewTests.AcrossADaylightSavingChangeInBerlin_ASkippedTimeRunsOnceAtTheGapsEnd_AndARepeatedOneOnceAtItsFirstInstance`, `DashboardSchedulePreviewTests.AnInvalidScheduleOrLocalTimeWithoutAValidIanaZone_PreviewsNothing_AndIs400SayingWhatIsWrong_AsTheEditAndTheLaunchAre`, `DashboardSchedulePreviewTests.AStoredJobsValidityWindow_TrimsThePreview_ToFewerThanFive_AndNoneOnceItHasPassed_NeverMoreThanFive`, `DashboardRecurringHistoryTests.OfSixtyOccurrencesInEveryState_TheFiftyNewestAreShownNewestFirst_EachWithItsOutcomeJobAndTheLastAttemptsRunTime`, `DashboardRecurringHistoryTests.AJobWithSevenOccurrences_ShowsAllSeven_NeverAnotherJobs_AndKeepsThemOnceTheJobIsRemoved`, `DashboardRecurringHistoryTests.TheList_ShowsEachJobsMisfireAndOverlapPolicies_WithTheirMaxima_AndItsValidityWindow`, `DashboardNodeRegistrationTests.OnEachRegistrationOfTheDashboardNode_ThePreviewMakeRecurringTheEditAndTheHistory_WorkThroughTheStore_AndShowWhatAWorkerHostRan`, `SchedulePreviewBrowserTests.TheEditFormsPreview_FollowsTheExpressionAndTheZone_AndShowsTheServersProblem_WithNothingSaved`, `SchedulePreviewBrowserTests.MakeRecurringsPreview_FollowsTheExpressionAndTheZone_AndShowsTheServersProblem_WithNothingSaved`, `RecurringJobPageBrowserTests.ThePage_ShowsTheSettings_AndTheOccurrencesNewestFirst_WithOutcomeJobAndDuration_AndShowsANewOneAsItComes` and `RecurringJobPageBrowserTests.TheJobsNameOnTheRecurringPage_OpensItsPage_WhichShowsDefaultsAndNoOccurrence_AndAJobNoLongerStoredSaysSo`.
