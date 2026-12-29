using System.Text.Json.Serialization;

namespace Search.Core;

public sealed partial class Preferences
{
    [JsonPropertyName("autocorrect")]
    public bool Autocorrect { get; set; } = true;

    // Older profiles only allowed the site's default IME policy. Don't
    // start making edits on their behalf until they choose this command.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool UseWindowsCorrections { get; set; }

    // No choice leaves Windows and the site's writing policy untouched.
    [JsonPropertyName("inlinePredictions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? InlinePredictions { get; set; }
}
