using VoicePipe.Audio;
using Xunit;

namespace VoicePipe.Tests;

public class AecDelayStabilizerTests
{
    [Fact]
    public void Bootstrap_RequiresSevenValidSamples()
    {
        var stabilizer = new AecDelayStabilizer();
        for (int i = 0; i < 6; i++)
            Assert.False(stabilizer.Observe(60, out _));

        Assert.True(stabilizer.Observe(60, out int applied));
        Assert.Equal(60, applied);
    }

    [Fact]
    public void InvalidValue_DoesNotCreateAppliedDelay()
    {
        var stabilizer = new AecDelayStabilizer();
        Assert.False(stabilizer.Observe(-1, out _));
        Assert.False(stabilizer.Observe(501, out _));
        Assert.Null(stabilizer.Snapshot.AppliedDelayMs);
        Assert.Equal(2, stabilizer.Snapshot.InvalidSamples);
    }

    [Fact]
    public void SingleOutlier_DoesNotMoveAppliedDelay()
    {
        var stabilizer = Bootstrapped(60);
        FeedUntilEvaluation(stabilizer, 60);
        Assert.False(stabilizer.Observe(300, out _));
        FeedUntilEvaluation(stabilizer, 60);
        Assert.Equal(60, stabilizer.Snapshot.AppliedDelayMs);
    }

    [Fact]
    public void SmallMedianChange_SlewsAtMostOneMillisecondPerEvaluation()
    {
        var stabilizer = Bootstrapped(60);
        FeedUntilAppliedMoves(stabilizer, 62);
        Assert.Equal(61, stabilizer.Snapshot.AppliedDelayMs);
    }

    [Fact]
    public void LargePathChange_RequiresFiveConfirmedMediansThenSlewsFiveMilliseconds()
    {
        var stabilizer = Bootstrapped(60);
        int evaluationsAtTarget = 0;
        int guard = 1_000;

        while (stabilizer.Snapshot.AppliedDelayMs == 60 && guard-- > 0)
        {
            FeedOneEvaluation(stabilizer, 90);
            if (stabilizer.Snapshot.MedianDelayMs == 90)
                evaluationsAtTarget++;
            if (evaluationsAtTarget < AecDelayStabilizer.LargeConfirmations)
                Assert.Equal(60, stabilizer.Snapshot.AppliedDelayMs);
        }

        Assert.True(guard > 0, "Large delay change never became confirmed.");
        Assert.Equal(AecDelayStabilizer.LargeConfirmations, evaluationsAtTarget);
        Assert.Equal(65, stabilizer.Snapshot.AppliedDelayMs);

        FeedOneEvaluation(stabilizer, 90);
        Assert.Equal(70, stabilizer.Snapshot.AppliedDelayMs);
    }

    [Fact]
    public void TimestampInvalidation_PreservesAppliedButRequiresFreshBootstrap()
    {
        var stabilizer = Bootstrapped(60);
        stabilizer.InvalidateTiming();

        Assert.Equal(60, stabilizer.Snapshot.AppliedDelayMs);
        Assert.Equal(0, stabilizer.Snapshot.ValidSamples);
        for (int i = 0; i < 6; i++)
            Assert.False(stabilizer.Observe(62, out _));
        Assert.True(stabilizer.Observe(62, out int applied));
        Assert.Equal(61, applied);
    }

    [Fact]
    public void Reset_ClearsAppliedAndHistory()
    {
        var stabilizer = Bootstrapped(60);
        stabilizer.Reset();
        Assert.Null(stabilizer.Snapshot.AppliedDelayMs);
        Assert.Null(stabilizer.Snapshot.MedianDelayMs);
        Assert.Equal(0, stabilizer.Snapshot.ValidSamples);
    }

    // ── 满 101 窗口稳态下的阶跃/离群/抖动响应（量化追踪延迟与鲁棒阈值，不改算法） ──

    private static AecDelayStabilizer FullWindowAt(int value)
    {
        var stabilizer = Bootstrapped(value);
        // 喂到窗口满 101（bootstrap 已喂 7，再喂 94）
        for (int i = 0; i < AecDelayStabilizer.Capacity - AecDelayStabilizer.BootstrapSamples; i++)
            stabilizer.Observe(value, out _);
        Assert.Equal(AecDelayStabilizer.Capacity, stabilizer.Snapshot.ValidSamples);
        Assert.Equal(value, stabilizer.Snapshot.AppliedDelayMs);
        return stabilizer;
    }

    [Fact]
    public void FullWindow_StepResponse_ConvergesWithinPredictedFrames()
    {
        // 满 101 窗口稳态 60，阶跃到 90。量化满窗口下追踪延迟的上界。
        // 预期：新值要占窗口多数（约 51 帧）才让中位数变 90；之后大变化需 5 次确认（每次间隔 10 帧）；
        // 确认后每次 slew 5ms，跨度 30ms 需 6 个评估周期（60 帧）。上界留余量到 200 帧。
        var stabilizer = FullWindowAt(60);

        int observeCount = 0;
        int guard = 5_000;
        while (stabilizer.Snapshot.AppliedDelayMs != 90 && guard-- > 0)
        {
            stabilizer.Observe(90, out _);
            observeCount++;
        }

        Assert.True(guard > 0, $"阶跃未在 {observeCount} 帧内收敛到 90");
        // 下界：至少要让中位数翻转（>=51）+ 5 次确认（>=40）= ~91 帧
        Assert.True(observeCount >= 80, $"收敛过快（{observeCount} 帧），可能未真正满窗口");
        // 上界：51 + 5*10 + 6*10 + 余量 = ~171，放宽到 220
        Assert.True(observeCount <= 220, $"收敛过慢（{observeCount} 帧），追踪延迟超出预期");
    }

    [Fact]
    public void FullWindow_OutlierContamination_DoesNotShiftMedianBelowMajority()
    {
        // 满 101 窗口 60，注入 k 个 300 离群。中位数鲁棒阈值 = 51：k<=50 不动，k>=51 中位跳变。
        var stabilizer = FullWindowAt(60);

        // k=50：离群未过半，中位数仍 60
        for (int i = 0; i < 50; i++)
            stabilizer.Observe(300, out _);
        // 触发一次评估让中位数重算
        for (int i = 0; i < AecDelayStabilizer.UpdateIntervalSamples; i++)
            stabilizer.Observe(60, out _);
        Assert.Equal(60, stabilizer.Snapshot.MedianDelayMs);
        // Applied 可能因小 slew 微动，但不应大幅跳到 300 附近
        Assert.InRange(stabilizer.Snapshot.AppliedDelayMs!.Value, 58, 62);

        // 继续注入到离群过半（再 1 帧即 k=51+），中位数应跳变
        for (int i = 0; i < AecDelayStabilizer.UpdateIntervalSamples + 1; i++)
            stabilizer.Observe(300, out _);
        // 此时窗口中 300 已过半，中位数应 > 60
        Assert.True(stabilizer.Snapshot.MedianDelayMs > 60, "离群过半后中位数应跳变");
    }

    [Theory]
    [InlineData(59)]
    [InlineData(61)]
    public void FullWindow_SmallJitter_AppliedStaysFlat(int jitterValue)
    {
        // 满 101 窗口 60，喂 100 帧 ±1ms 抖动。小变化 slew 限速（1ms/评估）应吃掉抖动。
        var stabilizer = FullWindowAt(60);

        for (int i = 0; i < 100; i++)
            stabilizer.Observe(jitterValue, out _);

        // Applied 应在 60 附近，不会被 ±1ms 抖动推远
        Assert.InRange(stabilizer.Snapshot.AppliedDelayMs!.Value, 58, 62);
    }

    [Fact]
    public void TimestampInvalidation_FullWindow_RequiresFreshEvaluation()
    {
        // 满 101 窗口稳态 60，InvalidateTiming 清候选窗口但保留 Applied=60。
        // 之后喂新值 62：因 Applied 仍有值（保留），不会重新 bootstrap 到 62，
        // 而是按小变化 slew 逐步逼近（与现有 TimestampInvalidation_PreservesAppliedButRequiresFreshBootstrap 同语义，
        // 此处验证满窗口场景下的行为一致性）。
        var stabilizer = FullWindowAt(60);
        int appliedBefore = stabilizer.Snapshot.AppliedDelayMs!.Value;

        stabilizer.InvalidateTiming();
        Assert.Equal(appliedBefore, stabilizer.Snapshot.AppliedDelayMs); // Applied 保留
        Assert.Equal(0, stabilizer.Snapshot.ValidSamples); // 候选窗口清空

        // 喂 6 帧不够 bootstrap 阈值（7），Applied 不变
        for (int i = 0; i < 6; i++)
            stabilizer.Observe(62, out _);
        Assert.Equal(appliedBefore, stabilizer.Snapshot.AppliedDelayMs);

        // 第 7 帧达到 bootstrap 阈值（_sampleCount>=7 && _median==null）触发评估：
        // 中位数=62，diff=2，小变化 slew 1ms -> Applied=61（Applied 保留故不重新 bootstrap 到 62）
        bool changed = stabilizer.Observe(62, out int applied);
        Assert.True(changed);
        Assert.Equal(appliedBefore + 1, applied);
        // 后续继续 slew 直到 Applied 抵达 62
        for (int i = 0; i < AecDelayStabilizer.UpdateIntervalSamples; i++)
            stabilizer.Observe(62, out _);
        Assert.Equal(62, stabilizer.Snapshot.AppliedDelayMs);
    }

    private static AecDelayStabilizer Bootstrapped(int value)
    {
        var stabilizer = new AecDelayStabilizer();
        for (int i = 0; i < AecDelayStabilizer.BootstrapSamples; i++)
            stabilizer.Observe(value, out _);
        return stabilizer;
    }

    private static void FeedUntilEvaluation(AecDelayStabilizer stabilizer, int value)
    {
        for (int i = 0; i < AecDelayStabilizer.UpdateIntervalSamples; i++)
            stabilizer.Observe(value, out _);
    }

    private static void FeedOneEvaluation(AecDelayStabilizer stabilizer, int value)
        => FeedUntilEvaluation(stabilizer, value);

    private static void FeedUntilAppliedMoves(AecDelayStabilizer stabilizer, int value)
    {
        int original = stabilizer.Snapshot.AppliedDelayMs!.Value;
        int guard = 1_000;
        while (stabilizer.Snapshot.AppliedDelayMs == original && guard-- > 0)
            stabilizer.Observe(value, out _);
        Assert.True(guard > 0, "Applied delay did not move toward the expected target.");
    }
}
