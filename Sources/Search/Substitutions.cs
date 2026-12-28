using System.Text.Json.Serialization;

namespace Search.Core;

public sealed partial class Preferences
{
    [JsonPropertyName("WebAutomaticQuoteSubstitutionEnabled")]
    public bool SmartQuotes { get; set; }

    [JsonPropertyName("WebAutomaticDashSubstitutionEnabled")]
    public bool SmartDashes { get; set; }
}
