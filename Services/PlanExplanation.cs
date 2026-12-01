using System.Text.Json;
using System.Text.Json.Serialization;

namespace TrainerApp.Services;

[JsonConverter(typeof(JsonStringEnumConverter<CoachNoteStatus>))]
public enum CoachNoteStatus { Legacy, NotRequested, Unconfigured, Unavailable, Error, Available }

public sealed record PlanExplanation(string? LocalRationale, CoachNoteStatus Status, string? CoachNote, string? LegacyText, bool OpeningBlock = false, DateOnly? AsOf = null)
{
    // Older versions concatenated local and optional AI text. Its provenance cannot be reconstructed.
    private const string Prefix = "trainerapp:plan-explanation:v1\n";

    internal static string Store(string rationale, CoachNoteStatus status, string? note, bool openingBlock = false) =>
        Prefix + JsonSerializer.Serialize(new Stored(rationale, status, note, openingBlock,
            status == CoachNoteStatus.Available ? DateOnly.FromDateTime(DateTime.Today) : null));

    public static PlanExplanation Read(string? aiDescription)
    {
        if (aiDescription?.StartsWith(Prefix, StringComparison.Ordinal) != true)
            return new(null, CoachNoteStatus.Legacy, null, aiDescription);
        try
        {
            var data = JsonSerializer.Deserialize<Stored>(aiDescription.AsSpan(Prefix.Length));
            if (data is not null && !string.IsNullOrWhiteSpace(data.LocalRationale) &&
                Enum.IsDefined(data.Status) && data.Status != CoachNoteStatus.Legacy &&
                (data.Status == CoachNoteStatus.Available) == !string.IsNullOrWhiteSpace(data.CoachNote))
                return new(data.LocalRationale, data.Status, data.CoachNote, null, data.OpeningBlock, data.AsOf);
        }
        catch (JsonException) { }
        return new(null, CoachNoteStatus.Error, null, null);
    }

    private sealed record Stored(string LocalRationale, CoachNoteStatus Status, string? CoachNote, bool OpeningBlock = false, DateOnly? AsOf = null);
}
