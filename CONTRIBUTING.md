# Contributing to Bellhop

Thank you for helping. This page covers the terms your contribution is accepted under and the checks it has to pass.

## Licence of contributions

Contributions are accepted under the project's licence, MIT. There is no Contributor Licence Agreement (CLA) to sign, and the project will never ask for one. See [GOVERNANCE.md](GOVERNANCE.md).

## Before you open a pull request

Run the gate. It is the same sequence CI runs:

```bash
bash eng/gate.sh
```

It restores with the NuGet vulnerability audit, builds for net10.0 with warnings as errors and trim analysis on the core, packs every package, and runs every test, including the package checks over the packed output.

Every package under `src/` is a first-party package, and the gate holds each one to these rules:

- It targets net10.0 and nothing else: no .NET Framework, and no framework that is out of support.
- Its id is `Bellhop` or `Bellhop.<Area>`, and its public types are in the `Bellhop` namespace or under it.
- It declares the MIT licence and has the same version as every other first-party package. It depends on other first-party packages at exactly that version.
- It does not depend on a distributed-lock library. Coordination lives in the job store.
- The core package `Bellhop` depends only on the BCL and `Microsoft.Extensions.*`, never on ASP.NET Core or Entity Framework Core, and builds without trim warnings.

## Issues

Issues are triaged on a best-effort basis. Please don't report security problems in issues; follow [SECURITY.md](SECURITY.md).
