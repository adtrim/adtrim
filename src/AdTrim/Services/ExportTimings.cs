using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AdTrim.Services;

/// <summary>
/// How long the steps after encoding take on this computer, learned from finished exports so the progress
/// ring can divide its range by time. Encoding is projected from its own progress while it runs, so only
/// the later steps need a rate. Only rates are kept: no recording, path or history.
/// A null rate has not been measured yet and uses its default.
/// </summary>
public sealed record ExportTimings(
    double? StitchSecondsPerOutputSecond = null,
    double? CommentSourceBytesPerSecond = null,
    double? RecordSeconds = null)
{
    // Starting guesses: stitching copies the encoded output once, the comment step copies and rereads the
    // source several times on a hard disk, and the record step writes a small file.
    public const double DefaultStitchSecondsPerOutputSecond = 0.01;
    public const double DefaultCommentSourceBytesPerSecond = 20_000_000;
    public const double DefaultRecordSeconds = 2;
    // Each new measurement moves a rate a third of the way, so one unusual export does not undo the rest.
    private const double NewWeight = 1 / 3.0;
    private const string FileName = "export-timings.json";
    private static readonly SemaphoreSlim Gate = new(1, 1);

    [JsonIgnore] public double StitchRate => StitchSecondsPerOutputSecond ?? DefaultStitchSecondsPerOutputSecond;
    [JsonIgnore] public double CommentRate => CommentSourceBytesPerSecond ?? DefaultCommentSourceBytesPerSecond;
    [JsonIgnore] public double Record => RecordSeconds ?? DefaultRecordSeconds;

    /// <summary>These rates with one export's measurements folded in. A missing or unusable measurement leaves its rate alone.</summary>
    public ExportTimings Learn(double? stitchSecondsPerOutputSecond, double? commentSourceBytesPerSecond, double? recordSeconds) => new(
        Fold(StitchSecondsPerOutputSecond, stitchSecondsPerOutputSecond),
        Fold(CommentSourceBytesPerSecond, commentSourceBytesPerSecond),
        Fold(RecordSeconds, recordSeconds));

    // The first measurement replaces the default outright: it is a guess, not a measurement of this computer.
    private static double? Fold(double? current, double? sample)
        => sample is not { } value || !double.IsFinite(value) || value <= 0 ? current
            : current is { } known ? known + (value - known) * NewWeight : value;

    public static async Task<ExportTimings> LoadAsync(string? directory = null)
    {
        try
        {
            var loaded = JsonSerializer.Deserialize<ExportTimings>(await File.ReadAllTextAsync(PathIn(directory)));
            // A damaged value is dropped rather than trusted.
            return loaded is null ? new() : new(Usable(loaded.StitchSecondsPerOutputSecond),
                Usable(loaded.CommentSourceBytesPerSecond), Usable(loaded.RecordSeconds));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    /// <summary>Folds one export's measurements into the saved rates. Exports in other windows learn through the same gate.
    /// Losing a measurement only makes the next estimate a little less accurate, so failures are ignored.</summary>
    public static async Task LearnAsync(double? stitchSecondsPerOutputSecond, double? commentSourceBytesPerSecond, double? recordSeconds,
        string? directory = null)
    {
        if (stitchSecondsPerOutputSecond is null && commentSourceBytesPerSecond is null && recordSeconds is null) return;
        await Gate.WaitAsync();
        try
        {
            var learned = (await LoadAsync(directory)).Learn(stitchSecondsPerOutputSecond, commentSourceBytesPerSecond, recordSeconds);
            var path = PathIn(directory);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            try
            {
                await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(learned));
                File.Move(temp, path, true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        finally { Gate.Release(); }
    }

    private static double? Usable(double? value) => value is { } v && double.IsFinite(v) && v > 0 ? v : null;
    private static string PathIn(string? directory) => Path.Combine(directory ?? AppDataDirectory.Path, FileName);
}
