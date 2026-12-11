using System.Text.Json;

namespace Surround.Engine.Config;

/// <summary>
/// A listening scenario (tray menu "Senaryo"): which speakers are muted. Positions, delays and gains are left alone;
/// switching only turns speakers on or off (e.g. "Senaryo 1": rear speakers off, "Senaryo 2": everything on).
/// </summary>
public sealed record Scenario
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    /// <summary>Speaker ids (config <c>speakers[].id</c>) muted in this scenario; every other speaker is on.</summary>
    public List<string> Muted { get; init; } = new();
}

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

    /// <summary>A new scenario remembering the speakers muted right now, appended to <paramref name="list"/>; null when full.</summary>
    public static List<Scenario>? Add(IReadOnlyList<Scenario> list, SurroundConfig cfg)
    {
        if (list.Count >= MaxCount) return null;
        var sc = new Scenario { Id = "s-" + Guid.NewGuid().ToString("N")[..8], Name = NextName(list), Muted = CurrentMuted(cfg).ToList() };
        return [.. list, sc];
    }

    /// <summary>Speaker ids muted right now.</summary>
    public static HashSet<string> CurrentMuted(SurroundConfig cfg) =>
        cfg.Speakers.Where(s => s.Mute).Select(SpeakerId).OfType<string>().ToHashSet();

    /// <summary>The scenario whose mute set equals the config's (ids of removed speakers ignored), or null.</summary>
    public static string? ActiveId(IReadOnlyList<Scenario> scenarios, SurroundConfig cfg)
    {
        var ids = cfg.Speakers.Select(SpeakerId).OfType<string>().ToHashSet();
        var current = CurrentMuted(cfg);
        foreach (var sc in scenarios)
            if (sc.Muted.Where(ids.Contains).ToHashSet().SetEquals(current)) return sc.Id;
        return null;
    }

    /// <summary>
    /// Mutes the scenario's speakers and unmutes the others. Returns the speakers whose state changed (id → muted);
    /// empty when the config already matched.
    /// </summary>
    public static Dictionary<string, bool> Apply(SurroundConfig cfg, Scenario scenario)
    {
        var muted = scenario.Muted.ToHashSet();
        var changed = new Dictionary<string, bool>();
        foreach (var s in cfg.Speakers)
        {
            if (SpeakerId(s) is not { } id) continue;
            bool mute = muted.Contains(id);
            if (s.Mute == mute) continue;
            s.Mute = mute;
            changed[id] = mute;
        }
        return changed;
    }

    private static string? Str(SpeakerConfig s, string name) =>
        s.Extra is not null && s.Extra.TryGetValue(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
