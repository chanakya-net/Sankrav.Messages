using ErrorOr;
using FluentValidation;

namespace MessageBridge.Application.Templates;

// Keep sensitive business values out of Wolverine envelopes and fault logs.
public sealed record UtilityJob(string Application, string Route, byte[] Ciphertext);
public interface IUtilityDelivery
{
    Task<string> DeliverAsync(UtilityJob job, CancellationToken token);
}

public sealed class UtilityValidator : AbstractValidator<UtilityJob>
{
    public UtilityValidator()
    {
        RuleFor(j => j.Application).NotEmpty();
        RuleFor(j => j.Route).NotEmpty();
        RuleFor(j => j.Ciphertext).Must(b => b is { Length: >= 28 and <= 65564 });
    }
}

public sealed class UtilityHandler(IUtilityDelivery delivery, IValidator<UtilityJob> validator)
{
    public async Task<ErrorOr<string>> Handle(UtilityJob job, CancellationToken token)
    {
        if (!(await validator.ValidateAsync(job, token)).IsValid)
        {
            return Error.Validation("InvalidEnvelope");
        }
        return await delivery.DeliverAsync(job, token);
    }
}
