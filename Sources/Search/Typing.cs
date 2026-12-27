using System.Text.Json.Serialization;

namespace Search.Core;

public sealed partial class Preferences
{
    [JsonPropertyName("autocorrect")]
    public bool Autocorrect { get; set; } = true;

    // No choice leaves Windows and the site's writing policy untouched.
    [JsonPropertyName("inlinePredictions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? InlinePredictions { get; set; }
}
