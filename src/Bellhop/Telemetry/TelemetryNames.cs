namespace Bellhop.Telemetry;

/// <summary>
/// The names of Bellhop's activity source, meter, spans' and instruments' attributes, and the OpenTelemetry semantic
/// conventions version they follow. Dashboards and alerts are built on them, so they never change in a minor release.
/// </summary>
internal static class TelemetryNames
{
    /// <summary>The name of the activity source and of the meter.</summary>
    public const string Source = "Bellhop";

    /// <summary>The OpenTelemetry semantic conventions the spans and the shared attributes follow.</summary>
    public const string SchemaUrl = "https://opentelemetry.io/schemas/1.44.0";

    /// <summary>The value of <see cref="MessagingSystem"/>.</summary>
    public const string System = "bellhop";

    public const string MessagingSystem = "messaging.system";

    public const string OperationName = "messaging.operation.name";

    public const string OperationType = "messaging.operation.type";

    public const string Destination = "messaging.destination.name";

    public const string MessageId = "messaging.message.id";

    public const string ErrorType = "error.type";

    public const string JobName = "bellhop.job.name";

    public const string Attempt = "bellhop.job.attempt";

    public const string State = "bellhop.job.state";

    public const string NotificationRule = "bellhop.notification.rule";

    public const string NotificationChannel = "bellhop.notification.channel";

    public const string Enqueue = "enqueue";

    public const string Schedule = "schedule";

    public const string Process = "process";

    /// <summary>The operation type of enqueue and schedule spans.</summary>
    public const string Send = "send";
}
