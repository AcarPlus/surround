using System.Text.Json;
using Surround.Engine;
using Surround.Engine.Audio;
using Surround.Engine.Calibration;
using Surround.Engine.Config;

namespace Surround.Desktop.Bridge;

public sealed record DeviceDto(string Id, string Name, string Kind, string Flow, int Channels, int SampleRate, bool IsDefault, bool HandsFree = false);

/// <summary>The SurroundApi (ui/src/api/client.ts) implemented against the real engine. Transport-agnostic.</summary>
public sealed partial class SurroundBackend : IDisposable
{
    private const double ToneSeconds = 2;

    private readonly ConfigStore _store;
    private readonly EngineHost _host = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CancellationTokenSource? _toneCts;
    private CancellationTokenSource? _calCts;
    private string? _runningFingerprint;
    private readonly AppSettingsStore _settings;
    private readonly DefaultDeviceGuard _guard;
    private int _disposed;

    public event Action<IReadOnlyList<SinkStatusDto>>? Status { add => _host.StatusChanged += value; remove => _host.StatusChanged -= value; }
    public event Action<float[]>? Levels { add => _host.LevelsChanged += value; remove => _host.LevelsChanged -= value; }
    public event Action<EngineInfoDto>? Info { add => _host.InfoChanged += value; remove => _host.InfoChanged -= value; }
    public event Action<string>? EngineError { add => _host.Error += value; remove => _host.Error -= value; }

    /// <summary>Raised after the engine started or stopped (or failed to restart), on a worker thread.</summary>
    public event Action<bool>? RunningChanged;
    /// <summary>Raised after <c>saveAppSettings</c>, on a worker thread.</summary>
    public event Action<AppSettings>? SettingsChanged;
    /// <summary>Calibration progress (<c>calibrate</c>), on a worker thread.</summary>
    public event Action<CalibrationProgress>? CalibrationProgress;
    /// <summary>Raised after every config save (page or tray), on a worker thread.</summary>
    public event Action<SurroundConfig>? ConfigSaved;
    /// <summary>A profile was applied from the tray (not by the page), on a worker thread.</summary>
    public event Action<string>? ProfileApplied;
    /// <summary>A scenario was applied from the tray: speaker id → new state (only the ones that changed) and its name, on a worker thread.</summary>
    public event Action<IReadOnlyDictionary<string, ScenarioChange>, string>? ScenarioApplied;
    /// <summary>The page asked to install the downloaded update; the window exits so the updater can run.</summary>
    public event Action? UpdateRestartRequested;

    /// <summary>Automatic updates from the GitHub releases; the window starts the background checks.</summary>
    public AppUpdater Updater { get; } = new();

    public SurroundBackend(ConfigStore? store = null, AppSettingsStore? settings = null, DefaultDeviceGuard? guard = null)
    {
        _store = store ?? new ConfigStore();
        _settings = settings ?? new AppSettingsStore(AppPaths.AppSettingsFile);
        _guard = guard ?? new DefaultDeviceGuard(new WasapiDefaultDeviceSwitcher(), _settings,
            msg => { System.Diagnostics.Debug.WriteLine(msg); _host.ReportError(msg); });
        StartRecovery();
        ConfigSaved += OnConfigSavedForVolume;
    }

    public AppSettingsStore Settings => _settings;
    /// <summary>Running, or stopped by a device change and waiting to restart (the user has not stopped it).</summary>
    public bool IsRunning => _host.IsRunning || EngineState.State != EngineStateDto.StoppedName;

    /// <summary>Dispatches a JSON-RPC method. <paramref name="args"/> is the positional params array.</summary>
    public async Task<object?> InvokeAsync(string method, JsonElement args)
    {
        switch (method)
        {
            case "listDevices": return await Task.Run(ListDevices);
            case "getConfig": return await Task.Run(GetConfig);
            case "takeConfigNotice": return _store.TakeNotice() is { } n ? new { backupPath = n.BackupPath } : null;
            case "startWithoutMissing": await StartWithoutMissingAsync(); return null;
            case "openLogFolder": OpenLogFolder(); return null;
            case "resetConfig": await Task.Run(_store.ResetToDefault); return null;
            case "saveConfig": return await SaveConfigAsync(Arg(args, 0));
            case "start": await StartAsync(); return null;
            case "stop": await StopAsync(); return null;
            case "getAppSettings": return await Task.Run(GetAppSettings);
            case "saveAppSettings": await SaveAppSettingsAsync(Arg(args, 0)); return null;
            case "getStatus": return _host.LastStatus;
            case "getEngineState": return EngineState;
            case "playTone": return await Task.Run(() => PlayTone(Arg(args, 0).GetString() ?? "", Arg(args, 1).GetInt32()));
            case "openSoundPanel": OpenSoundPanel(); return null;
            case "demoStart": return await _host.StartDemoAsync(DemoSceneOf(Arg(args, 0).GetString()));
            case "demoStop": await _host.StopDemoAsync(); return null;
            case "cableSetup": return await CableSetupAsync();
            case "calibrate": return await CalibrateAsync(Arg(args, 0));
            case "cancelCalibration": Volatile.Read(ref _calCts)?.Cancel(); return null;
            case "getVolume" or "setVolume" or "setMute": return await VolumeAsync(method, args);
            case "getUpdate": return Updater.State;
            case "startupMark": StartupTrace.Mark("ui-" + (Arg(args, 0).GetString() ?? "?")); return null;
            case "checkUpdate": return await Updater.CheckAsync();
            case "applyUpdate":
                if (Updater.State.State != "ready") throw new BridgeException("Uygulanacak indirilmiş güncelleme yok.");
                UpdateRestartRequested?.Invoke();
                return null;
            case "phoneLinkStart" or "phoneLinkStop" or "phoneLinkStatus" or "phoneLinkPrompt" or "phoneLinkAllowFirewall": return await PhoneLinkAsync(method, args);
            default: throw new BridgeException($"Bilinmeyen yöntem: {method}");
        }
    }

    private static Surround.Engine.Dsp.DemoScene DemoSceneOf(string? id) => id switch
    {
        "orbit" => Surround.Engine.Dsp.DemoScene.Orbit,
        "pingpong" => Surround.Engine.Dsp.DemoScene.PingPong,
        "flyby" => Surround.Engine.Dsp.DemoScene.Flyby,
        "speakers" => Surround.Engine.Dsp.DemoScene.Speakers,
        _ => throw new BridgeException($"Bilinmeyen ses turu sahnesi: {id}"),
    };

    private static void OpenLogFolder()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.LogDir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{AppPaths.LogDir}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { throw new BridgeException($"Kayıt klasörü açılamadı: {ex.Message}"); }
    }

    private static JsonElement Arg(JsonElement args, int i) =>
        args.ValueKind == JsonValueKind.Array && args.GetArrayLength() > i
            ? args[i]
            : throw new BridgeException($"Eksik parametre ({i + 1}. argüman).");

    // ---- devices ----

    public static List<DeviceDto> ListDevices()
    {
        return DeviceEnumeration.List(includeInactive: false)
            .Select(d => new DeviceDto(
                d.Id, d.Name,
                d.Bluetooth ? "bluetooth" : d.Channels > 2 ? "multichannel" : "local", // "network" reserved
                d.Flow == DeviceFlow.Render ? "render" : "capture",
                d.Channels, d.SampleRate, d.IsDefault, d.HandsFree))
            .ToList();
    }

    // ---- config ----

    public JsonElement GetConfig()
    {
        var cfg = _store.Load();
        using var doc = JsonDocument.Parse(cfg.ToJson());
        return doc.RootElement.Clone();
    }

    private async Task<object?> SaveConfigAsync(JsonElement doc)
    {
        SurroundConfig cfg;
        try { cfg = SurroundConfig.Parse(doc.GetRawText()); }
        catch (JsonException ex) { throw new BridgeException($"Yapılandırma okunamadı: {ex.Message}"); }

        return await SaveCoreAsync(cfg, edit: null);
    }

    /// <summary>
    /// Tray menu: applies a stored sound profile (<see cref="ProfileCatalog.Apply"/>) to the saved config and, when
    /// the engine runs, to the live sound. Returns false for an unknown profile. The page hears of it via <see cref="ProfileApplied"/>.
    /// </summary>
    public async Task<bool> ApplyProfileAsync(string id)
    {
        bool applied = false;
        try { await SaveCoreAsync(null, c => applied = ProfileCatalog.Apply(c, id)); }
        finally
        {
            // Saved even when applying to the live sound failed: the page must still follow the stored config.
            if (applied) ProfileApplied?.Invoke(id);
        }
        return applied;
    }

    /// <summary>The profiles and the selected one, as stored (for the tray menu).</summary>
    public (List<ProfileEntry> Profiles, string? ActiveId) GetProfiles()
    {
        var cfg = _store.Load();
        return (ProfileCatalog.List(cfg), ProfileCatalog.ActiveId(cfg));
    }

    /// <summary>The scenarios (seeded on first use) and the one the current mutes match, for the tray menu.</summary>
    public (List<Scenario> Scenarios, string? ActiveId) GetScenarios() => GetScenarios(_store.Load());

    public (List<Scenario> Scenarios, string? ActiveId) GetScenarios(SurroundConfig cfg)
    {
        var settings = _settings.Load();
        var list = settings.Scenarios;
        if (list is null)
        {
            var seeded = ScenarioCatalog.Defaults(cfg);
            list = _settings.Update(s => s with { Scenarios = s.Scenarios ?? seeded }).Scenarios!;
        }
        else if (ScenarioCatalog.Migrate(list) is { } renamed)
        {
            list = _settings.Update(s => s with { Scenarios = s.Scenarios is { } cur ? ScenarioCatalog.Migrate(cur) ?? cur : renamed }).Scenarios!;
        }
        return (list, ScenarioCatalog.ActiveId(list, cfg, settings.ActiveScenarioId));
    }

    /// <summary>
    /// Tray menu: turns speakers on/off and sets their gains as the scenario says (positions and delays untouched), saves
    /// and, when the engine runs, plays it. The scenario being left remembers its current gains first. Returns false for an unknown scenario. The page hears of it via <see cref="ScenarioApplied"/>.
    /// </summary>
    public async Task<bool> ApplyScenarioAsync(string id)
    {
        var (list, _) = GetScenarios();
        if (list.FirstOrDefault(s => s.Id == id) is not { } sc) return false;
        Dictionary<string, ScenarioChange> changed = new();
        try
        {
            await SaveCoreAsync(null, c =>
            {
                var next = _settings.Update(s => s with
                {
                    Scenarios = ScenarioCatalog.Capture(s.Scenarios ?? list, c, s.ActiveScenarioId),
                    ActiveScenarioId = id,
                });
                changed = ScenarioCatalog.Apply(c, next.Scenarios!.FirstOrDefault(s => s.Id == id) ?? sc);
                return true;
            });
        }
        finally
        {
            // Saved even when the engine could not restart: the page must still follow the stored config.
            if (changed.Count > 0) ScenarioApplied?.Invoke(changed, sc.Name);
            AppLog.Info($"Senaryo: {sc.Name} ({changed.Count} hoparlör değişti)");
        }
        return true;
    }

    /// <summary>The scenario a "next" request (<see cref="RemoteControl"/>) goes to; null when there is none.</summary>
    public Scenario? NextScenario()
    {
        var cfg = _store.Load();
        var (list, _) = GetScenarios(cfg);
        return ScenarioCatalog.Next(list, cfg, _settings.Load().ActiveScenarioId);
    }

    /// <summary>Tray menu: a new "Senaryo N" with the mutes and gains as they are now; it becomes the active one. Returns its name, null when the list is full.</summary>
    public string? AddScenario()
    {
        var cfg = _store.Load();
        var (list, _) = GetScenarios(cfg);
        string? name = null;
        _settings.Update(s =>
        {
            if (ScenarioCatalog.Add(ScenarioCatalog.Capture(s.Scenarios ?? list, cfg, s.ActiveScenarioId), cfg) is not { } next) return s;
            name = next[^1].Name;
            return s with { Scenarios = next, ActiveScenarioId = next[^1].Id };
        });
        return name;
    }

    /// <summary>Tray menu: removes a scenario (speakers stay as they are). False when unknown.</summary>
    public bool DeleteScenario(string id)
    {
        var (list, _) = GetScenarios();
        if (list.All(s => s.Id != id)) return false;
        _settings.Update(s => s with { Scenarios = (s.Scenarios ?? list).Where(x => x.Id != id).ToList() });
        return true;
    }

    /// <summary>Tray menu: the scenario remembers the mutes and gains of right now and becomes the active one.</summary>
    public bool SaveScenarioFromCurrent(string id)
    {
        var cfg = _store.Load();
        var (list, _) = GetScenarios(cfg);
        if (list.All(s => s.Id != id)) return false;
        var muted = ScenarioCatalog.CurrentMuted(cfg).ToList();
        var gains = ScenarioCatalog.CurrentGains(cfg);
        _settings.Update(s => s with
        {
            Scenarios = (s.Scenarios ?? list).Select(x => x.Id == id ? x with { Muted = muted, Gains = gains } : x).ToList(),
            ActiveScenarioId = id,
        });
        return true;
    }

    /// <param name="edit">Applied to the freshly loaded config under the gate (tray: profile, scenario); false = unknown, nothing saved.</param>
    private async Task<object?> SaveCoreAsync(SurroundConfig? cfg, Func<SurroundConfig, bool>? edit)
    {
        await _gate.WaitAsync();
        try
        {
            if (edit is not null)
            {
                // Under the gate so a concurrent page save cannot slip in between load and save.
                cfg = _store.Load();
                if (!edit(cfg)) return null;
            }
            // Always persist: the UI edits continuously and the document is a draft until started.
            if (cfg is null) return null;
            ApplyRebound(cfg);
            await Task.Run(() => FillDeviceNames(cfg));

            // Fast path for continuous edits (a speaker dragged on the room map, a slider): the running engine already
            // plays this audio graph on these devices, so no device probing is needed, the change is applied in place
            // (gliding, no restart, no dropout) and the file is written once the edits pause.
            // Started without absent devices (e.g. the Bluetooth speaker is off): the engine plays the config minus those
            // devices; their return is watched by the recovery loop, so the last known absent set is used, not a new probe.
            if (_host.IsRunning && edit is null && _recovery.State == RecoveryState.Running
                && LiveTarget(cfg) is { } live && live.EngineFingerprint() == _runningFingerprint)
            {
                _store.SaveSoon(cfg);
                ConfigSaved?.Invoke(cfg);
                var configErrors = ConfigValidator.Validate(cfg);
                if (configErrors.Count > 0) throw new BridgeException(configErrors);
                await ApplyLiveAsync(live);
                return null;
            }

            _store.Save(cfg);
            ConfigSaved?.Invoke(cfg);
            // Started "without the missing devices": the engine keeps following the saved config minus what is still absent.
            List<DeviceProbe>? stillAbsent = null;
            if (_degraded && _host.IsRunning)
            {
                var probes = await ProbeAsync(DeviceRecovery.RequiredIds(cfg));
                stillAbsent = probes.Where(p => !p.Present).ToList();
                cfg = DeviceRecovery.WithoutMissing(cfg, probes, out _) ?? cfg;
            }
            // Waiting for devices: the restart uses this config, so its device list may have changed (e.g. a speaker removed).
            if (_recovery.State == RecoveryState.Waiting) SignalRecovery();

            // A brand-new empty room (no outputs, no speakers) is legitimate, not an error.
            if (cfg.Outputs.Count == 0 && cfg.Speakers.Count == 0) return null;

            var (decision, errors, _) = await PlanStartAsync(cfg);
            // Required devices not there yet: fine while stopped or waiting (a start waits for them); a running engine cannot restart onto them.
            if (decision == StartDecision.Wait && !_host.IsRunning) return null;
            if (decision == StartDecision.Wait) errors = await Task.Run(() => Validate(cfg));
            if (errors.Count > 0) throw new BridgeException(errors);

            if (_host.IsRunning)
            {
                var fp = cfg.EngineFingerprint();
                if (fp != _runningFingerprint)
                {
                    try { await RestartAsync(cfg); }
                    catch when (!_host.IsRunning)
                    {
                        // Neither the new nor the previous config runs: stopped, so the user gets their default output back.
                        _runningFingerprint = null;
                        MarkStopped();
                        await Task.Run(_guard.Restore);
                        throw;
                    }
                    finally { RunningChanged?.Invoke(_host.IsRunning); }
                    _runningFingerprint = fp;
                    await MarkStartedAsync(cfg, stillAbsent);
                    await SyncDefaultDeviceAsync(cfg);
                }
                else
                {
                    // Same audio graph: processing and speaker EQ are swapped in place, no dropout.
                    await ApplyLiveAsync(cfg);
                }
            }
            return null;
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// What the running engine would play for <paramref name="cfg"/>: the config itself, or (started without absent
    /// devices) the config minus the devices still left out. Null when that leaves nothing to play.
    /// </summary>
    private SurroundConfig? LiveTarget(SurroundConfig cfg)
    {
        if (!_degraded) return cfg;
        var absent = _recovery.RejoinIds;
        if (absent.Count == 0) return cfg;
        return DeviceRecovery.WithoutMissing(cfg, absent.Select(id => new DeviceProbe(id, null, false)).ToList(), out _);
    }

    /// <summary>
    /// Under <c>_gate</c>: applies a same-graph change to the running engine in place. Should the engine have to restart
    /// for it (a delay beyond the delay lines' headroom) and fail on both the new and the previous config, it is stopped:
    /// the page and the default output follow.
    /// </summary>
    private async Task ApplyLiveAsync(SurroundConfig cfg)
    {
        try
        {
            await _host.UpdateLiveAsync(cfg);
            if (_degraded) { NoteLive(cfg); PublishState(); }
        }
        catch (Exception ex)
        {
            if (!_host.IsRunning)
            {
                _runningFingerprint = null;
                MarkStopped();
                RunningChanged?.Invoke(false);
                await Task.Run(_guard.Restore);
            }
            throw new BridgeException($"Ses ayarları uygulanamadı: {ex.Message}");
        }
    }

    /// <summary>
    /// Config errors fail; required devices that are missing mean wait (see <see cref="DeviceRecovery.PlanStart"/>); only then
    /// the remaining device checks (kind, channel count) run and may fail.
    /// </summary>
    private async Task<(StartDecision Decision, List<string> Errors, List<DeviceProbe> Probes)> PlanStartAsync(SurroundConfig cfg)
    {
        _recovery.SeedNames(cfg);
        var configErrors = await Task.Run(() => ConfigValidator.Validate(cfg));
        var probes = configErrors.Count > 0 ? new List<DeviceProbe>() : await ProbeAsync(DeviceRecovery.RequiredIds(cfg));
        var decision = DeviceRecovery.PlanStart(configErrors, probes);
        if (decision == StartDecision.Start)
        {
            var errors = await Task.Run(() => Validate(cfg));
            return errors.Count > 0 ? (StartDecision.Fail, errors, probes) : (StartDecision.Start, errors, probes);
        }
        return (decision, configErrors, probes);
    }

    private static List<string> Validate(SurroundConfig cfg)
    {
        var errors = ConfigValidator.Validate(cfg);
        if (errors.Count == 0) errors = ConfigValidator.CheckDevices(cfg, new WasapiDeviceCatalog());
        return errors;
    }

    // ---- engine ----

    private async Task RestartAsync(SurroundConfig cfg)
    {
        try { await _host.StartAsync(cfg); }
        catch (ConfigException ex) { throw new BridgeException(ex.Errors); }
        catch (Exception ex) { throw new BridgeException($"Motor yeniden başlatılamadı: {ex.Message}"); }
    }

    public async Task StartAsync()
    {
        await _gate.WaitAsync();
        try
        {
            // Waiting for devices counts as started: the restart happens on its own (Stop cancels it).
            if (_host.IsRunning || _recovery.State == RecoveryState.Waiting) return;
            await TryRebindAsync(); // e.g. at boot the HDMI speaker came up under another endpoint id
            var cfg = _store.Load();
            var (decision, errors, probes) = await PlanStartAsync(cfg);
            if (decision == StartDecision.Fail) throw new BridgeException(errors);
            if (decision == StartDecision.Wait)
            {
                // Some speakers' devices are absent (e.g. a Bluetooth speaker that is off): play on the ones that are there
                // right away (the page warns about the missing one); they join again when their device comes back.
                var reduced = DeviceRecovery.WithoutMissing(cfg, probes, out var dropped);
                if (reduced is not null && (await Task.Run(() => Validate(reduced))).Count == 0)
                {
                    await StartReducedAsync(reduced, probes, dropped);
                    return;
                }
                // A required device (e.g. a USB / Bluetooth speaker) is not there yet: behave as if it vanished while running.
                _recovery.WaitForDevices(probes, Now);
                PublishState();
                SignalRecovery(); // the loop re-reads its next check time
                await Task.Run(_guard.RestoreIfPending); // nothing is switched yet; undo a leftover of an earlier crash
                return;
            }
            try { await _host.StartAsync(cfg); }
            catch (ConfigException ex) { throw new BridgeException(ex.Errors); }
            catch (Exception ex) { throw new BridgeException($"Motor başlatılamadı: {ex.Message}"); }
            _degraded = false;
            _runningFingerprint = cfg.EngineFingerprint();
            await MarkStartedAsync(cfg);
            RunningChanged?.Invoke(true);
            await SyncDefaultDeviceAsync(cfg);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// The user chose to stop waiting for absent devices: starts with the devices that are there (speakers on absent ones
    /// stay silent; the saved config is not changed). Fails when the source itself is absent or nothing would play.
    /// </summary>
    public async Task StartWithoutMissingAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_host.IsRunning) return;
            await TryRebindAsync();
            var cfg = _store.Load();
            var probes = await ProbeAsync(DeviceRecovery.RequiredIds(cfg));
            var reduced = DeviceRecovery.WithoutMissing(cfg, probes, out var dropped)
                ?? throw new BridgeException("Eksik cihaz olmadan başlatılamıyor: kaynak cihaz yok ya da çalacak hoparlör kalmıyor.");
            var errors = await Task.Run(() => Validate(reduced));
            if (errors.Count > 0) throw new BridgeException(errors);
            await StartReducedAsync(reduced, probes, dropped);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Starts the engine on a config without the absent devices (caller holds the gate and validated it).</summary>
    private async Task StartReducedAsync(SurroundConfig reduced, IReadOnlyList<DeviceProbe> probes, List<string> dropped)
    {
        try { await _host.StartAsync(reduced); }
        catch (ConfigException ex) { throw new BridgeException(ex.Errors); }
        catch (Exception ex) { throw new BridgeException($"Motor başlatılamadı: {ex.Message}"); }
        _degraded = true;
        _runningFingerprint = reduced.EngineFingerprint();
        await MarkStartedAsync(reduced, probes.Where(p => !p.Present).ToList());
        RunningChanged?.Invoke(true);
        await SyncDefaultDeviceAsync(reduced);
        AppLog.Info($"Eksik cihaz olmadan başlatıldı; sessiz hoparlörler: {string.Join(", ", dropped)}; kalanlar: {DeviceRecovery.Describe(reduced)}");
    }

    private const long NameCacheMs = 5000;
    private readonly Dictionary<string, (string? Name, long At)> _nameCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Remembers each device's friendly name in the config (from Windows, else the previous file) so it can be shown while absent.
    /// Windows is asked at most every few seconds per device: the page saves many times a second while something is dragged.
    /// Runs under <c>_gate</c>.
    /// </summary>
    private void FillDeviceNames(SurroundConfig cfg)
    {
        Dictionary<string, string> known = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            var prev = _store.Load();
            if (!string.IsNullOrWhiteSpace(prev.Source.DeviceName)) known[prev.Source.DeviceId.Trim()] = prev.Source.DeviceName!;
            foreach (var o in prev.Outputs.Where(o => !string.IsNullOrWhiteSpace(o.DeviceName))) known[o.DeviceId.Trim()] = o.DeviceName!;
        }
        catch { /* first save */ }
        string? NameFor(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return null;
            string key = id.Trim();
            long now = Environment.TickCount64;
            string? live;
            if (_nameCache.TryGetValue(key, out var c) && now - c.At < NameCacheMs) live = c.Name;
            else _nameCache[key] = (live = DeviceEnumeration.Probe(id).Name, now);
            return !string.IsNullOrWhiteSpace(live) ? live : known.GetValueOrDefault(id.Trim());
        }
        cfg.Source.DeviceName = NameFor(cfg.Source.DeviceId) ?? cfg.Source.DeviceName;
        foreach (var o in cfg.Outputs) o.DeviceName = NameFor(o.DeviceId) ?? o.DeviceName;
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await _host.StopAsync();
            _runningFingerprint = null;
            MarkStopped(); // also ends waiting for devices
            RunningChanged?.Invoke(false);
            await Task.Run(_guard.Restore); // back to the user's own default output
        }
        finally { _gate.Release(); }
    }

    // ---- calibration ----

    /// <summary>
    /// Measures the speakers with a microphone (see docs/kalibrasyon.md). A running engine is stopped for the
    /// measurement and restarted afterwards; the default-device guard stays engaged meanwhile, so other applications'
    /// sound keeps going to the (unread) source instead of disturbing the measurement.
    /// </summary>
    private async Task<CalibrationResult> CalibrateAsync(JsonElement doc)
    {
        var req = ParseCalibration(doc);
        var external = PhoneFor(req);
        var cts = new CancellationTokenSource();
        if (Interlocked.CompareExchange(ref _calCts, cts, null) != null) throw new BridgeException("Kalibrasyon zaten sürüyor.");
        try
        {
            await _gate.WaitAsync(cts.Token);
            try
            {
                var cfg = _store.Load();
                bool wasRunning = _host.IsRunning;
                if (wasRunning)
                {
                    await _host.StopAsync();
                    _runningFingerprint = null;
                    RunningChanged?.Invoke(false);
                }
                try
                {
                    var result = await Task.Run(() => CalibrationRunner.Run(cfg, req, p =>
                    {
                        CalibrationProgress?.Invoke(p);
                        PhoneProgress(req, p);
                    }, cts.Token, AppLog.Info, external));
                    PhoneResult(req, cfg, result, null);
                    return result;
                }
                catch (OperationCanceledException) { PhoneResult(req, cfg, null, "Ölçüm iptal edildi."); throw new BridgeException("Kalibrasyon iptal edildi."); }
                catch (ArgumentException ex) { PhoneResult(req, cfg, null, ex.Message); throw new BridgeException(ex.Message); }
                catch (BridgeException ex) { PhoneResult(req, cfg, null, ex.Message); throw; }
                catch (Exception ex) { PhoneResult(req, cfg, null, ex.Message); throw new BridgeException($"Kalibrasyon başarısız: {ex.Message}"); }
                finally
                {
                    if (wasRunning) await ResumeAfterCalibrationAsync(cfg);
                }
            }
            finally { _gate.Release(); }
        }
        catch (OperationCanceledException) { throw new BridgeException("Kalibrasyon iptal edildi."); }
        finally
        {
            Interlocked.CompareExchange(ref _calCts, null, cts);
        }
    }

    /// <summary>
    /// Restarts the engine stopped for calibration; on failure the page learns it stays stopped (RunningChanged(false):
    /// "off" engine event, plus an engineError) and the user gets their default output back.
    /// </summary>
    private async Task ResumeAfterCalibrationAsync(SurroundConfig cfg)
    {
        try { await _host.StartAsync(cfg); }
        catch (Exception ex)
        {
            _runningFingerprint = null;
            MarkStopped();
            RunningChanged?.Invoke(false);
            _host.ReportError($"Kalibrasyondan sonra motor yeniden başlatılamadı: {ex.Message}");
            await Task.Run(_guard.Restore);
            return;
        }
        _runningFingerprint = cfg.EngineFingerprint();
        await MarkStartedAsync(cfg);
        RunningChanged?.Invoke(true);
        // saveAppSettings does not wait for a calibration and sees a stopped engine meanwhile, so a switchDefaultDevice
        // toggle during the measurement is applied here, from the settings as they are now.
        if (_settings.Load().SwitchDefaultDevice) await SyncDefaultDeviceAsync(cfg);
        else await Task.Run(_guard.Restore);
    }

    private static CalibrationRequest ParseCalibration(JsonElement doc)
    {
        if (doc.ValueKind != JsonValueKind.Object) throw new BridgeException("Kalibrasyon isteği bir nesne olmalı.");
        static JsonElement? Get(JsonElement o, string name) =>
            o.TryGetProperty(name, out var v) && v.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ? v : null;
        static List<string>? Strings(JsonElement o, string name)
        {
            if (Get(o, name) is not { } v) return null;
            if (v.ValueKind != JsonValueKind.Array || v.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String))
                throw new BridgeException($"'{name}' metin dizisi olmalı.");
            return v.EnumerateArray().Select(x => x.GetString()!).ToList();
        }
        static double? Number(JsonElement o, string name) => Get(o, name) is { } v
            ? v.ValueKind == JsonValueKind.Number ? v.GetDouble() : throw new BridgeException($"'{name}' sayı olmalı.")
            : null;

        string mic = Get(doc, "micDeviceId") is { ValueKind: JsonValueKind.String } m ? m.GetString()! : "";
        if (string.IsNullOrWhiteSpace(mic)) throw new BridgeException("Mikrofon seçilmedi.");
        var speakers = Strings(doc, "speakerIds");
        if (speakers is null || speakers.Count == 0) throw new BridgeException("Kalibre edilecek hoparlör seçilmedi.");
        string? reference = Get(doc, "referenceSpeakerId") is { ValueKind: JsonValueKind.String } r ? r.GetString() : null;
        bool loopback = Flag(doc, "micLoopback", false);
        return new CalibrationRequest(mic, speakers, reference, loopback,
            (int)Math.Round(Number(doc, "repeats") ?? 2), Number(doc, "levelDb") ?? -20, Strings(doc, "lowBandSpeakerIds"))
        {
            ApplyCorrections = Flag(doc, "applyCorrections", false),
            Responses = Flag(doc, "responses", false),
        };
    }

    // ---- default output device ----

    /// <summary>Makes the loopback source the Windows default (if enabled); COM failures are logged, never thrown.</summary>
    private async Task SyncDefaultDeviceAsync(SurroundConfig cfg)
    {
        if (!_settings.Load().SwitchDefaultDevice) return;
        if (!cfg.Source.Mode.Trim().Equals("loopback", StringComparison.OrdinalIgnoreCase)) return;
        string id = cfg.Source.DeviceId;
        await Task.Run(() => _guard.Engage(id));
    }

    /// <summary>Launch-time repair after a crash left the source as the default. No-op when nothing is remembered.</summary>
    public void RestoreDefaultDevice() => _guard.RestoreIfPending();

    // ---- app settings ----

    private object GetAppSettings() => ToDto(_settings.Load());

    private static object ToDto(AppSettings s) => new
    {
        switchDefaultDevice = s.SwitchDefaultDevice,
        startWithWindows = s.StartWithWindows,
        startEngineOnLaunch = s.StartEngineOnLaunch,
        minimizeToTray = s.MinimizeToTray,
    };

    private async Task SaveAppSettingsAsync(JsonElement doc)
    {
        if (doc.ValueKind != JsonValueKind.Object) throw new BridgeException("Uygulama ayarları bir nesne olmalı.");
        var before = _settings.Load();
        // Missing members keep their value; restore* members from the page are ignored.
        var user = new AppSettings
        {
            SwitchDefaultDevice = Flag(doc, "switchDefaultDevice", before.SwitchDefaultDevice),
            StartWithWindows = Flag(doc, "startWithWindows", before.StartWithWindows),
            StartEngineOnLaunch = Flag(doc, "startEngineOnLaunch", before.StartEngineOnLaunch),
            MinimizeToTray = Flag(doc, "minimizeToTray", before.MinimizeToTray),
        };
        var after = _settings.Update(s => s.WithUserSettings(user));

        string? registryError = null;
        try { StartupRegistration.Apply(after.StartWithWindows); }
        catch (Exception ex) { registryError = ex.Message; }

        // Toggled while running: act now instead of at the next start/stop. (During a calibration the engine is stopped;
        // the restart after it re-reads the setting.) While waiting for devices nothing reads the cable, so
        // the default output is not switched then (it is engaged when the engine starts); turning the switch off restores it.
        if (before.SwitchDefaultDevice != after.SwitchDefaultDevice
            && (_host.IsRunning || EngineState.State == EngineStateDto.WaitingName))
        {
            if (after.SwitchDefaultDevice) { if (_host.IsRunning) await SyncDefaultDeviceAsync(_store.Load()); }
            else await Task.Run(_guard.Restore);
        }

        SettingsChanged?.Invoke(after);
        if (registryError is not null) throw new BridgeException($"Windows ile başlatma ayarlanamadı: {registryError}");
    }

    private static bool Flag(JsonElement obj, string name, bool fallback)
    {
        if (!obj.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return fallback;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new BridgeException($"'{name}' true/false olmalı."),
        };
    }

    // ---- system ----

    /// <summary>Opens the Windows Sound control panel (e.g. to set VB-Cable to 7.1).</summary>
    private static void OpenSoundPanel()
    {
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("control", "mmsys.cpl") { UseShellExecute = true });
        }
        catch (Exception ex) { throw new BridgeException($"Ses denetim masası açılamadı: {ex.Message}"); }
    }

    // ---- tone ----

    private object? PlayTone(string deviceId, int channel)
    {
        var dev = new WasapiDeviceCatalog().Find(deviceId)
            ?? throw new BridgeException($"Cihaz bulunamadı: {deviceId}");
        if (dev.Flow != DeviceFlow.Render) throw new BridgeException($"'{dev.Name}' bir çıkış cihazı değil.");
        if (channel < 1 || channel > dev.Channels)
            throw new BridgeException($"'{dev.Name}' {dev.Channels} kanallı; istenen kanal {channel}.");

        // Non-blocking: replaces a tone that is still playing; failures arrive as engineError events.
        var cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _toneCts, cts)?.Cancel();
        _ = Task.Run(() =>
        {
            try { ToneRunner.Play(deviceId, channel, ToneSeconds, cts.Token); }
            catch (Exception ex) { _host.ReportError($"Test sesi çalınamadı: {ex.Message}"); }
        });
        return null;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Interlocked.Exchange(ref _toneCts, null)?.Cancel();
        Volatile.Read(ref _calCts)?.Cancel();
        StopRecovery();
        DisposePhone();
        DisposeVolume();
        Updater.Dispose();
        try { _store.Flush(); } catch (Exception ex) { AppLog.Error($"Yapılandırma kaydedilemedi: {ex.Message}"); }
        _host.Dispose(); // stops the engine
        _guard.Restore(); // app exit / session end: give the user their default output back
    }
}
