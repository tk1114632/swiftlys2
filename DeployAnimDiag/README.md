# DeployAnimDiag

Diagnostic plugin for SwiftlyS2 that probes every known vector for shortening / removing the
first-person weapon **deploy** animation that plays after a player spawn or pickup.

It does NOT pick a single "right" answer — it lets you turn on/off each candidate at runtime
via a chat/console command and then dumps the relevant CCSWeaponBase / WeaponServices /
AG2 graph state at every tick offset around the spawn so you can correlate observed behavior
with the underlying values.

## Layout

```
swiftlys2/
└── DeployAnimDiag/
    ├── DeployAnimDiag.csproj
    ├── DeployAnimDiag.cs
    └── README.md
```

It lives at the swiftlys2 repo root and references the sibling `../managed/managed.csproj` via
`ProjectReference` — clone the repo on the `claude/review-v1-3-0-updates-HwIDk` branch and the
plugin is right next to `managed/`.

## Build

```bash
cd swiftlys2/DeployAnimDiag
dotnet build -c Release
```

Output:

```
swiftlys2/DeployAnimDiag/build/Release/net10.0/DeployAnimDiag.dll
```

(BaseOutputPath is `build/`. The exact relative path depends on your dotnet sdk; check the build
log for "DeployAnimDiag -> ...DeployAnimDiag.dll".)

## Deploy

Drop the produced `DeployAnimDiag.dll` (and any deps it pulled into the build folder) into:

```
<server>/csgo/addons/swiftly/plugins/DeployAnimDiag/
```

Restart the server (or hot-reload if your runner supports it).

## Commands

In CS2 chat or server console:

| Command | Description |
|---|---|
| `!da_help` | print state and available flags |
| `!da_strat A1 C1 D1` | enable a set of strategies (case-insensitive) |
| `!da_strat all` | enable everything (chaos test, useful as upper-bound check) |
| `!da_strat None` | disable all |
| `!da_dump` | dump the active weapon's full state right now |
| `!da_apply` | apply currently-active strategies right now (no event needed) |
| `!da_auto spawn on/off` | toggle auto-apply on PlayerSpawn (default on) |
| `!da_auto equip on/off` | toggle auto-apply on ItemEquip (default on) |
| `!da_offsets 0 1 2 3` | tick offsets (relative to event) where Apply runs |

## Strategy flags

| Flag | What it writes |
|---|---|
| `A1_AnimStateIdle` | `CCSWeaponBase.WeaponGameplayAnimState = WPN_ANIMSTATE_IDLE (50)` + Updated |
| `A2_DeployTickPast` | `CCSWeaponBase.DeployTick = now - 128` + Updated |
| `A3_PlaybackRate100` | `CCSWeaponBase.WeaponActionPlaybackRate = 100` + Updated |
| `A4_RenderOffsetNeg` | `CCSWeaponBase.NextAttackRenderTimeOffset = -1` |
| `A5_StateTimestamp` | `CCSWeaponBase.WeaponGameplayAnimStateTimestamp.Value = -1` + Updated |
| `B1_VDataDeploy0` | `WeaponBaseVData.DeployDuration = 0` (⚠ shared between same-class weapons) |
| `C1_ActionReset` | `CCS2WeaponGraphController.ActionReset = true` |
| `C2_ActionIdle` | `CCS2WeaponGraphController.Action = "Idle"` |
| `C3_AGSpeedScale100` | `CCS2WeaponGraphController.WeaponActionSpeedScale = 100` |
| `C4_PawnAGReset` | `CCS2PawnGraphController.ActionReset/Action` (pawn side) |
| `C5_DeployVariation0` | `CCS2WeaponGraphController.DeployVariation = 0` |
| `D1_DisableAutoDeploy` | `CCSPlayer_WeaponServices.DisableAutoDeploy = true` |
| `D2_ClearBeingGiven` | `CCSPlayer_WeaponServices.IsBeingGivenItem = false` |
| `D3_ClearPickedUp` | `CCSPlayer_WeaponServices.PickedUpWeapon = false` |
| `D4_UnblockInspect` | `BlockInspectUntilNextGraphUpdate = false` + Updated |
| `E1_ReSelect` | call `SelectWeapon(activeWeapon)` again |

## Recommended workflow

### Round 1 — pure observation

```
!da_strat None
!da_auto spawn on
```

Then suicide / respawn once. Server log will print `SPAWN+0 ... SPAWN+8` dumps. Look for:

1. The **tick** at which `AnimState` flips from `WPN_ANIMSTATE_DEPLOY (11)` to `WPN_ANIMSTATE_IDLE (50)`.
   That tells us how long the engine *thinks* deploy lasts.
2. Whether `AG2.weapon Action.IsValid=True` or `AG2.pawn Action.IsValid=True` (or neither).
   That tells us which graph controller carries the deploy state on this server build.
3. The string value of `Action` during deploy — it might be `"Deploy"`, `"Equip"`, `""` or something
   weapon-specific. That's the input we need for `C2`.
4. The starting `DeployTick` value relative to current tick, and `VData.DeployDuration`.
5. Whether `WS.IsBeingGivenItem` / `PickedUpWeapon` flip and on what tick.

### Round 2 — single-vector tests

For each strategy, isolate it:

```
!da_strat A1
# suicide, respawn, watch FPV
!da_strat A2
# suicide, respawn, watch FPV
!da_strat C1
...
```

After each round, paste the `*.preApply` and `*.postApply` blocks back to me along with a one-line
note: "**still see deploy / no deploy**". We'll narrow down quickly.

### Round 3 — combos

Once you find the strategies that *partially* work, combine:

```
!da_strat A1 A2 C1
```

## Caveats

- Many writes need their `*Updated()` companion to actually network — the plugin calls them where
  applicable; if you add a new strategy, don't forget.
- `.As<CCS2WeaponGraphController>()` may throw if the controller at index `i` is a different
  controller subclass (e.g. `CCS2PawnGraphController` is on the pawn, not the weapon). The dump
  catches the exception per-controller and logs `cast/read FAIL`. That itself is data — paste it.
- VData (`B1`) is shared between same-classname weapons, so once set, all AKs in the server share
  the new DeployDuration until the next map / restart. This is fine for DM but be aware.
- Lambda capture: the schema interface refs are resolved on each access, not cached, so writes from
  multiple strategies in the same `Apply()` call all hit the same memory.
