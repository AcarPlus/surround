using Surround.Engine.Config;

namespace Surround.Engine.Tests;

public class ScenarioCatalogTests
{
    // Sample room: two speakers on the HDMI "2.1" device (rear pair), a Bluetooth speaker as center.
    private const string Json = """
    {
      "source": { "deviceId": "SRC", "mode": "loopback" },
      "outputs": [ { "deviceId": "HDMI" }, { "deviceId": "BEATS" } ],
      "speakers": [
        { "id": "r", "role": "left", "name": "Yan sağ", "outputDeviceId": "HDMI", "deviceChannel": 1, "source": { "FL": 1 }, "delayMs": 43.84, "gainDb": 12, "mute": true },
        { "id": "l", "role": "right", "name": "Yan sol", "outputDeviceId": "hdmi", "deviceChannel": 2, "source": { "FR": 1 }, "delayMs": 43.02, "gainDb": 12, "mute": true },
        { "id": "c", "role": "center", "name": "Orta", "outputDeviceId": "BEATS", "deviceChannel": 1, "source": { "FC": 1 }, "mute": false }
      ]
    }
    """;

    [Fact]
    public void DefaultsMuteEverythingOffTheCenterDeviceAtTheDesk()
    {
        var list = ScenarioCatalog.Defaults(SurroundConfig.Parse(Json));
        Assert.Equal(["Senaryo 1", "Senaryo 2"], list.Select(s => s.Name));
        Assert.Equal(["r", "l"], list[0].Muted);
        Assert.Empty(list[1].Muted);
    }

    [Fact]
    public void DefaultsWithoutCenterKeepTheCurrentMutes()
    {
        var cfg = SurroundConfig.Parse(Json);
        cfg.Speakers[2].Extra!.Remove("role");
        cfg.Speakers[0].Mute = false;
        cfg.Speakers[1].Mute = false;
        cfg.Speakers[2].Mute = true;
        var list = ScenarioCatalog.Defaults(cfg);
        Assert.Equal(["c"], list[0].Muted);
    }

    [Fact]
    public void NextStepsThroughTheListAndWraps()
    {
        var cfg = SurroundConfig.Parse(Json); // mutes match Senaryo 1
        var list = ScenarioCatalog.Add(ScenarioCatalog.Defaults(cfg), cfg)!; // Senaryo 3: same mutes as Senaryo 1
        Assert.Equal("Senaryo 2", ScenarioCatalog.Next(list, cfg)!.Name);
        Assert.Equal("Senaryo 1", ScenarioCatalog.Next(list, cfg, list[2].Id)!.Name);

        ScenarioCatalog.Apply(cfg, list[1]);
        Assert.Equal("Senaryo 3", ScenarioCatalog.Next(list, cfg, list[1].Id)!.Name);
    }

    [Fact]
    public void NextGoesOnFromTheLastAppliedOneWhenAMuteWasChangedByHand()
    {
        var cfg = SurroundConfig.Parse(Json);
        var list = ScenarioCatalog.Defaults(cfg);
        cfg.Speakers[0].Mute = false;
        Assert.Equal("Senaryo 2", ScenarioCatalog.Next(list, cfg, ScenarioCatalog.FirstId)!.Name);
        Assert.Equal("Senaryo 1", ScenarioCatalog.Next(list, cfg)!.Name);
        Assert.Null(ScenarioCatalog.Next([], cfg, ScenarioCatalog.FirstId));
    }

    [Fact]
    public void ActiveScenarioFollowsTheMutes()
    {
        var cfg = SurroundConfig.Parse(Json);
        var list = ScenarioCatalog.Defaults(cfg);
        Assert.Equal(ScenarioCatalog.FirstId, ScenarioCatalog.ActiveId(list, cfg));

        cfg.Speakers[0].Mute = false;
        Assert.Null(ScenarioCatalog.ActiveId(list, cfg));

        cfg.Speakers[1].Mute = false;
        Assert.Equal(ScenarioCatalog.SecondId, ScenarioCatalog.ActiveId(list, cfg));
    }

    [Fact]
    public void ApplyWithoutRecordedGainsOnlyTogglesMute()
    {
        var cfg = SurroundConfig.Parse(Json);
        var list = ScenarioCatalog.Defaults(cfg);

        var changed = ScenarioCatalog.Apply(cfg, list[1]); // Senaryo 2
        Assert.Equal(new Dictionary<string, ScenarioChange> { ["r"] = new(false, 12), ["l"] = new(false, 12) }, changed);
        Assert.All(cfg.Speakers, s => Assert.False(s.Mute));
        // Positions, delays and gains stay as calibrated.
        Assert.Equal(43.84, cfg.Speakers[0].DelayMs);
        Assert.Equal(12, cfg.Speakers[0].GainDb);

        Assert.Empty(ScenarioCatalog.Apply(cfg, list[1]));

        changed = ScenarioCatalog.Apply(cfg, list[0]); // Senaryo 1
        Assert.Equal(new Dictionary<string, ScenarioChange> { ["r"] = new(true, 12), ["l"] = new(true, 12) }, changed);
        Assert.False(cfg.Speakers[2].Mute);
    }

    private static double Gain(SurroundConfig cfg, string id) => cfg.Speakers.Single(s => ScenarioCatalog.SpeakerId(s) == id).GainDb;

    /// <summary>What the tray does: the scenario being left keeps its gains, then the new one is applied.</summary>
    private static List<Scenario> Switch(List<Scenario> list, SurroundConfig cfg, ref string? last, string to)
    {
        list = ScenarioCatalog.Capture(list, cfg, last);
        ScenarioCatalog.Apply(cfg, list.Single(s => s.Id == to));
        last = to;
        return list;
    }

    [Fact]
    public void EachScenarioKeepsItsOwnGains()
    {
        var cfg = SurroundConfig.Parse(Json); // Senaryo 1, center at 0 dB
        var list = ScenarioCatalog.Defaults(cfg);
        string? last = null;

        list = Switch(list, cfg, ref last, ScenarioCatalog.SecondId);
        cfg.Speakers[2].GainDb = -16; // set while Senaryo 2 plays

        list = Switch(list, cfg, ref last, ScenarioCatalog.FirstId);
        Assert.Equal(0, Gain(cfg, "c"));

        list = Switch(list, cfg, ref last, ScenarioCatalog.SecondId);
        Assert.Equal(-16, Gain(cfg, "c"));
        Assert.Equal(12, Gain(cfg, "r"));
        Assert.Equal(12, Gain(cfg, "l"));

        // Choosing the active one again keeps an edit instead of undoing it.
        cfg.Speakers[2].GainDb = -10;
        Switch(list, cfg, ref last, ScenarioCatalog.SecondId);
        Assert.Equal(-10, Gain(cfg, "c"));
    }

    [Fact]
    public void AGainSetByAScenarioIsNoLongerAutomatic()
    {
        var cfg = SurroundConfig.Parse(Json.Replace("\"id\": \"c\",", "\"id\": \"c\", \"auto\": { \"delay\": false, \"gain\": true },"));
        ScenarioCatalog.Apply(cfg, new Scenario { Muted = ["r", "l"], Gains = new() { ["c"] = 0 } });
        Assert.True(cfg.Speakers[2].Extra!["auto"].GetProperty("gain").GetBoolean()); // nothing changed
        ScenarioCatalog.Apply(cfg, new Scenario { Muted = ["r", "l"], Gains = new() { ["c"] = -16 } });
        var auto = SurroundConfig.Parse(cfg.ToJson()).Speakers[2].Extra!["auto"];
        Assert.False(auto.GetProperty("gain").GetBoolean());
        Assert.False(auto.GetProperty("delay").GetBoolean());
    }

    [Fact]
    public void RecordedGainsAreNotOverwrittenByAScenarioThatOnlyLooksActive()
    {
        var cfg = SurroundConfig.Parse(Json);
        List<Scenario> list =
        [
            new() { Id = "a", Muted = ["r", "l"], Gains = new() { ["c"] = -3 } },
            new() { Id = "b", Muted = ["r", "l"], Gains = new() { ["c"] = -6 } },
        ];
        // Never applied: the mutes match by chance, the recorded gains stay.
        Assert.Equal(-3, ScenarioCatalog.Capture(list, cfg, null)[0].Gains!["c"]);
        // Same mutes, different gains: the one applied last is the active one and the only one that is updated.
        Assert.Equal("b", ScenarioCatalog.ActiveId(list, cfg, "b"));
        var next = ScenarioCatalog.Capture(list, cfg, "b");
        Assert.Equal(-3, next[0].Gains!["c"]);
        Assert.Equal(0, next[1].Gains!["c"]);
        // Its mutes no longer match: the gains belong to no scenario.
        cfg.Speakers[0].Mute = false;
        Assert.Equal(-6, ScenarioCatalog.Capture(list, cfg, "b")[1].Gains!["c"]);
    }

    [Fact]
    public void ScenariosRoundTripInAppSettings()
    {
        var dir = Path.Combine(Path.GetTempPath(), "surround-sc-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new AppSettingsStore(Path.Combine(dir, "app.json"));
            Assert.Null(store.Load().Scenarios);
            var list = ScenarioCatalog.Defaults(SurroundConfig.Parse(Json));
            list[1] = list[1] with { Gains = new() { ["c"] = -16, ["r"] = 12 } };
            store.Update(s => s with { Scenarios = list, ActiveScenarioId = list[1].Id });
            var back = store.Load().Scenarios!;
            Assert.Equal(list.Select(s => (s.Id, s.Name, string.Join(",", s.Muted))), back.Select(s => (s.Id, s.Name, string.Join(",", s.Muted))));
            Assert.Null(back[0].Gains);
            Assert.Equal(list[1].Gains, back[1].Gains);
            // The page's settings save keeps them.
            store.Update(s => s.WithUserSettings(new AppSettings { MinimizeToTray = false }));
            Assert.Equal(2, store.Load().Scenarios!.Count);
            Assert.Equal(list[1].Id, store.Load().ActiveScenarioId);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void OldPersonalNamesAreRenamed()
    {
        var old = new List<Scenario>
        {
            new() { Id = "masa", Name = "Masa", Muted = ["r"] },
            new() { Id = "yatak", Name = "Yatak" },
            new() { Id = "x", Name = "Masa" },
        };
        var list = ScenarioCatalog.Migrate(old)!;
        Assert.Equal(["Senaryo 1", "Senaryo 2", "Masa"], list.Select(s => s.Name));
        Assert.Equal(["r"], list[0].Muted);
        Assert.Null(ScenarioCatalog.Migrate(list));
    }

    [Fact]
    public void AddNamesTheNextNumberAndKeepsCurrentMutes()
    {
        var cfg = SurroundConfig.Parse(Json);
        var list = ScenarioCatalog.Defaults(cfg);
        list.RemoveAt(0); // only "Senaryo 2" left
        var next = ScenarioCatalog.Add(list, cfg)!;
        Assert.Equal(["Senaryo 2", "Senaryo 3"], next.Select(s => s.Name));
        Assert.Equal(["l", "r"], next[1].Muted.Order());
        Assert.Equal(ScenarioCatalog.CurrentGains(cfg), next[1].Gains);
        Assert.NotEqual(next[0].Id, next[1].Id);
        Assert.Equal("Senaryo 1", ScenarioCatalog.NextName([]));

        var full = Enumerable.Range(0, ScenarioCatalog.MaxCount).Select(i => new Scenario { Id = $"i{i}", Name = $"Senaryo {i + 1}" }).ToList();
        Assert.Null(ScenarioCatalog.Add(full, cfg));
    }
}
