namespace Bellhop.Notifications;

/// <summary>What a notification rule watches, and so which of its settings it reads.</summary>
public enum NotificationTrigger
{
    /// <summary>A job is dead-lettered; the job is the subject. Reads no threshold, window or tolerance.</summary>
    DeadLettered = 0,

    /// <summary>
    /// An attempt of a job fails and the job's attempt number is <see cref="NotificationRule.Threshold"/>, a whole number
    /// of at least 1; the job is the subject.
    /// </summary>
    RepeatedFailures = 1,

    /// <summary>
    /// The failure rate of a job name over <see cref="NotificationRule.Window"/> rises above
    /// <see cref="NotificationRule.Threshold"/>, a fraction from 0 up to, not including, 1; the job name is the subject.
    /// </summary>
    FailureRate = 2,

    /// <summary>
    /// A recurring job's occurrence is missed, or starts, or has not started, later than
    /// <see cref="NotificationRule.Tolerance"/> after its due time; the recurring job is the subject.
    /// </summary>
    RecurringLate = 3,

    /// <summary>A node has sent no heartbeat for NodeLostAfter; the node is the subject. Reads no threshold, window or tolerance.</summary>
    NodeLost = 4,

    /// <summary>A queue's depth rises above <see cref="NotificationRule.Threshold"/>, a whole number of at least 0; the queue is the subject.</summary>
    QueueDepth = 5,

    /// <summary>Jobs have waited on a throttle key for longer than <see cref="NotificationRule.Tolerance"/>; the key is the subject.</summary>
    ThrottleStarved = 6,
}
