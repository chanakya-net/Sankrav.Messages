using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using MessageBridge.Contracts.V2;
using MessageBridge.Infrastructure.Catalog;
using Microsoft.Extensions.Configuration;
using RabbitMQ.Client;

namespace MessageBridge.Infrastructure.Delivery;

internal sealed class AgentBrokerAccess : IBrokerAccess
{
    private readonly ConnectionFactory _factory;
    private readonly byte[] _key;

    public AgentBrokerAccess(IConfiguration config, string environment)
    {
        var key = config["Applications:AgentKey"];
        if (environment != "dev" || config["RabbitMq:VirtualHost"] != "dev" ||
            !string.IsNullOrWhiteSpace(config["Applications:ManagementUri"]) ||
            !string.IsNullOrWhiteSpace(config["Applications:ManagementUser"]) ||
            !string.IsNullOrWhiteSpace(config["Applications:ManagementPassword"]) ||
            !Uri.TryCreate(config["Applications:AgentUri"], UriKind.Absolute, out var uri) ||
            uri.Scheme != "amqps" || uri.AbsolutePath != "/mb-control-dev" || uri.Query.Length != 0 ||
            uri.Fragment.Length != 0 || !uri.UserInfo.StartsWith("mb-controller:", StringComparison.Ordinal) ||
            uri.UserInfo.Length <= "mb-controller:".Length || key?.Length != 64 || !key.All(Uri.IsHexDigit))
        {
            throw new InvalidOperationException("Check isolated Dev provisioning credentials and remove direct management settings.");
        }
        _key = Convert.FromHexString(key);
        _factory = new ConnectionFactory
        {
            Uri = uri,
            AutomaticRecoveryEnabled = false,
            RequestedConnectionTimeout = TimeSpan.FromSeconds(3),
            ContinuationTimeout = TimeSpan.FromSeconds(3)
        };
        _factory.Ssl.ServerName = uri.Host;
        _factory.Ssl.AcceptablePolicyErrors = System.Net.Security.SslPolicyErrors.None;
    }

    public async Task SetAsync(ApplicationKey key, string exchange, bool remove, CancellationToken ct)
    {
        if (!UtilityWire.ValidApp(key.ApplicationId) ||
            (!remove && exchange != "dev-" + UtilityWire.Route(key.ApplicationId)))
        {
            throw new InvalidOperationException("Invalid provisioning route.");
        }
        var nonce = Guid.NewGuid().ToString("N");
        var operation = remove ? "retire" : "ensure";
        var digest = remove ? "-" : key.BrokerHash;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var body = FormattableString.Invariant($"mb1|{nonce}|{now}|{operation}|{key.BrokerUser}|{key.ApplicationId}|{digest}");
        var request = Sign(body);
        var expected = Sign($"ack1|{Convert.ToHexStringLower(SHA256.HashData(request))}|ok");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var reply = await CallAsync(nonce, request, timeout.Token);
            if (!CryptographicOperations.FixedTimeEquals(reply.Span, expected))
            {
                throw new InvalidOperationException("No matching broker confirmation.");
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("No broker acknowledgement before deadline.");
        }
        catch (Exception error) when (error is RabbitMQ.Client.Exceptions.RabbitMQClientException or
            IOException or AuthenticationException or System.Net.Sockets.SocketException or TimeoutException)
        {
            throw new InvalidOperationException("Provisioning unavailable. Retry the desired state.");
        }
    }

    private byte[] Sign(string body)
    {
        var mac = HMACSHA256.HashData(_key, Encoding.ASCII.GetBytes(body));
        return Encoding.ASCII.GetBytes(body + "|" + Convert.ToHexStringLower(mac));
    }

    private async Task<ReadOnlyMemory<byte>> CallAsync(string nonce, byte[] request, CancellationToken ct)
    {
        await using var connection = await _factory.CreateConnectionAsync(ct);
        // Publisher confirmation tracking also rejects mandatory basic.return responses.
        await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(true, true), ct);
        var queue = "mb.reply." + nonce;
        await channel.QueueDeclareAsync(queue, durable: false, exclusive: true, autoDelete: true, cancellationToken: ct);
        await channel.BasicPublishAsync("mb.commands", "change", true,
            new BasicProperties { Persistent = true, Expiration = "8000" }, request, ct);
        while (true)
        {
            var reply = await channel.BasicGetAsync(queue, true, ct);
            if (reply != null)
            {
                return reply.Body;
            }
            await Task.Delay(100, ct);
        }
    }
}
