namespace MessageBridge.Infrastructure.Messaging.Options;

public sealed class TransportRetryOptions
{
    public const string SectionName = "MessageBridge:TransportRetry";
    public static readonly TimeSpan[] DefaultDelayedRedeliveryIntervals =
    [
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(15),
        TimeSpan.FromHours(1)
    ];

    public int ImmediateRetryCount { get; set; } = 3;

    /// <summary>Use native delayed delivery on dedicated RabbitMQ 4.4+ quorum queues.</summary>
    public bool UseQuorumRedelivery { get; set; }

    public TimeSpan[] DelayedRedeliveryIntervals { get; set; } = [];

    public TimeSpan[] EffectiveDelayedRedeliveryIntervals =>
        DelayedRedeliveryIntervals.Length > 0
            ? DelayedRedeliveryIntervals
            : DefaultDelayedRedeliveryIntervals;
}
