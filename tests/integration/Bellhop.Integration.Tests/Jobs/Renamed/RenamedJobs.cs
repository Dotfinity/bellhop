using Bellhop.Attributes;
using Bellhop.Jobs;

namespace Bellhop.Tests.Jobs.Renamed;

// The same job as SendWelcomeEmail after a rename and a move to another namespace.
[JobName("send-welcome-email")]
public sealed record WelcomeMessage(string Email) : IJob;

public sealed record PlainJob(string To, int Count) : IJob;
