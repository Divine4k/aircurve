using Aircurve.Core;
using Aircurve.Core.Devices;
using Xunit;

namespace Aircurve.Core.Tests;

internal sealed class FakeHid : IHidBus, IHidDevice
{
    public List<HidCandidate> Present { get; } = new();
    public List<byte[]> Written { get; } = new();
    public List<byte[]> Features { get; } = new();
    public byte[] InputReport { get; set; } = new byte[65];
    public byte[] FeatureReport { get; set; } = [];
    public bool Fail { get; set; }
    public bool FailReads { get; set; }
    public int Opens { get; private set; }

    public IReadOnlyList<HidCandidate> Find(int vid, IReadOnlyCollection<int> pids) =>
        Present.Where(c => c.VendorId == vid && pids.Contains(c.ProductId)).ToList();
    public IHidDevice Open(HidCandidate c) { Opens++; return this; }
    public void Write(ReadOnlySpan<byte> report) { if (Fail) throw new IOException("unplugged"); Written.Add(report.ToArray()); }
    public byte[] GetInputReport(byte id) { if (Fail || FailReads) throw new IOException("unplugged"); return InputReport; }
    public byte[] GetFeature(byte id, int length) => FeatureReport;
    public void SetFeature(ReadOnlySpan<byte> report) => Features.Add(report.ToArray());
    public void Dispose() { }
}

public class DeviceTests
{
    private static (LianLiUniHub hub, FakeHid hid, LianLiSettings cfg) Hub()
    {
        var hid = new FakeHid();
        hid.Present.Add(new HidCandidate("other", 0x0CF2, 0xA100, "LianLi-UNI FAN-SL-v1.8", 8, 8, 0, [0x01]));
        hid.Present.Add(new HidCandidate("right", 0x0CF2, 0xA100, "LianLi-UNI FAN-SL-v1.8", 353, 65, 0, [0xE0]));
        var cfg = new LianLiSettings { FansPerPort = [3, 3, 1, 0] };
        var hub = new LianLiUniHub(hid, () => cfg, sleep: _ => { });
        hub.Open();
        return (hub, hid, cfg);
    }

    [Fact]
    public void Hub_takes_over_used_ports_and_leaves_empty_ones_to_the_motherboard()
    {
        var (hub, hid, _) = Hub();
        Assert.True(hub.IsOpen);
        Assert.Equal(
            new[] { "E0-10-31-10", "E0-10-31-20", "E0-10-31-40", "E0-10-31-88" },
            hid.Written.Select(w => BitConverter.ToString(w)));
        Assert.Equal(3, hub.Controls.Count);
        Assert.Equal("/lianli/unihub/0/fan/1", hub.Controls[1].RpmSensorId);
    }

    [Fact]
    public void Hub_speed_bytes_cover_800_to_1900_rpm()
    {
        Assert.Equal(42, LianLiUniHub.SpeedByte(0));
        Assert.Equal(71, LianLiUniHub.SpeedByte(50));
        Assert.Equal(100, LianLiUniHub.SpeedByte(100));
    }

    [Fact]
    public void Hub_sets_speed_per_port_and_skips_repeats()
    {
        var (hub, hid, _) = Hub();
        hid.Written.Clear();
        hub.SetControl("/lianli/unihub/0/control/1", 50);
        hub.SetControl("/lianli/unihub/0/control/1", 50.4f);
        Assert.Equal("E0-21-00-47", BitConverter.ToString(Assert.Single(hid.Written)));
        Assert.Equal(50, hub.Read("/lianli/unihub/0/control/1"));
    }

    [Fact]
    public void Hub_reads_rpm_for_all_ports_from_one_report()
    {
        var (hub, hid, _) = Hub();
        hid.InputReport = new byte[65];
        new byte[] { 0xE0, 0x03, 0x84, 0x04, 0xB0, 0x07, 0x6C, 0x00, 0x00 }.CopyTo(hid.InputReport, 0);
        hub.Update();
        Assert.Equal(900, hub.Read("/lianli/unihub/0/fan/0"));
        Assert.Equal(1200, hub.Read("/lianli/unihub/0/fan/1"));
        Assert.Equal(1900, hub.Read("/lianli/unihub/0/fan/2"));
        Assert.Equal(6, hub.Sensors.Count);   // rpm + control for 3 ports; port 4 is empty
    }

    [Fact]
    public void Hub_release_sets_a_safe_fixed_speed()
    {
        var (hub, hid, _) = Hub();
        hub.SetControl("/lianli/unihub/0/control/0", 10);
        hid.Written.Clear();
        hub.ReleaseControl("/lianli/unihub/0/control/0");
        Assert.Equal(new byte[] { 0xE0, 0x20, 0x00, LianLiUniHub.SpeedByte(70) }, hid.Written.Single());
    }

    [Fact]
    public void Hub_port_following_motherboard_has_no_control()
    {
        var (hub, hid, cfg) = Hub();
        cfg.FollowMotherboard = [false, true, false, false];
        hid.Written.Clear();
        hub.Update();
        Assert.Contains(hid.Written, w => BitConverter.ToString(w) == "E0-10-31-22");
        Assert.DoesNotContain(hub.Controls, c => c.Id.EndsWith("/1"));
        Assert.Contains(hub.Sensors, s => s.Id == "/lianli/unihub/0/fan/1");
    }

    [Fact]
    public void Hub_that_wont_report_rpm_still_controls_fans()
    {
        var (hub, hid, _) = Hub();
        hid.FailReads = true;
        hub.Update(); hub.Update(); hub.Update();
        Assert.True(hub.IsOpen);
        Assert.Equal(3, hub.Controls.Count);
        Assert.Null(hub.Read("/lianli/unihub/0/fan/0"));
        Assert.Contains("won't report RPM", hub.Status);
        hub.SetControl("/lianli/unihub/0/control/0", 50);
    }

    [Fact]
    public void Hub_unplugged_drops_on_write_and_reports_no_readings()
    {
        var (hub, hid, _) = Hub();
        hid.Fail = true;
        Assert.Throws<IOException>(() => hub.SetControl("/lianli/unihub/0/control/0", 50));
        Assert.False(hub.IsOpen);
        hub.Update();
        Assert.Empty(hub.Controls);
        Assert.Null(hub.Read("/lianli/unihub/0/fan/0"));
    }

    [Fact]
    public void Every_frame_to_the_V2_hub_is_new_frame_then_colors_then_show()
    {
        var hid = new FakeHid();
        hid.Present.Add(new HidCandidate("v2", 0x0CF2, 0xA103, "LianLi-UNI FAN-SL V2", 353, 65, 0, [0xE0]));
        var cfg = new LianLiSettings { FansPerPort = [3, 0, 0, 1] };
        var hub = new LianLiUniHub(hid, () => cfg, sleep: _ => { });
        hub.Open();
        var light = hub.Discover().First();
        light.SetLeds(new Rgb[48]);
        hid.Written.Clear();
        light.SetLeds(new Rgb[48]);
        light.SetLeds(new Rgb[48]);
        Assert.Equal(["E0-10-60-03", "E0-30", "E0-10-01", "E0-10-60-03", "E0-30", "E0-10-01"],
            hid.Written.Select(w => BitConverter.ToString(w, 0, w[1] == 0x30 ? 2 : w[2] == 0x60 ? 4 : 3)));

        hid.Written.Clear();
        Assert.True(hub.RunLightTest(1, seconds: 0.05).Ok);
        Assert.Equal(hid.Written.Count(w => w[1] is 0x30 or 0x33), hid.Written.Count(w => w[1] == 0x10 && w[2] == 0x60));
    }

    [Fact]
    public void Newer_hub_models_use_their_own_commands()
    {
        var hid = new FakeHid();
        hid.Present.Add(new HidCandidate("v2", 0x0CF2, 0xA103, "LianLi-UNI FAN-SL V2", 353, 65, 0, [0xE0]));
        var cfg = new LianLiSettings { FansPerPort = [2, 0, 0, 0] };
        var hub = new LianLiUniHub(hid, () => cfg, sleep: _ => { });
        hub.Open();
        Assert.Equal("E0-10-62-10", BitConverter.ToString(hid.Written[0]));
        hid.InputReport = new byte[65];
        new byte[] { 0xE0, 0x00, 0x05, 0xDC }.CopyTo(hid.InputReport, 0);
        hub.Update();
        Assert.Equal(1500, hub.Read("/lianli/unihub/0/fan/0"));          // V2 reports start one byte later
        hid.Written.Clear();
        hub.SetControl("/lianli/unihub/0/control/0", 100);
        Assert.Equal(new byte[] { 0xE0, 0x20, 0x00, 100 }, hid.Written.Single());   // 2000 rpm / 20

        hid.Written.Clear();
        var light = hub.Discover().Single();
        Assert.Equal(32, light.FrameLeds);
        var leds = new Rgb[32];
        leds[0] = new Rgb(10, 20, 30);
        leds[1] = new Rgb(255, 255, 255);
        light.SetLeds(leds);
        Assert.Equal("E0-10-61-00-00-00-00", BitConverter.ToString(hid.Written[0]));   // hub drives its own LEDs
        Assert.Equal("E0-10-60-02", BitConverter.ToString(hid.Written[1]));            // port 1, two fans
        Assert.Equal(2 + 96 * 3, hid.Written[2].Length);
        Assert.Equal(new byte[] { 0xE0, 0x30, 10, 30, 20, 153, 153, 153 }, hid.Written[2][..8]);   // red, blue, green; white is limited
        Assert.Equal("E0-10-01-02-00-00", BitConverter.ToString(hid.Written[3]));

        // The hub's own color cycle: fan count, colors, then effect 4 at top speed, backward, full brightness.
        hid.Written.Clear();
        Assert.True(light.TrySetEffect(new LightRule { Mode = LightMode.Spectrum, Speed = 100, Reverse = true }));
        Assert.Equal("E0-10-60-02", BitConverter.ToString(hid.Written[0]));
        Assert.Equal("E0-10-04-FE-01-00", BitConverter.ToString(hid.Written[2]));
        Assert.False(light.TrySetEffect(new LightRule { Mode = LightMode.Static }));
        Assert.False(light.TrySetEffect(new LightRule { Mode = LightMode.Rainbow }));   // drawn by Aircurve instead
    }

    [Fact]
    public void Hub_lighting_sends_setup_once_then_color_and_mode()
    {
        var (hub, hid, _) = Hub();
        var lights = hub.Discover().ToList();
        Assert.Equal(3, lights.Count);
        Assert.Equal(48, lights[0].LedCount);
        hid.Written.Clear();

        lights[1].SetColor(new Rgb(10, 20, 30));
        var w = hid.Written;
        Assert.Equal("E0-10-30-00-00-00-00", BitConverter.ToString(w[0]));      // hub owns the LEDs
        Assert.Equal("E0-10-32-03", BitConverter.ToString(w[1]));                // port 1: 3 fans
        Assert.Equal("E0-10-32-13", BitConverter.ToString(w[2]));
        Assert.Equal("E0-10-32-21", BitConverter.ToString(w[3]));
        Assert.Equal("E0-10-34", BitConverter.ToString(w[4]));
        var color = w[5];
        Assert.Equal(194, color.Length);
        Assert.Equal(new byte[] { 0xE0, 0x31, 10, 30, 20 }, color[..5]);         // red, blue, green
        Assert.Equal(new byte[] { 10, 30, 20 }, color[(2 + 47 * 3)..(2 + 48 * 3)]);
        Assert.All(color[(2 + 48 * 3)..], b => Assert.Equal(0, b));              // unused LEDs stay dark
        Assert.Equal("E0-11-01-02-00-00", BitConverter.ToString(w[6]));

        hid.Written.Clear();
        lights[1].SetColor(new Rgb(1, 2, 3));
        Assert.Equal(2, hid.Written.Count);
    }

    [Fact]
    public void Kraken_fixed_color_packet()
    {
        var p = KrakenX3Lights.FixedColorPacket(0b010, new Rgb(0x11, 0x22, 0x33));
        Assert.Equal(64, p.Length);
        Assert.Equal(new byte[] { 0x2A, 0x04, 0x02, 0x02, 0x00, 0x32, 0x00, 0x22, 0x11, 0x33 }, p[..10]);
        Assert.Equal(new byte[] { 0x00, 0x01, 0x00, 0x08, 0x03 }, p[55..60]);
        Assert.Equal(1, KrakenX3Lights.FixedColorPacket(0b100, Rgb.Black)[58]);
    }

    [Fact]
    public void Kraken_lighting_writes_ring_and_logo_and_respects_the_switch()
    {
        var hid = new FakeHid();
        hid.Present.Add(new HidCandidate("k", 0x1E71, 0x2007, "NZXT KrakenX Control", 64, 64, 0, []));
        var on = true;
        var kraken = new KrakenX3Lights(hid, () => on);
        var light = Assert.Single(kraken.Discover());
        light.SetColor(new Rgb(255, 0, 0));
        Assert.Equal(new byte[] { 2, 4 }, hid.Written.Select(w => w[2]));
        on = false;
        Assert.Empty(kraken.Discover());
    }

    [Fact]
    public void Msi_changes_only_color_fields_and_never_saves()
    {
        var current = new byte[185];
        for (var i = 0; i < current.Length; i++) current[i] = (byte)(i % 7 + 1);
        current[0] = 0x52;
        current[184] = 1;
        var next = MsiMysticLight.WithStaticColor(current, new Rgb(1, 2, 3));
        Assert.Equal(0, next[184]);
        Assert.Equal(new byte[] { 1, 1, 2, 3 }, next[1..5]);
        Assert.Equal(new byte[] { 1, 2, 3 }, next[6..9]);
        Assert.Equal(0x80, next[9] & 0x80);
        Assert.Equal(10, (next[5] >> 2) & 0x1F);
        // Zones Aircurve doesn't manage (the two JPIPE headers at 11-30, JCORSAIR at 53-73) are untouched.
        Assert.Equal(current[11..31], next[11..31]);
        Assert.Equal(current[53..74], next[53..74]);
    }

    [Fact]
    public void Msi_refuses_a_board_with_a_different_report_size()
    {
        var hid = new FakeHid { FeatureReport = new byte[162] };
        hid.Present.Add(new HidCandidate("m", 0x1462, 0x7D32, "MYSTIC LIGHT", 0, 0, 185, [0x52]));
        var msi = new MsiMysticLight(hid, () => true);
        Assert.Empty(msi.Discover());

        hid.FeatureReport = new byte[185];
        hid.FeatureReport[0] = 0x52;
        var light = Assert.Single(msi.Discover());
        light.SetColor(new Rgb(9, 9, 9));
        Assert.Equal(185, hid.Features.Single().Length);
    }

    [Fact]
    public void Msi_lights_fans_one_led_at_a_time_through_its_headers()
    {
        var hid = new FakeHid { FeatureReport = new byte[185] };
        hid.FeatureReport[0] = 0x52;
        hid.Present.Add(new HidCandidate("m", 0x1462, 0x7D32, "MYSTIC LIGHT", 0, 0, 725, [0x52, 0x53]));
        var header = 2;
        var msi = new MsiMysticLight(hid, () => true, fanStrip: () => new MsiMysticLight.FanStrip(48, header), sleep: _ => { });
        var lights = msi.Discover().ToList();
        Assert.Equal(["Fans", "Motherboard"], lights.Select(l => l.Type));
        Assert.Equal(48, lights[0].FrameLeds);

        var frame = new Rgb[48];
        frame[0] = new Rgb(1, 2, 3);
        frame[47] = new Rgb(7, 8, 9);
        lights[0].SetLeds(frame);
        // First the switch to per-LED mode (never saved), then one packet for the chosen header.
        Assert.Equal(2, hid.Features.Count);
        Assert.Equal(185, hid.Features[0].Length);
        Assert.Equal(0x25, hid.Features[0][42]);
        Assert.Equal(0, hid.Features[0][184]);
        var p = hid.Features[1];
        Assert.Equal(725, p.Length);
        Assert.Equal(new byte[] { 0x53, 0x25, 4, 1, 0, 1, 2, 3 }, p[..8]);
        Assert.Equal(new byte[] { 7, 8, 9 }, p[(5 + 47 * 3)..(8 + 47 * 3)]);

        // Not knowing the header sends the same colors to all three.
        header = 0;
        hid.Features.Clear();
        msi.Discover().First().SetLeds(frame);
        Assert.Equal(["4-0", "4-1", "5-0"], hid.Features.Select(f => $"{f[2]}-{f[3]}"));

        // The board's own LED rides in its own packet, only when its color changes.
        hid.Features.Clear();
        lights[1].SetColor(new Rgb(5, 5, 5));
        lights[1].SetColor(new Rgb(5, 5, 5));
        Assert.Equal(new byte[] { 0x53, 0x25, 6, 0, 0, 5, 5, 5, 5, 5, 5 }, hid.Features.Single()[..11]);
    }

    [Fact]
    public void V2_hub_copies_the_motherboard_signal_when_asked_and_offers_no_lights()
    {
        var hid = new FakeHid();
        hid.Present.Add(new HidCandidate("v2", 0x0CF2, 0xA103, "LianLi-UNI FAN-SL V2", 353, 65, 0, [0xE0]));
        var cfg = new LianLiSettings { FansPerPort = [3, 0, 0, 1], LightsThroughMotherboard = true };
        var hub = new LianLiUniHub(hid, () => cfg, sleep: _ => { });
        hub.Open();
        hid.Written.Clear();
        hub.Update();
        hub.Update();
        Assert.Single(hid.Written, w => BitConverter.ToString(w, 0, 4) == "E0-10-61-01");
        Assert.Empty(hub.Discover());

        cfg.LightsThroughMotherboard = false;
        hub.Update();
        var light = hub.Discover().First();
        hid.Written.Clear();
        light.SetLeds(new Rgb[48]);
        Assert.Equal("E0-10-61-00", BitConverter.ToString(hid.Written[0], 0, 4));
    }

    [Fact]
    public void Composite_routes_each_id_to_its_owner_and_survives_a_failing_part()
    {
        var a = new FakeHardware();
        var sim = new SimulatedHardware();
        var errors = 0;
        var all = new CompositeHardware([a, new Broken(), sim]) { OnError = (_, _) => errors++ };
        all.Open();
        Assert.True(errors > 0);
        Assert.Contains(all.Controls, c => c.Hardware == "Lian Li UNI HUB");
        all.SetControl("/lianli/unihub/0/control/0", 33);
        all.Update();
        Assert.Equal(33, all.Read("/lianli/unihub/0/control/0"));
        Assert.Null(all.Read("nope"));
    }

    [Fact]
    public void Engine_tracks_min_and_max_for_the_monitor()
    {
        var sim = new SimulatedHardware();
        sim.Open();
        var cfg = new AircurveConfig();
        var e = new ControlEngine(sim, null, new FakeProcesses(), () => cfg);
        var t = DateTimeOffset.UtcNow;
        e.Tick(t);
        e.Tick(t.AddSeconds(1));
        var s = e.State!.Sensors.First(x => x.Id == "/intelcpu/0/temperature/0");
        Assert.NotNull(s.Min);
        Assert.True(s.Min <= s.Value && s.Value <= s.Max);
        Assert.Equal("°C", s.Unit);
    }

    private sealed class Broken : IHardware
    {
        public IReadOnlyList<SensorInfo> Sensors => [];
        public IReadOnlyList<ControlInfo> Controls => [];
        public void Open() => throw new IOException("no driver");
        public void Update() => throw new IOException("no driver");
        public float? Read(string id) => null;
        public void SetControl(string id, float p) { }
        public void ReleaseControl(string id) { }
        public void Dispose() { }
    }
}

public class ReleaseTests
{
    [Theory]
    [InlineData("v0.2.15", "0.2.15")]
    [InlineData("0.2.7+abc123", "0.2.7")]
    [InlineData("1.4", "1.4.0")]
    public void Versions_parse(string text, string expected) =>
        Assert.Equal(Version.Parse(expected), Releases.ParseVersion(text));

    [Fact]
    public void Garbage_is_not_a_version() => Assert.Null(Releases.ParseVersion("latest"));

    [Fact]
    public void Reads_a_github_release()
    {
        const string json = """
            {"tag_name":"v0.2.31","body":"Fix lighting","assets":[
              {"name":"other.zip","url":"https://api.github.com/repos/a/b/releases/assets/1","size":5},
              {"name":"AircurveSetup.exe","url":"https://api.github.com/repos/a/b/releases/assets/2","size":123}]}
            """;
        var r = Releases.Parse(json)!;
        Assert.Equal(new Version(0, 2, 31), r.Version);
        Assert.Equal("Fix lighting", r.Notes);
        Assert.Equal(123, r.InstallerSize);
        Assert.True(Releases.IsTrustedUrl(r.InstallerUrl));
        Assert.True(r.Version > Releases.ParseVersion("0.2.9"));
    }

    [Fact]
    public void Only_github_api_downloads_are_trusted()
    {
        Assert.False(Releases.IsTrustedUrl("http://api.github.com/x"));
        Assert.False(Releases.IsTrustedUrl("https://api.github.com.evil.example/x"));
        Assert.False(Releases.IsTrustedUrl(null));
    }
}

public class MsiGpuTests
{
    private sealed class FakeBus(uint subsystem, bool answers) : II2cBus, IGpuI2c
    {
        public List<(byte Reg, byte Value)> Writes { get; } = new();
        public string Name => "GeForce RTX 4070 Ti";
        public uint DeviceId => 0x278210DE;
        public uint SubsystemId => subsystem;
        public byte ReadByte(byte address, byte register) => answers && address == 0x68 ? (byte)0 : throw new IOException("no answer");
        public void WriteByte(byte address, byte register, byte value) { Assert.Equal(0x68, address); Writes.Add((register, value)); }
        public IReadOnlyList<II2cBus> Buses() => [this];
    }

    [Fact]
    public void Msi_card_gets_a_static_color_and_setup_only_once()
    {
        var bus = new FakeBus(0x51321462, answers: true);
        var gpu = new MsiGpuLights(bus, () => true, sleep: _ => { });
        var light = gpu.Discover().Single();
        light.SetColor(new Rgb(1, 2, 3));
        Assert.Equal([(0x2E, 0), (0x22, 0x1C), (0x30, 1), (0x31, 2), (0x32, 3), (0x36, 100), (0x22, 0x13)], bus.Writes.Select(w => ((int)w.Reg, (int)w.Value)));
        bus.Writes.Clear();
        light.SetColor(new Rgb(4, 5, 6));
        Assert.Equal([(0x30, 4), (0x31, 5), (0x32, 6), (0x22, 0x13)], bus.Writes.Select(w => ((int)w.Reg, (int)w.Value)));
    }

    [Fact]
    public void Other_brands_and_cards_without_a_lighting_chip_are_left_alone()
    {
        var asus = new FakeBus(0x88881043, answers: true);
        Assert.Empty(new MsiGpuLights(asus, () => true, sleep: _ => { }).Discover());
        var ventus = new FakeBus(0x51361462, answers: false);
        var gpu = new MsiGpuLights(ventus, () => true, sleep: _ => { });
        Assert.Empty(gpu.Discover());
        Assert.Contains("no lighting chip", gpu.Status);
        Assert.Empty(asus.Writes);
        Assert.Empty(ventus.Writes);
    }
}

public class CorsairRamTests
{
    /// <summary>A memory bus with a Corsair stick at 0x19 and an unrelated chip at 0x50 that must never be written.</summary>
    private sealed class FakeSmbus : ISmbus, IDisposable
    {
        public List<(byte Address, byte Command, byte[] Data)> Writes { get; } = new();
        public bool Blocks = true;
        public ushort Product = 0x0700;
        private int _infoAt;
        private byte[] Info()
        {
            var d = new byte[32];
            d[0] = 0x1C; d[1] = 0x1B; d[2] = (byte)Product; d[3] = (byte)(Product >> 8); d[28] = 4;
            return d;
        }
        public string? Unavailable => null;
        public IDisposable Hold() => this;
        public void Dispose() { }
        public byte ReadByteData(byte address, byte command)
        {
            if (address != 0x19) throw new IOException("no answer");
            return command switch
            {
                0x43 => 0x1B, 0x44 => 0x04,
                0x40 => Info()[_infoAt++ % 32],
                0x42 => CorsairRamLights.Crc8(Info()),
                _ => 0,
            };
        }
        public void WriteByteData(byte address, byte command, byte value) { if (command == 0x21) _infoAt = 0; Writes.Add((address, command, [value])); }
        public void WriteWordData(byte address, byte command, ushort value) => Writes.Add((address, command, [(byte)value, (byte)(value >> 8)]));
        public void WriteBlockData(byte address, byte command, ReadOnlySpan<byte> data)
        {
            if (!Blocks) throw new NotSupportedException();
            Writes.Add((address, command, data.ToArray()));
        }
    }

    [Fact]
    public void Stick_is_found_by_reading_and_gets_one_block_per_frame()
    {
        var bus = new FakeSmbus();
        var ram = new CorsairRamLights(bus, () => true);
        var stick = ram.Discover().Single();
        Assert.Equal("Corsair Vengeance RGB DDR5 stick 1", stick.Name);
        Assert.Equal(10, stick.FrameLeds);
        Assert.All(bus.Writes, w => Assert.Equal(0x19, w.Address));   // only the chip that identified itself

        bus.Writes.Clear();
        var leds = new Rgb[10];
        leds[0] = new Rgb(1, 2, 3);
        stick.SetLeds(leds);
        var (address, command, data) = bus.Writes.Single();
        Assert.Equal((0x19, 0x31, 32), (address, command, data.Length));
        Assert.Equal(new byte[] { 10, 1, 2, 3 }, data[..4]);
        Assert.Equal(CorsairRamLights.Crc8(data.AsSpan(0, 31)), data[31]);
    }

    [Fact]
    public void Crc_matches_the_standard_crc8()
    {
        Assert.Equal(0xF4, CorsairRamLights.Crc8("123456789"u8));
    }

    [Fact]
    public void Unknown_sticks_are_left_alone_and_word_writes_carry_the_same_bytes()
    {
        var unknown = new FakeSmbus { Product = 0x7777 };
        var ram = new CorsairRamLights(unknown, () => true);
        Assert.Empty(ram.Discover());
        Assert.Contains("1B1C:7777", ram.Status);

        var bus = new FakeSmbus { Blocks = false };
        var stick = new CorsairRamLights(bus, () => true).Discover().Single();
        bus.Writes.Clear();
        stick.SetColor(new Rgb(0xAB, 0xCD, 0xEF));
        // First group: bytes 0 and 1 as a word, byte 2 split over the two command bytes, bytes 3 and 4 as a word.
        Assert.Equal(0x90 | 0x0D, bus.Writes[0].Command);
        Assert.Equal(new byte[] { 10, 0xAB }, bus.Writes[0].Data);
        Assert.Equal(0xA0 | 0x0C, bus.Writes[1].Command);
        Assert.Equal(new byte[] { 0xEF, 0xAB }, bus.Writes[1].Data);
        Assert.Equal(13, bus.Writes.Count);   // 32 bytes: six groups of five as two writes each, then the last two bytes
    }
}

