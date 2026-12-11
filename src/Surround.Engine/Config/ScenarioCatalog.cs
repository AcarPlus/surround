using System.Text.Json;

namespace Surround.Engine.Config;

/// <summary>
/// A listening scenario (tray menu "Senaryo"): which speakers are muted. Positions, delays and gains are left alone;
/// switching only turns speakers on or off (e.g. "Masa": rear 2.0 off, "Yatak": everything on).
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
    public const string DeskId = "masa";
    public const string BedId = "yatak";

    /// <summary>The speaker's UI id (<c>speakers[].id</c>), or null.</summary>
    public static string? SpeakerId(SpeakerConfig s) => Str(s, "id");

    /// <summary>
    /// First-use scenarios: "Masa" plays only the device of the center speaker (the Beats) and mutes the rest,
    /// "Yatak" plays everything. Without a center speaker "Masa" keeps the speakers muted right now.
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
            new Scenario { Id = DeskId, Name = "Masa", Muted = deskMuted },
            new Scenario { Id = BedId, Name = "Yatak", Muted = new() },
        ];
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
