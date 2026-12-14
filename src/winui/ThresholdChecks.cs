namespace NksTaskMgr.WinUI;

/// <summary>Self-checks of the limits: the state machine with invented times, the dialog validation, the session text, the notification rate and the icon.</summary>
internal static class ThresholdChecks
{
    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }

    internal static void Check()
    {
        States(); Tracker(); Limiter(); Input(); Session(); Icon(); Texts();
    }

    private static void States()
    {
        const long Delay = 10_000;
        var limits = new ReadingLimits(true, 85, 95);
        static AlertLevel Step(ThresholdState state, double? value, long seconds, ReadingLimits limits) => state.Step(value, seconds * 1000, limits, Delay);

        var s = new ThresholdState();
        for (int t = 0; t < 10; ++t) Require(Step(s, 90, t, limits) == AlertLevel.Normal, "A reading over the high limit changed the state before the delay.");
        Require(Step(s, 90, 10, limits) == AlertLevel.High, "A reading over the high limit for the whole delay did not become high.");
        Require(Step(s, 84, 11, limits) == AlertLevel.High && Step(s, 83, 12, limits) == AlertLevel.High, "The high state ended before the reading was 3 points under the limit.");
        Require(Step(s, 82, 13, limits) == AlertLevel.Normal, "The high state did not end at 3 points under the limit.");

        s = new ThresholdState();
        Require(Step(s, 85, 0, limits) == AlertLevel.Normal && Step(s, 85, 10, limits) == AlertLevel.High, "A reading exactly at the limit does not count as over it.");

        s = new ThresholdState();
        for (int t = 0; t <= 5; ++t) Step(s, 90, t, limits);
        Step(s, 80, 6, limits);
        for (int t = 7; t <= 16; ++t) Require(Step(s, 90, t, limits) == AlertLevel.Normal, "A dip under the limit did not restart the delay.");
        Require(Step(s, 90, 17, limits) == AlertLevel.High, "The delay after a dip did not end.");

        s = new ThresholdState();
        for (int t = 0; t < 10; ++t) Require(Step(s, 96, t, limits) == AlertLevel.Normal, "A critical reading changed the state before the delay.");
        Require(Step(s, 96, 10, limits) == AlertLevel.Critical, "A reading over the critical limit did not become critical in one step.");
        Require(Step(s, 93, 11, limits) == AlertLevel.Critical, "The critical state ended before 3 points under its limit.");
        Require(Step(s, 92, 12, limits) == AlertLevel.High, "Falling from critical did not stop at high.");
        Require(Step(s, 82, 13, limits) == AlertLevel.Normal, "Falling from high after critical did not reach normal.");

        s = new ThresholdState();
        for (int t = 0; t <= 10; ++t) Step(s, 90, t, limits);
        for (int t = 11; t < 21; ++t) Require(Step(s, 96, t, limits) == AlertLevel.High, "High became critical before its own delay.");
        Require(Step(s, 96, 21, limits) == AlertLevel.Critical, "High did not become critical after the delay over the critical limit.");

        s = new ThresholdState();
        for (int t = 0; t < 120; ++t) Require(Step(s, t % 2 == 0 ? 90 : 80, t, limits) == AlertLevel.Normal, "A flapping reading reached the high state.");
        s = new ThresholdState();
        for (int t = 0; t <= 10; ++t) Step(s, 90, t, limits);
        for (int t = 11; t < 71; ++t) Require(Step(s, t % 2 == 0 ? 86 : 83, t, limits) == AlertLevel.High, "A reading flapping inside the hysteresis left the high state.");
        Require(Step(s, 81, 71, limits) == AlertLevel.Normal, "A reading 4 points under the limit did not end the high state.");

        s = new ThresholdState();
        for (int t = 0; t <= 10; ++t) Step(s, 90, t, limits);
        Require(Step(s, null, 11, limits) == AlertLevel.Normal && Step(s, double.NaN, 12, limits) == AlertLevel.Normal, "A missing value kept a state.");
        for (int t = 13; t < 23; ++t) Require(Step(s, 90, t, limits) == AlertLevel.Normal, "A missing value kept the time already spent over the limit.");
        Require(Step(s, 90, 23, limits) == AlertLevel.High, "A reading back after a missing value never became high.");

        s = new ThresholdState();
        for (int t = 0; t <= 8; ++t) Step(s, 90, t, limits);
        const long Jump = 8_000 - 100_000;
        Require(s.Step(90, Jump, limits, Delay) == AlertLevel.Normal && s.Step(90, Jump + 9_000, limits, Delay) == AlertLevel.Normal, "A clock that went back kept the time over the limit.");
        Require(s.Step(90, Jump + 10_000, limits, Delay) == AlertLevel.High, "The delay did not run again after the clock went back.");

        s = new ThresholdState();
        Step(s, 90, 0, limits);
        Require(Step(s, 90, 3600, limits) == AlertLevel.Normal && Step(s, 90, 3609, limits) == AlertLevel.Normal && Step(s, 90, 3610, limits) == AlertLevel.High,
            "A sleep of an hour counted as time over the limit.");
        s = new ThresholdState();
        Step(s, 90, 0, limits);
        Require(Step(s, 90, 30, limits) == AlertLevel.High, "A sample exactly at the largest gap was treated as a gap.");
        s = new ThresholdState();
        for (int t = 0; t <= 10; ++t) Step(s, 90, t, limits);
        Require(Step(s, 70, 4000, limits) == AlertLevel.Normal, "A low value after a long gap did not end the high state.");

        var disabled = limits with { Enabled = false };
        s = new ThresholdState();
        for (int t = 0; t < 60; ++t) Require(Step(s, 99, t, disabled) == AlertLevel.Normal, "A switched-off reading changed state.");

        s = new ThresholdState();
        Require(s.Step(90, 0, limits, 0) == AlertLevel.High && s.Step(96, 1, limits, 0) == AlertLevel.Critical, "A delay of zero did not change the state at once.");

        var temperature = new ReadingLimits(true, 80, 90);
        s = new ThresholdState();
        for (int t = 0; t <= 10; ++t) Step(s, 85, t, temperature);
        Require(Step(s, 78, 11, temperature) == AlertLevel.High && Step(s, 77, 12, temperature) == AlertLevel.Normal, "The temperature did not come back 3 degrees under its limit.");
    }

    private static void Tracker()
    {
        var config = ThresholdConfig.Defaults();
        var tracker = new ThresholdTracker();
        var values = new double?[ThresholdConfig.Count];
        values[(int)ThresholdReading.Cpu] = 90; values[(int)ThresholdReading.Memory] = 99; values[(int)ThresholdReading.Disk] = 100;
        bool memoryRaised = false, cpuRaised = false;
        for (int t = 0; t <= 11; ++t) {
            tracker.Update(values, t * 1000L, config);
            memoryRaised |= tracker.Raised(ThresholdReading.Memory); cpuRaised |= tracker.Raised(ThresholdReading.Cpu);
        }
        Require(tracker.Level(ThresholdReading.Cpu) == AlertLevel.High && tracker.Level(ThresholdReading.Memory) == AlertLevel.Critical
            && tracker.Level(ThresholdReading.Disk) == AlertLevel.Normal && tracker.Worst == ThresholdReading.Memory && tracker.WorstLevel == AlertLevel.Critical,
            "The tracker did not pick the worst reading, or judged a switched-off one.");
        Require(memoryRaised && cpuRaised && !tracker.Raised(ThresholdReading.Memory), "A rise was not reported once, or was reported again on the next sample.");
        values[(int)ThresholdReading.Cpu] = 99;
        for (int t = 12; t <= 22; ++t) tracker.Update(values, t * 1000L, config);
        Require(tracker.Worst == ThresholdReading.Cpu && tracker.WorstLevel == AlertLevel.Critical, "Two critical readings did not give the first one.");
        values[(int)ThresholdReading.Cpu] = null; values[(int)ThresholdReading.Memory] = null;
        tracker.Update(values, 23_000, config);
        Require(tracker.Worst is null && tracker.WorstLevel == AlertLevel.Normal, "Missing readings kept the worst state.");
        values[(int)ThresholdReading.Cpu] = 99;
        tracker.Update(values, 24_000, config); tracker.Reset();
        Require(tracker.Worst is null && tracker.Level(ThresholdReading.Cpu) == AlertLevel.Normal && !tracker.Raised(ThresholdReading.Cpu), "Reset left a state behind.");
        tracker.Update([], 25_000, config);
        Require(tracker.Worst is null, "A short array of values was not read as missing.");
    }

    private static void Limiter()
    {
        var limiter = new ThresholdAlertLimiter();
        Require(limiter.Allow(ThresholdReading.Cpu, 0) && !limiter.Allow(ThresholdReading.Cpu, 1) && !limiter.Allow(ThresholdReading.Cpu, 899_999)
            && limiter.Allow(ThresholdReading.Cpu, 900_000) && !limiter.Allow(ThresholdReading.Cpu, 900_001), "A reading was announced twice in a quarter of an hour, or not after it.");
        Require(limiter.Allow(ThresholdReading.Memory, 10) && limiter.Allow(ThresholdReading.GpuTemperature, 10), "Readings share one notification budget.");
        limiter = new ThresholdAlertLimiter();
        Require(limiter.Allow(ThresholdReading.Cpu, 1_000_000) && !limiter.Allow(ThresholdReading.Cpu, 500_000) && !limiter.Allow(ThresholdReading.Cpu, 500_000 + 899_999)
            && limiter.Allow(ThresholdReading.Cpu, 500_000 + 900_000), "A clock that went back silenced the reading for the whole jump, or let it repeat.");
        limiter = new ThresholdAlertLimiter();
        Require(limiter.Allow(ThresholdReading.Cpu, 0) && limiter.Allow(ThresholdReading.Cpu, 8L * 3600 * 1000), "A long sleep kept the quarter of an hour closed.");
        // A reading that rises every minute for an hour is announced four times.
        limiter = new ThresholdAlertLimiter();
        int announced = 0;
        for (long second = 0; second < 3600; second += 60) if (limiter.Allow(ThresholdReading.Disk, second * 1000)) ++announced;
        Require(announced == 4, "A reading rising every minute was announced " + announced + " times in an hour.");
    }

    private static ThresholdInputRow[] RowsOf(ThresholdConfig config)
        => [.. config.Limits.Select(limit => new ThresholdInputRow(limit.Enabled, limit.High.ToString(System.Globalization.CultureInfo.InvariantCulture), limit.Critical.ToString(System.Globalization.CultureInfo.InvariantCulture)))];

    private static void Input()
    {
        var current = ThresholdConfig.Defaults();
        var rows = RowsOf(current);
        var same = ThresholdConfig.FromInput(current, rows, "10", false);
        Require(same.Config is { } config && config.Serialize() == current.Serialize() && !ReferenceEquals(config, current), "The untouched dialog changed the configuration or returned the same object.");
        rows[0] = new(true, "70", "90"); rows[2] = new(true, " 50 ", "60");
        var changed = ThresholdConfig.FromInput(current, rows, "30", true);
        Require(changed.Config is { Notify: true, DelaySeconds: 30 } edited && edited.Limits[0] == new ReadingLimits(true, 70, 90) && edited.Limits[2] == new ReadingLimits(true, 50, 60)
            && current.Limits[0] == new ReadingLimits(true, 85, 95) && current.DelaySeconds == 10 && !current.Notify, "A valid dialog did not give its values, or changed the current configuration.");

        static ThresholdInputResult With(ThresholdConfig baseline, int row, ThresholdInputRow value, string seconds = "10")
        {
            var typed = RowsOf(baseline); typed[row] = value;
            return ThresholdConfig.FromInput(baseline, typed, seconds, false);
        }
        foreach (var (high, critical, problem) in new[] {
            ("abc", "95", ThresholdProblem.NotANumber), ("85", "", ThresholdProblem.NotANumber), ("-1", "95", ThresholdProblem.NotANumber), ("85.5", "95", ThresholdProblem.NotANumber),
            ("", "", ThresholdProblem.NotANumber), ("4", "95", ThresholdProblem.OutOfRange), ("85", "101", ThresholdProblem.OutOfRange), ("0", "95", ThresholdProblem.OutOfRange),
            ("95", "85", ThresholdProblem.Order), ("85", "85", ThresholdProblem.Order) }) {
            var result = With(current, 0, new(true, high, critical));
            Require(result.Config is null && result.Problem == problem && result.Row == 0 && ThresholdConfig.ProblemText(problem, 0).Length > 0, $"The dialog did not refuse '{high}'/'{critical}' as {problem}.");
        }
        Require(With(current, 4, new(true, "80", "130")).Config is not null && With(current, 4, new(true, "80", "131")).Problem == ThresholdProblem.OutOfRange
            && With(current, 0, new(true, "80", "101")).Problem == ThresholdProblem.OutOfRange && With(current, 0, new(true, " 80", "90 ")).Config is not null,
            "The ranges of the temperature and of the percent readings, or the trimming, are wrong.");
        var disabledBad = With(current, 0, new(false, "x", "y"));
        Require(disabledBad.Config is { } kept && kept.Limits[0] == new ReadingLimits(false, 85, 95), "A malformed row that is switched off blocked the dialog or lost its limits.");
        Require(With(current, 2, new(false, "50", "60")).Config is { } typed && typed.Limits[2] == new ReadingLimits(false, 50, 60), "A valid row that is switched off lost what was typed.");
        foreach (var bad in new[] { "", "x", "601", "-1", "1.5" })
            Require(With(current, 0, new(true, "85", "95"), bad) is { Config: null, Problem: ThresholdProblem.Delay, Row: -1 }, "The dialog accepted the delay '" + bad + "'.");
        Require(With(current, 0, new(true, "85", "95"), "0").Config is { DelaySeconds: 0 } && With(current, 0, new(true, "85", "95"), "600").Config is { DelaySeconds: 600 }, "The ends of the delay range were refused.");
        var both = RowsOf(current); both[1] = new(true, "x", "1"); both[0] = new(true, "x", "1");
        Require(ThresholdConfig.FromInput(current, both, "10", false).Row == 0, "The dialog did not report the first problem.");
        Require(ThresholdConfig.ProblemText(ThresholdProblem.None, -1).Length == 0 && ThresholdConfig.ProblemText(ThresholdProblem.Delay, -1).Length > 0, "A problem text is missing, or None has one.");
    }

    private static void Session()
    {
        var defaults = ThresholdConfig.Defaults();
        Require(defaults.Serialize() == "1:85:95,1:85:95,0:90:98,0:90:98,1:80:90;10;0" && !defaults.Notify, "The default limits changed or do not serialize as documented.");
        var custom = ThresholdConfig.Defaults();
        custom.Limits[1] = new(false, 60, 70); custom.Limits[4] = new(true, 50, 130); custom.DelaySeconds = 0; custom.Notify = true;
        var back = ThresholdConfig.Parse(custom.Serialize());
        Require(back.Serialize() == custom.Serialize() && back.Notify && back.DelaySeconds == 0 && back.Limits[4] == new ReadingLimits(true, 50, 130), "The limits did not survive the session.");
        foreach (string damaged in new[] { "", "x", "1:85:95;10;0", "1:85:95,1:85:95,0:90:98,0:90:98,1:80:90;10", "1:85:95,1:85:95,0:90:98,0:90:98,1:80:90;10;0;1" })
            Require(ThresholdConfig.Parse(damaged).Serialize() == defaults.Serialize(), "A damaged session text was applied: " + damaged);
        Require(ThresholdConfig.Parse(null).Serialize() == defaults.Serialize(), "A missing session text did not give the defaults.");
        var partly = ThresholdConfig.Parse("x;30;1");
        Require(partly.Limits.SequenceEqual(defaults.Limits) && partly.DelaySeconds == 30 && partly.Notify, "A damaged limits part spoiled the delay or the switch.");
        partly = ThresholdConfig.Parse("1:95:85,1:85:95,0:90:98,0:90:98,1:80:90;20;1");
        Require(partly.Limits.SequenceEqual(defaults.Limits) && partly.DelaySeconds == 20, "A high limit over the critical one was applied.");
        partly = ThresholdConfig.Parse("1:85:95,1:85:95,0:90:98,0:90:98,1:80:131;20;1");
        Require(partly.Limits.SequenceEqual(defaults.Limits), "A temperature limit over 130 was applied.");
        partly = ThresholdConfig.Parse("1:85:95,1:85:95,0:90:98,0:90:98,1:80:90;601;2");
        Require(partly.DelaySeconds == 10 && !partly.Notify && partly.Limits[4] == new ReadingLimits(true, 80, 90), "A damaged delay or switch was applied, or spoiled the limits.");
        partly = ThresholdConfig.Parse("2:85:95,1:85:95,0:90:98,0:90:98,1:80:90;10;0");
        Require(partly.Limits.SequenceEqual(defaults.Limits), "A switch other than 0 or 1 was applied.");
    }

    private static int Count(uint[] pixels, uint color) => pixels.Count(pixel => pixel == color);

    private static void Icon()
    {
        foreach (bool light in new[] { false, true }) {
            uint high = TrayIcon.AlertColor(light, AlertLevel.High), critical = TrayIcon.AlertColor(light, AlertLevel.Critical);
            var normal = TrayIcon.Meter(16, 50, light);
            Require(high != critical && high != TrayIcon.AlertColor(!light, AlertLevel.High) && !normal.Contains(high) && !normal.Contains(critical), "The icon colours of the states are not distinct.");
            // 16 px: the frame holds 48 pixels, the bar of a half-full meter 8 by 7.
            Require(Count(TrayIcon.Meter(16, 50, light, AlertLevel.High), high) == 48 + 56 && Count(TrayIcon.Meter(16, 50, light, AlertLevel.Critical), critical) == 48 + 56,
                "A state over a limit did not colour the frame and the bar.");
            Require(Count(TrayIcon.Meter(16, 0, light, AlertLevel.High), high) == 48, "A state over a limit without a CPU value did not draw an empty framed meter.");
            Require(TrayIcon.Meter(16, 50, light, AlertLevel.Normal, true).SequenceEqual(normal), "The normal state got a shape.");
            Require(TrayIcon.Meter(16, 50, light, AlertLevel.High).SequenceEqual(TrayIcon.Meter(16, 50, light, AlertLevel.High, false)), "The shape appeared without high contrast.");
            var shapedHigh = TrayIcon.Meter(16, 50, light, AlertLevel.High, true); var shapedCritical = TrayIcon.Meter(16, 50, light, AlertLevel.Critical, true);
            Require(Count(shapedHigh, high) == 48 + 56 + 16 && Count(shapedCritical, critical) == 48 + 56 + 32, "The side bars of the high and critical shapes are wrong.");
            bool Column(uint[] pixels, int x, uint color) { for (int y = 0; y < 16; ++y) if (pixels[y * 16 + x] != color) return false; return true; }
            Require(Column(shapedHigh, 15, high) && shapedHigh[0] == 0 && Column(shapedCritical, 15, critical) && Column(shapedCritical, 0, critical),
                "High is not one side bar and critical two.");
        }
        Require(TrayIcon.Meter(32, 50, false, AlertLevel.Critical, true).Length == 32 * 32 && Count(TrayIcon.Meter(32, 50, false, AlertLevel.Critical, true), TrayIcon.AlertColor(false, AlertLevel.Critical)) > 0,
            "The shaped icon at 32 pixels is broken.");
    }

    private static void Texts()
    {
        Require(ThresholdText.Value(ThresholdReading.Cpu, 96.6) == Display.Number(97, " %", 0) && ThresholdText.Value(ThresholdReading.GpuTemperature, 81.2) == Display.Number(81, " °C", 0),
            "A reading value was not formatted with its unit.");
        var names = Enum.GetValues<ThresholdReading>().Select(ThresholdText.Name).ToArray();
        Require(names.All(name => name.Length > 0) && names.Distinct().Count() == names.Length, "Reading names are empty or repeated.");
        string tip = ThresholdText.Tip(ThresholdReading.Memory, AlertLevel.Critical, 97);
        Require(tip.Contains(ThresholdText.Name(ThresholdReading.Memory), StringComparison.Ordinal) && tip.Contains(ThresholdText.Value(ThresholdReading.Memory, 97), StringComparison.Ordinal)
            && tip != ThresholdText.Tip(ThresholdReading.Memory, AlertLevel.High, 97), "The tooltip line does not name the reading, its value and its level.");
        string title = ThresholdText.Title(ThresholdReading.Cpu, AlertLevel.High);
        Require(title.Contains(ThresholdText.Name(ThresholdReading.Cpu), StringComparison.Ordinal) && title != ThresholdText.Title(ThresholdReading.Cpu, AlertLevel.Critical), "The notification title does not name the reading and its level.");
        string body = ThresholdText.Body("97 %", [("a.exe", "40 %"), ("b.exe", "20 %"), ("c.exe", "10 %"), ("d.exe", "5 %")]);
        Require(body == "97 % · a.exe 40 %, b.exe 20 %, c.exe 10 %" && ThresholdText.Body("97 %", []) == "97 %", "A notification did not name the value and its three biggest consumers.");
        string longBody = ThresholdText.Body("97 %", [(new string('x', 300), "1 %")]);
        Require(longBody.Length == ThresholdText.NotificationBodyLimit && longBody.EndsWith('…'), "A long notification text was not clipped to what the shell shows.");
        Require(ThresholdText.Title(ThresholdReading.Cpu, AlertLevel.High).Length <= ThresholdText.NotificationTitleLimit, "A notification title is longer than the shell shows.");
    }
}
