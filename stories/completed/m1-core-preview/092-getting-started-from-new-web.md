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

Status: done (2026-11-21)

- NFR-24's five-minute run by a new user is pending in ST-037. If that run happens before this story, its result shows how much these gaps cost.
- Whether the dashboard should refuse to start, or warn, when it has an authorization requirement but no authentication services is a behaviour question for the specs' owner (ST-037's spec findings). It is not part of this story unless the owner adds it.

### Decisions and trade-offs

- **Program.cs keeps the §3 code line for line and gains two lines.** They are `builder.Services.AddApplicationServices();` after `AddAuthorization`, and `app.MapApplicationEndpoints();` after the dashboard line. Everything a new project lacks is in files beside it, each shown whole on the page under the path it goes to:
  - `Application/ApplicationSetup.cs`: the email-sender and `RegisterUser` registrations, cookie authentication, and the two Development stand-ins;
  - `Application/Email.cs`: `IEmailSender` and `LoggingEmailSender`, which logs instead of sending;
  - `Application/User.cs`;
  - `Jobs/SendFollowUpEmail.cs` (the job and its handler) and `Jobs/NightlyCleanupHandler.cs`, moved out of `Application/`, where no page showed them.
  - **Rejected: no change to Program.cs at all.** A hosting startup (`[assembly: HostingStartup]`) and an `IStartupFilter` could add all of it, which is what ST-037's acceptance app does. But that would teach a new user an unusual mechanism for their own services and endpoints, one no real application uses for them. That is the wrong first lesson for code people copy. Two named lines are the smallest honest change.
  - **Rejected: the additions inline in Program.cs.** About ten more lines, which would bury Bellhop's part of the file and move it further from §3.
  - **Cost:** README.md and src/PACKAGE.md (the NuGet readme) show Program.cs from the same source, so they show the two lines too. Each has a sentence saying what they are.
- **Development sign-in: cookie authentication, with a Development-only `/sign-in` as its `LoginPath`.**
  - `AddCookie` is in the shared framework, so there is no package to add, and it is production-shaped: a real application keeps the scheme and puts its own page at the LoginPath.
  - `/sign-in` (GET) signs the caller in as `developer` in the Admins role, with `Results.SignIn` and a fixed `RedirectUri` of `/jobs`. The cookie handler redirects only on its LoginPath and ignores the query's `ReturnUrl` when `RedirectUri` is set, so there is no open redirect.
  - A signed-out reader who opens `/jobs` is sent to `/sign-in` and back, signed in. The first thing they meet is the dashboard, not a 500 or a 404.
  - **Rejected: `dotnet user-jwts` with JwtBearer.** A browser cannot send the bearer header to the dashboard's pages and streams, and it needs a package.
  - **Rejected: ASP.NET Core Identity.** Far too much for five minutes.
- **The stand-ins are mapped in Development only, and only for loopback host names.**
  - Both `/sign-in` and `POST /users` (the sign-up stand-in) sit behind `if (!app.Environment.IsDevelopment()) return;`, so a copy deployed anywhere else exposes neither. Tests prove both are 404 in Production and in Staging.
  - Both also have `.RequireHost("localhost", "127.0.0.1")`, so a web page cannot reach them by DNS rebinding. That is the same threat the dashboard's own Development rule guards against.
  - The page says that another machine can send any host name, so keep a Development app on localhost.
  - `"[::1]"` was tried in `RequireHost` and makes every request to the group answer 500. ASP.NET Core does not parse that pattern, so IPv6 loopback is left out. The template binds `localhost`.
  - `POST /users` is anonymous because a sign-up is. It is Development-only because, copied as it is, it would let anyone enqueue jobs.
- **What `/jobs` needs, on the page:** the application's authentication. The page also says what a reader sees:
  - without `AddAuthentication`, the application starts and `/jobs` answers 500 ("Unable to find the required 'IAuthenticationService'");
  - signed out, a redirect to `/sign-in`;
  - signed in outside the Admins role, a redirect to `/Account/AccessDenied`.
- **The follow-up email now does something.** `IEmailSender` gained `SendFollowUpAsync`, so its handler is no longer an empty stand-in. Every job type has a `[JobName]`, as ST-053's analyzers will require. `SendFollowUpEmail` keeps its stored name, `SendFollowUpEmail`.
- **The page starts from the command.** The setup block now begins `dotnet new web -o MyApp` and `cd MyApp`, the page says each file goes in `MyApp/` at the path named above it, and the curl request is quoted, so `<port>` is not read as a redirection.
- **`LoggingEmailSender` logs through `[LoggerMessage]`.** The repository's analysis level refuses `LogInformation` (CA1848, CA1873) in the docs build. A reader's project from `dotnet new web` would accept either.

### AC-3: how the page is kept completable

- **Default gate (cheap), `GettingStartedPageTests`, in Bellhop.Docs.Tests.** `GettingStartedPage` reads the page and `Check` reports:
  - a `.cs` file of `Bellhop.Docs.GettingStarted` that the page does not show (whole, or only as a region, which marks an illustration such as `SplitProcesses.cs`, not a reader's file);
  - a file block whose path the line above it does not name;
  - prose naming a `.cs` file the page does not show;
  - a project file that needs more than the page gives a reader: a `ProjectReference` set different from the setup's `dotnet add package` names, any other item (`PackageReference`, `Using`, ...), a property other than `RootNamespace` and `NoWarn`, or an SDK other than Web;
  - a setup the acceptance run cannot follow: not exactly one block starting `dotnet new web`, a command other than `dotnet new/add/user-secrets` or `cd` into a folder below, or a shell character outside double quotes (`&&`, `\`, `'`, `$`, `<`, ...) or an open quote;
  - a curl request not of the form `curl -X <method> "http://localhost:<port>/<path>"`, or none.
  Each check fails on an in-memory page (16 tests), so the check cannot pass by finding nothing.
- **Default gate, `GettingStartedTests` (PostgreSQL), which runs the page's Program.cs unchanged.**
  - The four Production tests are as before, with a test sign-in in place of the cookie.
  - In Development, as `dotnet run` starts it, with the host's DI validation on, which catches failure 2: `POST /users` sends the welcome email; a signed-out `/jobs/` redirects to `/sign-in`, which redirects to `/jobs`, which then answers 200; and the stand-ins answer 404 to a non-loopback host name and set no cookie.
  - In Production and Staging: `/sign-in` and `POST /users` are 404, and `/jobs/` redirects to `/sign-in`.
- **Opt-in acceptance run (`BELLHOP_ACCEPTANCE=1`), `GettingStartedFromNewWebTests`.** `DemoApps.GetFromPageAsync` builds the project the way the page says:
  - it runs the setup block's commands as the page writes them: `dotnet new web -o MyApp`, `cd MyApp`, `dotnet add package` against the packed feed, `dotnet user-secrets init/set`;
  - it writes each file the page shows at the path the page names, overwriting the template's Program.cs;
  - it runs `dotnet build`, Debug, with the template's settings: an empty `Directory.Build.props`/`.targets` and a root `.editorconfig` keep the acceptance apps' strict rules out;
  - `APPDATA` points into the run's folder, so the user secret never touches the machine's real store.
  The tests:
  - **Development:** the page's user-secrets command is run again with the run's connection string, and the app is started (`dotnet MyApp.dll`, `ASPNETCORE_ENVIRONMENT=Development`, a free loopback port). It creates the schema with no Bellhop warning. A signed-out `/jobs/` redirects to `/sign-in`. The page's own curl request, parsed from the page, registers a user, and "Sending the welcome email to user …" is logged. The welcome job succeeds, the follow-up is Scheduled three days out, and the recurring job is stored. A cookie client that opens `/jobs` ends signed in on `/jobs/` with 200. No secret is leaked.
  - **Production:** `/sign-in` and `POST /users` are 404, and `/jobs/` redirects to `/sign-in`.
  - **Inspection:** the project has no `.cs` but the page's (so the template brought none), its PackageReferences are only Bellhop.PostgreSql and Bellhop.Dashboard, and every Bellhop package is at the packed version.
- **The acceptance web app (ST-037)** still copies every source of the page's project byte for byte, so `MinimalSetupTests` still compares Program.cs byte for byte. Its `Acceptance/` folder lost `LoggingEmailSender` and the registrations the page now makes. Its hosting startup adds the bearer-token scheme and makes it the default with `PostConfigure`, because Program.cs's cookie default is set after the hosting startup runs, and a Production run has no sign-in page. The welcome-log assertion now matches the page's sender.
- **Shared code:** the acceptance project links `DocSnippets.cs` and `GettingStartedPage.cs` from Bellhop.Docs.Tests, so the run follows exactly the page that the docs tests check.

### Review changes (2026-11-21)

The `dotnet-code-reviewer` agent and a separate security review read the whole diff. Neither found a blocker.

- **Fixed (code review):**
  - **High:** the cheap check compared only `.cs` files, so a new reference or `<Using>` in the snippet project would pass the gate and break a reader's build. `Check` now compares the project file against the setup's packages and the template's properties, with tests.
  - **Medium:**
    - The README and NuGet readme now explain the two application lines.
    - A setup line with `&&`, a continuation, single quotes or `$` passed the cheap check and would fail the run obscurely. It is now refused, and so are any `dotnet` command but `new`, `add` and `user-secrets` (`dotnet run` would hang the run), and `cd ..`. The run asserts that `cd` stays in its folder.
    - The user-secrets failure now gives the exception's kind, and its comment says that the command line holds the password too.
  - **Low:**
    - `Check` turns an unclosed fence into a problem instead of throwing, and reads the blocks once.
    - The sign-in path is one constant, with a comment on why the redirect works only on the LoginPath.
    - The non-Development tests assert that the redirect goes to `/sign-in`.
    - The one-Development-test constraint on the shared user secret is in `SetPageConnectionStringAsync`'s doc comment.
  - **Nits:**
    - the cookie comment;
    - the page read once through `DemoApps.Page()`;
    - the inspection test renamed to what it proves;
    - the acceptance class's doc no longer overclaims.
- **Fixed (security review):** no finding reached the bar (confidence 8 or more). Its one hardening suggestion, `RequireHost` on the stand-ins against DNS rebinding, is taken, with a test.
- **Left, recorded (security review, dropped):**
  - login CSRF through GET `/sign-in`: a cross-site page can sign the developer in on their own machine, but cannot read the dashboard or operate it, because of the Sec-Fetch-Site check;
  - cross-site `POST /users`: Development only, and it only enqueues a logged email;
  - XML parsing of the repository's own csproj, and the page's commands in the test-only run: the input is controlled by the repository.
- **Left, recorded (code review):**
  - AC-3's real build runs only in the opt-in acceptance run, which CI does not enable (see Open items).
  - The claims about the 500 without `AddAuthentication` and about `/Account/AccessDenied` have no test. The first was observed by ST-037. The second is the cookie handler's default and would need a cookie for a non-Admin user, which the page's sign-in cannot give.
  - The cached build tasks in `DemoApps` hold the first caller's cancellation token, as `BuildAllAsync` already did.

### What was verified

- **The gate** (`bash eng/gate.sh`, logs in `artifacts/gate-N.log` of the worktree):
  - **gate-1, before the review changes:** passed, 3883 tests: 3857 succeeded, 26 skipped, 0 failed.
  - **gate-2 and gate-3, after the last code change:** 3898 tests each, 3871 succeeded, 26 skipped and 1 failed. Both failures were `GettingStartedTests` with `ObjectDisposedException` in `RecurringTriggerDuty.StopAsync`, from the host's `StopAsync` while `WebApplicationFactory` disposes: `TheApplication_StartsOnAnEmptyDatabase…` in gate-2 and `TheNightlyCleanup_IsStoredAtThreeInTheMorningInSofiaTime` in gate-3. Both are tests this story did not change. This is the duty-shutdown race ST-093 is fixing, so no gate after the last change was green.
  - This story more than doubles how often the page's host is started and stopped (13 `GettingStartedTests`, up from 6), so the gate hits that race more often until ST-093 lands. Run alone with the final code, the class passed 13 of 13 in three of four runs; the other failed the same way.
- **The full opt-in acceptance suite** (`BELLHOP_ACCEPTANCE=1`, `BELLHOP_PACKAGES_DIR` absolute, PostgreSQL 18 in Docker; logs in `artifacts/acceptance-N.log`):
  - **acceptance-1, before the review changes:** 25 of 25 passed. That includes the ST-037 suite with the changed hosting startup.
  - **acceptance-2, after the last code change, on gate-3's packages:** 24 of 25 passed. The failure was `SimultaneousStartTests…`, where 4 of 6 worker and console nodes' reports arrived in time. That test starts no web app and does not use the page. Rerun alone, it passed twice.
  - `GettingStartedFromNewWebTests` (3 tests, about 20 s) and `MinimalSetupTests` passed in every run.
- **The run fails when the page drifts.** With the `dotnet add package Bellhop.Dashboard` line removed from the page:
  - the cheap check still passed, since that was before the project-file check was added (the project-file check now catches this case);
  - the opt-in run failed all three of its tests on CS1061, `MapBellhopDashboard` missing, in `MyApp/Program.cs`.
  The page was restored afterwards.
- No product code changed. No log ids, no `IJobStore` member and no public type were added; nothing under `src/` changed except `PACKAGE.md`.

### Spec updates for the specs' owner

Recorded here only; no spec was edited.

- **NFR-24 conflicts with itself, and this story chose a side.** "Page code identical to §3" and "completed using only the page" cannot both hold: §3's code needs types, a registration, a sign-up and authentication that it does not show.
  - The page now shows §3's code with two added lines in Program.cs, plus five files.
  - To make both hold, put this Program.cs and the page's files into the §3 spec item. Or reword NFR-24's measure to "the page's Bellhop code is §3's, and the page is completable from `dotnet new web` alone", which this story's tests check.
  - If the owner wants Program.cs byte-identical to §3, the alternative is a hosting startup (rejected above). It would also need the page to explain it.
- **NFR-1's "without writing an authorization filter" still holds.** But a dashboard with an authorization requirement needs the application's authentication, and without it `/jobs` answers 500 while the application starts. Whether Bellhop should refuse to start, or warn, as it refuses a requirement without `AddAuthorization` (ST-031), is still open. With it, the page's 500 sentence could go.
- **NFR-28, open question 4:** shell blocks are no longer all unchecked. The getting-started setup block and its curl request are parsed, restricted, and run by the acceptance run. docs/README.md says so.
- **AC-3's wording** names `GettingStartedTests`. The build from `dotnet new web` lives in the acceptance suite, because it needs the packed packages and minutes. `GettingStartedTests` and `GettingStartedPageTests` are its every-build part.

### Open items

- **CI does not run the acceptance suite** (`BELLHOP_ACCEPTANCE=1` is in no workflow), so a page change that only the real build catches surfaces only when someone runs the suite. Owner: whoever owns CI (ST-001's area), to add `--filter-class "*.GettingStartedFromNewWebTests"`, which takes about 20 s once the packages are packed, or the whole suite on a schedule.
- **The merge with ST-053.** ST-053 adds `[JobName("SendFollowUpEmail")]` to `Application/SendFollowUpEmail.cs`, which this story moved to `Jobs/SendFollowUpEmail.cs` (with the same attribute) and merged with its handler. Expect a modify/delete conflict on the old path: resolve it by deleting the old file. Owner: whoever merges the second of the two.
- **The duty-shutdown race fails `GettingStartedTests` in the gate** (`ObjectDisposedException` in `RecurringTriggerDuty.StopAsync`), now more often, since the class starts more hosts. Owner: ST-093. After it lands, run the gate again to get the green run this story could not record.
- **NFR-24's five-minute run by a new user.** Owner: ST-037's pending item. ST-037's steps 3 to 5 now work from the page alone.

### Where to look hardest

- `docs/snippets/Bellhop.Docs.GettingStarted/Application/ApplicationSetup.cs`: readers will copy it. Check the Development gate, `RequireHost`, and the sign-in's redirect.
- `tests/Bellhop.Docs.Tests/TestSupport/GettingStartedPage.cs`: whether a page can still need something a reader does not get, with every test green. It cannot check C# that compiles only against the repository's analyzers or build properties; that is left to the opt-in run.
- `tests/Bellhop.Acceptance.Tests/TestSupport/DemoApps.cs`: `PrepareAsync`, now shared by both builds, and `BuildFromPageAsync`'s isolation from the run folder's build rules.
- The NFR-24 trade-off above, for the owner.
