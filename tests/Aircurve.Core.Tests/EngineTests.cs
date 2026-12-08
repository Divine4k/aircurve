using Aircurve.Core;
using Xunit;

namespace Aircurve.Core.Tests;

internal sealed class FakeHardware : IHardware
{
    public Dictionary<string, float?> Values { get; } = new();
    public Dictionary<string, float> Set { get; } = new();
    public HashSet<string> Released { get; } = new();
    public IReadOnlyList<SensorInfo> Sensors => [];
    public IReadOnlyList<ControlInfo> Controls => [];
    public void Open() { }
    public void Update() { }
    public float? Read(string id) => Values.TryGetValue(id, out var v) ? v : null;
    public void SetControl(string id, float p) { Set[id] = p; Released.Remove(id); }
    public void ReleaseControl(string id) { Set.Remove(id); Released.Add(id); }
    public void Dispose() { }
}

internal sealed class FakeProcesses : IProcessSource
{
    public HashSet<string> Names { get; } = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlySet<string> RunningProcessNames() => Names;
}

public class EngineTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static AircurveConfig Config() => new()
    {
        EmergencyTemperature = 90,
        EmergencySensors = { "cpu" },
        Mixes = { ["hot"] = new SensorMix { Sources = { "cpu", "gpu" }, Mode = MixMode.Max } },
        Curves =
        {
            ["c"] = new FanCurve { Sensor = "hot", Points = { new(30, 20), new(70, 100) }, Hysteresis = 3, RampUpPerSecond = 100, RampDownPerSecond = 10 },
            ["quiet"] = new FanCurve { Sensor = "hot", Points = { new(30, 20), new(90, 40) }, RampUpPerSecond = 100, RampDownPerSecond = 100 },
        },
        Fans = { new FanConfig { Name = "front", Control = "ctl", Curve = "c", MinPercent = 25 } },
        Profiles =
        {
            ["Normal"] = new Profile(),
            ["Silent"] = new Profile { FanCurves = { ["front"] = "quiet" } },
            ["Game"] = new Profile { FanCurves = { ["front"] = "c" }, Processes = { "game.exe" }, Priority = 5 },
        },
        DefaultProfile = "Normal",
    };

    private static (ControlEngine, FakeHardware, FakeProcesses, AircurveConfig) Make()
    {
        var hw = new FakeHardware();
        hw.Values["cpu"] = 50; hw.Values["gpu"] = 40;
        var procs = new FakeProcesses();
        var cfg = Config();
        return (new ControlEngine(hw, null, procs, () => cfg), hw, procs, cfg);
    }

    [Fact]
    public void Curve_interpolates_and_clamps()
    {
        var c = new FanCurve { Points = { new(60, 80), new(40, 40) } };
        Assert.Equal(40, c.Evaluate(10));
        Assert.Equal(60, c.Evaluate(50));
        Assert.Equal(80, c.Evaluate(99));
    }

    [Fact]
    public void Uses_hottest_source_of_mix()
    {
        var (e, hw, _, _) = Make();
        hw.Values["gpu"] = 70;
        e.Tick(T0);
        Assert.Equal(100, hw.Set["ctl"]);
    }

    [Fact]
    public void Missing_sensor_goes_to_full_speed_immediately()
    {
        var (e, hw, _, _) = Make();
        e.Tick(T0);
        Assert.Equal(60, hw.Set["ctl"], 3);
        hw.Values.Remove("gpu");
        e.Tick(T0.AddSeconds(1));
        Assert.Equal(100, hw.Set["ctl"]);
        Assert.NotNull(e.State!.Fans[0].Problem);
    }

    [Fact]
    public void NaN_counts_as_missing()
    {
        var (e, hw, _, _) = Make();
        hw.Values["cpu"] = float.NaN;
        e.Tick(T0);
        Assert.Equal(100, hw.Set["ctl"]);
    }

    [Fact]
    public void Slows_down_gradually_and_respects_hysteresis()
    {
        var (e, hw, _, _) = Make();
        e.Tick(T0);                        // 50°C → 60%
        hw.Values["cpu"] = 48;             // within 3° hysteresis: no change
        e.Tick(T0.AddSeconds(1));
        Assert.Equal(60, hw.Set["ctl"], 3);
        hw.Values["cpu"] = 30;             // target 25% (min), ramp down 10%/s
        e.Tick(T0.AddSeconds(2));
        Assert.Equal(50, hw.Set["ctl"], 3);
        e.Tick(T0.AddSeconds(3));
        Assert.Equal(40, hw.Set["ctl"], 3);
    }

    [Fact]
    public void Min_percent_is_enforced()
    {
        var (e, hw, _, _) = Make();
        hw.Values["cpu"] = 20; hw.Values["gpu"] = 20;
        e.Tick(T0);
        Assert.Equal(25, hw.Set["ctl"]);
    }

    [Fact]
    public void Emergency_overrides_and_releases_with_margin()
    {
        var (e, hw, _, _) = Make();
        hw.Values["cpu"] = 91;
        e.Tick(T0);
        Assert.True(e.State!.Emergency);
        Assert.Equal(100, hw.Set["ctl"]);
        hw.Values["cpu"] = 87;             // still within 5° release band
        e.Tick(T0.AddSeconds(1));
        Assert.True(e.State!.Emergency);
        hw.Values["cpu"] = 80;
        e.Tick(T0.AddSeconds(2));
        Assert.False(e.State!.Emergency);
    }

    [Fact]
    public void Process_switches_profile_and_manual_wins()
    {
        var (e, _, procs, _) = Make();
        e.Tick(T0);
        Assert.Equal("Normal", e.State!.ActiveProfile);
        procs.Names.Add("Game");
        e.Tick(T0.AddSeconds(5));
        Assert.Equal("Game", e.State!.ActiveProfile);
        e.ManualProfile = "Silent";
        e.Tick(T0.AddSeconds(6));
        Assert.Equal("Silent", e.State!.ActiveProfile);
        Assert.Equal("quiet", e.State!.Fans[0].Curve);
    }

    [Fact]
    public void ReleaseAll_hands_back_controls()
    {
        var (e, hw, _, _) = Make();
        e.Tick(T0);
        e.ReleaseAll();
        Assert.Contains("ctl", hw.Released);
    }

    [Fact]
    public void Removed_fan_is_released()
    {
        var (e, hw, _, cfg) = Make();
        e.Tick(T0);
        cfg.Fans.Clear();
        e.Tick(T0.AddSeconds(1));
        Assert.Contains("ctl", hw.Released);
    }

    [Fact]
    public void Lighting_follows_temperature_and_only_sends_changes()
    {
        var hw = new FakeHardware();
        hw.Values["cpu"] = 40;
        var light = new SimulatedLighting();
        var cfg = new AircurveConfig
        {
            Lighting =
            {
                new LightRule { Device = "kraken", Mode = LightMode.Static, Color = "#00ff00" },
                new LightRule { Device = "*", Mode = LightMode.Temperature, Sensor = "cpu", Gradient = { new(30, "#0000ff"), new(50, "#ff0000") } },
            },
        };
        var e = new ControlEngine(hw, light, new FakeProcesses(), () => cfg);
        e.Tick(T0);
        Assert.Equal(new Rgb(128, 0, 128), light.Colors[0]);
        Assert.Equal(new Rgb(0, 255, 0), light.Colors[3]);
        light.Colors.Clear();
        e.Tick(T0.AddSeconds(1));
        Assert.Empty(light.Colors);
    }

    [Fact]
    public void Gradient_without_reading_shows_hottest_color()
    {
        var rule = new LightRule { Gradient = { new(30, "#0000ff"), new(80, "#ff0000") } };
        Assert.Equal(new Rgb(255, 0, 0), ControlEngine.GradientColor(rule, null));
    }

    [Fact]
    public async Task Calibration_finds_stop_and_start()
    {
        var hw = new SimulatedHardware();
        hw.Open();
        var cfg = new AircurveConfig();
        var e = new ControlEngine(hw, null, new FakeProcesses(), () => cfg);
        var cal = new Calibrator(e, (_, _) => { hw.Update(); return Task.CompletedTask; });
        var fan = new FanConfig { Name = "sys", Control = "/lpc/nct6687d/0/control/2", RpmSensor = "/lpc/nct6687d/0/fan/2" };
        var r = await cal.RunAsync(fan, ct: TestContext.Current.CancellationToken);
        Assert.True(r.MaxRpm > 1000);
        Assert.Equal(20, r.StopPercent);
        Assert.Equal(25, r.StartPercent);
        Calibrator.Apply(fan, r);
        Assert.Equal(30, fan.MinPercent);
    }

    [Fact]
    public void Starter_config_is_valid_and_finds_pump()
    {
        var hw = new SimulatedHardware();
        hw.Open();
        var cfg = StarterConfig.Create(hw.Sensors, hw.Controls);
        Assert.Empty(ConfigValidator.Validate(cfg));
        Assert.Equal("Pump Balanced", cfg.Fans.Single(f => f.Control.Contains("krakenx3")).Curve);
        Assert.Equal("Case Balanced", cfg.Fans.Single(f => f.Name.StartsWith("Pump Fan")).Curve);
        Assert.Equal("Cooler Balanced", cfg.Fans.Single(f => f.Name == "Lian Li port 3").Curve);
        Assert.Equal("Case Balanced", cfg.Fans.Single(f => f.Name == "Lian Li port 1").Curve);
        Assert.Contains("Liquid", cfg.Mixes.Keys);
        // Each mode has its own set of curves, and the case curves are mixes of two others.
        foreach (var mode in StarterConfig.Modes)
        {
            Assert.Equal("Liquid", cfg.Curves[$"Cooler {mode}"].Sensor);
            Assert.Equal([$"GPU {mode}", $"Cooler {mode}"], cfg.Curves[$"Case {mode}"].Combine);
            Assert.Equal($"Pump {mode}", cfg.Profiles[mode].FanCurves[cfg.Fans.Single(f => f.Control.Contains("krakenx3")).Name]);
        }

        // Survives a JSON round trip.
        var again = ConfigJson.Deserialize(ConfigJson.Serialize(cfg));
        Assert.Equal(cfg.Fans.Count, again.Fans.Count);
        Assert.Equal(LightMode.Temperature, again.Lighting[0].Mode);
    }

    [Fact]
    public void An_older_config_gets_the_tuned_curves_once_and_keeps_its_own()
    {
        var hw = new SimulatedHardware();
        hw.Open();
        var cfg = StarterConfig.Create(hw.Sensors, hw.Controls);
        cfg.Version = 2;
        cfg.Curves["Mine"] = new FanCurve { Sensor = "CPU", Points = { new(40, 30) } };
        cfg.Curves["Quiet"] = new FanCurve { Sensor = "CPU", Points = { new(40, 30) } };
        cfg.Profiles["Night"] = new Profile { FanCurves = { [cfg.Fans[0].Name] = "Mine" } };
        Assert.True(StarterConfig.Upgrade(cfg, hw.Sensors, hw.Controls));
        Assert.Empty(ConfigValidator.Validate(cfg));
        Assert.Contains("Mine", cfg.Curves.Keys);
        Assert.DoesNotContain("Quiet", cfg.Curves.Keys);
        Assert.Equal("Mine", cfg.Profiles["Night"].FanCurves[cfg.Fans[0].Name]);
        Assert.False(StarterConfig.Upgrade(cfg, hw.Sensors, hw.Controls));
    }

    [Fact]
    public void Version_4_configs_get_the_radiator_moved_to_port_3_without_losing_own_choices()
    {
        var hw = new SimulatedHardware();
        hw.Open();
        var cfg = StarterConfig.Create(hw.Sensors, hw.Controls);
        var (one, two, three) = (cfg.Fans.Single(f => f.Name == "Lian Li port 1"), cfg.Fans.Single(f => f.Name == "Lian Li port 2"), cfg.Fans.Single(f => f.Name == "Lian Li port 3"));
        // As version 4 left it: port 1 on the cooler curves, port 3 on the case curves, and one renamed fan.
        cfg.Version = 4;
        one.Curve = "Cooler Balanced"; three.Curve = "Case Balanced";
        foreach (var mode in StarterConfig.Modes) { cfg.Profiles[mode].FanCurves[one.Name] = $"Cooler {mode}"; cfg.Profiles[mode].FanCurves[three.Name] = $"Case {mode}"; }
        cfg.Profiles["Silent"].FanCurves[two.Name] = "Pump Silent";      // the user's own odd choice
        cfg.Curves["Cooler Silent"].Points[0] = new(30, 11);             // the user's own edit
        Assert.True(StarterConfig.Upgrade(cfg, hw.Sensors, hw.Controls));
        Assert.Empty(ConfigValidator.Validate(cfg));
        Assert.Equal("Cooler Balanced", three.Curve);
        Assert.Equal("Case Balanced", one.Curve);
        Assert.Equal("Cooler Gaming", cfg.Profiles["Gaming"].FanCurves[three.Name]);
        Assert.Equal("Case Silent", cfg.Profiles["Silent"].FanCurves[one.Name]);
        Assert.Equal("Pump Silent", cfg.Profiles["Silent"].FanCurves[two.Name]);
        Assert.Equal(11, cfg.Curves["Cooler Silent"].Points[0].Percent);
    }

    [Fact]
    public void A_mix_curve_follows_whichever_of_its_curves_asks_for_more()
    {
        var (engine, hw, _, cfg) = Make();
        cfg.Curves["cpu curve"] = new FanCurve { Sensor = "cpu", Points = { new(40, 30), new(80, 90) }, Hysteresis = 0 };
        cfg.Curves["gpu curve"] = new FanCurve { Sensor = "gpu", Points = { new(40, 20), new(80, 100) }, Hysteresis = 0 };
        cfg.Curves["mix"] = new FanCurve { Combine = { "cpu curve", "gpu curve" }, Function = MixMode.Max, RampUpPerSecond = 100, RampDownPerSecond = 100 };
        cfg.Fans[0].Curve = "mix";
        Assert.Empty(ConfigValidator.Validate(cfg));

        hw.Values["cpu"] = 60; hw.Values["gpu"] = 40;     // cpu curve 60 %, gpu curve 20 %
        engine.Tick(T0);
        Assert.Equal(60, hw.Set["ctl"], 1);
        Assert.Equal(60, engine.State!.Fans[0].Temperature);

        hw.Values["cpu"] = 40; hw.Values["gpu"] = 80;     // cpu curve 30 %, gpu curve 100 %
        engine.Tick(T0.AddSeconds(1));
        Assert.Equal(100, hw.Set["ctl"], 1);
        Assert.Equal(80, engine.State!.Fans[0].Temperature);

        cfg.Curves["mix"].Function = MixMode.Min;
        engine.Tick(T0.AddSeconds(2));
        Assert.Equal(30, hw.Set["ctl"], 1);

        // A missing reading in any of them is a problem, and problems mean full speed.
        hw.Values["gpu"] = null;
        engine.Tick(T0.AddSeconds(3));
        Assert.Equal(100, hw.Set["ctl"], 1);
        Assert.NotNull(engine.State!.Fans[0].Problem);
    }

    [Fact]
    public void A_smoothed_curve_ignores_a_short_spike_but_follows_a_lasting_rise()
    {
        var (engine, hw, _, cfg) = Make();
        cfg.Curves["c"] = new FanCurve { Sensor = "cpu", Points = { new(40, 20), new(80, 100) }, Hysteresis = 0, SmoothSeconds = 10, RampUpPerSecond = 100, RampDownPerSecond = 100 };
        hw.Values["cpu"] = 40; hw.Values["gpu"] = 30;
        engine.Tick(T0);
        Assert.Equal(25, hw.Set["ctl"], 1);              // 20 % from the curve, lifted to the fan's minimum
        hw.Values["cpu"] = 80;                            // a two second spike
        engine.Tick(T0.AddSeconds(1));
        engine.Tick(T0.AddSeconds(2));
        Assert.InRange(hw.Set["ctl"], 25, 40);
        Assert.Equal(80, engine.State!.Fans[0].Temperature);   // the card still shows the real reading
        for (var i = 3; i < 60; i++) engine.Tick(T0.AddSeconds(i));
        Assert.InRange(hw.Set["ctl"], 97, 100);
    }

    [Fact]
    public void A_profile_can_switch_on_while_a_load_sensor_stays_busy()
    {
        var (engine, hw, _, cfg) = Make();
        cfg.Profiles["Game"].Processes.Clear();
        cfg.Profiles["Game"].AutoSensor = "gpuload";
        cfg.Profiles["Game"].AutoAbove = 70;
        hw.Values["gpuload"] = 95;
        engine.Tick(T0);
        engine.Tick(T0.AddSeconds(10));
        Assert.Equal("Normal", engine.State!.ActiveProfile);     // not yet: it has to last
        engine.Tick(T0.AddSeconds(16));
        Assert.Equal("Game", engine.State!.ActiveProfile);
        Assert.Equal("load", engine.State.ProfileReason);
        hw.Values["gpuload"] = 50;                                // a menu: neither busy nor idle
        engine.Tick(T0.AddSeconds(200));
        Assert.Equal("Game", engine.State!.ActiveProfile);
        hw.Values["gpuload"] = 5;
        engine.Tick(T0.AddSeconds(201));
        engine.Tick(T0.AddSeconds(250));
        Assert.Equal("Game", engine.State!.ActiveProfile);
        engine.Tick(T0.AddSeconds(292));
        Assert.Equal("Normal", engine.State!.ActiveProfile);
    }

    [Fact]
    public void Only_a_manual_zero_or_a_fan_allowed_to_stop_sends_a_true_zero()
    {
        var (engine, hw, _, cfg) = Make();
        cfg.Curves["c"] = new FanCurve { Sensor = "cpu", Points = { new(40, 0), new(80, 100) }, RampUpPerSecond = 100, RampDownPerSecond = 100 };
        cfg.Fans[0].MinPercent = 0;
        hw.Values["cpu"] = 30;
        engine.Tick(T0);
        Assert.Equal(1, hw.Set["ctl"], 1);
        cfg.Fans[0].Manual = true; cfg.Fans[0].ManualPercent = 0;
        engine.Tick(T0.AddSeconds(1));
        Assert.Equal(0, hw.Set["ctl"]);
        // A pump is never stopped by hand.
        cfg.Fans[0].Name = "Pump"; cfg.Fans[0].MinPercent = 50;
        engine.Tick(T0.AddSeconds(2));
        Assert.Equal(30, hw.Set["ctl"]);
    }

    [Fact]
    public void A_mix_curve_cannot_combine_missing_curves_or_other_mixes()
    {
        var cfg = Config();
        cfg.Curves["mix"] = new FanCurve { Combine = { "c", "gone" } };
        cfg.Curves["mix2"] = new FanCurve { Combine = { "mix" } };
        var errors = ConfigValidator.Validate(cfg);
        Assert.Contains(errors, e => e.Contains("'gone'"));
        Assert.Contains(errors, e => e.Contains("is a mix curve"));
    }

    [Fact]
    public void Validator_catches_broken_references()
    {
        var cfg = Config();
        cfg.Fans[0].Curve = "nope";
        cfg.DefaultProfile = "missing";
        var errors = ConfigValidator.Validate(cfg);
        Assert.Contains(errors, x => x.Contains("nope"));
        Assert.Contains(errors, x => x.Contains("missing"));
    }
}

public class ManualFanTests
{
    [Fact]
    public void Manual_fan_holds_its_speed_until_an_emergency()
    {
        var hw = new FakeHardware();
        hw.Values["cpu"] = 50;
        var cfg = new AircurveConfig
        {
            EmergencyTemperature = 90,
            EmergencySensors = { "cpu" },
            Curves = { ["c"] = new FanCurve { Sensor = "cpu", Points = { new(30, 20), new(70, 100) }, RampUpPerSecond = 5, RampDownPerSecond = 5 } },
            Fans = { new FanConfig { Name = "front", Control = "ctl", Curve = "c", MinPercent = 25, Manual = true, ManualPercent = 10 } },
        };
        var engine = new ControlEngine(hw, null, new FakeProcesses(), () => cfg);
        var t = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        engine.Tick(t);
        Assert.Equal(10, hw.Set["ctl"]);
        Assert.True(engine.State!.Fans[0].Manual);

        cfg.Fans[0].ManualPercent = 80;
        engine.Tick(t.AddSeconds(1));
        Assert.Equal(80, hw.Set["ctl"]);

        hw.Values["cpu"] = 95;
        engine.Tick(t.AddSeconds(2));
        Assert.Equal(100, hw.Set["ctl"]);
    }
}

public class LightEffectTests
{
    private static Rgb[] Frame(LightRule rule, double t, int n)
    {
        var leds = new Rgb[n];
        LightEffects.Render(rule, t, null, leds);
        return leds;
    }

    [Fact]
    public void Rainbow_spreads_colors_over_the_leds_and_moves()
    {
        var rule = new LightRule { Mode = LightMode.Rainbow, Speed = 50 };
        var a = Frame(rule, 0, 16);
        Assert.Equal(16, a.Distinct().Count());
        Assert.NotEqual(a[0], Frame(rule, 1, 16)[0]);
        // A one-color device still cycles.
        Assert.NotEqual(Frame(rule, 0, 1)[0], Frame(rule, 1, 1)[0]);
    }

    [Fact]
    public void Brightness_dims_and_breathing_never_goes_dark()
    {
        Assert.Equal(new Rgb(100, 50, 0), Frame(new LightRule { Mode = LightMode.Static, Color = "#c86400", Brightness = 50 }, 0, 1)[0]);
        var breath = new LightRule { Mode = LightMode.Breathing, Color = "#ff0000" };
        var period = LightEffects.Period(LightMode.Breathing, 50);
        Assert.InRange(Frame(breath, 0, 1)[0].R, 1, 40);
        Assert.Equal(255, Frame(breath, period / 2, 1)[0].R);
    }

    [Fact]
    public void Comet_lights_only_part_of_the_loop()
    {
        var f = Frame(new LightRule { Mode = LightMode.Comet, Color = "#ffffff" }, 0.3, 48);
        Assert.Contains(f, c => c.R > 200);
        Assert.Contains(f, c => c == Rgb.Black);
    }

    [Fact]
    public void Moving_effects_send_frames_between_control_ticks_at_the_devices_pace()
    {
        var hw = new FakeHardware();
        var light = new SimulatedLighting();
        var cfg = new AircurveConfig { Lighting = { new LightRule { Device = "port 1", Mode = LightMode.Rainbow } } };
        var e = new ControlEngine(hw, light, new FakeProcesses(), () => cfg);
        var t = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        e.Tick(t);
        Assert.True(e.LightsAnimated);
        var before = light.Frames;
        for (var ms = 10; ms <= 500; ms += 10) e.TickLights(t.AddMilliseconds(ms));
        // The simulated hub takes 30 frames a second.
        Assert.InRange(light.Frames - before, 14, 16);
        Assert.Equal(48, e.Lights[0].Leds!.Count);
    }
}

public class OnDeviceEffectTests
{
    private static readonly DateTimeOffset T = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_part_with_the_effect_built_in_plays_it_itself_and_is_told_twice()
    {
        var light = new SimulatedLighting();
        light.NativeDevices.Add(0);
        var cfg = new AircurveConfig { Lighting = { new LightRule { Device = "port", Mode = LightMode.Breathing } } };
        var e = new ControlEngine(new FakeHardware(), light, new FakeProcesses(), () => cfg);
        e.Tick(T);
        Assert.Equal([(0, LightMode.Breathing)], light.Effects);
        Assert.True(e.Lights[0].OnDevice);
        Assert.False(e.Lights[1].OnDevice);

        // Sent once more shortly after, in case the part missed it, and then left alone.
        light.Colors.Clear();
        for (var ms = 50; ms <= 3000; ms += 50) e.TickLights(T.AddMilliseconds(ms));
        Assert.Equal(2, light.Effects.Count);
        Assert.False(light.Colors.ContainsKey(0));      // no frames for the device running it itself
        Assert.True(light.Colors.ContainsKey(1));       // the others still get frames

        // A changed setting starts it again (twice); a plain color goes back to frames.
        cfg.Lighting[0].Speed = 80;
        for (var ms = 3050; ms <= 4000; ms += 50) e.TickLights(T.AddMilliseconds(ms));
        Assert.Equal(4, light.Effects.Count);
        cfg.Lighting[0].Mode = LightMode.Static;
        e.TickLights(T.AddSeconds(5));
        Assert.True(light.Colors.ContainsKey(0));
        Assert.False(e.LightsAnimated);
    }

    [Fact]
    public void A_still_color_is_sent_again_now_and_then()
    {
        var light = new SimulatedLighting();
        var cfg = new AircurveConfig { Lighting = { new LightRule { Device = "*", Mode = LightMode.Static, Color = "#FF0000" } } };
        var e = new ControlEngine(new FakeHardware(), light, new FakeProcesses(), () => cfg);
        e.Tick(T);
        var first = light.Frames;
        e.TickLights(T.AddSeconds(1));
        Assert.Equal(first, light.Frames);
        e.TickLights(T.AddSeconds(6));
        Assert.True(light.Frames > first);
    }
}

public class LayoutTests
{
    [Fact]
    public void Fans_in_a_row_put_their_leds_on_rings_along_the_row()
    {
        var part = new LayoutPart { X = 0.5, Y = 0.9, Z = 0.5, Facing = LayoutAxis.Y, Along = LayoutAxis.X };
        var at = LightLayout.Positions(part, "Fans", 48);
        Assert.Equal(48, at.Length);
        // Three fans side by side: the middle one is centered on the part, all at the same height.
        Assert.Equal(0.5, at[16..32].Average(p => p.X), 6);
        Assert.True(at[..16].Average(p => p.X) < 0.4 && at[32..].Average(p => p.X) > 0.6);
        Assert.All(at, p => Assert.Equal(0.9, p.Y, 6));
        // Flipped, the first fan is at the other end.
        part.Flip = true;
        Assert.True(LightLayout.Positions(part, "Fans", 48)[..16].Average(p => p.X) > 0.6);
        // A row can't run the way the fans face; it falls back to another direction.
        part.Along = LayoutAxis.Y;
        Assert.Equal(LayoutAxis.X, LightLayout.RowAxis(part));
    }

    [Fact]
    public void A_comet_across_the_build_lights_parts_in_the_order_it_passes_them()
    {
        var rule = new LightRule { Mode = LightMode.Comet, Color = "#FFFFFF", Across = LightSpread.Build, Speed = 0 };
        var period = LightEffects.Period(LightMode.Comet, 0);
        Rgb At(double along, double phase)
        {
            var led = new Rgb[1];
            LightEffects.Render(rule, phase * period, null, led, [along]);
            return led[0];
        }
        // Early in the sweep only the left of the case is lit; later the right is, and the left has gone dark.
        Assert.True(At(0.1, 0.15).R > 0);
        Assert.Equal(Rgb.Black, At(0.9, 0.15));
        Assert.True(At(0.9, 0.75).R > 0);
        Assert.Equal(Rgb.Black, At(0.1, 0.75));
        // Backward, the same moment lights the other side.
        rule.Reverse = true;
        Assert.True(At(0.9, 0.15).R > 0);
    }

}

public class NewEffectTests
{
    [Fact]
    public void Every_moving_effect_changes_over_time_on_strips_and_single_lights()
    {
        foreach (var mode in Enum.GetValues<LightMode>().Where(m => LightEffects.Animated(m) && m != LightMode.Scene))
        {
            var rule = new LightRule { Mode = mode, Color = "#FF8000", Colors = ["#FF0000", "#0000FF", "#00FF00"], Speed = 70, Brightness = 100 };
            foreach (var n in new[] { 1, 10, 64 })
            {
                // Real clock times, a few seconds of frames: something must light up and something must change.
                var frames = Enumerable.Range(0, 240).Select(f =>
                {
                    var leds = new Rgb[n];
                    LightEffects.Render(rule, 1_796_700_000 + f / 30.0, null, leds);
                    return leds;
                }).ToList();
                Assert.True(frames.Any(f => f.Any(c => c != Rgb.Black)), $"{mode} stays dark on {n} LEDs");
                Assert.True(frames.Any(f => !f.SequenceEqual(frames[0])), $"{mode} does not move on {n} LEDs");
            }
        }
    }

    [Fact]
    public void Effects_with_chance_in_them_move_smoothly_from_frame_to_frame()
    {
        foreach (var mode in new[] { LightMode.Fire, LightMode.Aurora, LightMode.Candle, LightMode.Twinkle, LightMode.Confetti })
        {
            var rule = new LightRule { Mode = mode, Color = "#FF8000", Colors = ["#00FF88", "#00C8FF", "#7A3CFF"], Speed = 50 };
            var (a, b) = (new Rgb[32], new Rgb[32]);
            for (var f = 0; f < 300; f++)
            {
                LightEffects.Render(rule, 1_796_700_000 + f / 60.0, null, a);
                LightEffects.Render(rule, 1_796_700_000 + (f + 1) / 60.0, null, b);
                for (var i = 0; i < 32; i++)
                    Assert.True(Math.Abs(a[i].R - b[i].R) < 70 && Math.Abs(a[i].G - b[i].G) < 70 && Math.Abs(a[i].B - b[i].B) < 70, $"{mode} jumps at frame {f}");
            }
        }
    }

    [Fact]
    public void A_palette_effect_needs_two_colors_to_be_valid()
    {
        var cfg = new AircurveConfig();
        cfg.Lighting.Add(new LightRule { Mode = LightMode.Police, Colors = ["#FF0000"] });
        Assert.NotEmpty(ConfigValidator.Validate(cfg));
    }
}

public class SceneTests
{
    [Fact]
    public void Every_pattern_draws_a_canvas_that_changes_over_time_and_across_space()
    {
        foreach (var (id, _) in LightScenes.All)
        {
            var rule = new LightRule { Mode = LightMode.Scene, Scene = id, Speed = 60 };
            var a = LightScenes.Canvas(rule, 100, 40, 26);
            var b = LightScenes.Canvas(rule, 103.7, 40, 26);
            Assert.Equal(40 * 26 * 3, a.Length);
            Assert.True(a.Distinct().Count() > 8, $"{id} is flat");
            Assert.False(a.SequenceEqual(b), $"{id} does not move");
        }
    }

    [Fact]
    public void Patterns_keep_their_detail_at_real_clock_times()
    {
        // The engine passes Unix seconds. Every row of the picture must still differ along X.
        foreach (var id in new[] { "fire", "aurora", "lava", "plasma" })
        {
            var rule = new LightRule { Mode = LightMode.Scene, Scene = id, Speed = 60 };
            var now = LightScenes.Canvas(rule, 1_796_700_000.25, 40, 26);
            var early = LightScenes.Canvas(rule, 1_796_700_000.25 % 4096.0, 40, 26);
            Assert.Equal(early, now);
            var columns = Enumerable.Range(0, 40).Select(i => string.Join(",", Enumerable.Range(0, 26).Select(j => now[(j * 40 + i) * 3] + ":" + now[(j * 40 + i) * 3 + 1]))).Distinct().Count();
            var rows = Enumerable.Range(0, 26).Select(j => string.Join(",", Enumerable.Range(0, 40).Select(i => now[(j * 40 + i) * 3] + ":" + now[(j * 40 + i) * 3 + 1]))).Distinct().Count();
            Assert.True(columns > 10 && rows > 10, $"{id}: {columns} columns, {rows} rows");
        }
    }

    [Fact]
    public void Lights_show_the_color_of_the_canvas_where_they_sit()
    {
        var rule = new LightRule { Mode = LightMode.Scene, Scene = "bands", Colors = ["#FF0000", "#0000FF"], Brightness = 100 };
        var canvas = LightScenes.Canvas(rule, 50, 40, 26);
        var leds = new Rgb[2];
        // Two LEDs at the centers of two canvas cells.
        LightScenes.Render(rule, 50, [new Vec3(10.5 / 40, 5.5 / 26, 0.3), new Vec3(30.5 / 40, 20.5 / 26, 0.9)], leds);
        Rgb Cell(int i, int j) => new(canvas[(j * 40 + i) * 3], canvas[(j * 40 + i) * 3 + 1], canvas[(j * 40 + i) * 3 + 2]);
        Assert.Equal(Cell(10, 5), leds[0]);
        Assert.Equal(Cell(30, 20), leds[1]);
        Assert.NotEqual(leds[0], leds[1]);
    }

    [Fact]
    public void A_pattern_reaches_every_part_as_frames_from_its_place_in_the_layout()
    {
        var light = new SimulatedLighting();
        light.NativeDevices.Add(0);
        var cfg = new AircurveConfig
        {
            Lighting = { new LightRule { Device = "*", Mode = LightMode.Scene, Scene = "bands" } },
            Layout = { new LayoutPart { Device = "port 1", X = 0.2, Y = 0.9, Count = 3 }, new LayoutPart { Device = "port 2", X = 0.8, Y = 0.1 } },
        };
        var e = new ControlEngine(new FakeHardware(), light, new FakeProcesses(), () => cfg);
        e.Tick(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        Assert.Empty(light.Effects);
        Assert.True(e.LightsAnimated);
        Assert.NotEqual(e.Lights[0].Leds, e.Lights[1].Leds);
    }
}

public class StarterConfigTests
{
    private static SensorInfo Rpm(string id, float value) => new(id, id, "Board", "Motherboard", SensorKind.FanRpm, value, "RPM", null, null);
    private static ControlInfo Ctl(string id, string type, string? rpm = null) => new(id, id, "Board", type, rpm);

    [Fact]
    public void Gpu_fans_and_empty_headers_are_listed_but_not_driven()
    {
        var sensors = new[] { Rpm("r1", 900), Rpm("r2", 0) };
        var controls = new[] { Ctl("c1", "Motherboard", "r1"), Ctl("c2", "Motherboard", "r2"), Ctl("g", "GpuNvidia"), Ctl("/lianli/unihub/0/control/0", "FanHub") };
        var cfg = StarterConfig.Create(sensors, controls);
        Assert.Equal([true, false, false, true], cfg.Fans.Select(f => f.Enabled));
    }

    [Fact]
    public void Old_config_is_tidied_once_and_hub_fans_are_added_when_the_hub_appears()
    {
        var sensors = new[] { Rpm("r1", 900), new SensorInfo("t", "CPU Package", "CPU", "Cpu", SensorKind.Temperature, 40, "°C", null, null) };
        var controls = new List<ControlInfo> { Ctl("c1", "Motherboard", "r1"), Ctl("g", "GpuNvidia") };
        var cfg = StarterConfig.Create(sensors, controls);
        cfg.Version = 0;
        foreach (var f in cfg.Fans) f.Enabled = true;
        Assert.True(StarterConfig.Upgrade(cfg, sensors, controls));
        Assert.False(cfg.Fans.Single(f => f.Control == "g").Enabled);
        cfg.Fans.Single(f => f.Control == "g").Enabled = true;
        Assert.False(StarterConfig.Upgrade(cfg, sensors, controls));

        controls.Add(Ctl("/lianli/unihub/0/control/0", "FanHub"));
        Assert.True(StarterConfig.AdoptHubFans(cfg, controls));
        Assert.False(StarterConfig.AdoptHubFans(cfg, controls));
        Assert.Empty(ConfigValidator.Validate(cfg));
    }
}
