# Upgrading

Within a major version an upgrade needs no change to an application. Minor and patch releases only add: they never remove or narrow a public API, an option, a configuration key, a table or column, a Redis key or a JSON API field. The [changelog](https://github.com/Dotfinity/bellhop/blob/main/CHANGELOG.md) lists what each release adds.

Jobs that one release enqueued run on the next one, which migrates the store when its nodes start.

A major release may break that. Each major release from 2.0 on has one page here, `vN.md`, with two sections:

- **Upgrading from N-1.x:** the steps, in order, from the last release of the previous major.
- **Breaking changes:** every change that can break an application, store or client written against the previous major, with what to do about each.

Before a major release removes an API, the API is deprecated for at least one minor release. A deprecated API carries a warning with its own Bellhop id, listed under [Deprecated APIs](../diagnostics.md#deprecated-apis) on the diagnostics page.

1.0 is the first supported release, so it has no page here!
