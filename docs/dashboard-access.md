# The dashboard's access rules

The dashboard is protected by your application's ASP.NET Core authorization; there is no Bellhop authorization filter to write. A team without an identity provider can protect it with [basic authentication](#basic-authentication) against users kept in configuration instead.

## One authorization requirement

With an authorization requirement, such as `.RequireAuthorization("Admins")`, the users it accepts can view every page and operate: trigger, pause and edit recurring jobs, requeue dead letters, and pause and resume queues.

Once permission policies, roles or claims (below) decide the levels, the requirement still has to pass but grants no level of its own.

## Separate view and operate policies

With separate view and operate policies, viewers see everything and only operators change anything:

<!-- snippet: docs/snippets/Bellhop.Docs.Snippets/Operations/DashboardAccess.cs#dashboard-policies -->
```csharp
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("JobsViewers", policy => policy.RequireRole("Support", "Admins"));
    options.AddPolicy("JobsOperators", policy => policy.RequireRole("Admins"));
});
```

<!-- snippet: docs/snippets/Bellhop.Docs.Snippets/Operations/DashboardAccess.cs#dashboard-permission-policies -->
```csharp
app.MapBellhopDashboard("/jobs").RequirePermissionPolicies("JobsViewers", "JobsOperators");
```

## Roles and claims

Roles and claims grant the levels without writing policies (`DashboardPermission` is in `Bellhop.Dashboard.Security`). Here Support views and Admins operate:

<!-- snippet: docs/snippets/Bellhop.Docs.Snippets/Operations/DashboardAccess.cs#dashboard-roles -->
```csharp
app.MapBellhopDashboard("/jobs")
    .RequireRole(DashboardPermission.View, "Support")
    .RequireRole(DashboardPermission.Operate, "Admins");
```

- Each `.RequireRole(...)` grants its level to signed-in users in any of its roles.
- Each `.RequireClaim(...)`, such as `.RequireClaim(DashboardPermission.Operate, "scope", "jobs.operate")`, grants its level to signed-in users with that claim. With no values, as in `.RequireClaim(DashboardPermission.View, "scope")`, it accepts any value.
- The calls add up: a user needs any one of them, not all, and gets the highest level among those they hold, operate including view.
- A rule that needs a role and a claim together is a policy for `.RequirePermissionPolicies(...)`.
- Roles and claims match as on your other endpoints: values case-sensitively, claim types in any case, as ASP.NET Core's own `RequireRole` and `RequireClaim` do.
- A signed-in user with none of them is refused with 403, or views where `.AllowAnonymous()` lets anonymous requests view. An anonymous request gets your scheme's challenge.

## Combining the rules

- Next to `.RequireAuthorization(...)`, every request must still pass that policy. So `.RequireAuthorization("Admins").RequireRole(DashboardPermission.View, "Support")` lets only Admins who are also in Support view, and nobody operate. The node warns about it when it starts (event 3016) unless the dashboard is `.ReadOnly()`.
- Next to `.RequirePermissionPolicies(...)`, each policy, role and claim grants its own level.
- `.ReadOnly()` refuses every operate action, whoever asks.

## A dashboard with no authorization requirement

Outside Development the application does not start with a dashboard that has no authorization requirement, such as `.RequireAuthorization(...)` or `.RequireBasicAuth()`, unless you call `.AllowAnonymous()`, which lets anonymous requests view it but never operate. A dashboard protected only by the host's fallback policy can be viewed, never operated.

In Development, a dashboard with no requirement is open:

- Anonymous requests can operate when the request's host name is a loopback name (`localhost` or a name under it, or a loopback address such as `127.0.0.1` or `[::1]`), and only view otherwise.
- With a fallback policy it is view-only for requests that pass it.

The node logs which rules it applies when it starts.

> **Never run a reachable deployment in the Development environment.** The host-name rule protects browsers against DNS rebinding; it does not stop another machine, which can send any host name. So keep a Development application bound to loopback, or give its dashboard a requirement.

## What viewers see

View shows every job's arguments, parameters and failure stack traces. Allow anonymous viewers only where everyone who can reach the dashboard may see that, and keep secrets and personal data out of job arguments: pass ids, as `SendWelcomeEmail(UserId)` does.

## Live-update connections

Every page holds a Server-Sent Events stream open for live updates, and a job's page and the nodes page hold a second one, so an open tab holds one connection, or two on those pages. Browsers allow only six connections to one origin over HTTP/1.1, so serve the dashboard over HTTP/2 (Kestrel and most proxies do over HTTPS) if operators keep many tabs open.

## Basic authentication

For a team without an identity provider, `.RequireBasicAuth()` signs users in with a name and a password kept, as a hash, in configuration:

<!-- snippet: docs/snippets/Bellhop.Docs.Snippets/Operations/DashboardAccess.cs#dashboard-basic-auth -->
```csharp
app.MapBellhopDashboard("/jobs").RequireBasicAuth();
```

The node reads the users from the `Bellhop:Dashboard:BasicAuth` section when it starts. `MaxFailedLogins` and `LoginLockoutWindow` are shown with their defaults ([option reference](options.md)):

```json
{
  "Bellhop": {
    "Dashboard": {
      "BasicAuth": {
        "Users": [
          { "Name": "alice", "PasswordHash": "$pbkdf2-sha256$i=600000$<salt>$<hash>", "Permission": "Operate" },
          { "Name": "support", "PasswordHash": "$pbkdf2-sha256$i=600000$<salt>$<hash>" }
        ],
        "MaxFailedLogins": 5,
        "LoginLockoutWindow": "00:15:00"
      }
    }
  }
}
```

`.RequireBasicAuth(options => ...)` can change the options after they are read from configuration.

> **Serve the dashboard over HTTPS only.** The browser sends the password, merely encoded, with every request.

### Users

A user has a name, a hash and a permission.

- **Name.** The name is what the user signs in with, matched exactly, and what the audit log records for the user's actions. It is 1 to 64 ASCII letters, digits, `.`, `_`, `-` and `@`, starting with a letter or digit, with no two names differing only in case, and neither `anonymous` nor `unnamed`.
- **Permission.** The permission is `View` or `Operate`. A user given none can only view. Where no user can operate, the node warns when it starts (event 3025) unless the dashboard is `.ReadOnly()`.

The application does not start without users, or with a user whose name or permission is not valid.

### Password hashes

Make each hash with `DashboardPasswordHash.Create` from the Bellhop.Dashboard package. A .NET 10 file-based program does it: save these lines as `hash-password.cs`, with `#:package Bellhop.Dashboard@*-*` as its first line, run `dotnet run hash-password.cs`, and type the password. The terminal shows it as you type, but it stays out of the shell's history.

<!-- snippet: docs/snippets/Bellhop.Docs.Snippets/Operations/DashboardAccess.cs#dashboard-password-hash -->
```csharp
var password = Console.ReadLine() ?? throw new InvalidOperationException("Type the password, then press Enter.");
Console.WriteLine(Bellhop.Dashboard.Security.DashboardPasswordHash.Create(password));
```

The hash is salted PBKDF2-HMAC-SHA256 with at least 600,000 iterations, in the form `$pbkdf2-sha256$i=<iterations>$<salt>$<hash>` that `DashboardPasswordHash.Create` writes. The application does not start with:

- a plain-text password;
- an Argon2 or PBKDF2-HMAC-SHA1 hash;
- fewer iterations;
- more than 10,000,000 iterations, which would make every sign-in slow.

The message names the user and shows how to make the hash, and never shows what was configured.

> **Keep the hashes as secrets.** Use user secrets while you develop and your host's secret store in production. A hash cannot be turned back into its password, but whoever holds it can guess passwords offline at their own pace, so choose long passwords.

### Lockout after failed sign-ins

Failed sign-ins lock out a user name, or a client address. After `MaxFailedLogins` failures within `LoginLockoutWindow`, 5 within 15 minutes by default, that name or address is refused for the next `LoginLockoutWindow`, even with the right password. Failures are counted in two ways:

- for one user name, from any address;
- from one address, for any names.

What is counted:

- A refused attempt is not counted and does not extend the lockout.
- A successful sign-in does not clear earlier failures.
- A name that is no user's is counted like a user's.
- A name and password that cannot be read count against the address.
- IPv6 addresses are counted by their /64 prefix, which one host usually holds whole.

The node logs each lockout as event 3023, naming the user, or the address; never a name that is no user's, which may be a mistyped password.

Anyone who knows a user's name can lock the user out this way for a while; API keys keep working.

<details markdown="1">
<summary>Sign-ins at once, floods of guesses, and how many names a node tracks</summary>

Sign-ins whose passwords are still being checked count towards the limit too. So a burst of different guesses at once gets no more checks than the limit allows, and the rest are refused without being counted. Sign-ins at once with the same name and password, such as a browser's requests for one page, share one check.

A node checks at most one password per processor at once, for all its dashboards together, so a flood of guesses cannot take every core from the node's jobs. A sign-in that finds no free check within 2 seconds is refused with the same 401 and is not counted, so during such a flood users may have to sign in again once it passes.

Each node tracks up to 100,000 names and as many addresses. When either is full of recent failures, it counts no new ones until some expire, and logs event 3024.

</details>

### Several nodes and reverse proxies

- Each node counts on its own, in memory, and forgets the failures when it restarts. Behind a load balancer that spreads requests over N nodes, a guesser gets up to N × `MaxFailedLogins` tries per window.
- Behind a reverse proxy, configure ASP.NET Core's forwarded headers middleware with your proxies, so the dashboard sees each client's own address. Otherwise every request comes from the proxy's address, and one guesser locks everybody out.

### Refused sign-ins

Every refused sign-in gets the same answer: 401 with the challenge `WWW-Authenticate: Basic realm="Bellhop dashboard", charset="UTF-8"`, so a browser asks for the name and password again, whether the name is unknown, the password wrong or the user locked out. Event 3003, at Debug, says why.

A user with view permission who tries to operate is answered 403.

### Signed-in browsers

There is no sign-out: the browser keeps the name and password until it is closed.

Checking a password costs a few hundred milliseconds of CPU, so the node remembers a password it verified for 5 minutes, as a keyed digest in memory, and a browser's further requests do not pay it again.

### Basic authentication and the other rules

Basic authentication is the dashboard's only authorization requirement:

- Outside Development the application starts with it.
- In Development it does not open the dashboard to anonymous requests.
- It needs no `AddAuthorization()`, and the host's fallback policy does not apply to the dashboard.
- Combined with `.RequireAuthorization(...)`, `.RequirePermissionPolicies(...)`, `.RequireRole(...)` or `.RequireClaim(...)`, the application does not start.
- `.AllowAnonymous()` still lets requests that send no name and password view, never operate.
- `.ReadOnly()` refuses every operate action to users too.
- With `.RequireApiKey()`, a request with a key is judged by the key alone: keys never count towards a lockout and are never locked out.

## API keys for scripts

Scripts, CI jobs and the CLI call the dashboard's JSON API with an API key, created on the dashboard by an operator. Add `.RequireApiKey()` to the dashboard:

<!-- snippet: docs/snippets/Bellhop.Docs.Snippets/Operations/DashboardAccess.cs#dashboard-api-keys -->
```csharp
app.MapBellhopDashboard("/jobs")
    .RequireRole(DashboardPermission.Operate, "Admins")
    .RequireApiKey();
```

> **`.RequireApiKey()` protects nothing.** It adds a way in for scripts; requests without a key are judged exactly as before, so outside Development the dashboard still needs an authorization requirement, such as `.RequireBasicAuth()`, or `.AllowAnonymous()`.

### Creating a key

An Admin opens **API keys** and gives the key:

- a name (lowercase letters, digits, `.`, `_` and `-`, up to 64 characters);
- a scope, view or operate;
- an expiry: 90 days unless another date, or never, is chosen.

The dashboard shows the key once, `bellhop_` and 64 hexadecimal digits. Store it in the script's secret store at once, as the dashboard keeps only its SHA-256 hash and cannot show it again.

The JSON API does the same with `POST /jobs/api/keys/create`, and `POST /jobs/api/keys/revoke` revokes one.

### Using a key

A script sends its key in the `Bellhop-Api-Key` header:

<!-- snippet: docs/snippets/Bellhop.Docs.Snippets/Operations/DashboardAccess.cs#dashboard-api-key-script -->
```csharp
using var request = new HttpRequestMessage(HttpMethod.Get, "queues");
request.Headers.Add("Bellhop-Api-Key", apiKey);
using var response = await http.SendAsync(request, ct);
response.EnsureSuccessStatusCode();
var queues = await response.Content.ReadAsStringAsync(ct);
```

A key authenticates with its scope and the principal `apikey:` followed by its name, which the audit log records for every action it performs.

A key never creates or revokes a key, whatever its scope: only an operator does that, on the dashboard, so a leaked key cannot make more.

A `.ReadOnly()` dashboard refuses every operate action to keys too. Without `.RequireApiKey()`, a request that sends the header is answered 401.

### Revoked and expired keys

A revoked or expired key, or one never issued, is answered 401 from the moment it is revoked or its expiry passes, on every node: each request with a key reads it from the store, with nothing cached.

A live-update stream (`GET /jobs/api/events`) opened with a key ends at the key's expiry. One open when the key is revoked ends at its next reconnect, within 5 minutes, as a stream does after a sign-out.

Failed keys are never counted and a key is never locked out; a key's 256 random bits are what makes guessing one infeasible.

### Rotating a key

Names are never reused. To rotate a key, create one with a new name, move the script to it, then revoke the old one; several keys can be active at once.

### One dashboard per key

A key works only on the dashboard it was created on. Another dashboard of the application, or one mapped at another path, refuses it with 401, does not list it and cannot revoke it. Map the dashboard at the same path on every node.

<details markdown="1">
<summary>Moving a dashboard to another path, restoring a backup, and a Redis flush</summary>

Moving a dashboard to another path leaves its keys behind: they stop authenticating, no dashboard lists or revokes them, and their names stay taken. Create new keys on the moved dashboard, or map it at the old path again to manage the old ones.

Restoring the store from a backup brings back the keys as they were then: a key revoked after the backup was taken authenticates again. Revoke such keys again after a restore.

A Redis flush removes every key.

</details>
