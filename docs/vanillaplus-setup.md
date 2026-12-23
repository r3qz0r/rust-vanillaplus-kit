# Vanilla+ Solo/Duo/Trio setup guide

A light-touch Vanilla+ setup: vanilla gameplay with a few quality-of-life plugins, 2x gathering, 2x crafting speed, much slower lantern fuel burn, half weapon wear, larger raw-resource stacks, weekend-only raiding and a team size limit of 3.

Compatibility target: Rust Protocol 2638 / Unity 6000, Oxide 2.0.8159.

## 1. Example `server.cfg`

`server/YOUR_SERVER_IDENTITY/cfg/server.cfg` (the path depends on your host). Replace every placeholder value with your own.

```
server.hostname "My Vanilla+ Solo/Duo/Trio"
server.maxplayers 50
server.gamemode vanilla
server.tags "monthly"
relationshipmanager.maxteamsize "3"
decayentity.demolish_seconds "1800"
```

- `relationshipmanager.maxteamsize "3"` limits in-game teams to trios.
- `decayentity.demolish_seconds "1800"` gives a 30-minute hammer demolish window (vanilla default is 600).
- ServerAudit sets `server.max_privilege_auths` to 3 while it is loaded (and restores the previous value on unload) so tool cupboards and vehicle privileges refuse a 4th authorisation on normal player actions; admin commands and other plugins that edit the lists directly are corrected by the periodic sweep.
- Keep RCON credentials, server IP and ports out of any file you share.

## 2. Plugins

Copy the plugins you want from `plugins/` into `oxide/plugins/`.

| Plugin | Suggested use |
|---|---|
| WeekendRaid | Weekend-only raiding. Default window Fri 18:00 - Sun 23:59 in UTC; set `UTC offset for schedule (hours) - 0 = UTC` in `oxide/config/WeekendRaid.json` for your community's timezone. Days are English day names, times are `HH:mm` (24 h). If the schedule is invalid, scheduled raiding stays blocked and a warning is printed. If the start and end fall on the same moment (for example Monday 00:00 to Sunday), the window has zero length and scheduled raiding stays closed; use the admin override to keep raiding open. If the config file is missing, Oxide creates a new one with the defaults; an existing file with an invalid schedule is left unchanged and keeps scheduled raiding blocked. An admin override takes precedence over the schedule. |
| ShortNight | Half-length nights. |
| FastCraft | 2x crafting speed (configurable). See Crafting speed (FastCraft) below. |
| InventorySort | SORT button on the inventory screen. |
| SimpleWelcome | Join welcome, `/rules`, `/info`. Edit the text in the `.cs` file to match your rules. |
| ServerAudit | Telemetry log, 3-player authorisation cap on TCs / vehicle privileges / code locks / turrets, stash alerts, `/report`. |
| SilentGive | Hide admin item gives from global chat. |
| SlowLanternFuel | Lanterns burn fuel 100x slower (configurable). See Lantern fuel (SlowLanternFuel) below. |
| SlowItemWear | Ranged weapons and barrel attachments lose condition at half speed (configurable). See Weapon wear (SlowItemWear) below. |
| AdminGod, CheaterTroll | Owner/admin tools only. |

### Crafting speed (FastCraft)

- FastCraft makes crafting faster by a configurable multiplier. It scales the effective vanilla craft time of every user-craftable blueprint on the server, including era-specific craft time overrides. The default is 2x speed (half the vanilla craft time):

```json
{
  "Crafting speed multiplier (2 = 2x speed = half craft time, 1 = vanilla)": 2.0
}
```

- The value must be between 0.01 and 100; anything else falls back to 2. A value of 1 keeps vanilla craft times. Reload the plugin (`o.reload FastCraft`) after editing `oxide/config/FastCraft.json`.
- Vanilla workbench tier bonuses and workbench upgrade craft-speed bonuses still apply on top of the multiplier. Industrial crafters use the same blueprint craft times, so they get the same speed-up. Admin `craft.instant` keeps its vanilla behaviour.
- The in-game crafting menu may still show vanilla craft times, because the client reads its own blueprint data. The server-side craft timer uses the faster time for newly started crafts; a craft already in progress keeps its current duration.
- `o.unload FastCraft` restores vanilla craft times immediately.
- Why it is included: the uMod CraftingController plugin (3.3.7) does not compile on Rust Protocol 2638, because it uses `ItemCraftTask.cancelled`, which no longer exists. FastCraft is a small original plugin that only changes crafting speed.

### Lantern fuel (SlowLanternFuel)

- SlowLanternFuel slows fuel consumption on an explicit allowlist of fuel-burning lanterns only: `lantern.deployed`, `tunalight.deployed`, `tunalight.skull.deployed`, `chineselantern.deployed`, `chineselantern_white.deployed`, `jackolantern.happy`, `jackolantern.angry` and `carvable.pumpkin`. Furnaces, campfires, BBQs, fireplaces, hobo barrels, cauldrons, refineries and every other fuel-burning entity keep vanilla behaviour.
- It skips all but one fuel-consumption cycle out of every N (N = the slowdown factor) and tracks the progress per lantern in `oxide/data/SlowLanternFuel.json`, so the slowdown survives plugin reloads and restarts. Entries are cleaned up when a lantern is destroyed, on server save and on map wipe.

```json
{
  "Slowdown factor (20 = lantern fuel lasts 20x as long as vanilla, 1 = vanilla)": 100.0,
  "Lantern prefabs affected (ShortPrefabName allowlist; nothing else is ever changed)": [
    "lantern.deployed",
    "tunalight.deployed",
    "tunalight.skull.deployed",
    "chineselantern.deployed",
    "chineselantern_white.deployed",
    "jackolantern.happy",
    "jackolantern.angry",
    "carvable.pumpkin"
  ]
}
```

- The factor must be between 1 and 10000; anything else falls back to 100. A value of 1 is vanilla. Reload with `o.reload SlowLanternFuel` after editing `oxide/config/SlowLanternFuel.json`.
- Burn times (vanilla: 1 low grade fuel = 10 min, 1 wood in a jack-o-lantern or pumpkin = 40 s): at 20x, 1 low grade fuel lasts 3 h 20 min; at 100x it lasts 16 h 40 min and 100 fuel about 69 days; 1 wood lasts about 1 h 7 min at 100x.
- None of these lanterns produce charcoal, so slowing them cannot be used to farm charcoal.

### Weapon wear (SlowItemWear)

- SlowItemWear multiplies the condition lost by ranged weapons (firearms, bows, crossbows, nailgun, speargun, launchers, flamethrowers; detected automatically from the item's held-entity prefab) and by weapon barrel attachments that wear out (silencers, muzzle brake, muzzle boost). Melee weapons, tools, armour, clothing, torches, diving gear and other use-counters are not touched.
- Every condition loss on an affected item is multiplied, including the final hit, so an item at the default 0.5 simply lasts about twice as many shots or swings before it breaks.

```json
{
  "Wear multiplier (0.5 = items lose half as much condition and last 2x as long, 1 = vanilla)": 0.5,
  "Affect ranged weapons (auto-detected from the item's held-entity prefab: guns, bows, crossbows, launchers, flamethrowers; no melee, tools or armour)": true,
  "Also affect weapon barrel attachments that wear out (weapon.mod.* with condition: silencers, muzzle brake, muzzle boost)": true,
  "Extra item shortnames affected (added on top of the detected items)": [],
  "Item shortnames never affected (exclusion always wins)": []
}
```

- The multiplier must be between 0.01 and 10; anything else falls back to 0.5. A value of 1 is vanilla. Reload with `o.reload SlowItemWear` after editing `oxide/config/SlowItemWear.json`.
- Repair bench costs and the maximum-condition loss from repairs are unchanged.
- Items that wear through other mechanics (car engine parts, handcuffs, parachutes, vehicle modules, thrown boomerang impacts) do not go through the condition-loss hook and stay vanilla.

### Team limit (ServerAudit)

- A new authorisation is blocked when the tool cupboard, auto turret or code lock (main + guest list) already has 3 unique authorised players. This covers self-authorise, assigning a friend (`OnCupboardAssign` / `OnTurretAssign`) and entering a code.
- Changing a code lock's main or guest code is blocked if the resulting combined main + guest list would have more than 3 players.
- Friend-list bulk authorisation raises no Oxide hook. Cupboards and vehicle privileges are capped natively by `server.max_privilege_auths 3`. Auto turrets ignore that setting, so ServerAudit also sweeps every 5 seconds (and just after a turret loot session ends) and removes any authorisations above 3 on cupboards, vehicle privileges, auto turrets and code locks (keeping the owner). It logs `team_limit_reconciled` and alerts online admins. Turret bulk authorisation can therefore exceed 3 only until the next sweep.
- WeekendRaid cannot protect wallpaper: Rust applies wallpaper damage and removal outside the damage hooks plugins can block, so wallpaper is cosmetic and may still be damaged during protected hours.
- The plugin hooks do not block server admins when authorising, but normal cupboard/vehicle authorisation still goes through the native capacity check, and the sweep trims any list above 3.

### Raid protection (WeekendRaid)

Outside raid hours, damage to protected player bases is allowed only for:
- the entity owner,
- a player directly authorised on the covering tool cupboard,
- holders of `weekendraid.bypass`.

Teammates are **not** exempt unless `Allow teammates of authorised players or of the entity owner to damage bases outside raid hours` is set to `true`. Decay and damage from non-player sources (helicopter, Bradley, NPCs, animals) are not blocked. Explosion or fire damage that cannot be attributed to any player is blocked on protected bases while `Block unattributed explosion and fire damage to protected bases outside raid hours` is `true` (default).

Optional third-party uMod plugins used in this setup (download from umod.org; see Credits below): GatherManager (2x), StackSizeController (5,000 raw resource stacks), Backpacks (small keep-on-death pouch), QuickSort, SortButton, FurnaceSplitter, NTeleportation (1 home), NoEscape (can block home teleport in combat/raid; raid blocking needs the matching NoEscape permissions such as `noescape.raid.tpblock`, and combat blocking is off by default in NoEscape and needs its combat settings plus `noescape.combat.tpblock`, or NTeleportation's own NoEscape integration enabled), RemoverTool, BlueprintShare, and admin tools AdminRadar, Vanish, EntityOwner and BoxLooters.

## 3. Permissions model

Keep admin permissions out of the `default` group.

```
# Players
oxide.grant group default inventorysort.use
oxide.grant group default backpacks.use
oxide.grant group default backpacks.keepondeath
oxide.grant group default backpacks.gui
oxide.grant group default removertool.normal
oxide.grant group default nteleportation.home
oxide.grant group default blueprintshare.use

# Admins (example group "admin")
oxide.grant group admin admingod.use
oxide.grant group admin removertool.admin

# Owner-only tools: grant to a single SteamID
oxide.grant user STEAMID64 cheatertroll.use
```

- `/troll` and the `troll` console command require `cheatertroll.use` for every connected player, including moderators and admins. The server console and RCON can always use `troll`.
- `/god` is available to server admins/moderators and holders of `admingod.use`. God mode is removed automatically if the player stops being an admin and does not hold `admingod.use`.

Optional, only after testing on a staging server: `oxide.grant group default quicksort.use`, `oxide.grant group default sortbutton.use`, `oxide.grant group default quicksort.lootall` and `oxide.grant group default furnacesplitter.use`. QuickSort and SortButton move items between containers on the player's behalf, and Loot All and furnace splitting change upstream item handling; these third-party paths may not apply every vanilla check, so grant them only after testing. InventorySort (`/sort`) is the built-in sorting option for this kit.

Check with `oxide.show group default` and `oxide.show group admin`.

## 4. Prison Wallet icon (Backpacks)

Backpacks can show a custom GUI button image. The reliable way is a direct `https://` PNG URL in `oxide/config/Backpacks.json`; the Rust client downloads it itself. Backpacks only uses the image URL when `Skin Id` is `0` (its default is a non-zero skin), so set both.

1. Host `assets/icons/prison-wallet-256.png` at a public HTTPS URL that serves the raw PNG (for example a `raw.githubusercontent.com` URL from a public repository).
2. In `oxide/config/Backpacks.json` set:

```json
"GUI Button": {
  "Enabled": true,
  "Skin Id": 0,
  "Image": "https://example.com/prison-wallet-256.png"
}
```

3. Reload Backpacks (`oxide.reload Backpacks`). Players may need to reconnect to see a newly changed image.

Other Prison Wallet settings used in this setup: `Backpack size > Default size` = 4, `Drop on Death (true/false)` = false, `Erase on Death (true/false)` = false, `Clear on wipe > Enabled` = false, and `Item restrictions > Enabled` = true with raid items in `Item restrictions > Default ruleset > Disallowed item short names` (e.g. `explosive.timed`, `explosive.satchel`, `ammo.rocket.basic`, `rocket.launcher`).

## 5. Credits and third-party licenses

The plugins in `plugins/` are original work by r3qz0r, written for the Oxide/uMod API. Rust is developed by [Facepunch Studios](https://rust.facepunch.com/). The plugins run on the [Oxide/uMod](https://umod.org/) modding framework.

Third-party plugins named in this guide are separate works by their authors. They are not bundled or modified in this repository and remain under their authors' licenses:

- Backpacks - WhiteThunder - https://umod.org/plugins/backpacks
- Sort Button - WhiteThunder, MON@H - https://umod.org/plugins/sort-button
- Quick Sort - MON@H - https://umod.org/plugins/quick-sort
- Furnace Splitter - FastBurst - https://umod.org/plugins/furnace-splitter
- Gather Manager - Mughisi - https://umod.org/plugins/gather-manager
- Stack Size Controller - AnExiledDev/patched by chrome - https://umod.org/plugins/stack-size-controller
- NTeleportation - nivex - https://umod.org/plugins/nteleportation
- No Escape - Calytic - https://umod.org/plugins/no-escape
- Remover Tool - Reneb/Fuji/Arainrr/Tryhard - https://umod.org/plugins/remover-tool
- Blueprint Share - c_creep, modified by SeesAll - https://umod.org/plugins/blueprint-share
- Admin Radar - nivex - https://umod.org/plugins/admin-radar
- Entity Owner - Calytic - https://umod.org/plugins/entity-owner
- BoxLooters - 4seti / k1lly0u - https://umod.org/plugins/box-looters
- Vanish - Whispers88 - https://umod.org/plugins/vanish
- Automatic Authorization - k1lly0u/Arainrr/ADS - https://umod.org/plugins/automatic-authorization (referenced only as an optional plugin name)

See also the Credits section in the [README](../README.md).
