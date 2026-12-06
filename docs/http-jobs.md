# HTTP jobs

An HTTP job sends one HTTP request when it runs, and the response decides whether the job succeeds. This page covers registering HTTP jobs, the payload, the rules that guard outbound requests, and how responses are stored.

## Registering HTTP jobs

Setting up HTTP jobs takes three steps:

1. Register them with `AddHttpJobs`.
2. List the hosts they may reach in `DestinationAllowlist`.
3. Put credentials on a named HttpClient registration, and opt it in with `UseForBellhopHttpJobs`.

<!-- snippet: docs/snippets/Bellhop.Docs.Snippets/Concepts/HttpJobs.cs#http-jobs-register -->
```csharp
builder.Services.AddBellhop(bellhop => bellhop
    .AddWorker()
    .AddHttpJobs()
    .Configure(options => options.DestinationAllowlist = ["api.partner.example", "*.hooks.example.com"]));

// Credentials live on the registration, never in a job's payload, and go only to the hosts it lists.
builder.Services.AddHttpClient("partner")
    .ConfigureHttpClient(client => client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey))
    .UseForBellhopHttpJobs("api.partner.example");
```

## Enqueueing a request

An HTTP job is an `HttpRequestJob`, stored under the job name `Bellhop.HttpRequest`:

<!-- snippet: docs/snippets/Bellhop.Docs.Snippets/Concepts/HttpJobs.cs#http-jobs-enqueue -->
```csharp
var sync = await jobs.EnqueueAsync(new HttpRequestJob
{
    Method = "POST",
    Url = new Uri("https://api.partner.example/orders/sync"),
    ClientName = "partner",
    Body = """{"since": "2026-11-01"}""",
    ContentType = "application/json",
    Headers = new Dictionary<string, string> { ["X-Request-Source"] = "bellhop" },
    AcceptedStatusCodes = [200, 202],
    SuccessPredicate = new HttpSuccessPredicate { Path = "$.status", EqualTo = "accepted" },
    Timeout = TimeSpan.FromSeconds(10),
}, ct: ct);
```

## The payload

| Property | What it holds |
|---|---|
| `Url` | An absolute http or https URL. The only required property. |
| `Method` | GET by default (also HEAD, POST, PUT, PATCH, DELETE and OPTIONS). |
| `Body` | Sent as UTF-8, as `text/plain; charset=utf-8` unless `ContentType` says otherwise, so a `ContentType` with another charset is refused. |
| `Headers` | May not set Host, Content-Length, Transfer-Encoding, Connection, Upgrade or Content-Type. A value holds only visible ASCII, spaces and tabs. |
| `ClientName` | The registration the request goes through, `Bellhop` by default, which `AddHttpJobs` registers without credentials, redirects or cookies. A name that is not opted in fails the attempt. |
| `Timeout` | 30 seconds by default and at most 1 day. It covers the whole exchange, redirects and reading the body included; the HttpClient's own timeout is not used. |

The other properties have sections of their own: `SensitiveHeaders` under [Masking](#masking), `AcceptedStatusCodes` and `ResponseCaptureLimit` under [Results and failures](#results-and-failures), and `SuccessPredicate` under [Success predicates](#success-predicates).

The job's own attempt timeout (`DefaultJobTimeout`, or the job's, such as `EnqueueOptions.Timeout`) bounds the request too: when it ends first, the attempt ends with reason `Timeout`.

In JSON the properties are camelCase whatever the serializer's naming policy: `method`, `url`, `headers`, `sensitiveHeaders`, `body`, `contentType`, `clientName`, `timeout`, `acceptedStatusCodes`, `successPredicate` and `responseCaptureLimit`.

A trimmed or Native AOT application adds `HttpRequestJob`, `HttpSuccessPredicate` and `HttpJobResponse` to the JsonSerializerContext its job serializer is built from.

## The destination allowlist

`DestinationAllowlist`, in section `Bellhop`, lists the hosts Bellhop's outbound calls may reach. It is empty by default, so nothing is sent until you add hosts.

An entry is a host name, an IP address (IPv6 with or without brackets), or a wildcard `*.example.com`, which covers every subdomain at any depth but not `example.com` itself. It has no scheme, port or path, letter case does not matter, and an internationalised name matches in its punycode form.

Each node reads its list at start, and the check is made when the request is sent, so a host removed from the list after a job was enqueued is refused.

A refused request is never sent. The job is [dead-lettered](concepts.md#retries) at once with `OutboundRequestRefusedException`, whose `Rule` names the rule and whose message names the host. A warning (event 2240, `OutboundRequestRefused`) says the same.

## Private addresses

A host that only a wildcard entry covers is resolved first, and refused (rule `PrivateAddress`) when any of its addresses is not globally reachable. Those addresses are:

- private networks, loopback and link-local addresses, among them 169.254.169.254, where clouds serve instance credentials;
- carrier-grade NAT, multicast and reserved ranges;
- the local-use NAT64 (`64:ff9b:1::/48`) and discard-only (`100::/64`) IPv6 prefixes;
- IPv6 addresses that carry one of those IPv4 addresses.

A host that is itself an entry is permitted whatever it resolves to, so list an internal service by its own name. A name that does not resolve fails the attempt like a refused connection.

<details markdown="1">
<summary>DNS rebinding, and which handlers are checked again at connect time</summary>

When the registration's primary handler is a SocketsHttpHandler, the rule is checked again when the connection is made. That is the case for the `Bellhop` client and a plain `AddHttpClient(name)`. The host is resolved once more and refused if any address is now private, and the connection goes only to the addresses checked. A name that answers with a public address first and a private one when the connection is made (DNS rebinding) is refused too.

Only the check before the request holds, and rebinding is not caught, with any of these:

- an HttpClientHandler or another primary handler;
- a ConnectCallback of your own on the SocketsHttpHandler;
- a proxy.

Keep the allowlist narrow: it is the main defence.

</details>

## Redirects

`MaxRedirects` is 0 by default, so a 3xx is the response. It succeeds the job only when the job lists it among its accepted status codes. When `MaxRedirects` is raised (to at most 20):

- A 301, 302, 303, 307 or 308 is followed only to the same scheme, host and port. Any other redirect is the response.
- A 303, and a 301 or 302 after a POST, continue as a GET without the body.
- Every hop passes the allowlist again and the registration's handlers run for it.

`UseForBellhopHttpJobs` turns off the redirects a SocketsHttpHandler or HttpClientHandler would follow itself, so a plain `AddHttpClient(name)` registration keeps these limits.

## Credentials

A payload may not carry credentials: an Authorization, Proxy-Authorization or Cookie header, in any letter case, or user information in its URL. A job whose payload does is refused when it is created, with an error that points to named registrations, and nothing is stored:

- Enqueue, schedule, bulk enqueue, continuations, chains and `IRecurringJobManager` throw an `ArgumentException`.
- A recurring job declared with `AddRecurring` or in configuration is rejected when it is loaded, so it fails the start, and a configuration reload that holds it is refused (event 2173).
- A stored job that carries one anyway is dead-lettered without being sent (rule `PayloadCredentials`).

Other secrets, such as an X-Api-Key header, are not detected; put them on the registration too.

> **A registration that carries credentials should always list its hosts.** Write them in the syntax of the allowlist, as `UseForBellhopHttpJobs("api.partner.example")` does under [Registering HTTP jobs](#registering-http-jobs). A payload names its URL and its registration separately, so a registration opted in without hosts can be used towards any host the allowlist permits, an attacker's subdomain under a wildcard entry included.

The registration's hosts must cover the job's URL host and the host of every redirect it follows. A job with a host that none of them covers is dead-lettered without a request to that host (rule `DestinationAllowlist`, with a message that names the registration). The allowlist must permit the host as well.

A registration whose primary handler keeps cookies, as the default handler of `AddHttpClient(name)` does, shares them among every job that uses it.

## Masking

Name the headers whose values are secret in `SensitiveHeaders`. The dashboard shows the job's payload with their values replaced by `***`, and the stored response masks them too. The stored response always masks Set-Cookie, Cookie, Authorization and Proxy-Authorization.

The dashboard also shows a URL's user information as `***` (`https://***@host/...`). A payload written straight into the store could carry it. The dashboard does not show a payload it cannot read well enough to mask, one without a `url` property included.

The stored response masks the user information of a Location or Content-Location URL the same way. Microsoft.Extensions.Http's own logging of an opted-in registration writes no header value.

To mask members of your own job types, see [masking sensitive values](masking.md).

## Results and failures

A response succeeds the job when its status is accepted (any 2xx when `AcceptedStatusCodes` is empty) and its body satisfies the [success predicate](#success-predicates), when one is set. An `HttpJobResponse` with its status, headers and body is then the job's result: read it with `GetResultAsync<HttpJobResponse>`.

The body is cut so that its stored UTF-8 form is at most `ResponseCaptureLimit` bytes, 64 KB by default and at most 1 MB, and `BodyTruncated` says so. The result then meets `ResultSizeLimit` like any other [result](concepts.md#bulk-enqueue-results-and-waiting).

Any other response fails the attempt with `HttpRequestJobException`, so the retry policy decides between a retry and a dead letter. The response is kept in the job's `Bellhop.FailedResponse` parameter (`HttpRequestJob.FailedResponseParameter`), replaced by a later failed attempt's response.

- It is the response of the last attempt that got one, not necessarily of the last attempt: an attempt that times out after an earlier one got a 503 leaves the 503 there.
- A kept response whose serialized size exceeds `ResultSizeLimit` is kept without its body, marked `BodyTruncated`.

A timeout fails the attempt with `TimeoutException`, and a refused connection, an unknown host or a failed TLS handshake with `HttpRequestException`. Neither stores a response.

## Success predicates

A success predicate tests the response's JSON body at one path. It has two forms:

- `{"path": "$.status", "equals": "ok"}` holds when the value at the path is the string "ok", or a number, true, false or null written as that text.
- `{"path": "$.id", "exists": true}` holds when the path is present, a JSON null included. With `false` it holds when the path is absent.

A body that is not JSON satisfies neither. The path is `$` followed by `.name`, `['name']` and `[0]` segments only. It is judged on the body as it arrived, up to 1 MB; a longer body fails the attempt.

## Recurring HTTP jobs in configuration

A recurring HTTP job is declared like any other, with the job's JSON as its `Payload`:

```json
{
  "Bellhop": {
    "DestinationAllowlist": [ "status.example.com" ],
    "RecurringJobs": {
      "status-ping": {
        "Job": "Bellhop.HttpRequest",
        "Schedule": "*/5 * * * *",
        "Payload": "{\"url\": \"https://status.example.com/ping\", \"successPredicate\": {\"path\": \"$.status\", \"equals\": \"ok\"}}"
      }
    }
  }
}
```

## Next steps

- [Retries](concepts.md#retries) and [timeouts](concepts.md#timeouts): what happens to an HTTP job whose attempt fails.
- [Recurring jobs in configuration](concepts.md#recurring-jobs-in-configuration): every setting of a recurring entry.
- [Alerts](alerts.md): webhook channels, which follow the same outbound rules.
- [Option reference](options.md): `DestinationAllowlist`, `MaxRedirects` and `ResultSizeLimit`.
