# Contributing to Bellhop

Thank you for helping. This page covers the terms your contribution is accepted under and the checks it has to pass.

## Sign off your commits (DCO)

Contributions are accepted under the [Developer Certificate of Origin 1.1](https://developercertificate.org). By signing off a commit, you certify that you wrote it or have the right to submit it under the project's licence (MIT).

Sign off every commit with `-s`:

```bash
git commit -s -m "fix: keep the lease when the heartbeat is late"
```

This adds a trailer with your name and the email address you commit with:

```text
Signed-off-by: Ada Lovelace <ada@example.com>
```

A required check on every pull request fails if any commit lacks a sign-off from its author. Merge commits need a sign-off too, so update your branch by rebasing rather than merging. To sign off commits you have already made, run `git rebase --signoff main` and force-push your branch.

There is no Contributor Licence Agreement (CLA) to sign, and the project will never ask for one. See [GOVERNANCE.md](GOVERNANCE.md).

## Before you open a pull request

Run the gate. It is the same sequence CI runs:

```bash
bash eng/gate.sh
```

It restores with the NuGet vulnerability audit, builds for net8.0 and net10.0 with warnings as errors and trim analysis on the core, packs every package, and runs every test, including the package checks over the packed output.

Every package under `src/` is a first-party package, and the gate holds each one to these rules:

- It targets net8.0 and net10.0, and no .NET Framework.
- Its id is `Bellhop` or `Bellhop.<Area>`, and its public types are in the `Bellhop` namespace or under it.
- It declares the MIT licence and has the same version as every other first-party package. It depends on other first-party packages at exactly that version.
- It does not depend on a distributed-lock library. Coordination lives in the job store.
- The core package `Bellhop` depends only on the BCL and `Microsoft.Extensions.*`, never on ASP.NET Core or Entity Framework Core, and builds without trim warnings.

## Issues

Issues are triaged on a best-effort basis. Please don't report security problems in issues; follow [SECURITY.md](SECURITY.md).
