using MessageBridge.Publisher.Internal;
using ErrorOr;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using MessageBridge.Contracts.V2;

namespace MessageBridge.Publisher;

internal sealed partial class DirectMessageBridgePublisher
{
    public async Task<ErrorOr<MessageBridgePublisherResult>> PublishUtilityAsync(
        SendUtilityCommand request, CancellationToken cancellationToken = default)
    {
        var result = PrepareUtility(request);
        if (result.IsError)
        {
            return result.Errors;
        }
        var envelope = result.Value;
        await _transport.PublishAsync(envelope, cancellationToken);
        return new MessageBridgePublisherResult(envelope.MessageId, envelope.CorrelationId, envelope.Headers["x-tenant-id"]);
    }

    internal ErrorOr<MessageBridgePublisherEnvelope> PrepareUtility(SendUtilityCommand request)
    {
        if (request == null || request.ApplicationId != _options.UtilityApplication ||
            (_options.ApplicationOnly ? request.TenantId.Length > 0 : request.ApplicationOnly) ||
            _options.EnvironmentPrefix.Length == 0 || string.IsNullOrWhiteSpace(_options.UtilityKeyVariable))
        {
            return Error.Validation("utility.binding", "Configure a dedicated utility test route.");
        }
        ErrorOr<string> tenant = _options.ApplicationOnly ? string.Empty : ResolveTenant(request.TenantId);
        if (tenant.IsError)
        {
            return tenant.Errors;
        }
        var now = DateTimeOffset.UtcNow;
        var command = request.Clone();
        if (_options.ApplicationOnly)
        {
            command.ApplicationOnly = true;
            command.ClearTenantId();
        }
        else
        {
            command.TenantId = tenant.Value;
        }
        command.CorrelationId = ResolveCorrelation(request.CorrelationId);
        command.PhoneNumber = request.PhoneNumber.Trim();
        command.RequestedAtUtc ??= Timestamp.FromDateTimeOffset(now);
        if (command.Document is { DeliveryMode: "", ObjectRef.Length: > 0 })
        {
            command.Document.DeliveryMode = "Attachment";
        }
        if (!UtilityWire.Valid(command, now))
        {
            return Error.Validation("utility.invalid", "Check identity, deadline, ordered values and document mode.");
        }
        return BuildEnvelope(UtilityWire.Route(command.ApplicationId), nameof(SendUtilityCommand),
            "urn:message:MessageBridge.Contracts.V2:SendUtilityCommand", command.ToByteArray(),
            new NormalizedRequest<SendUtilityCommand>(tenant.Value, command.MessageId, command.CorrelationId, command));
    }
}
