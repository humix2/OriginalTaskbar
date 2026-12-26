using System.Text.Json.Serialization;

namespace OriginalTaskbar.Fan;

// Shared by the service and the bar (the bar's .csproj links this file).
//
// One request per connection, one ASCII line: "status" or "mode quiet|standard|max|auto".
// The reply is one JSON line holding a FanStatus. Nothing else is accepted - in particular there
// is no way to name an EC address or a raw speed from outside the service.
internal static class FanProtocol
{
    public const string PipeName = "OriginalTaskbar.Fan";
    public const int MaxRequestLength = 32;
    public const int MaxResponseLength = 1024;
}

[JsonConverter(typeof(JsonStringEnumConverter<FanMode>))]
internal enum FanMode { Auto, Quiet, Standard, Max }

[JsonConverter(typeof(JsonStringEnumConverter<FanState>))]
internal enum FanState
{
    Starting,
    Auto,      // the EC is in charge because the user chose it
    Manual,    // we are in charge
    Emergency, // too hot - handed back to the EC
    Yielded,   // another fan-control app is running
    Error,     // sensor/driver/fan problem - handed back to the EC
}

internal sealed record FanStatus(FanMode Mode, FanState State, double? TempC, int? Rpm, int? Speed);
