# Rust Vanilla+ Kit

A small set of lean, from-scratch [Oxide/uMod](https://umod.org) plugins and a setup guide for running a **Vanilla+ Solo/Duo/Trio** Rust server.

## Compatibility target

- Rust **Protocol 2638** (Unity 6000)
- **Oxide 2.0.8159**

The plugins use Rust/Oxide APIs as of this build. After a Rust or Oxide update, check the server console / `oxide/logs` for compile errors.

## What's included

### `plugins/` - custom plugins

| Plugin | Purpose | Permissions |
|---|---|---|
| `AdminGod.cs` | Admin `/god` (and console `admingod`): no incoming damage, metabolism topped up, protected from looting (other admins and holders of admingod.use can still loot them). Persists across restarts, and is removed automatically when the player is no longer an admin and does not hold `admingod.use`. | `admingod.use` (or server admin / moderator) |
| `CheaterTroll.cs` | Owner tool `/troll` (and console `troll`) toggles to quietly inconvenience a suspected cheater while evidence is gathered: `nodamage`, `heal`, `c4beep`, `drop`, `butterfingers`. | `cheatertroll.use` only (server console / RCON always allowed) |
| `FastCraft.cs` | Speeds up crafting by a configurable multiplier (default 2 = 2x speed = half craft time) by scaling blueprint craft times on the server. Vanilla workbench tier bonuses still apply on top, and industrial crafters get the same speed-up. The crafting menu may still show vanilla times; crafts in progress keep their current duration. `o.unload FastCraft` restores vanilla craft times. | none |
| `InventorySort.cs` | SORT button on the Tab inventory screen, plus `/sort` / `/sortinv`: merges and sorts the 24 main inventory slots (category, name, amount). Refuses while dead, wounded, sleeping, restrained or surrendering; locked items keep their slots. | `inventorysort.use` |
| `ServerAudit.cs` | Silent JSONL telemetry (F7 reports, anti-hack violations, other players' stash reveals, looting of other players' containers); enforces a 3-player authorisation cap on tool cupboards, vehicle privileges, code locks and auto turrets (immediately on normal player actions; turret bulk authorisation, admin commands and direct edits by other plugins are caught by a sweep every 5 seconds); alerts admins when a non-teammate uncovers someone's stash; `/report` and admin `/reports`. | `serveraudit.admin` (or server admin) for `/reports` |
| `ShortNight.cs` | Halves night length without changing daytime; restores the original day length on unload. | server admin |
| `SilentGive.cs` | Hides the global chat broadcast when admins spawn items; the give is still written to the server log and to `oxide/logs/SilentGive/`. | none |
| `SimpleWelcome.cs` | Short join welcome, `/rules`, `/info` (also `/help`, `/commands`), and `/home help\|set\|cancel` aliases for NTeleportation (only while NTeleportation is loaded). | none |
| `SlowItemWear.cs` | Scales durability loss for ranged weapons (guns, bows, crossbows, launchers, flamethrowers) and their wearing barrel attachments (silencers, muzzle brake, muzzle boost) by a configurable multiplier (default 0.5 = half the wear, twice the lifespan). Melee, tools, armour, clothing and use-counters such as torches are untouched. | none |
| `SlowLanternFuel.cs` | Slows fuel burn on an explicit allowlist of lanterns only (lantern, tunalight, skull tunalight, Chinese lanterns, jack-o-lanterns, carvable pumpkin) by a configurable factor (default 100x: 1 low grade fuel lasts about 16 h 40 min instead of 10 min). Furnaces, campfires, BBQs, fireplaces and every other fuel-burning entity are untouched. | none |
| `WeekendRaid.cs` | Weekend-only raiding (default Fri 18:00 - Sun 23:59 UTC, configurable days and UTC offset). `/raid` shows status; admins can override open/close. | `weekendraid.admin`, `weekendraid.bypass` |

### `assets/icons/`

`prison-wallet-256.png` - a 256x256 icon for a small keep-on-death backpack ("Prison Wallet") built with the Backpacks plugin. It is original artwork generated for this project (AI image generation, then resized to 256x256) and contains no third-party game assets.

### `docs/`

[`docs/vanillaplus-setup.md`](docs/vanillaplus-setup.md) - example server settings, permissions model, how to use the icon with Backpacks, and credits.

## Install

1. Copy the `.cs` files you want from `plugins/` into `oxide/plugins/` on your server. Oxide compiles each file on upload/change.
2. Grant permissions as needed, e.g. `oxide.grant group default inventorysort.use`.
3. Edit the generated files in `oxide/config/` if you want to change defaults.

## Data and logs written at runtime

These plugins write operational data on the server (player SteamIDs, names, positions, reports). Keep those files private.

| Plugin | Location |
|---|---|
| ServerAudit | `oxide/data/ServerAudit/audit_YYYY-MM-DD.jsonl`, `oxide/logs/ServerAudit/reports_YYYY-MM-DD.txt` (files older than 30 days are deleted) |
| AdminGod | `oxide/data/AdminGod.json` |
| CheaterTroll | `oxide/data/CheaterTroll.json` |
| InventorySort | `oxide/data/InventorySort.json` (players who hid the button) |
| WeekendRaid | `oxide/data/WeekendRaid.json` (admin override, explosive ownership memory) |
| SilentGive | `oxide/logs/SilentGive/` |
| SlowLanternFuel | `oxide/data/SlowLanternFuel.json` (per-lantern burn progress keyed by entity ID, plus the slowdown factor and a save timestamp; no player identifiers) |

## Credits and third-party licenses

- **[Rust](https://rust.facepunch.com/)** is developed by **Facepunch Studios**. This project is not affiliated with or endorsed by Facepunch Studios.
- **[Oxide / uMod](https://umod.org)** is the plugin framework these plugins are written for ([uMod GitHub](https://github.com/OxideMod)).

The setup guide describes optional third-party uMod plugins. They are **not** included or redistributed in this repository; download them from their official pages, and they remain under their respective authors' licenses and terms.

| Plugin | Author(s) | Official page |
|---|---|---|
| Backpacks | WhiteThunder | [umod.org/plugins/backpacks](https://umod.org/plugins/backpacks) |
| Sort Button | WhiteThunder, MON@H | [umod.org/plugins/sort-button](https://umod.org/plugins/sort-button) |
| Quick Sort | MON@H | [umod.org/plugins/quick-sort](https://umod.org/plugins/quick-sort) |
| Furnace Splitter | FastBurst | [umod.org/plugins/furnace-splitter](https://umod.org/plugins/furnace-splitter) |
| Gather Manager | Mughisi | [umod.org/plugins/gather-manager](https://umod.org/plugins/gather-manager) |
| Stack Size Controller | AnExiledDev (patched by chrome) | [umod.org/plugins/stack-size-controller](https://umod.org/plugins/stack-size-controller) |
| NTeleportation | nivex | [umod.org/plugins/nteleportation](https://umod.org/plugins/nteleportation) |
| No Escape | Calytic | [umod.org/plugins/no-escape](https://umod.org/plugins/no-escape) |
| Remover Tool | Reneb, Fuji, Arainrr, Tryhard | [umod.org/plugins/remover-tool](https://umod.org/plugins/remover-tool) |
| Blueprint Share | c_creep, modified by SeesAll | [umod.org/plugins/blueprint-share](https://umod.org/plugins/blueprint-share) |
| Admin Radar | nivex | [umod.org/plugins/admin-radar](https://umod.org/plugins/admin-radar) |
| Entity Owner | Calytic | [umod.org/plugins/entity-owner](https://umod.org/plugins/entity-owner) |
| BoxLooters | 4seti, k1lly0u | [umod.org/plugins/box-looters](https://umod.org/plugins/box-looters) |
| Vanish | Whispers88 | [umod.org/plugins/vanish](https://umod.org/plugins/vanish) |
| Automatic Authorization | k1lly0u, Arainrr, ADS | [umod.org/plugins/automatic-authorization](https://umod.org/plugins/automatic-authorization) |

Thanks to all of these authors for their work on the uMod community.

## License

The custom plugins, documentation and icon in this repository are original work, MIT licensed (see [LICENSE](LICENSE)). Third-party plugins mentioned in the documentation are not part of this repository and keep their own licenses.
