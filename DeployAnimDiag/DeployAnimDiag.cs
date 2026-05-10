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
    None                  = 0,
    A1_AnimStateIdle      = 1L << 0,
    A2_DeployTickPast     = 1L << 1,
    A3_PlaybackRate100    = 1L << 2,
    A4_RenderOffsetNeg    = 1L << 3,
    A5_StateTimestamp     = 1L << 4,
    B1_VDataDeploy0       = 1L << 5,
    C1_ActionReset        = 1L << 6,
    C2_ActionIdle         = 1L << 7,
    C3_AGSpeedScale100    = 1L << 8,
    C4_PawnAGReset        = 1L << 9,
    C5_DeployVariation0   = 1L << 10,
    D1_DisableAutoDeploy  = 1L << 11,
    D2_ClearBeingGiven    = 1L << 12,
    D3_ClearPickedUp      = 1L << 13,
    D4_UnblockInspect     = 1L << 14,
    E1_ReSelect           = 1L << 15,
}

[PluginMetadata(
    Id = "deployanim.diag",
    Version = "0.1.0",
    Name = "DeployAnim Diagnostic",
    Author = "diag",
    Description = "Probe deploy animation removal vectors",
    MinimumAPIVersion = "1.3.4")]
public class DeployAnimDiagPlugin : BasePlugin {

    private Strat _active = Strat.None;
    private bool _autoOnSpawn = true;
    private bool _autoOnEquip = true;
    private int[] _applyTickOffsets = { 0, 1, 2 };

    public DeployAnimDiagPlugin(ISwiftlyCore core) : base(core) { }
    public override void ConfigureSharedInterface(IInterfaceManager m) { }
    public override void UseSharedInterface(IInterfaceManager m) { }

    public override void Load(bool hotReload) {
        Log("Loaded. Use !da_help in console / chat.");
    }

    public override void Unload() { }

    private void Log(string s) => Core.Logger.LogInformation("[DA] {Msg}", s);
    private void Warn(string s) => Core.Logger.LogWarning("[DA] {Msg}", s);

    private int Tick => Core.Engine.GlobalVars.TickCount;

    // ============================================================
    //  COMMANDS
    // ============================================================

    [Command("da_help")]
    public void HelpCmd(ICommandContext _) {
        Log("Commands:");
        Log("  !da_strat <FLAG ...>     - set strategies (e.g. !da_strat A1 C1)");
        Log("  !da_strat None           - clear all");
        Log("  !da_strat all            - enable everything (chaos test)");
        Log("  !da_dump                 - dump current weapon state");
        Log("  !da_apply                - apply active strategies right now");
        Log("  !da_auto spawn|equip on|off  - toggle auto apply on events");
        Log("  !da_offsets 0 1 2 3      - tick offsets where strategies fire");
        Log("Flags: A1 A2 A3 A4 A5  B1  C1 C2 C3 C4 C5  D1 D2 D3 D4  E1");
        Log("  A* = CCSWeaponBase fields (instance)");
        Log("  B* = WeaponBaseVData (shared)");
        Log("  C* = CCS2WeaponGraphController / PawnGraphController (AG2)");
        Log("  D* = CCSPlayer_WeaponServices flags");
        Log("  E* = workflow tricks");
        Log($"Active={_active}, autoSpawn={_autoOnSpawn}, autoEquip={_autoOnEquip}, offsets=[{string.Join(",", _applyTickOffsets)}]");
    }

    [Command("da_strat")]
    public void StratCmd(ICommandContext c) {
        if (c.Args.Length == 0) { Log($"Active={_active}"); return; }
        if (c.Args.Length == 1 && c.Args[0].Equals("all", StringComparison.OrdinalIgnoreCase)) {
            _active = (Strat)~0L;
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
        DumpWeaponState("MANUAL", pawn);
    }

    [Command("da_apply")]
    public void ApplyCmd(ICommandContext c) {
        var pawn = c.Sender?.PlayerPawn;
        if (pawn == null || !pawn.IsValid) { c.Reply("no valid pawn"); return; }
        DumpWeaponState("APPLY-BEFORE", pawn);
        Apply(_active, pawn);
        DumpWeaponState("APPLY-AFTER", pawn);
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

    [Command("da_offsets")]
    public void OffsetsCmd(ICommandContext c) {
        if (c.Args.Length == 0) { Log($"offsets=[{string.Join(",", _applyTickOffsets)}]"); return; }
        var list = new List<int>();
        foreach (var a in c.Args) if (int.TryParse(a, out var v) && v >= 0 && v <= 32) list.Add(v);
        if (list.Count > 0) _applyTickOffsets = list.ToArray();
        Log($"offsets=[{string.Join(",", _applyTickOffsets)}]");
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

        DumpWeaponState($"SPAWN+0(t={Tick})", pawn);
        ScheduleDumpsAndApplies(pawn, "SPAWN", _autoOnSpawn);
        return HookResult.Continue;
    }

    [GameEventHandler(HookMode.Post)]
    public HookResult OnItemEquip(EventItemEquip @event) {
        var p = @event.UserIdPlayer;
        if (p is null || !p.IsValid) return HookResult.Continue;
        var pawn = p.PlayerPawn;
        if (pawn == null || !pawn.IsValid) return HookResult.Continue;

        DumpWeaponState($"EQUIP+0(item={@event.Item} t={Tick})", pawn);
        ScheduleDumpsAndApplies(pawn, "EQUIP", _autoOnEquip);
        return HookResult.Continue;
    }

    [GameEventHandler(HookMode.Post)]
    public HookResult OnItemPickup(EventItemPickup @event) {
        var p = @event.UserIdPlayer;
        if (p is null || !p.IsValid) return HookResult.Continue;
        var pawn = p.PlayerPawn;
        if (pawn == null || !pawn.IsValid) return HookResult.Continue;

        DumpWeaponState($"PICKUP+0(item={@event.Item} t={Tick})", pawn);
        return HookResult.Continue;
    }

    private void ScheduleDumpsAndApplies(CBasePlayerPawn pawn, string tag, bool autoApply) {
        // dump at +1..+8
        for (int i = 1; i <= 8; i++) {
            int offset = i;
            Core.Scheduler.Delay(offset, () => {
                if (pawn == null || !pawn.IsValid) return;
                DumpWeaponState($"{tag}+{offset}(t={Tick})", pawn);
            });
        }
        // apply at configured offsets
        if (autoApply && _active != Strat.None) {
            foreach (var off in _applyTickOffsets) {
                int captured = off;
                Action work = () => {
                    if (pawn == null || !pawn.IsValid) return;
                    DumpWeaponState($"{tag}+{captured}.preApply(t={Tick})", pawn);
                    Apply(_active, pawn);
                    DumpWeaponState($"{tag}+{captured}.postApply(t={Tick})", pawn);
                };
                if (captured == 0) Core.Scheduler.NextTick(work);
                else Core.Scheduler.Delay(captured, work);
            }
        }
    }

    // ============================================================
    //  CORE: dump + apply
    // ============================================================

    private void DumpWeaponState(string tag, CBasePlayerPawn basePawn) {
        try {
            var pawn = basePawn.As<CCSPlayerPawn>();
            var ws = pawn.WeaponServices;
            if (ws == null) { Log($"{tag} ws=null"); return; }
            var wHandle = ws.ActiveWeapon.Value;
            if (wHandle == null) { Log($"{tag} no active weapon (MyWeapons={ws.MyWeapons.Count})"); return; }
            var w = wHandle.As<CCSWeaponBase>();

            Log($"== {tag} ==");
            Log($"  weapon=@0x{w.Address:X} designer={w.DesignerName}");
            Log($"  AnimState={w.WeaponGameplayAnimState}({(int)w.WeaponGameplayAnimState}) TS={w.WeaponGameplayAnimStateTimestamp.Value} DeployTick={w.DeployTick.Value} (now={Tick} delta={Tick - w.DeployTick.Value})");
            Log($"  PlaybackRate={w.WeaponActionPlaybackRate} NextAttackRenderOffset={w.NextAttackRenderTimeOffset} InReload={w.InReload} InspectPending={w.InspectPending}");
            try {
                var v = w.WeaponBaseVData;
                Log($"  VData.DeployDuration={v.DeployDuration}");
            } catch (Exception ex) { Log($"  VData FAIL: {ex.Message}"); }

            Log($"  WS.NextAttack={ws.NextAttack.Value} DisableAutoDeploy={ws.DisableAutoDeploy} IsBeingGivenItem={ws.IsBeingGivenItem} PickedUpWeapon={ws.PickedUpWeapon} IsPickingUpItemWithUse={ws.IsPickingUpItemWithUse} IsPickingUpGroundWeapon={ws.IsPickingUpGroundWeapon} BlockInspect={ws.BlockInspectUntilNextGraphUpdate}");

            // --- AG2 weapon-side ---
            try {
                var mgr = w.GraphControllerManager;
                int n = mgr.Controllers.Count;
                Log($"  AG2.weapon controllers={n} bindingsCreated={mgr.GraphBindingsCreated}");
                for (int i = 0; i < n; i++) {
                    try {
                        var ctrl = mgr.Controllers[i].Value;
                        if (ctrl == null) { Log($"    [{i}] null"); continue; }
                        // try cast to CCS2WeaponGraphController
                        var wg = ctrl.As<CCS2WeaponGraphController>();
                        Log($"    [w{i}] Action={SafeStr(() => $"v={wg.Action.IsValid}/\"{wg.Action.Value}\"")} ActionReset={SafeStr(() => $"v={wg.ActionReset.IsValid}/{wg.ActionReset.Value}")} SpdScale={SafeStr(() => $"v={wg.WeaponActionSpeedScale.IsValid}/{wg.WeaponActionSpeedScale.Value}")} DeployVar={SafeStr(() => $"v={wg.DeployVariation.IsValid}/{wg.DeployVariation.Value}")}");
                    } catch (Exception ex) { Log($"    [w{i}] cast/read FAIL: {ex.Message}"); }
                }
            } catch (Exception ex) { Log($"  AG2.weapon FAIL: {ex.Message}"); }

            // --- AG2 pawn-side ---
            try {
                var mgr = pawn.GraphControllerManager;
                int n = mgr.Controllers.Count;
                Log($"  AG2.pawn controllers={n} bindingsCreated={mgr.GraphBindingsCreated}");
                for (int i = 0; i < n; i++) {
                    try {
                        var ctrl = mgr.Controllers[i].Value;
                        if (ctrl == null) { Log($"    [p{i}] null"); continue; }
                        var pg = ctrl.As<CCS2PawnGraphController>();
                        Log($"    [p{i}] Action={SafeStr(() => $"v={pg.Action.IsValid}/\"{pg.Action.Value}\"")} ActionReset={SafeStr(() => $"v={pg.ActionReset.IsValid}/{pg.ActionReset.Value}")} MoveType={SafeStr(() => $"v={pg.MoveType.IsValid}/\"{pg.MoveType.Value}\"")}");
                    } catch (Exception ex) { Log($"    [p{i}] cast/read FAIL: {ex.Message}"); }
                }
            } catch (Exception ex) { Log($"  AG2.pawn FAIL: {ex.Message}"); }
        } catch (Exception ex) {
            Warn($"{tag} dump fatal: {ex.Message}");
        }
    }

    private static string SafeStr(Func<string> f) {
        try { return f(); } catch (Exception ex) { return $"ERR({ex.GetType().Name})"; }
    }

    private void Apply(Strat s, CBasePlayerPawn basePawn) {
        if (s == Strat.None) { Log("Apply: None"); return; }
        try {
            var pawn = basePawn.As<CCSPlayerPawn>();
            var ws = pawn.WeaponServices;
            if (ws == null) { Log("Apply: ws=null"); return; }
            var wHandle = ws.ActiveWeapon.Value;
            if (wHandle == null) { Log("Apply: no active weapon"); return; }
            var w = wHandle.As<CCSWeaponBase>();

            Log($"Apply -> {s}  (tick={Tick})");

            // ---- A series: instance fields ----
            if (s.HasFlag(Strat.A1_AnimStateIdle)) {
                w.WeaponGameplayAnimState = WeaponGameplayAnimState.WPN_ANIMSTATE_IDLE;
                w.WeaponGameplayAnimStateUpdated();
            }
            if (s.HasFlag(Strat.A2_DeployTickPast)) {
                w.DeployTick.Value = Tick - 128;
                w.DeployTickUpdated();
            }
            if (s.HasFlag(Strat.A3_PlaybackRate100)) {
                w.WeaponActionPlaybackRate = 100f;
                w.WeaponActionPlaybackRateUpdated();
            }
            if (s.HasFlag(Strat.A4_RenderOffsetNeg)) {
                w.NextAttackRenderTimeOffset = -1f;
            }
            if (s.HasFlag(Strat.A5_StateTimestamp)) {
                w.WeaponGameplayAnimStateTimestamp.Value = -1f;
                w.WeaponGameplayAnimStateTimestampUpdated();
            }

            // ---- B series: VData ----
            if (s.HasFlag(Strat.B1_VDataDeploy0)) {
                try { w.WeaponBaseVData.DeployDuration = 0f; }
                catch (Exception ex) { Log($"  B1 FAIL: {ex.Message}"); }
            }

            // ---- C series: AG2 ----
            try {
                var mgr = w.GraphControllerManager;
                for (int i = 0; i < mgr.Controllers.Count; i++) {
                    var ctrl = mgr.Controllers[i].Value;
                    if (ctrl == null) continue;
                    try {
                        var wg = ctrl.As<CCS2WeaponGraphController>();
                        if (s.HasFlag(Strat.C1_ActionReset) && wg.ActionReset.IsValid) wg.ActionReset.Value = true;
                        if (s.HasFlag(Strat.C2_ActionIdle)  && wg.Action.IsValid)      wg.Action.Value      = "Idle";
                        if (s.HasFlag(Strat.C3_AGSpeedScale100) && wg.WeaponActionSpeedScale.IsValid) wg.WeaponActionSpeedScale.Value = 100f;
                        if (s.HasFlag(Strat.C5_DeployVariation0) && wg.DeployVariation.IsValid) wg.DeployVariation.Value = 0f;
                    } catch (Exception ex) { Log($"  C(weapon) ctrl[{i}] FAIL: {ex.Message}"); }
                }
            } catch (Exception ex) { Log($"  C(weapon) FAIL: {ex.Message}"); }

            if (s.HasFlag(Strat.C4_PawnAGReset)) {
                try {
                    var mgr = pawn.GraphControllerManager;
                    for (int i = 0; i < mgr.Controllers.Count; i++) {
                        var ctrl = mgr.Controllers[i].Value;
                        if (ctrl == null) continue;
                        try {
                            var pg = ctrl.As<CCS2PawnGraphController>();
                            if (pg.ActionReset.IsValid) pg.ActionReset.Value = true;
                            if (pg.Action.IsValid)      pg.Action.Value      = "Idle";
                        } catch (Exception ex) { Log($"  C4 ctrl[{i}] FAIL: {ex.Message}"); }
                    }
                } catch (Exception ex) { Log($"  C4 FAIL: {ex.Message}"); }
            }

            // ---- D series: WeaponServices flags ----
            if (s.HasFlag(Strat.D1_DisableAutoDeploy)) ws.DisableAutoDeploy = true;
            if (s.HasFlag(Strat.D2_ClearBeingGiven))   ws.IsBeingGivenItem  = false;
            if (s.HasFlag(Strat.D3_ClearPickedUp))     ws.PickedUpWeapon    = false;
            if (s.HasFlag(Strat.D4_UnblockInspect)) {
                ws.BlockInspectUntilNextGraphUpdate = false;
                ws.BlockInspectUntilNextGraphUpdateUpdated();
            }

            // ---- E series: workflow ----
            if (s.HasFlag(Strat.E1_ReSelect)) {
                try { ws.SelectWeapon(w); }
                catch (Exception ex) { Log($"  E1 FAIL: {ex.Message}"); }
            }
        } catch (Exception ex) {
            Warn($"Apply fatal: {ex.Message}");
        }
    }

    // ============================================================
    //  utils
    // ============================================================

    private static bool TryParseFlag(string raw, out Strat s) {
        s = Strat.None;
        if (raw.Equals("None", StringComparison.OrdinalIgnoreCase)) return true;
        // accept short ("A1") or full ("A1_AnimStateIdle")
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
