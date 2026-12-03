using System.Text.Json;
using System.Text.Json.Serialization;

namespace VideoRental.Platform.Messaging;

/// <summary>
/// Єдиний формат повідомлень (Лаб. 08, Частина 2.4) — однаковий для publisher і consumer:
/// camelCase, enum-и рядками, дати ISO 8601 (UTC), null-поля не пишуться.
/// JSON читається будь-якою мовою, не лише .NET.
/// </summary>
public static class JsonDefaults
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };
}
