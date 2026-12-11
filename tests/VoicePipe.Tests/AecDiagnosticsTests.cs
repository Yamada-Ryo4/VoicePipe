using VoicePipe.Audio;
using Xunit;

namespace VoicePipe.Tests;

public sealed class AecDiagnosticsTests
{
    private static readonly float[] Mic = Enumerable.Repeat(.25f, 480).ToArray();

    [Fact]
    public void IntervalFramesAndResetEventsSurviveEveryGenerationReset()
    {
        using var d = new AecDiagnostics(automaticReporting: false);
        for (int i = 1; i <= 1000; i++)
        {
            d.RecordAecReset("ReferenceDiscontinuity");
            d.RecordReferenceRead(new("device", "Speakers", new(NativeDiscontinuities: 1), 480));
            d.Reset(i);
            d.PushPipeline(Mic, Mic, Mic, 0, i, "Recovering", 1, false, 0, true);
        }
        var s = d.TakePipelineSnapshot();
        Assert.Equal(1000, s.Frames);
        Assert.Equal(1, s.EpochFrames);
        Assert.Equal(1000, s.AecResets);
        Assert.Equal(1000, s.ReferenceReads);
        Assert.Equal(1000, s.Events.NativeDiscontinuities);
        Assert.Equal(1000, s.MissingFrames);
        Assert.Equal(1000, s.RecoveringFrames);
        Assert.Equal(1000, s.BypassFrames);
        Assert.Equal(30_000d, s.MicEnergy);
        Assert.Equal(s.MicEnergy, s.PostAecEnergy);
        var next = d.TakePipelineSnapshot();
        Assert.False(next.HasActivity);
        Assert.Equal(1, next.EpochFrames);
        Assert.Equal("Recovering", next.ReferenceState);
        Assert.Equal("device", next.SourceId);
        Assert.Equal(0, next.Events.NativeDiscontinuities);
    }

    [Fact]
    public void ReadsAreDeltasAndLastAbnormalDetailSurvivesEmptyRead()
    {
        using var d = new AecDiagnostics(false);
        d.RecordReferenceRead(new("one", "Speakers", new(TimestampAnomalies: 3,
            LastIssue: RenderReferenceIssue.TimestampAnomaly, QpcDelta100Ns: -20000), 480, 1, 1));
        d.RecordReferenceRead(new("one", "Speakers", default, 0));
        d.RecordReferenceRead(new("two", "Fallback", new(NativeDiscontinuities: 2,
            LastIssue: RenderReferenceIssue.NativeDiscontinuity), 480, 1));
        d.Reset(5);
        var s = d.TakePipelineSnapshot();
        Assert.Equal(3, s.ReferenceReads);
        Assert.Equal(3, s.Events.TimestampAnomalies);
        Assert.Equal(2, s.Events.NativeDiscontinuities);
        Assert.Equal(2, s.SourceChanges);
        Assert.Equal(1, s.RouteChanges);
        Assert.Equal(0, s.AecResets);
        Assert.Equal("two", s.SourceId);
        Assert.Equal(RenderReferenceIssue.NativeDiscontinuity, s.Events.LastIssue);
    }

    [Fact]
    public async Task ConcurrentSnapshotsDoNotDropCompletedPipelineFrames()
    {
        using var d = new AecDiagnostics(false);
        long seen = 0;
        var writer = Task.Run(() =>
        {
            for (int i = 0; i < 4000; i++)
            {
                if (i % 3 == 0) d.Reset(i);
                d.PushPipeline(Mic, Mic, Mic, 0, i, "Active", 0, true, 1, false);
            }
        });
        while (!writer.IsCompleted)
        {
            seen += d.TakePipelineSnapshot().Frames;
            await Task.Yield();
        }
        await writer;
        seen += d.TakePipelineSnapshot().Frames;
        Assert.Equal(4000, seen);
    }

    [Fact]
    public void DisposedDiagnosticsIgnoreFurtherUpdates()
    {
        var d = new AecDiagnostics(false);
        d.Dispose();
        d.Reset(1);
        d.RecordAecReset("ignored");
        d.RecordReferenceRead(default);
        d.PushPipeline(Mic, Mic, Mic, 0, 1, "Unavailable", 1, false, 0, false);
        Assert.False(d.TakePipelineSnapshot().HasActivity);
    }
}
