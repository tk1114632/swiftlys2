using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Misc;
using SwiftlyS2.Shared.Plugins;
using SwiftlyS2.Shared.Commands;
using SwiftlyS2.Shared.GameEvents;
using SwiftlyS2.Shared.GameEventDefinitions;
using SwiftlyS2.Shared.SchemaDefinitions;
using SwiftlyS2.Shared.Players;

namespace DeployAnimDiag;

[Flags]
public enum Strat : long {
    None                = 0,
    A1_AnimStateIdle    = 1L << 0,
    A3_PlaybackRate100  = 1L << 1,
    B1_VDataDeploy0     = 1L << 2,
    C4_PawnAGReset      = 1L << 3,
}

[PluginMetadata(
    Id = "deployanim.diag",
    Version = "0.2.0",
    Name = "DeployAnim Diagnostic",
    Author = "diag",
    Description = "Probe deploy animation removal vectors (slim)",
    MinimumAPIVersion = "1.3.4")]
public class DeployAnimDiagPlugin : BasePlugin {

    private Strat _active = Strat.None;
    private bool _autoOnSpawn = false;
    private bool _autoOnEquip = false;

    // Cache for B1: remember original DeployDuration per weapon class for restore
    private Dictionary<string, float> _origDeployDuration = new();

    public DeployAnimDiagPlugin(ISwiftlyCore core) : base(core) { }
    public override void ConfigureSharedInterface(IInterfaceManager m) { }
    public override void UseSharedInterface(IInterfaceManager m) { }

    public override void Load(bool hotReload) {
        Log("Loaded v0.2.0 (slim). !da_help for commands.");
    }

    public override void Unload() { }

    private void Log(string s) => Core.Logger.LogInformation("[DA] {Msg}", s);

    private int Tick => Core.Engine.GlobalVars.TickCount;

    // ============================================================
    //  COMMANDS
    // ============================================================

    [Command("da_help")]
    public void HelpCmd(ICommandContext _) {
        Log("Strategies: A1 A3 B1 C4   |   None | all");
        Log("  A1  WeaponGameplayAnimState=IDLE       (server state hint)");
        Log("  A3  PlaybackRate=100                   (proven baseline, accelerates ALL anims)");
        Log("  B1  VData.DeployDuration=0             (shared per weapon class!)");
        Log("  C4  Pawn AG2 Action='action_idle'+reset");
        Log("Commands:");
        Log("  !da_strat <FLAG ...>   - select strategies (e.g. !da_strat B1 C4)");
        Log("  !da_apply              - apply right now");
        Log("  !da_dump               - dump current weapon state");
        Log("  !da_auto equip on|off  - auto-apply on every item_equip");
        Log("  !da_auto spawn on|off  - auto-apply on player_spawn");
        Log("  !da_restore            - PlaybackRate=1, VData.DeployDuration=original");
        Log($"State: Active={_active}, autoSpawn={_autoOnSpawn}, autoEquip={_autoOnEquip}");
    }

    [Command("da_strat")]
    public void StratCmd(ICommandContext c) {
        if (c.Args.Length == 0) { Log($"Active={_active}"); return; }
        if (c.Args.Length == 1 && c.Args[0].Equals("all", StringComparison.OrdinalIgnoreCase)) {
            _active = Strat.A1_AnimStateIdle | Strat.A3_PlaybackRate100 | Strat.B1_VDataDeploy0 | Strat.C4_PawnAGReset;
            Log($"Active={_active}");
            return;
        }
        var combined = Strat.None;
        foreach (var raw in c.Args) {
            if (TryParseFlag(raw, out var s)) combined |= s;
            else Log($"Unknown flag: {raw}");
        }
        _active = combined;
        Log($"Active={_active}");
    }

    [Command("da_dump")]
    public void DumpCmd(ICommandContext c) {
        var pawn = c.Sender?.PlayerPawn;
        if (pawn == null || !pawn.IsValid) { c.Reply("no valid pawn"); return; }
        DumpCompact("MANUAL", pawn);
    }

    [Command("da_apply")]
    public void ApplyCmd(ICommandContext c) {
        var pawn = c.Sender?.PlayerPawn;
        if (pawn == null || !pawn.IsValid) { c.Reply("no valid pawn"); return; }
        DumpCompact("BEFORE", pawn);
        Apply(_active, pawn);
        DumpCompact("AFTER ", pawn);
    }

    [Command("da_auto")]
    public void AutoCmd(ICommandContext c) {
        if (c.Args.Length < 2) { Log("usage: !da_auto spawn|equip on|off"); return; }
        var which = c.Args[0].ToLowerInvariant();
        var on = c.Args[1].Equals("on", StringComparison.OrdinalIgnoreCase);
        if (which == "spawn") _autoOnSpawn = on;
        else if (which == "equip") _autoOnEquip = on;
        else { Log("usage: !da_auto spawn|equip on|off"); return; }
        Log($"autoSpawn={_autoOnSpawn}, autoEquip={_autoOnEquip}");
    }

    [Command("da_restore")]
    public void RestoreCmd(ICommandContext c) {
        var pawn = c.Sender?.PlayerPawn;
        if (pawn == null || !pawn.IsValid) { c.Reply("no valid pawn"); return; }
        var p = pawn.As<CCSPlayerPawn>();
        var ws = p.WeaponServices;
        if (ws == null) { c.Reply("ws=null"); return; }
        var wh = ws.ActiveWeapon.Value;
        if (wh == null) { c.Reply("no active weapon"); return; }
        var w = wh.As<CCSWeaponBase>();

        var name = w.DesignerName;
        var notes = new List<string>();

        // Restore PlaybackRate
        w.WeaponActionPlaybackRate = 1f;
        w.WeaponActionPlaybackRateUpdated();
        notes.Add("rate=1");

        // Restore VData.DeployDuration
        if (_origDeployDuration.TryGetValue(name, out var orig)) {
            try {
                w.WeaponBaseVData.DeployDuration = orig;
                notes.Add($"dur={orig}");
            } catch (Exception ex) { notes.Add($"dur restore FAIL:{ex.Message}"); }
        } else {
            notes.Add("dur(no cache)");
        }

        Log($"restored {name}: {string.Join(", ", notes)}");
    }

    // ============================================================
    //  EVENT HANDLERS
    // ============================================================

    [GameEventHandler(HookMode.Post)]
    public HookResult OnPlayerSpawn(EventPlayerSpawn @event) {
        var p = @event.UserIdPlayer;
        if (p is null || !p.IsValid) return HookResult.Continue;
        var pawn = p.PlayerPawn;
        if (pawn == null || !pawn.IsValid) return HookResult.Continue;
        ScheduleApply(pawn, "SPAWN", _autoOnSpawn);
        return HookResult.Continue;
    }

    [GameEventHandler(HookMode.Post)]
    public HookResult OnItemEquip(EventItemEquip @event) {
        var p = @event.UserIdPlayer;
        if (p is null || !p.IsValid) return HookResult.Continue;
        var pawn = p.PlayerPawn;
        if (pawn == null || !pawn.IsValid) return HookResult.Continue;
        ScheduleApply(pawn, $"EQUIP[{@event.Item}]", _autoOnEquip);
        return HookResult.Continue;
    }

    private void ScheduleApply(CBasePlayerPawn pawn, string tag, bool autoApply) {
        // Baseline dump immediately (before any modification)
        DumpCompact($"{tag} +0", pawn);

        if (autoApply && _active != Strat.None) {
            // Apply once at NextTick (offset 0 — proven sufficient by A3 test)
            Core.Scheduler.NextTick(() => {
                if (pawn == null || !pawn.IsValid) return;
                Apply(_active, pawn);
            });
        }

        // Dump at +3 ticks to see post-deploy state
        Core.Scheduler.Delay(3, () => {
            if (pawn == null || !pawn.IsValid) return;
            DumpCompact($"{tag} +3", pawn);
        });
    }

    // ============================================================
    //  CORE: compact dump + apply
    // ============================================================

    private void DumpCompact(string tag, CBasePlayerPawn basePawn) {
        try {
            var pawn = basePawn.As<CCSPlayerPawn>();
            var ws = pawn.WeaponServices;
            if (ws == null) { Log($"{tag} ws=null"); return; }
            var wh = ws.ActiveWeapon.Value;
            if (wh == null) { Log($"{tag} no-weapon (My={ws.MyWeapons.Count})"); return; }
            var w = wh.As<CCSWeaponBase>();

            string deployDurStr = "?";
            try { deployDurStr = w.WeaponBaseVData.DeployDuration.ToString("0.###"); } catch { }

            string pawnAg = "-";
            try {
                var mgr = pawn.GraphControllerManager;
                if (mgr.Controllers.Count > 0) {
                    var ctrl = mgr.Controllers[0].Value;
                    if (ctrl != null) {
                        var pg = ctrl.As<CCS2PawnGraphController>();
                        pawnAg = pg.Action.IsValid ? pg.Action.Value : "(invalid)";
                    }
                }
            } catch { }

            Log($"{tag} t={Tick} {w.DesignerName} state={w.WeaponGameplayAnimState}({(int)w.WeaponGameplayAnimState}) " +
                $"dt={w.DeployTick.Value}(Δ{Tick - w.DeployTick.Value}) rate={w.WeaponActionPlaybackRate} dur={deployDurStr} " +
                $"pawnAG={pawnAg}");
        } catch (Exception ex) {
            Log($"{tag} dump failed: {ex.Message}");
        }
    }

    private void Apply(Strat s, CBasePlayerPawn basePawn) {
        if (s == Strat.None) return;
        try {
            var pawn = basePawn.As<CCSPlayerPawn>();
            var ws = pawn.WeaponServices;
            if (ws == null) { Log("Apply: ws=null"); return; }
            var wh = ws.ActiveWeapon.Value;
            if (wh == null) { Log("Apply: no active weapon"); return; }
            var w = wh.As<CCSWeaponBase>();

            var changes = new List<string>();

            // A1: WeaponGameplayAnimState → IDLE
            if (s.HasFlag(Strat.A1_AnimStateIdle)) {
                var was = w.WeaponGameplayAnimState;
                w.WeaponGameplayAnimState = WeaponGameplayAnimState.WPN_ANIMSTATE_IDLE;
                w.WeaponGameplayAnimStateUpdated();
                changes.Add($"A1:state {was}→IDLE");
            }

            // A3: PlaybackRate = 100
            if (s.HasFlag(Strat.A3_PlaybackRate100)) {
                w.WeaponActionPlaybackRate = 100f;
                w.WeaponActionPlaybackRateUpdated();
                changes.Add("A3:rate=100");
            }

            // B1: VData.DeployDuration = 0 (cache original first)
            if (s.HasFlag(Strat.B1_VDataDeploy0)) {
                try {
                    var v = w.WeaponBaseVData;
                    var orig = v.DeployDuration;
                    var name = w.DesignerName;
                    if (!_origDeployDuration.ContainsKey(name))
                        _origDeployDuration[name] = orig;
                    v.DeployDuration = 0f;
                    changes.Add($"B1:dur {orig}→0");
                } catch (Exception ex) { changes.Add($"B1 FAIL:{ex.Message}"); }
            }

            // C4: Pawn AG2 → action_idle + reset
            if (s.HasFlag(Strat.C4_PawnAGReset)) {
                try {
                    var mgr = pawn.GraphControllerManager;
                    int hit = 0;
                    for (int i = 0; i < mgr.Controllers.Count; i++) {
                        var ctrl = mgr.Controllers[i].Value;
                        if (ctrl == null) continue;
                        try {
                            var pg = ctrl.As<CCS2PawnGraphController>();
                            if (pg.Action.IsValid)      pg.Action.Value      = "action_idle";
                            if (pg.ActionReset.IsValid) pg.ActionReset.Value = true;
                            hit++;
                        } catch (Exception ex) { changes.Add($"C4[{i}] FAIL:{ex.Message}"); }
                    }
                    if (hit > 0) changes.Add($"C4:pawnAG→action_idle({hit})");
                } catch (Exception ex) { changes.Add($"C4 FAIL:{ex.Message}"); }
            }

            Log($"Apply {s} → {string.Join(" | ", changes)}");
        } catch (Exception ex) {
            Log($"Apply fatal: {ex.Message}");
        }
    }

    // ============================================================
    //  utils
    // ============================================================

    private static bool TryParseFlag(string raw, out Strat s) {
        s = Strat.None;
        if (raw.Equals("None", StringComparison.OrdinalIgnoreCase)) return true;
        foreach (Strat v in Enum.GetValues(typeof(Strat))) {
            var name = v.ToString();
            if (name.Equals(raw, StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith(raw + "_", StringComparison.OrdinalIgnoreCase)) {
                s = v;
                return true;
            }
        }
        return false;
    }
}
