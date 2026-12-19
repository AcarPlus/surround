using System.Text.Json;

namespace Surround.Engine.Config;

/// <summary>
/// A listening scenario (tray menu "Senaryo"): which speakers are muted and how loud each one is. Positions and delays
/// are left alone (e.g. "Senaryo 1": rear speakers off, "Senaryo 2": everything on, front quieter).
/// </summary>
public sealed record Scenario
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    /// <summary>Speaker ids (config <c>speakers[].id</c>) muted in this scenario; every other speaker is on.</summary>
    public List<string> Muted { get; init; } = new();
    /// <summary>Speaker id → gain (dB) in this scenario; null until first recorded. Speakers not listed keep their gain.</summary>
    public Dictionary<string, double>? Gains { get; init; }
}

/// <summary>A speaker's state after a scenario changed it.</summary>
public sealed record ScenarioChange(bool Mute, double GainDb);

/// <summary>Builds, matches and applies <see cref="Scenario"/>s against a <see cref="SurroundConfig"/>.</summary>
public static class ScenarioCatalog
{
    public const string FirstId = "s1";
    public const string SecondId = "s2";
    private const string NamePrefix = "Senaryo ";
    public const int MaxCount = 12;

    /// <summary>The speaker's UI id (<c>speakers[].id</c>), or null.</summary>
    public static string? SpeakerId(SpeakerConfig s) => Str(s, "id");

    /// <summary>
    /// First-use scenarios: "Senaryo 1" plays only the device of the center speaker and mutes the rest,
    /// "Senaryo 2" plays everything. Without a center speaker "Senaryo 1" keeps the speakers muted right now.
    /// </summary>
    public static List<Scenario> Defaults(SurroundConfig cfg)
    {
        var center = cfg.Speakers.FirstOrDefault(s => Str(s, "role") == "center");
        var deskMuted = cfg.Speakers
            .Where(s => center is not null
                ? !string.Equals(s.OutputDeviceId, center.OutputDeviceId, StringComparison.OrdinalIgnoreCase)
                : s.Mute)
            .Select(SpeakerId).OfType<string>().ToList();
        return
        [
            new Scenario { Id = FirstId, Name = NamePrefix + "1", Muted = deskMuted },
            new Scenario { Id = SecondId, Name = NamePrefix + "2", Muted = new() },
        ];
    }

    /// <summary>0.7.3 seeded personal names ("Masa", "Yatak"); they become "Senaryo 1/2". Null when nothing changed.</summary>
    public static List<Scenario>? Migrate(IReadOnlyList<Scenario> list)
    {
        static string? Renamed(Scenario s) => (s.Id, s.Name) switch
        {
            ("masa", "Masa") => NamePrefix + "1",
            ("yatak", "Yatak") => NamePrefix + "2",
            _ => null,
        };
        if (!list.Any(s => Renamed(s) is not null)) return null;
        return list.Select(s => Renamed(s) is { } n ? s with { Name = n } : s).ToList();
    }

    /// <summary>"Senaryo N" with N one past the highest number in use (1 for an empty list).</summary>
    public static string NextName(IReadOnlyList<Scenario> list)
    {
        int max = 0;
        foreach (var s in list)
            if (s.Name.StartsWith(NamePrefix, StringComparison.Ordinal) && int.TryParse(s.Name[NamePrefix.Length..], out var n) && n > max)
                max = n;
        return NamePrefix + (max + 1);
    }

    /// <summary>A new scenario remembering the mutes and gains of right now, appended to <paramref name="list"/>; null when full.</summary>
    public static List<Scenario>? Add(IReadOnlyList<Scenario> list, SurroundConfig cfg)
    {
        if (list.Count >= MaxCount) return null;
        var sc = new Scenario { Id = "s-" + Guid.NewGuid().ToString("N")[..8], Name = NextName(list), Muted = CurrentMuted(cfg).ToList(), Gains = CurrentGains(cfg) };
        return [.. list, sc];
    }

    /// <summary>Speaker ids muted right now.</summary>
    public static HashSet<string> CurrentMuted(SurroundConfig cfg) =>
        cfg.Speakers.Where(s => s.Mute).Select(SpeakerId).OfType<string>().ToHashSet();

    /// <summary>Every speaker's gain right now (speaker id → dB).</summary>
    public static Dictionary<string, double> CurrentGains(SurroundConfig cfg)
    {
        var gains = new Dictionary<string, double>();
        foreach (var s in cfg.Speakers)
            if (SpeakerId(s) is { } id) gains[id] = s.GainDb;
        return gains;
    }

    /// <summary>
    /// The scenario whose mute set equals the config's (ids of removed speakers ignored), or null. Scenarios may differ
    /// in gains only, so the one applied last (<paramref name="lastId"/>) wins when several match.
    /// </summary>
    public static string? ActiveId(IReadOnlyList<Scenario> scenarios, SurroundConfig cfg, string? lastId = null)
    {
        var ids = cfg.Speakers.Select(SpeakerId).OfType<string>().ToHashSet();
        var current = CurrentMuted(cfg);
        string? first = null;
        foreach (var sc in scenarios)
        {
            if (!sc.Muted.Where(ids.Contains).ToHashSet().SetEquals(current)) continue;
            if (sc.Id == lastId) return sc.Id;
            first ??= sc.Id;
        }
        return first;
    }

    /// <summary>
    /// The scenario after the current one, in menu order and wrapping around; null for an empty list. When the mutes match
    /// none (a speaker was switched by hand) it goes on from the one applied last.
    /// </summary>
    public static Scenario? Next(IReadOnlyList<Scenario> scenarios, SurroundConfig cfg, string? lastId = null)
    {
        if (scenarios.Count == 0) return null;
        var current = ActiveId(scenarios, cfg, lastId) ?? lastId;
        int i = -1;
        for (int k = 0; k < scenarios.Count; k++)
            if (scenarios[k].Id == current) { i = k; break; }
        return scenarios[(i + 1) % scenarios.Count];
    }

    /// <summary>
    /// Before leaving the active scenario: it remembers the gains of right now, so levels set while it was on come back
    /// with it. A scenario that merely has the same mutes (not applied last) only takes them when it has none yet.
    /// </summary>
    public static List<Scenario> Capture(IReadOnlyList<Scenario> scenarios, SurroundConfig cfg, string? lastId)
    {
        var active = ActiveId(scenarios, cfg, lastId);
        return scenarios
            .Select(s => s.Id == active && (s.Id == lastId || s.Gains is null) ? s with { Gains = CurrentGains(cfg) } : s)
            .ToList();
    }

    /// <summary>
    /// Mutes the scenario's speakers, unmutes the others and sets the recorded gains. Returns the speakers whose state
    /// changed (id → new state); empty when the config already matched.
    /// </summary>
    public static Dictionary<string, ScenarioChange> Apply(SurroundConfig cfg, Scenario scenario)
    {
        var muted = scenario.Muted.ToHashSet();
        var changed = new Dictionary<string, ScenarioChange>();
        foreach (var s in cfg.Speakers)
        {
            if (SpeakerId(s) is not { } id) continue;
            bool mute = muted.Contains(id);
            double gain = scenario.Gains is not null && scenario.Gains.TryGetValue(id, out var g) ? g : s.GainDb;
            if (s.Mute == mute && s.GainDb == gain) continue;
            s.Mute = mute;
            if (s.GainDb != gain)
            {
                s.GainDb = gain;
                SetGainManual(s);
            }
            changed[id] = new ScenarioChange(mute, gain);
        }
        return changed;
    }

    /// <summary>The page recomputes gains marked automatic (<c>auto.gain</c>); one set by a scenario must not be.</summary>
    private static void SetGainManual(SpeakerConfig s)
    {
        if (s.Extra is null) return;
        bool delay = !(s.Extra.TryGetValue("auto", out var a) && a.ValueKind == JsonValueKind.Object
            && a.TryGetProperty("delay", out var d) && d.ValueKind == JsonValueKind.False);
        s.Extra["auto"] = JsonSerializer.SerializeToElement(new { delay, gain = false });
    }

    private static string? Str(SpeakerConfig s, string name) =>
        s.Extra is not null && s.Extra.TryGetValue(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
