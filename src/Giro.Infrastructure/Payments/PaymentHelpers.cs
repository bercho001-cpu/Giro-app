using System.Text.Json;
using Giro.Application.Common.Interfaces;
using Giro.Domain.Enums;

namespace Giro.Infrastructure.Payments;

public sealed class PaymentGatewayResolver(IEnumerable<IPaymentGateway> gateways) : IPaymentGatewayResolver
{
    private readonly Dictionary<PaymentProviderType, IPaymentGateway> _map =
        gateways.ToDictionary(g => g.Provider);

    public IPaymentGateway Resolve(PaymentProviderType provider) =>
        _map.TryGetValue(provider, out var gateway)
            ? gateway
            : throw new NotSupportedException($"Payment provider '{provider}' is not registered.");
}

internal static class JsonHelper
{
    public static string GetRequiredString(string json, string propertyName)
    {
        using var doc = JsonDocument.Parse(json);
        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase) &&
                prop.Value.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(prop.Value.GetString()))
            {
                return prop.Value.GetString()!;
            }
        }
        throw new InvalidOperationException($"Missing required credential property '{propertyName}'.");
    }
}

internal static class HeaderHelper
{
    public static string? Get(IReadOnlyDictionary<string, string> headers, string name)
    {
        foreach (var kv in headers)
        {
            if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase))
                return kv.Value;
        }
        return null;
    }

    public static string? GetQuery(IReadOnlyDictionary<string, string> query, string name)
    {
        foreach (var kv in query)
        {
            if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase))
                return kv.Value;
        }
        return null;
    }
}
