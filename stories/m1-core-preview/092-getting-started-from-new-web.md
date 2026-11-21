# ST-092 — Make the getting-started page completable from `dotnet new web`

**Milestone:** M1 · **Epic:** m1-core-preview · **Priority:** must · **Depends on:** ST-035 · **Kind:** bug

## Context

Found by ST-037 on 2026-11-21, while it prepared the steps for NFR-24's demonstration ("a new user completes the getting-started page in five minutes or less, using only the page"). The page, `docs/getting-started.md`, asks for "an ASP.NET Core project (`dotnet new web` makes one)". The agent made one, added the packages from the packed feed, set the connection string in user secrets and pasted the page's five code blocks into it. These are the steps that fail, in order:

1. **The build fails.** The page's code uses `IEmailSender`, `User` and `SendFollowUpEmail`, and needs a handler for `NightlyCleanup`. None of them is shown, and the build fails with CS0246. The page names `IEmailSender` ("stands for your own service: register it as usual") and the recurring job's handler, but not `User` or `SendFollowUpEmail` and its handler. In the repository these are in `docs/snippets/Bellhop.Docs.GettingStarted/Application/`, which no page shows.
2. **The app does not start.** With the types written and no `IEmailSender` registered, `dotnet run` (Development) stops at the host's service validation: "Unable to resolve service for type 'IEmailSender' while attempting to activate 'SendWelcomeEmailHandler'". The page says to register it, but not where or how.
3. **Nothing calls `RegisterUser`.** "Register a user, and the welcome email goes out within a second", but the new project has no endpoint or page that registers a user, and the page shows none. The agent added `app.MapPost("/users", …)` and registered `RegisterUser` itself.
4. **The dashboard answers 500.** `/jobs` throws "Unable to find the required 'IAuthenticationService' service. Please add all the required services by calling 'IServiceCollection.AddAuthentication'". The page's `RequireAuthorization("Admins")` needs the application's authentication, which the page says the application "already uses", but a `dotnet new web` project has none. Bellhop's startup check refuses a dashboard requirement without `AddAuthorization` (ST-031). It does not check for authentication, so the app starts and fails at the first request.

With the agent's additions, the welcome email went out and the follow-up was stored. So Bellhop works; it is the page that cannot be completed "using only the page". NFR-24 also asks that the page's code be identical to the §3 snippet. That snippet is the source of steps 1, 3 and 4, so part of the fix may be a spec change: see ST-037's spec findings.

## Acceptance criteria

- From `dotnet new web` and the page alone, a reader gets a project that builds, starts, runs the welcome email when a user registers, and shows the dashboard at `/jobs` to a signed-in Admin. The page shows the extra code, or says exactly what to add and where. Whether that code goes in the page's blocks or beside them depends on the owner's answer about "identical to §3".
- The page says what `/jobs` needs to be viewed: the application's authentication, or, while developing, a way to sign in. It says what the reader sees without one, so a 500 is not the first thing a new user meets.
- `GettingStartedTests` builds the page's code exactly as the page tells a reader to, from an empty `dotnet new web` project, so the page cannot drift into needing code it does not show.

## Notes

Status: not started

- NFR-24's five-minute run by a new user is pending in ST-037. If that run happens before this story, its result shows how much these gaps cost.
- Whether the dashboard should refuse to start, or warn, when it has an authorization requirement but no authentication services is a behaviour question for the specs' owner (ST-037's spec findings). It is not part of this story unless the owner adds it.
