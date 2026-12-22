// SPDX-License-Identifier: MIT
// Copyright (c) 2026 r3qz0r

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Oxide.Core;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("Cheater Troll", "r3qz0r", "1.2.1")]
    [Description("Admin-only toggles to quietly punish suspected cheaters: nodamage, heal (players AND bases), c4beep, drop, butterfingers. Modes persist across restarts until turned off.")]
    public class CheaterTroll : RustPlugin
    {
        private const string PermUse = "cheatertroll.use";
        private const string C4BeepPrefab = "assets/prefabs/tools/c4/effects/c4_beep.prefab";
        private const float BeepInterval = 4f;
        private const float ButterInterval = 6f;
        private const float ButterChance = 0.25f;
        private const string DataFile = "CheaterTroll";

        private static readonly string[] Modes = { "nodamage", "heal", "c4beep", "drop", "butterfingers" };

        // SteamID -> active modes (persisted)
        private Dictionary<ulong, HashSet<string>> _active = new Dictionary<ulong, HashSet<string>>();
        private readonly Dictionary<ulong, Timer> _beepTimers = new Dictionary<ulong, Timer>();
        private readonly Dictionary<ulong, Timer> _butterTimers = new Dictionary<ulong, Timer>();
        private readonly System.Random _rng = new System.Random();

        private class StoredData
        {
            [JsonProperty("Active troll modes by SteamID")]
            public Dictionary<string, List<string>> Players = new Dictionary<string, List<string>>();
        }

        #region Persistence

        private void LoadData()
        {
            _active.Clear();
            StoredData data = null;
            try { data = Interface.Oxide.DataFileSystem.ReadObject<StoredData>(DataFile); }
            catch (Exception ex) { PrintWarning($"Could not read {DataFile}.json: {ex.Message}"); }
            if (data?.Players == null) return;
            foreach (var kv in data.Players)
            {
                ulong id;
                if (!ulong.TryParse(kv.Key, out id) || kv.Value == null) continue;
                var set = new HashSet<string>(kv.Value.Where(m => Modes.Contains(m)));
                if (set.Count > 0) _active[id] = set;
            }
        }

        private void SaveData()
        {
            var data = new StoredData();
            foreach (var kv in _active)
            {
                if (kv.Value == null || kv.Value.Count == 0) continue;
                data.Players[kv.Key.ToString()] = kv.Value.OrderBy(m => m).ToList();
            }
            try { Interface.Oxide.DataFileSystem.WriteObject(DataFile, data); }
            catch (Exception ex) { PrintError($"Could not write {DataFile}.json: {ex.Message}"); }
        }

        #endregion

        private void Init()
        {
            permission.RegisterPermission(PermUse, this);
            LoadData();
        }

        private void OnServerInitialized()
        {
            // Re-attach timers for players already online (e.g. plugin reload)
            foreach (var p in BasePlayer.activePlayerList) AttachTimers(p);
            if (_active.Count > 0)
                Puts($"Loaded {_active.Count} persisted troll target(s): " + string.Join("; ", _active.Select(kv => $"{kv.Key}: {string.Join(", ", kv.Value.OrderBy(m => m).ToArray())}").ToArray()));
        }

        private void OnPlayerConnected(BasePlayer player) => AttachTimers(player);

        private void OnPlayerDisconnected(BasePlayer player, string reason)
        {
            if (player == null) return;
            var id = (ulong)player.userID;
            DestroyTimer(_beepTimers, id);
            DestroyTimer(_butterTimers, id);
        }

        private void AttachTimers(BasePlayer player)
        {
            if (player == null) return;
            var id = (ulong)player.userID;
            if (HasMode(id, "c4beep")) UpdateBeep(player, true);
            if (HasMode(id, "butterfingers")) UpdateButter(player, true);
        }

        private void Unload()
        {
            SaveData();
            foreach (var t in _beepTimers.Values) t?.Destroy();
            foreach (var t in _butterTimers.Values) t?.Destroy();
            _beepTimers.Clear();
            _butterTimers.Clear();
        }

        private bool HasMode(ulong id, string mode)
        {
            HashSet<string> set;
            return _active.TryGetValue(id, out set) && set.Contains(mode);
        }

        // Owner-only by design: connected players (including moderators and admins) need cheatertroll.use.
        private bool CanUse(BasePlayer player)
        {
            return player != null && permission.UserHasPermission(player.UserIDString, PermUse);
        }

        #region Mode handling

        private string ApplyMode(ulong id, BasePlayer target, string mode)
        {
            var name = target != null ? target.displayName : id.ToString();

            if (mode == "status")
                return $"{name} ({id}): {DescribeModes(id)}";

            if (mode == "off")
            {
                ClearAll(id);
                SaveData();
                return $"Cleared all troll effects on {name} ({id}).";
            }

            if (!Modes.Contains(mode))
                return $"Unknown mode '{mode}'. Modes: {string.Join(", ", Modes)}, off, status.";

            HashSet<string> set;
            if (!_active.TryGetValue(id, out set))
            {
                set = new HashSet<string>();
                _active[id] = set;
            }

            bool enabled;
            if (set.Contains(mode))
            {
                set.Remove(mode);
                enabled = false;
            }
            else
            {
                set.Add(mode);
                enabled = true;
            }

            if (target != null && target.IsConnected)
            {
                if (mode == "c4beep") UpdateBeep(target, enabled);
                if (mode == "butterfingers") UpdateButter(target, enabled);
            }
            else
            {
                // Offline target: make sure stale timers are stopped; timers re-attach on connect.
                if (!enabled && mode == "c4beep") DestroyTimer(_beepTimers, id);
                if (!enabled && mode == "butterfingers") DestroyTimer(_butterTimers, id);
            }

            if (set.Count == 0) _active.Remove(id);
            SaveData();

            return $"{mode} {(enabled ? "enabled" : "disabled")} for {name} ({id}){(target == null ? " [offline]" : "")}. Active: {DescribeModes(id)}";
        }

        private static void DestroyTimer(Dictionary<ulong, Timer> dict, ulong id)
        {
            Timer t;
            if (dict.TryGetValue(id, out t)) { t?.Destroy(); dict.Remove(id); }
        }

        private string ListText()
        {
            if (_active.Count == 0) return "No players are currently trolled.";
            var lines = new List<string> { $"Trolled players ({_active.Count}):" };
            foreach (var kv in _active.OrderBy(k => k.Key))
            {
                var p = BasePlayer.FindByID(kv.Key) ?? BasePlayer.FindSleeping(kv.Key);
                var online = BasePlayer.FindByID(kv.Key)?.IsConnected == true ? "online" : "offline";
                lines.Add($"  {kv.Key} {(p != null ? p.displayName : "")} [{online}]: {string.Join(", ", kv.Value.OrderBy(m => m).ToArray())}");
            }
            return string.Join("\n", lines.ToArray());
        }

        private string DescribeModes(ulong id)
        {
            HashSet<string> set;
            if (!_active.TryGetValue(id, out set) || set.Count == 0) return "none";
            return string.Join(", ", set.OrderBy(m => m).ToArray());
        }

        private void ClearAll(ulong id)
        {
            _active.Remove(id);
            DestroyTimer(_beepTimers, id);
            DestroyTimer(_butterTimers, id);
        }

        #endregion

        #region Commands

        private const string Usage = "Usage: troll list | troll <steamid|name> <nodamage|heal|c4beep|drop|butterfingers|off|status>";

        [ChatCommand("troll")]
        private void CmdTroll(BasePlayer player, string command, string[] args)
        {
            if (!CanUse(player))
            {
                SendReply(player, "You don't have permission to use /troll.");
                return;
            }

            if (args.Length >= 1 && args[0].Equals("list", StringComparison.OrdinalIgnoreCase))
            {
                SendReply(player, ListText());
                return;
            }

            if (args.Length < 2)
            {
                SendReply(player, Usage);
                return;
            }

            ulong id;
            BasePlayer target;
            if (ulong.TryParse(args[0], out id) && args[0].Length >= 17)
            {
                target = BasePlayer.FindByID(id) ?? BasePlayer.FindSleeping(id);
            }
            else
            {
                target = FindPlayer(args[0], player);
                if (target == null) return;
                id = (ulong)target.userID;
            }

            var result = ApplyMode(id, target, args[1].ToLower());
            SendReply(player, result);
            Puts($"{player.displayName}: {result}");
        }

        [ConsoleCommand("troll")]
        private void CmdTrollConsole(ConsoleSystem.Arg arg)
        {
            var caller = arg.Connection?.player as BasePlayer;
            if (arg.Connection != null)
            {
                bool allowed = caller != null
                    ? permission.UserHasPermission(caller.UserIDString, PermUse)
                    : false; // connected client without a player object: deny
                if (!allowed) { arg.ReplyWith("Not allowed. Requires the cheatertroll.use permission."); return; }
            }

            var args = arg.Args == null ? new string[0] : arg.Args.Select(a => a.ToString()).ToArray();
            if (args.Length >= 1 && args[0].Equals("list", StringComparison.OrdinalIgnoreCase))
            {
                arg.ReplyWith(ListText());
                return;
            }
            if (args.Length < 2)
            {
                arg.ReplyWith(Usage);
                return;
            }

            ulong id;
            BasePlayer target = null;
            if (ulong.TryParse(args[0], out id) && args[0].Length >= 17)
            {
                target = BasePlayer.FindByID(id) ?? BasePlayer.FindSleeping(id);
            }
            else
            {
                var matches = BasePlayer.allPlayerList
                    .Where(p => p != null && p.displayName != null && p.displayName.IndexOf(args[0], StringComparison.OrdinalIgnoreCase) >= 0)
                    .ToList();
                if (matches.Count == 0) { arg.ReplyWith($"No player matching '{args[0]}'. Use a SteamID for offline players."); return; }
                var exactMatches = matches.Where(p => p.displayName.Equals(args[0], StringComparison.OrdinalIgnoreCase)).ToList();
                if (exactMatches.Count > 1 || (exactMatches.Count == 0 && matches.Count > 1))
                {
                    var show = exactMatches.Count > 1 ? exactMatches : matches;
                    arg.ReplyWith($"Multiple players match '{args[0]}', use the SteamID: {string.Join(", ", show.Select(p => $"{p.displayName} ({(ulong)p.userID})").ToArray())}");
                    return;
                }
                target = exactMatches.Count == 1 ? exactMatches[0] : matches[0];
                id = (ulong)target.userID;
            }

            var result = ApplyMode(id, target, args[1].ToLower());
            arg.ReplyWith(result);
            Puts($"CONSOLE: {result}");
        }

        private BasePlayer FindPlayer(string nameOrId, BasePlayer caller)
        {
            ulong uid;
            if (ulong.TryParse(nameOrId, out uid))
            {
                var byId = BasePlayer.FindByID(uid) ?? BasePlayer.FindSleeping(uid);
                if (byId == null) SendReply(caller, $"No player found with ID {nameOrId}.");
                return byId;
            }

            var matches = BasePlayer.activePlayerList
                .Where(p => p.displayName.IndexOf(nameOrId, StringComparison.OrdinalIgnoreCase) >= 0)
                .ToList();

            if (matches.Count == 0)
            {
                SendReply(caller, $"No online player matching '{nameOrId}'.");
                return null;
            }
            var exactMatches = matches.Where(p => p.displayName.Equals(nameOrId, StringComparison.OrdinalIgnoreCase)).ToList();
            if (exactMatches.Count == 1) return exactMatches[0];
            if (exactMatches.Count > 1 || matches.Count > 1)
            {
                var show = exactMatches.Count > 1 ? exactMatches : matches;
                SendReply(caller, $"Multiple players match '{nameOrId}', use the SteamID: {string.Join(", ", show.Select(p => $"{p.displayName} ({(ulong)p.userID})").ToArray())}");
                return null;
            }
            return matches[0];
        }

        #endregion

        #region Effects

        private void UpdateBeep(BasePlayer target, bool enabled)
        {
            var id = (ulong)target.userID;
            DestroyTimer(_beepTimers, id);
            if (!enabled) return;

            _beepTimers[id] = timer.Every(BeepInterval, () =>
            {
                var p = BasePlayer.FindByID(id);
                if (p == null || !p.IsConnected) return;
                var offset = new Vector3((float)(_rng.NextDouble() * 4.0 - 2.0), 0f, (float)(_rng.NextDouble() * 4.0 - 2.0));
                if (p.net?.connection == null) return;
                Effect.server.Run(C4BeepPrefab, p.transform.position + offset, Vector3.zero, null, false,
                    new List<Network.Connection> { p.net.connection });
            });
        }

        private void UpdateButter(BasePlayer target, bool enabled)
        {
            var id = (ulong)target.userID;
            DestroyTimer(_butterTimers, id);
            if (!enabled) return;

            _butterTimers[id] = timer.Every(ButterInterval, () =>
            {
                var p = BasePlayer.FindByID(id);
                if (p == null || !p.IsConnected || p.IsDead() || p.IsSleeping()) return;
                if (_rng.NextDouble() > ButterChance) return;
                DropHeld(p);
            });
        }

        // Drop only when the item would be dropped normally: never destroy items that cannot be dropped.
        private void DropHeld(BasePlayer p)
        {
            if (p == null || p.IsRestrainedOrSurrendering) return;
            var item = p.GetActiveItem();
            if (item == null || item.IsLocked()) return;
            if (item.parent != null && item.parent.IsLocked()) return;
            if (item.info == null || item.info.HasFlag(ItemDefinition.Flag.NoDropping)) return;
            var pos = p.GetDropPosition();
            if (pos == Vector3.zero) return;
            var dropCheck = Interface.CallHook("CanDropActiveItem", p);
            if (dropCheck is bool ? !(bool)dropCheck : dropCheck != null) return;
            item.Drop(pos, p.GetDropVelocity());
            p.SendNetworkUpdate();
        }

        // Rust calls OnWeaponReload(BaseProjectile, BasePlayer) when a reload starts.
        private void OnWeaponReload(BaseProjectile weapon, BasePlayer player)
        {
            if (player == null || weapon == null) return;
            var id = (ulong)player.userID;
            if (!HasMode(id, "drop")) return;
            var item = weapon.GetItem();
            if (item == null) return;
            var uid = item.uid;
            NextTick(() =>
            {
                if (player == null || !player.IsConnected || player.IsDead() || !HasMode(id, "drop")) return;
                var held = player.GetActiveItem();
                if (held == null || held.uid != uid) return; // switched items: leave it alone
                DropHeld(player);
            });
        }

        // Resolve the player responsible for damage, including explosives/rockets/fire where InitiatorPlayer may be unset.
        private BasePlayer ResolveAttacker(HitInfo info, out ulong attackerId)
        {
            attackerId = 0;
            if (info.InitiatorPlayer != null && !info.InitiatorPlayer.IsNpc)
            {
                attackerId = (ulong)info.InitiatorPlayer.userID;
                return info.InitiatorPlayer;
            }
            var init = info.Initiator;
            if (init == null) return null;
            var bp = init as BasePlayer;
            if (bp != null)
            {
                if (bp.IsNpc) return null;
                attackerId = (ulong)bp.userID;
                return bp;
            }
            if (init.OwnerID.IsSteamId())
            {
                attackerId = init.OwnerID;
                return BasePlayer.FindByID(attackerId) ?? BasePlayer.FindSleeping(attackerId);
            }
            var creator = init.creatorEntity as BasePlayer;
            if (creator != null && !creator.IsNpc)
            {
                attackerId = (ulong)creator.userID;
                return creator;
            }
            return null;
        }

        private static bool IsStructureLike(BaseCombatEntity entity)
        {
            if (entity is BasePlayer || entity is BaseNpc || entity is BaseCorpse) return false;
            if (entity is DecayEntity) return true;           // building blocks, doors, TC, external walls, barricades
            if (entity is BuildingBlock || entity is Door) return true;
            if (entity is BuildingPrivlidge) return true;
            if (entity is StorageContainer) return true;
            if (entity is BaseOven) return true;
            if (entity is AutoTurret || entity is FlameTurret || entity is GunTrap) return true;
            if (entity is SleepingBag) return true;
            if (entity is IOEntity) return true;
            string n = entity.ShortPrefabName ?? string.Empty;
            return n.Contains("deployed");
        }

        private object OnEntityTakeDamage(BaseCombatEntity entity, HitInfo info)
        {
            if (entity == null || info == null || _active.Count == 0) return null;

            ulong id;
            var attacker = ResolveAttacker(info, out id);
            if (id == 0) return null;

            HashSet<string> modes;
            if (!_active.TryGetValue(id, out modes) || modes.Count == 0) return null;

            var victimPlayer = entity as BasePlayer;
            if (victimPlayer != null && (ulong)victimPlayer.userID == id) return null;
            if (attacker != null && attacker == entity) return null;

            if (modes.Contains("nodamage"))
            {
                info.damageTypes.ScaleAll(0f);
                return null;
            }

            if (modes.Contains("heal"))
            {
                bool isOtherPlayer = victimPlayer != null && !victimPlayer.IsNpc;
                bool isOthersStructure = false;
                if (!isOtherPlayer && IsStructureLike(entity))
                {
                    ulong owner = entity.OwnerID;
                    if (owner != id)
                    {
                        // player-owned, or a building piece covered by someone's tool cupboard
                        isOthersStructure = owner.IsSteamId() || entity.GetBuildingPrivilege() != null;
                    }
                }
                if (!isOtherPlayer && !isOthersStructure) return null;

                var amount = info.damageTypes.Total();
                info.damageTypes.Clear();
                info.HitMaterial = 0;
                info.DoHitEffects = false;

                if (amount > 0f)
                {
                    if (isOtherPlayer)
                    {
                        if (victimPlayer.IsWounded()) victimPlayer.StopWounded();
                        victimPlayer.Heal(amount);
                    }
                    else
                    {
                        float max = entity.MaxHealth();
                        entity.health = Mathf.Min(max, entity.health + amount);
                        var bb = entity as BuildingBlock;
                        if (bb != null) bb.SendNetworkUpdate();
                        else entity.SendNetworkUpdate();
                    }
                }
                return true;
            }

            return null;
        }

        #endregion
    }
}
