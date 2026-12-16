using ARDU_OTK.Services.Fc;

namespace ARDU_OTK.App.Tests;

/// <summary>
/// Вердикт ОТК: годность изделия решают эталон, компас и датчики, а не
/// готовность борта взвестись на стенде.
/// </summary>
public sealed class AcceptanceVerdictTests
{
    private const uint Gyro = 0x01;
    private const uint Accel = 0x02;
    private const uint Mag = 0x04;
    private const uint Baro = 0x08;
    private const uint Gps = 0x20;
    private const uint Rc = 0x10000;
    private const uint Ahrs = 0x200000;
    private const uint Prearm = 0x10000000;

    private static readonly IReadOnlyList<string> None = [];

    /// <summary>Стенд: все датчики борта отвечают, а GPS, радио, AHRS и PREARM — нет.</summary>
    private static SensorHealth BenchHealth(uint silent = 0)
    {
        const uint present = Gyro | Accel | Mag | Baro | Gps | Rc | Ahrs | Prearm;
        var healthy = (Gyro | Accel | Mag | Baro) & ~silent;
        return new SensorHealth(present, present, healthy);
    }

    private static PrearmReport Report(SensorHealth? health, params string[] messages) => new(
        MavResult.Accepted,
        messages.Select(static m => new StatusTextEvent(MavSeverity.Critical, m, DateTimeOffset.UtcNow)).ToArray(),
        health);

    private static AcceptanceVerdictResult Decide(
        PrearmReport? report,
        IReadOnlyList<string>? paramDiffs = null,
        IReadOnlyList<string>? scriptDiffs = null,
        bool accepted = false) =>
        AcceptanceVerdict.Decide(
            AcceptanceVerdict.CheckParameters(true, paramDiffs ?? None, accepted),
            AcceptanceVerdict.CheckScripts(true, null, 2, scriptDiffs ?? None),
            report);

    [Fact]
    public void Bench_conditions_do_not_reject_a_good_board()
    {
        var verdict = Decide(Report(
            BenchHealth(),
            "PreArm: Radio failsafe on",
            "PreArm: GPS 1: Bad fix",
            "PreArm: EKF3 Yaw inconsistent by 28 deg",
            "PreArm: RC not found",
            "PreArm: AHRS: waiting for home"));

        Assert.True(verdict.Passed, verdict.Reason);
        Assert.Null(verdict.Reason);

        var other = Assert.Single(verdict.Checks, c => c.Id == AcceptanceVerdict.CheckIds.NotCriterion);
        Assert.Equal(CheckOutcome.Pass, other.Outcome);
        Assert.Contains("Radio failsafe on", other.Detail);
        Assert.Contains("GPS 1: Bad fix", other.Detail);
        Assert.Contains("EKF3 Yaw inconsistent by 28 deg", other.Detail);
    }

    [Theory]
    [InlineData("PreArm: Compass not calibrated")]
    [InlineData("PreArm: Compass offsets too high")]
    [InlineData("PreArm: Compass 2 not healthy")]
    public void Compass_complaint_rejects(string message)
    {
        var verdict = Decide(Report(BenchHealth(), "PreArm: Radio failsafe on", message));

        Assert.False(verdict.Passed);
        Assert.Equal(CheckOutcome.Fail,
            verdict.Checks.Single(c => c.Id == AcceptanceVerdict.CheckIds.Compass).Outcome);
        Assert.DoesNotContain("Radio failsafe", verdict.Reason);
    }

    [Fact]
    public void Silent_configured_sensor_rejects()
    {
        var verdict = Decide(Report(BenchHealth(silent: Baro)));

        Assert.False(verdict.Passed);
        var sensors = verdict.Checks.Single(c => c.Id == AcceptanceVerdict.CheckIds.Sensors);
        Assert.Equal(CheckOutcome.Fail, sensors.Outcome);
        Assert.Contains("барометр", sensors.Detail);
    }

    [Theory]
    [InlineData("PreArm: Gyros not healthy", PrearmMessageKind.Sensor)]
    [InlineData("PreArm: Baro not healthy", PrearmMessageKind.Sensor)]
    [InlineData("PreArm: Airspeed 1 not healthy", PrearmMessageKind.Sensor)]
    [InlineData("PreArm: GPS 1: was not found", PrearmMessageKind.Sensor)]
    [InlineData("PreArm: Compass not calibrated", PrearmMessageKind.Compass)]
    [InlineData("PreArm: GPS 1: Bad fix", PrearmMessageKind.NotCriterion)]
    [InlineData("PreArm: Radio failsafe on", PrearmMessageKind.NotCriterion)]
    [InlineData("PreArm: EKF3 Yaw inconsistent by 28 deg", PrearmMessageKind.NotCriterion)]
    [InlineData("PreArm: Accels inconsistent", PrearmMessageKind.NotCriterion)]
    public void Messages_are_classified_by_meaning_for_the_verdict(string message, PrearmMessageKind kind)
    {
        var classified = Assert.Single(AcceptanceVerdict.ClassifyPrearmMessages([message]));
        Assert.Equal(kind, classified.Kind);
    }

    [Fact]
    public void Sensor_message_rejects_even_when_status_bits_are_healthy()
    {
        var verdict = Decide(Report(BenchHealth(), "PreArm: Gyros not healthy"));

        Assert.False(verdict.Passed);
        Assert.Equal(CheckOutcome.Fail,
            verdict.Checks.Single(c => c.Id == AcceptanceVerdict.CheckIds.Sensors).Outcome);
    }

    [Fact]
    public void Parameter_mismatch_rejects_unless_accepted_by_operator()
    {
        Assert.False(Decide(Report(BenchHealth()), paramDiffs: ["FRAME_TYPE"]).Passed);

        var accepted = Decide(Report(BenchHealth()), paramDiffs: ["FRAME_TYPE"], accepted: true);
        Assert.True(accepted.Passed, accepted.Reason);
        Assert.Contains("FRAME_TYPE",
            accepted.Checks.Single(c => c.Id == AcceptanceVerdict.CheckIds.Parameters).Detail);
    }

    [Fact]
    public void Script_mismatch_rejects()
    {
        var verdict = Decide(Report(BenchHealth()), scriptDiffs: ["APM/scripts/led.lua"]);

        Assert.False(verdict.Passed);
        Assert.Contains("led.lua", verdict.Reason);
    }

    [Fact]
    public void Missing_comparison_or_report_is_not_a_pass()
    {
        var notCompared = AcceptanceVerdict.Decide(
            AcceptanceVerdict.CheckParameters(false, None, false),
            AcceptanceVerdict.CheckScripts(false, "нет связи", 0, None),
            Report(BenchHealth()));
        Assert.False(notCompared.Passed);

        Assert.False(Decide(report: null).Passed);
        Assert.False(Decide(Report(health: null)).Passed);
    }
}
