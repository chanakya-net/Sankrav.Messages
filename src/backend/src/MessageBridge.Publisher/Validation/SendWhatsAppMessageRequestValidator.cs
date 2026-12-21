using FluentValidation;
using MessageBridge.Contracts.V1;
using MessageBridge.Publisher.Requests;

namespace MessageBridge.Publisher.Validation;

public sealed class SendWhatsAppMessageRequestValidator : AbstractValidator<SendWhatsAppMessageRequest>
{
    public SendWhatsAppMessageRequestValidator()
    {
        RuleFor(x => x.PhoneNumber).NotEmpty().Matches(@"\A\+[1-9][0-9]{1,14}\z");
        RuleFor(x => x.TenantId).NotEmpty().MaximumLength(128);
        RuleFor(x => x.TemplateId).NotEmpty().MaximumLength(128);
        RuleFor(x => x.TestOrderDeliveryDate).NotNull()
            .When(x => x.TemplateId == OrderConfirmationTestTemplate.Name);
        RuleFor(x => x.TestOrderDeliveryDate).Null()
            .Unless(x => x.TemplateId == OrderConfirmationTestTemplate.Name);
        When(x => x.TemplateId is "hello_world" or OrderConfirmationTestTemplate.Name, () =>
        {
            RuleFor(x => x.Body).Must(string.IsNullOrEmpty);
            RuleFor(x => x.LanguageCode).Equal("en-US");
        }).Otherwise(() => RuleFor(x => x.Body).NotEmpty().MaximumLength(128));
        RuleFor(x => x.LanguageCode).NotEmpty().MaximumLength(32).Matches("^[a-zA-Z]{2,8}(-[a-zA-Z0-9]{2,8})*$");
        RuleFor(x => x.MessageId).MaximumLength(128);
        RuleFor(x => x.CorrelationId).MaximumLength(128);
    }
}
