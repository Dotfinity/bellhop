# Masking sensitive values

Mark a payload member with `[Sensitive]`, an attribute from `Bellhop.Attributes`, as in `[Sensitive] string CardToken`. Bellhop then masks its value with `***` wherever it shows the job: in the dashboard's payload, and in the job's [captured log lines](concepts.md#captured-logs-and-progress). The handler still receives the value as it was enqueued, and Bellhop's spans never carry a payload, a parameter or an exception's message.

This page is for anyone whose job payloads carry secrets. It covers what is masked in the payload, where else a marked value is recognised, when the masking happens, and the cases in which nothing can be masked.

## What is masked in the payload

- Any JSON value of the member is masked, an object or array whole. A null stays null.
- On a positional record the attribute works with or without `property:`.
- Marked members deeper in the payload are covered too: those of nested types, of collection elements, of dictionary values (never their keys) and of the derived types a polymorphic member declares with `[JsonDerivedType]`. They are matched by their JSON name in any letter case.

## Values in logs, failures and progress

Outside the payload, a value is recognised by its text as stored in the payload: a string as it reads or as it is escaped in the JSON, a number as written. So:

- The value is masked where a captured line logs the payload object or the value as a plain argument, or an exception quotes it.
- It is masked in the dashboard's job detail wherever it shows text: the log, the attempts' failures, the progress message and the parameters.
- A value the handler formats or transforms, such as a date in another format, is not masked.
- A short value is masked wherever its text appears, even inside unrelated words or numbers.

## When a value is masked

Captured lines, failures and progress messages are masked when they are stored:

- Captured lines are masked as they are stored. The application's other logging providers receive its lines as written.
- A failed attempt's exception message and text, and a progress message, are masked when they are stored. That happens before they are cut to the store's limit, so a value cut at the end leaves no part of it behind. The job's events and the other logging providers still receive the application's exception as thrown.

## What masking needs

Masking reads the marked members from the job type's System.Text.Json metadata, and the dashboard needs the job type registered on the node that serves it. Open the block below when a value you marked is not masked, or the dashboard shows a notice instead of a job's payload.

<details markdown="1">
<summary>Where the marked members are read from, and when nothing can be masked</summary>

The marked members are read from the System.Text.Json metadata of the job type. Which metadata depends on the job serializer:

- For the registered `SystemTextJsonJobSerializer`, it is the serializer's own, including a `JsonSerializerContext`'s.
- For another serializer, it is reflection-based metadata, when reflection-based System.Text.Json is enabled.

Without either, nothing is masked.

A member written by a custom converter, or declared as `object`, is masked only when it is marked itself.

The dashboard shows a notice instead of the payload in three cases:

- the metadata of a type the payload reaches cannot be read;
- such a type marks its `[JsonExtensionData]` member, whose entries are written as the type's own members and so cannot be told apart by name;
- a payload with marked members is not valid JSON.

For such a job it also shows a notice in place of each of its other texts: the parameters' values, the attempts' failures, the progress message and the log lines. No value could be told apart to mask them.

The dashboard knows a job's type from its own registrations, by name or alias. So the node that serves it should register the job types it shows: a job whose name it does not register is shown as stored.

</details>

## Next steps

- [Masking in HTTP jobs](http-jobs.md#masking): the headers and URLs of an HTTP job's payload and stored response.
- [Captured logs and progress](concepts.md#captured-logs-and-progress): the lines and messages that masking applies to.
- [The job page](dashboard.md#the-job-page): where the dashboard shows a job's payload, log and failures.
