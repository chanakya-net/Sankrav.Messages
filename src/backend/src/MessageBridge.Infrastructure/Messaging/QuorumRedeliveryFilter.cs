using MassTransit;
using MassTransit.Configuration;
using MassTransit.Middleware;

namespace MessageBridge.Infrastructure.Messaging;

// Install the context before MassTransit's retry middleware. Keep its attempt
// tracking and forwarding, changing only the RabbitMQ delay mechanism.
internal sealed class QuorumRedeliveryObserver(IConsumePipeConfigurator endpoints, TimeSpan[] intervals)
    : ScheduledRedeliveryConfigurationObserver(endpoints, retry => retry.Intervals(intervals))
{
    public static void Configure(IConsumePipeConfigurator configurator, TimeSpan[] delays) =>
        _ = new QuorumRedeliveryObserver(configurator, delays);

    protected override IRedeliveryPipeSpecification AddRedeliveryPipeSpecification<T>(IConsumePipeConfigurator configurator)
    {
        var filter = new QuorumRedeliveryFilter<T>();
        configurator.AddPipeSpecification(filter);
        return filter;
    }
}

internal sealed class QuorumRedeliveryFilter<T> : IFilter<ConsumeContext<T>>,
    IPipeSpecification<ConsumeContext<T>>, IRedeliveryPipeSpecification where T : class
{
    public RedeliveryOptions Options { get; set; }

    public void Apply(IPipeBuilder<ConsumeContext<T>> builder) => builder.AddFilter(this);

    public IEnumerable<ValidationResult> Validate() => [];

    public void Probe(ProbeContext context) => context.CreateFilterScope("quorumRedelivery");

    public Task Send(ConsumeContext<T> context, IPipe<ConsumeContext<T>> next)
    {
        context.GetOrAddPayload<MessageRedeliveryContext>(() => new NativeRedelivery(context, Options));
        return next.Send(context);
    }

    private sealed class NativeRedelivery(ConsumeContext<T> context, RedeliveryOptions options) : MessageRedeliveryContext
    {
        public Task ScheduleRedelivery(TimeSpan delay, Action<ConsumeContext, SendContext>? callback)
        {
            var forward = new DelayedMessageRedeliveryContext<T>(context, options);
            return forward.ScheduleRedelivery(delay, (received, send) =>
            {
                callback?.Invoke(received, send);
                // A non-null Delay tells MassTransit 8 to declare x-delayed-message.
                send.Delay = null;
                send.Headers.Set("x-opt-delivery-time", DateTimeOffset.UtcNow.Add(delay).ToUnixTimeMilliseconds());
            });
        }
    }
}
