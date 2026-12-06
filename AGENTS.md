# Instructions for AI agents

Bellhop is a background job library for .NET. What you should read depends on what you were asked to do.

## Using Bellhop in an application

Read the skill before writing any code that calls Bellhop: [.claude/skills/bellhop/SKILL.md](.claude/skills/bellhop/SKILL.md), then the file under [.claude/skills/bellhop/references/](.claude/skills/bellhop/references/) that it names for your task. It has the registration, the job contract, the rules that differ from other job libraries, and pointers into [docs/](docs/README.md).

Agents that discover skills under `.agents/skills/` find the same skill through the alias at [.agents/skills/bellhop/SKILL.md](.agents/skills/bellhop/SKILL.md).

To use the skill in another repository, copy the `.claude/skills/bellhop/` folder into that repository's `.claude/skills/` or `.agents/skills/`.

## Changing Bellhop itself

Follow [CLAUDE.md](CLAUDE.md): how to think about a change here, the build, test and gate commands, the conventions and the commit rules. [CONTRIBUTING.md](CONTRIBUTING.md) covers what a pull request needs.

When a change alters the public API, a default or a documented behaviour, update the skill in the same change, so it keeps describing the released packages.
