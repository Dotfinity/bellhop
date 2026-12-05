namespace Bellhop.Packaging.Tests.Deprecation;

/// <summary>An <see cref="ObsoleteAttribute"/> on an API an application can use, as an assembly's metadata gives it.</summary>
/// <param name="Api">The member, such as <c>Bellhop.Jobs.JobContext.Attempt</c>, a constructor as <c>.ctor</c>.</param>
/// <param name="Message">The attribute's message, or null when it has none.</param>
/// <param name="DiagnosticId">The id the compiler reports a use with, or null for the compiler's own CS0618.</param>
/// <param name="UrlFormat">The help link of the id, with {0} for the id, or null when it has none.</param>
public sealed record Deprecation(string Api, string? Message, string? DiagnosticId, string? UrlFormat);
