using AdTrim.Services;
using Xunit;

namespace AdTrim.Tests;

// The learned rates decide how the progress ring divides its range, so they must follow this computer's
// measurements without one odd export, or a damaged file, throwing the estimate off.
public sealed class ExportTimingsTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "adtrim-timings-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }

    [Fact]
    public void TheFirstMeasurementReplacesTheGuessAndLaterOnesMoveItAThird()
    {
        var first = new ExportTimings().Learn(0.03, 50_000_000, 10);
        Assert.Equal(0.03, first.StitchRate, 9);
        Assert.Equal(50_000_000, first.CommentRate, 3);
        Assert.Equal(10, first.Record, 9);

        // One export that took four times as long moves the rate, but only a third of the way.
        var second = first.Learn(0.12, null, 40);
        Assert.Equal(0.06, second.StitchRate, 9);
        Assert.Equal(20, second.Record, 9);
        Assert.Equal(50_000_000, second.CommentRate, 3);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void AnUnusableMeasurementLeavesTheRateAlone(double sample)
    {
        var learned = new ExportTimings(0.02, 30_000_000, 5);
        Assert.Equal(learned, learned.Learn(sample, sample, sample));
        Assert.Equal(new ExportTimings(), new ExportTimings().Learn(sample, sample, sample));
    }

    [Fact]
    public async Task RatesPersistAcrossExportsAndADamagedFileFallsBackToTheDefaults()
    {
        Assert.Equal(new ExportTimings(), await ExportTimings.LoadAsync(_directory));
        await ExportTimings.LearnAsync(0.03, null, 10, _directory);
        await ExportTimings.LearnAsync(0.06, 40_000_000, null, _directory);
        var loaded = await ExportTimings.LoadAsync(_directory);
        Assert.Equal(0.04, loaded.StitchRate, 9);
        Assert.Equal(40_000_000, loaded.CommentRate, 3);
        Assert.Equal(10, loaded.Record, 9);
        // Only rates are stored: nothing names a recording.
        var text = File.ReadAllText(Path.Combine(_directory, "export-timings.json"));
        Assert.DoesNotContain("\\", text);
        // Each rate is stored once, so a default is never written as if it had been measured.
        using (var stored = System.Text.Json.JsonDocument.Parse(text))
            Assert.Equal(new[] { "StitchSecondsPerOutputSecond", "CommentSourceBytesPerSecond", "RecordSeconds" },
                stored.RootElement.EnumerateObject().Select(p => p.Name));

        File.WriteAllText(Path.Combine(_directory, "export-timings.json"), "{ not json");
        Assert.Equal(new ExportTimings(), await ExportTimings.LoadAsync(_directory));
        File.WriteAllText(Path.Combine(_directory, "export-timings.json"),
            "{\"StitchSecondsPerOutputSecond\":-3,\"CommentSourceBytesPerSecond\":0,\"RecordSeconds\":7}");
        Assert.Equal(new ExportTimings(RecordSeconds: 7), await ExportTimings.LoadAsync(_directory));
    }
}
