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
    public void ApplyOnlyTogglesMuteAndReportsChanges()
    {
        var cfg = SurroundConfig.Parse(Json);
        var list = ScenarioCatalog.Defaults(cfg);

        var changed = ScenarioCatalog.Apply(cfg, list[1]); // Senaryo 2
        Assert.Equal(new Dictionary<string, bool> { ["r"] = false, ["l"] = false }, changed);
        Assert.All(cfg.Speakers, s => Assert.False(s.Mute));
        // Positions, delays and gains stay as calibrated.
        Assert.Equal(43.84, cfg.Speakers[0].DelayMs);
        Assert.Equal(12, cfg.Speakers[0].GainDb);

        Assert.Empty(ScenarioCatalog.Apply(cfg, list[1]));

        changed = ScenarioCatalog.Apply(cfg, list[0]); // Senaryo 1
        Assert.Equal(new Dictionary<string, bool> { ["r"] = true, ["l"] = true }, changed);
        Assert.False(cfg.Speakers[2].Mute);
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
            store.Update(s => s with { Scenarios = list });
            var back = store.Load().Scenarios!;
            Assert.Equal(list.Select(s => (s.Id, s.Name, string.Join(",", s.Muted))), back.Select(s => (s.Id, s.Name, string.Join(",", s.Muted))));
            // The page's settings save keeps them.
            store.Update(s => s.WithUserSettings(new AppSettings { MinimizeToTray = false }));
            Assert.Equal(2, store.Load().Scenarios!.Count);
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
        Assert.NotEqual(next[0].Id, next[1].Id);
        Assert.Equal("Senaryo 1", ScenarioCatalog.NextName([]));

        var full = Enumerable.Range(0, ScenarioCatalog.MaxCount).Select(i => new Scenario { Id = $"i{i}", Name = $"Senaryo {i + 1}" }).ToList();
        Assert.Null(ScenarioCatalog.Add(full, cfg));
    }
}
