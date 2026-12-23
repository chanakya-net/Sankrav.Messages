using System.Text.Json;
using MassTransit;
using MessageBridge.Contracts.V2;
using MessageBridge.Publisher.Internal;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace MessageBridge.Publisher;

public interface IContactPublisher
{
    Task PublishAsync(ContactUpdate update, CancellationToken cancellationToken = default);
}

// Publish only to a pre-provisioned exchange. A product principal has no topology permissions.
internal sealed class RestrictedProducer(IOptions<MessageBridgePublisherOptions> options) : IContactPublisher, IDisposable
{
    private readonly Func<ConnectionFactory, CancellationToken, Task<IConnection>> _connect =
        static (factory, token) => factory.CreateConnectionAsync(token);

    internal RestrictedProducer(IOptions<MessageBridgePublisherOptions> options,
        Func<ConnectionFactory, CancellationToken, Task<IConnection>> connect) : this(options) => _connect = connect;

    private readonly SemaphoreSlim _gate = new(1);
    private IConnection? _connection;

    public Task PublishAsync(ContactUpdate update, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        var settings = options.Value;
        var productWide = update is { Kind: "Withdraw", Tenant: "*", Purpose: "*" };
        if (!productWide && ((settings.ApplicationOnly && update.Tenant.Length != 0) || update.Tenant == "*" ||
            settings.AllowedTenantIds.Count > 0 && !settings.AllowedTenantIds.Contains(update.Tenant)))
        {
            throw new InvalidDataException("Unbound control tenant");
        }
        var key = Environment.GetEnvironmentVariable(settings.UtilityKeyVariable)
            ?? throw new InvalidOperationException("Missing control key");
        var route = settings.EnvironmentPrefix + ":" + UtilityWire.Route(settings.UtilityApplication) + ":contact";
        var encrypted = UtilityWire.Protect(JsonSerializer.SerializeToUtf8Bytes(update), route, key);
        return SendAsync(new ContactEnvelope(encrypted.Payload), cancellationToken);
    }

    private async Task<IConnection> ConnectAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (_connection is not { IsOpen: true })
            {
                _connection?.Dispose();
                var uri = Environment.GetEnvironmentVariable(options.Value.UtilityConnectionVariable)
                    ?? throw new InvalidOperationException("Missing restricted producer connection");
                var factory = new ConnectionFactory { Uri = new Uri(uri), AutomaticRecoveryEnabled = false };
                _connection = await _connect(factory, token);
            }
            return _connection;
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task SendAsync<T>(T payload, CancellationToken token, MessageBridgePublisherEnvelope? envelope = null)
        where T : class
    {
        var settings = options.Value;
        if (!UtilityWire.ValidApp(settings.UtilityApplication) || !UtilityWire.ValidId(settings.EnvironmentPrefix))
        {
            throw new InvalidOperationException("Invalid producer binding");
        }
        var route = UtilityWire.Route(settings.UtilityApplication);
        var exchange = settings.EnvironmentPrefix + "-" + route;
        var connection = await ConnectAsync(token);
        // Confirmation tracking turns mandatory returns into PublishException even if the broker then acknowledges them.
        var channelOptions = new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true);
        await using var channel = await connection.CreateChannelAsync(channelOptions, token);
        var id = Guid.TryParse(envelope?.MessageId, out var messageId) ? messageId : Guid.NewGuid();
        var headers = new Dictionary<string, string> { ["routing-key"] = route, ["x-environment"] = settings.EnvironmentPrefix };
        if (envelope != null)
        {
            headers["message-id"] = envelope.MessageId;
            headers["correlation-id"] = envelope.CorrelationId;
            foreach (var name in MassTransitMessageBridgeTransport.ForwardedHeaders)
            {
                if (envelope.Headers.TryGetValue(name, out var value))
                {
                    headers[name] = value;
                }
            }
        }
        var body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            messageId = id,
            messageType = new[] { MessageUrn.ForTypeString<T>() },
            message = payload,
            sentTime = DateTime.UtcNow,
            correlationId = Guid.TryParse(envelope?.CorrelationId, out var correlation) ? correlation : (Guid?)null,
            headers
        });
        var properties = new BasicProperties
        {
            ContentType = "application/vnd.masstransit+json",
            Persistent = true,
            MessageId = id.ToString(),
            CorrelationId = envelope?.CorrelationId,
            Headers = headers.ToDictionary(pair => pair.Key, pair => (object?)pair.Value)
        };
        await channel.BasicPublishAsync(exchange, route, true, properties, body, token);
    }

    public void Dispose()
    {
        _connection?.Dispose();
        _gate.Dispose();
    }
}
