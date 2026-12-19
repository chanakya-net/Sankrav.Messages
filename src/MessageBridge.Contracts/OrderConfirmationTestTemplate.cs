using System.Globalization;

namespace MessageBridge.Contracts.V1;

/// <summary>Meta's synthetic test order, with body fields in the dashboard's positional order.</summary>
public static class OrderConfirmationTestTemplate
{
    public const string Name = "jaspers_market_order_confirmation_v1";
    private const string DateFormat = "MMM d, yyyy";

    public static Dictionary<string, string> Parameters(DateOnly deliveryDate) => new()
    {
        ["1"] = "John Doe",
        ["2"] = "123456",
        ["3"] = deliveryDate.ToString(DateFormat, CultureInfo.InvariantCulture)
    };

    public static bool Matches(IReadOnlyDictionary<string, string>? fields) =>
        fields is { Count: 3 } &&
        fields.GetValueOrDefault("1") == "John Doe" &&
        fields.GetValueOrDefault("2") == "123456" &&
        DateOnly.TryParseExact(fields.GetValueOrDefault("3"), DateFormat,
            CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
}
