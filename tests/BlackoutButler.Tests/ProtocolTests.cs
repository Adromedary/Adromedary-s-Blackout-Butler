using BlackoutButler.Core.Engine;
using BlackoutButler.Core.Protocol;
using BlackoutButler.Core.Ups;
using Xunit;

namespace BlackoutButler.Tests;

public class MegatecTests
{
    static readonly DateTime T0 = new(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Parses_real_Q1_on_mains()
    {
        // Exact reply from the SVC unit on COM5.
        Assert.True(MegatecParser.TryParseStatus("(243.3 000.0 219.3 020 50.2 2.24 44.0 00000001", T0, out var s));
        Assert.Equal(243.3, s!.InputVoltage);
        Assert.Equal(219.3, s.OutputVoltage);
        Assert.Equal(20, s.LoadPercent);
        Assert.Equal(50.2, s.Frequency);
        Assert.Equal(2.24, s.BatteryVoltage);
        Assert.Equal(44.0, s.Temperature);
        Assert.False(s.OnBattery);
        Assert.False(s.BatteryLow);
        Assert.True(s.BeeperOn);
        Assert.Null(s.ChargePercent);
    }

    [Fact]
    public void Parses_real_Q1_on_battery()
    {
        Assert.True(MegatecParser.TryParseStatus("(000.0 000.0 219.9 018 50.2 2.10 44.0 10000001", T0, out var s));
        Assert.True(s!.OnBattery);
        Assert.Equal(0, s.InputVoltage);
    }

    [Theory]
    [InlineData("NAK")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("Q1")]
    [InlineData("(243.3 000.0 219.3 020 50.2 2.24 44.0 0000001")]
    [InlineData("(243.3 000.0 219.3 020 50.2 2.24 44.0 00000021")]
    [InlineData("(243.3 000.0 219.3")]
    public void Rejects_garbage(string? reply) => Assert.False(MegatecParser.TryParseStatus(reply, T0, out _));

    [Fact]
    public void Accepts_dashes_for_unsupported_fields()
    {
        Assert.True(MegatecParser.TryParseStatus("(230.0 230.0 230.0 010 --.- 27.30 --.- 00001000", T0, out var s));
        Assert.True(s!.IsStandbyType);
        Assert.Null(s.Frequency);
        Assert.Null(s.Temperature);
    }

    [Fact]
    public void Parses_ratings_and_identity()
    {
        Assert.True(MegatecParser.TryParseRatings("#220.0 004 024.0 50.0", out var r));
        Assert.Equal((220.0, 4.0, 24.0, 50.0), r);
        Assert.True(MegatecParser.TryParseIdentity("#222222222222222222222222222R1.00.48  ", out var id));
        Assert.Equal("R1.00.48", id.Firmware);
        Assert.Equal("", id.Company);
        var std = "#" + "ACME UPS CO".PadRight(15) + " " + "PowerX1K".PadRight(10) + " " + "V2.10".PadRight(10);
        Assert.True(MegatecParser.TryParseIdentity(std, out var id2));
        Assert.Equal(("ACME UPS CO", "PowerX1K", "V2.10"), id2);
    }

    [Theory]
    [InlineData(12, "S.2", 12)]
    [InlineData(30, "S.5", 30)]
    [InlineData(5, "S.2", 12)]
    [InlineData(60, "S01", 60)]
    [InlineData(120, "S02", 120)]
    [InlineData(150, "S03", 180)]
    [InlineData(900, "S10", 600)]
    public void Builds_shutdown_command(int seconds, string cmd, int effective)
    {
        Assert.Equal(cmd, MegatecParser.BuildShutdownCommand(seconds));
        Assert.Equal(effective, MegatecParser.EffectiveShutdownDelay(seconds));
    }
}

public class OtherProtocolTests
{
    static readonly DateTime T0 = DateTime.UtcNow;

    [Fact]
    public void Voltronic_builds_from_mode_measurements_and_battery()
    {
        var s = VoltronicParser.Build("(B", "(000.0 50.0 229.8 50.0 000.0 031 369.1 356.4 054.0 ---.- 033.4 100000000001", "(026.5 02 01 068 042", T0)!;
        Assert.True(s.OnBattery);
        Assert.Equal(229.8, s.OutputVoltage);
        Assert.Equal(31, s.LoadPercent);
        Assert.Equal(68, s.ChargePercent);
        Assert.Equal(42 * 60, s.RuntimeSeconds);
        Assert.Equal(33.4, s.Temperature);
    }

    [Fact]
    public void Voltronic_mode_alone_is_enough()
    {
        var s = VoltronicParser.Build("(L", null, "NAK", T0)!;
        Assert.False(s.OnBattery);
        Assert.Null(s.LoadPercent);
        Assert.Null(VoltronicParser.Build("NAK", null, null, T0));
        Assert.True(VoltronicParser.IsProtocolId("(PI30"));
        Assert.False(VoltronicParser.IsProtocolId("NAK"));
    }

    [Theory]
    [InlineData("08", false, false)]
    [InlineData("10", true, false)]
    [InlineData("50", true, true)]
    [InlineData("48", false, true)]
    public void Apc_flags(string q, bool onBatt, bool low)
    {
        Assert.True(ApcSmartParser.TryFlags(q, out var f));
        var s = ApcSmartParser.Build(f, "067.0", "0042:", "229.6", "230.4", "023.4", "50.00", "031.5", "27.36", T0);
        Assert.Equal(onBatt, s.OnBattery);
        Assert.Equal(low, s.BatteryLow);
        Assert.Equal(67, s.ChargePercent);
        Assert.Equal(2520, s.RuntimeSeconds);
        Assert.Equal(23, s.LoadPercent);
    }

    [Theory]
    [InlineData("NA")]
    [InlineData("")]
    [InlineData("XYZ")]
    public void Apc_rejects_bad_flags(string q) => Assert.False(ApcSmartParser.TryFlags(q, out _));
}

public class BatteryTests
{
    static UpsStatus S(double? v, int? pct = null, bool onBatt = false) => new() { BatteryVoltage = v, ChargePercent = pct, OnBattery = onBatt };
    static readonly UpsInfo Svc = new() { BatteryNominalVoltage = 24 };

    [Fact]
    public void Cell_voltage_handles_per_cell_and_pack()
    {
        Assert.Equal(2.24, Battery.CellVoltage(S(2.24), Svc)!.Value, 3);
        Assert.Equal(2.24, Battery.CellVoltage(S(26.88), Svc)!.Value, 3);
        Assert.Equal(26.88, Battery.PackVoltage(S(2.24), Svc)!.Value, 3);
        Assert.Null(Battery.CellVoltage(S(null), Svc));
    }

    [Fact]
    public void Percent_prefers_reported_value_then_estimates()
    {
        Assert.Equal(67, Battery.Percent(S(2.0, 67), Svc));
        Assert.False(Battery.PercentIsEstimate(S(2.0, 67)));
        Assert.Equal(83, Battery.Percent(S(2.0, null, onBatt: true), Svc));
        Assert.True(Battery.PercentIsEstimate(S(2.0)));
        Assert.Null(Battery.Percent(S(null), Svc));
    }

    [Fact]
    public void Estimate_is_clamped_monotonic_and_invertible()
    {
        Assert.Equal(0, Battery.EstimateFromCell(1.5, true));
        Assert.Equal(100, Battery.EstimateFromCell(2.4, true));
        Assert.True(Battery.EstimateFromCell(2.0, true) > Battery.EstimateFromCell(1.9, true));
        foreach (var p in new[] { 10, 20, 35, 50 })
            Assert.Equal(p, Battery.EstimateFromCell(Battery.CellForPercent(p), true));
    }

    [Fact]
    public void Info_display_and_cells()
    {
        Assert.Equal(12, Svc.Cells);
        Assert.Equal("880 VA UPS", new UpsInfo { RatedVA = 880 }.DisplayName);
        Assert.Equal("APC Smart-UPS", new UpsInfo { Manufacturer = "APC", Model = "Smart-UPS" }.DisplayName);
    }
}

public class HelperTests
{
    [Theory]
    [InlineData("Ctrl+P", new ushort[] { 0x11 }, 0x50)]
    [InlineData("Alt+F4", new ushort[] { 0x12 }, 0x73)]
    [InlineData("ctrl + shift + s", new ushort[] { 0x11, 0x10 }, 0x53)]
    [InlineData("Esc", new ushort[0], 0x1B)]
    [InlineData("F12", new ushort[0], 0x7B)]
    [InlineData("Win+D", new ushort[] { 0x5B }, 0x44)]
    [InlineData("MediaPlayPause", new ushort[0], 0xB3)]
    public void Parses_single_chords(string text, ushort[] mods, int key)
    {
        Assert.True(KeyCombo.TryParse(text, out var chords, out var err), err);
        Assert.Single(chords);
        Assert.Equal(mods, chords[0].Modifiers);
        Assert.Equal(key, chords[0].Key);
    }

    [Fact]
    public void Parses_sequences()
    {
        Assert.True(KeyCombo.TryParse("Ctrl+S, Alt+F4", out var chords, out _));
        Assert.Equal(new[] { 0x53, 0x73 }, chords.Select(c => (int)c.Key));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Ctrl+")]
    [InlineData("Banana")]
    [InlineData("P+Ctrl")]
    [InlineData("F25")]
    public void Rejects_bad_keys(string text)
    {
        Assert.False(KeyCombo.TryParse(text, out _, out var err));
        Assert.NotNull(err);
    }

    [Theory]
    [InlineData("23:00", "08:00", "23:30", true)]
    [InlineData("23:00", "08:00", "03:00", true)]
    [InlineData("23:00", "08:00", "08:00", false)]
    [InlineData("13:00", "15:00", "14:00", true)]
    [InlineData("10:00", "10:00", "10:00", false)]
    public void Quiet_hours(string s, string e, string t, bool expected) =>
        Assert.Equal(expected, QuietHours.Contains(s, e, TimeOnly.Parse(t)));

    [Fact]
    public void Settings_roundtrip_and_normalize()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bbtest-" + Guid.NewGuid());
        var path = Path.Combine(dir, "settings.json");
        var s = new AppSettings();
        s.Protection.CountdownSeconds = 45;
        s.Protection.CriticalPercent = 99;
        s.Connection.PollIntervalMs = 1;
        s.Connection.LearnedProfiles.Add(new LearnedProfile { VendorId = 0x0925, ProductId = 0x1234, ByteIndex = 2, Mask = 2, SetMeansBattery = true });
        s.PreShutdownActions.Add(new ActionDefinition { Type = ActionType.SendKeys, Keys = "Ctrl+P" });
        SettingsStore.Save(path, s);
        var back = SettingsStore.Load(path, out var problem);
        Assert.Null(problem);
        Assert.Equal(45, back.Protection.CountdownSeconds);
        Assert.Equal(60, back.Protection.CriticalPercent);
        Assert.Equal(500, back.Connection.PollIntervalMs);
        Assert.Equal("0925:1234", back.Connection.LearnedProfiles[0].VidPid);
        Assert.Contains("\"SendKeys\"", File.ReadAllText(path));
        Assert.DoesNotContain("\"Port\"", File.ReadAllText(path));
        Directory.Delete(dir, true);
    }

    [Fact]
    public void Migrates_prerelease_settings_file()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bbtest-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "settings.json");
        // Shape of a real 1.1 pre-release file (Hussain's): fixed port + voltage threshold.
        File.WriteAllText(path, """
        { "SchemaVersion": 1,
          "Connection": { "Port": "COM5", "LastGoodPort": "COM5", "Baud": 2400, "Dtr": true, "PollIntervalMs": 2000 },
          "Protection": { "GraceSeconds": 8, "CountdownSeconds": 22, "CriticalImmediate": true, "CriticalCellVoltage": 1.8 } }
        """);
        var s = SettingsStore.Load(path, out var problem);
        Assert.Null(problem);
        Assert.Equal("Fixed", s.Connection.Mode);
        Assert.Equal("serial", s.Connection.Driver);
        Assert.Equal("COM5", s.Connection.Target);
        Assert.Equal("COM5", s.Connection.LastTarget);
        Assert.Equal(17, s.Protection.CriticalPercent);
        Assert.Null(s.Protection.CriticalCellVoltage);
        Assert.Equal(8, s.Protection.GraceSeconds);
        Assert.Equal(2, s.SchemaVersion);
        Directory.Delete(dir, true);
    }

    [Fact]
    public void Corrupt_settings_fall_back_to_defaults_and_keep_backup()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bbtest-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "settings.json");
        File.WriteAllText(path, "{ this is not json");
        var s = SettingsStore.Load(path, out var problem);
        Assert.NotNull(problem);
        Assert.Equal(30, s.Protection.CountdownSeconds);
        Assert.Contains(Directory.GetFiles(dir), f => f.Contains(".broken-"));
        Directory.Delete(dir, true);
    }

    [Fact]
    public void Defaults_match_agreed_spec()
    {
        var s = new AppSettings();
        s.Normalize();
        Assert.Equal(30, s.Protection.CountdownSeconds);
        Assert.Equal(5, s.Protection.GraceSeconds);
        Assert.True(s.Protection.CriticalImmediate);
        Assert.Equal(20, s.Protection.CriticalPercent);
        Assert.Equal("Auto", s.Connection.Mode);
        Assert.True(s.Protection.CloseRemainingApps);
        Assert.False(s.Ups.UpsOffAfterShutdown);
    }

    [Fact]
    public void ProcessNames_split_and_strip_exe()
    {
        var a = new ActionDefinition { ProcessName = "steam.exe; xdm-app ;javaw" };
        Assert.Equal(new[] { "steam", "xdm-app", "javaw" }, a.ProcessNames);
    }
}

public class ShutdownReportTests
{
    static readonly DateTime Boot = new(2026, 12, 14, 14, 9, 30, DateTimeKind.Utc);
    const string KG = ShutdownReportBuilder.KernelGeneral, KP = ShutdownReportBuilder.KernelPower, EL = ShutdownReportBuilder.EventLogProvider;

    static ShutdownMarker Marker(DateTime t) => new(t, "On battery for the full countdown", false, ShutdownMode.Shutdown, t.AddSeconds(-44),
        new List<StepRecord> { new("Ask Steam to exit", true, "finished, exit code 0"), new("Close XDM", true, "killed 1") }, 3, 1);

    [Fact]
    public void Butler_shutdown_that_finished_is_clean()
    {
        var m = Marker(Boot.AddHours(-5));
        var r = ShutdownReportBuilder.Build(new List<PowerEvent> { new(13, KG, m.TimeUtc.AddSeconds(6)), new(12, KG, Boot) }, Boot, m);
        Assert.Equal(LastShutdownKind.CleanByButler, r.Kind);
        Assert.Contains("Ask Steam to exit", r.Body);
        Assert.Contains("6 s later", r.Body);
    }

    [Fact]
    public void Butler_shutdown_with_power_dying_is_flagged()
    {
        var m = Marker(Boot.AddHours(-5));
        var r = ShutdownReportBuilder.Build(new List<PowerEvent> { new(41, KP, Boot.AddSeconds(20)), new(6008, EL, Boot.AddSeconds(25)) }, Boot, m);
        Assert.Equal(LastShutdownKind.UncleanDuringButler, r.Kind);
        Assert.True(r.IsProblem);
    }

    [Fact]
    public void Old_clean_event_does_not_vouch_for_newer_butler_shutdown()
    {
        var m = Marker(Boot.AddHours(-5));
        Assert.Equal(LastShutdownKind.Unknown, ShutdownReportBuilder.Build(new List<PowerEvent> { new(13, KG, m.TimeUtc.AddDays(-1)) }, Boot, m).Kind);
    }

    [Fact]
    public void Unclean_without_marker_and_old_unclean_ignored()
    {
        Assert.Equal(LastShutdownKind.Unclean, ShutdownReportBuilder.Build(new List<PowerEvent> { new(41, KP, Boot.AddSeconds(30)) }, Boot, null).Kind);
        Assert.Equal(LastShutdownKind.CleanNormal, ShutdownReportBuilder.Build(new List<PowerEvent> { new(41, KP, Boot.AddDays(-3)), new(13, KG, Boot.AddMinutes(-10)) }, Boot, null).Kind);
    }

    [Fact]
    public void Stale_markers_are_ignored()
    {
        var ev = new List<PowerEvent> { new(13, KG, Boot.AddMinutes(-10)) };
        Assert.Equal(LastShutdownKind.CleanNormal, ShutdownReportBuilder.Build(ev, Boot, Marker(Boot.AddMinutes(30))).Kind);
        Assert.Equal(LastShutdownKind.CleanNormal, ShutdownReportBuilder.Build(ev, Boot, Marker(Boot.AddDays(-30))).Kind);
        var m = Marker(Boot.AddDays(-2));
        var ev2 = new List<PowerEvent> { new(13, KG, m.TimeUtc.AddSeconds(5)), new(12, KG, Boot.AddDays(-1)), new(13, KG, Boot.AddMinutes(-10)), new(12, KG, Boot) };
        Assert.Null(ShutdownReportBuilder.Build(ev2, Boot, m).Marker);
    }

    [Fact]
    public void Unreadable_log_is_unknown_and_marker_roundtrips()
    {
        Assert.Equal(LastShutdownKind.Unknown, ShutdownReportBuilder.Build(null, Boot, null).Kind);
        var path = Path.Combine(Path.GetTempPath(), "bbmarker-" + Guid.NewGuid() + ".json");
        ShutdownMarker.Save(path, Marker(Boot));
        var back = ShutdownMarker.Load(path)!;
        Assert.Equal(2, back.Steps.Count);
        Assert.Equal(1, back.AppsKilled);
        File.Delete(path);
    }
}
