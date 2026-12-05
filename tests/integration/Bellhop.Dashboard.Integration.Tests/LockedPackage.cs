namespace Bellhop.Dashboard.Tests;

/// <summary>An npm package as the dashboard UI's package-lock.json pins it.</summary>
/// <param name="Name">The package's name, such as react or @radix-ui/react-slot.</param>
/// <param name="Version">The version the lockfile pins.</param>
/// <param name="License">The licence the lockfile records, an SPDX expression.</param>
internal sealed record LockedPackage(string Name, string Version, string License);
