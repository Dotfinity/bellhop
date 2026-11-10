namespace Bellhop.Hosting;

/// <summary>A middleware type and the job types it runs for; every job type when <see cref="AppliesTo"/> is null.</summary>
internal sealed record MiddlewareRegistration(Type Type, Func<Type, bool>? AppliesTo);
