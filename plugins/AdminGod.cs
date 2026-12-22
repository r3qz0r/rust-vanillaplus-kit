// SPDX-License-Identifier: MIT
// Copyright (c) 2026 r3qz0r

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Oxide.Core;

namespace Oxide.Plugins
{
    [Info("Admin God", "r3qz0r", "1.2.1")]
    [Description("Admin-only /god mode: no incoming damage, no bleeding/radiation/poison/temperature/drowning damage, health/food/water topped up, protected from being looted. Persists across restarts. Silent to other players.")]
    public class AdminGod : RustPlugin
    {
        private const string PermUse = "admingod.use";
        private const string DataFile = "AdminGod";

        private HashSet<ulong> _godded = new HashSet<ulong>();
        private Timer _topUpTimer;

        private class StoredData
        {
            [JsonProperty("Godded SteamIDs")]
            public List<string> Godded = new List<string>();
        }

        #region Data

        private bool _dataReadFailed;

        // Reads the persisted file without letting Oxide replace an empty/null file with defaults.
        // Returns false if an existing file could not be read (it is then left untouched).


        // JObject.Parse silently collapses identically spelled duplicate keys, so scan the raw token stream.
        private static bool HasDuplicateKeys(string raw)
        {
            var stack = new Stack<HashSet<string>>();
            using (var sr = new System.IO.StringReader(raw))
            using (var jr = new Newtonsoft.Json.JsonTextReader(sr))
            {
                while (jr.Read())
                {
                    if (jr.TokenType == Newtonsoft.Json.JsonToken.StartObject) stack.Push(new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                    else if (jr.TokenType == Newtonsoft.Json.JsonToken.EndObject) stack.Pop();
                    else if (jr.TokenType == Newtonsoft.Json.JsonToken.PropertyName && stack.Count > 0)
                        if (!stack.Peek().Add((string)jr.Value)) return true;
                }
            }
            return false;
        }

        // Existing file must be a JSON object with exactly the expected key spelled exactly (case-sensitive),
        // no duplicates, otherwise misspelled keys would silently load as empty defaults and be saved back.
        private static bool SchemaOk(string raw, string key, Newtonsoft.Json.Linq.JTokenType kind)
        {
            try
            {
                if (HasDuplicateKeys(raw)) return false;
                var obj = Newtonsoft.Json.Linq.JObject.Parse(raw);
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                Newtonsoft.Json.Linq.JProperty found = null;
                foreach (var pr in obj.Properties())
                {
                    if (!seen.Add(pr.Name)) return false;
                    if (pr.Name == key) found = pr;
                    else return false; // unknown key
                }
                if (found == null) return false;
                return found.Value.Type == kind;
            }
            catch { return false; }
        }

        private bool TryReadRaw(string name, out string raw, out bool exists)
        {
            raw = null; exists = false;
            try
            {
                var path = System.IO.Path.Combine(Interface.Oxide.DataFileSystem.Directory, name + ".json");
                exists = System.IO.File.Exists(path);
                if (!exists) return true;
                raw = System.IO.File.ReadAllText(path);
                if (string.IsNullOrWhiteSpace(raw)) return false;
                return SchemaOk(raw, "Godded SteamIDs", Newtonsoft.Json.Linq.JTokenType.Array);
            }
            catch { return false; }
        }

        private void LoadData()
        {
            _godded.Clear();
            _dataReadFailed = false;
            string raw; bool exists;
            if (!TryReadRaw(DataFile, out raw, out exists))
            {
                _dataReadFailed = true;
                PrintError($"Could not read {DataFile}.json (empty or invalid). God-mode list left unchanged on disk; saves are paused until the file is fixed and the plugin reloaded.");
                return;
            }
            try
            {
                var data = Interface.Oxide.DataFileSystem.ReadObject<StoredData>(DataFile);
                if (data?.Godded != null)
                    foreach (var s in data.Godded)
                    {
                        ulong id;
                        if (ulong.TryParse(s, out id)) _godded.Add(id);
                    }
            }
            catch (Exception ex)
            {
                _dataReadFailed = true;
                PrintError($"Could not read {DataFile}.json: {ex.Message}. Saves are paused until the file is fixed and the plugin reloaded.");
            }
        }

        private void SaveData()
        {
            if (_dataReadFailed) return; // never overwrite a data file that failed to load
            var data = new StoredData { Godded = _godded.Select(i => i.ToString()).OrderBy(s => s).ToList() };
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
            RevalidateAll("startup");
            foreach (var p in BasePlayer.activePlayerList)
                if (IsGodded(p)) ApplyGodMetabolism(p);
            _topUpTimer = timer.Every(5f, () =>
            {
                if (_godded.Count == 0) return;
                RevalidateAll("periodic check"); // raw stored set, including offline players
                foreach (var p in BasePlayer.activePlayerList)
                    if (IsGodded(p) && p.IsAlive()) ApplyGodMetabolism(p);
            });
            if (_godded.Count > 0) Puts($"Restored {_godded.Count} godded player(s): {string.Join(", ", _godded.Select(i => i.ToString()).ToArray())}");
        }

        private void Unload()
        {
            _topUpTimer?.Destroy();
            SaveData();
        }

        private void OnPlayerConnected(BasePlayer player)
        {
            if (player == null || !_godded.Contains((ulong)player.userID)) return;
            NextTick(() =>
            {
                if (player == null || !player.IsConnected) return;
                RevokeIfIneligible((ulong)player.userID, "connected");
                if (IsGodded(player)) ApplyGodMetabolism(player);
            });
        }

        private bool HasAccess(BasePlayer player)
        {
            return player != null && (player.IsAdmin || permission.UserHasPermission(player.UserIDString, PermUse));
        }

        // God mode is an admin tool: it only stays active while the player is an owner/moderator or holds admingod.use.
        private bool IsEligible(ulong id)
        {
            if (permission.UserHasPermission(id.ToString(), PermUse)) return true;
            try
            {
                return ServerUsers.Is(id, ServerUsers.UserGroup.Owner) || ServerUsers.Is(id, ServerUsers.UserGroup.Moderator);
            }
            catch { return false; }
        }

        private void RevokeIfIneligible(ulong id, string why)
        {
            if (!_godded.Contains(id) || IsEligible(id)) return;
            _godded.Remove(id);
            SaveData();
            Puts($"God mode removed from {id}: no longer an admin or holder of {PermUse} ({why}).");
            var p = BasePlayer.FindByID(id);
            if (p != null && p.IsConnected) p.ChatMessage("Your god mode was removed because you no longer have admin access.");
        }

        private void RevalidateAll(string why)
        {
            foreach (var id in _godded.ToList()) RevokeIfIneligible(id, why);
        }

        private void OnUserPermissionRevoked(string id, string permName) { ulong uid; if (ulong.TryParse(id, out uid)) NextTick(() => RevokeIfIneligible(uid, "permission revoked")); }
        private void OnUserGroupRemoved(string id, string groupName) { ulong uid; if (ulong.TryParse(id, out uid)) NextTick(() => RevokeIfIneligible(uid, "group removed")); }
        private void OnGroupPermissionRevoked(string groupName, string permName) => NextTick(() => RevalidateAll("group permission revoked"));

        private bool IsGodded(BasePlayer p) => p != null && _godded.Contains((ulong)p.userID) && IsEligible((ulong)p.userID);

        #region God behaviour

        private void ApplyGodMetabolism(BasePlayer p)
        {
            if (p == null || p.metabolism == null) return;
            var m = p.metabolism;
            m.bleeding.value = 0f;
            m.radiation_level.value = 0f;
            m.radiation_poison.value = 0f;
            m.poison.value = 0f;
            m.oxygen.value = 1f;
            m.temperature.value = 25f;
            m.calories.value = m.calories.max;
            m.hydration.value = m.hydration.max;
            if (p.IsAlive() && p.health < p.MaxHealth()) p.health = p.MaxHealth();
            p.SendNetworkUpdate();
        }

        private object OnEntityTakeDamage(BasePlayer player, HitInfo info)
        {
            if (player == null || info == null || _godded.Count == 0) return null;
            if (!IsGodded(player)) return null;
            info.damageTypes.Clear();
            info.DoHitEffects = false;
            return true;
        }

        private void OnRunPlayerMetabolism(PlayerMetabolism metabolism, BaseCombatEntity ownerEntity, float delta)
        {
            if (metabolism == null || _godded.Count == 0) return;
            var player = ownerEntity as BasePlayer;
            if (player == null || !IsGodded(player)) return;
            metabolism.bleeding.value = 0f;
            metabolism.radiation_level.value = 0f;
            metabolism.radiation_poison.value = 0f;
            metabolism.poison.value = 0f;
            if (metabolism.oxygen.value < 1f) metabolism.oxygen.value = 1f;
            if (metabolism.temperature.value < 20f || metabolism.temperature.value > 30f) metabolism.temperature.value = 25f;
            if (metabolism.calories.value < metabolism.calories.max) metabolism.calories.value = metabolism.calories.max;
            if (metabolism.hydration.value < metabolism.hydration.max) metabolism.hydration.value = metabolism.hydration.max;
            if (player.IsAlive() && player.health < player.MaxHealth()) player.health = player.MaxHealth();
        }

        private object CanLootPlayer(BasePlayer target, BasePlayer looter)
        {
            if (target == null || looter == null || _godded.Count == 0) return null;
            if (!IsGodded(target)) return null;
            if (looter == target || looter.IsAdmin || permission.UserHasPermission(looter.UserIDString, PermUse)) return null;
            return false;
        }

        #endregion

        #region Toggle helpers

        private const string ManageDenied = "Only the server owner can change god mode for other players.";

        private string SetGod(ulong id, BasePlayer target, bool? enable)
        {
            bool currently = _godded.Contains(id);
            bool want = enable ?? !currently;
            if (want && !IsEligible(id))
                return $"God mode NOT enabled for {(target != null ? target.displayName + " (" + id + ")" : id.ToString())}: the player is not an admin and does not hold {PermUse}.";
            var name = target != null ? $"{target.displayName} ({id})" : id.ToString();
            if (want) _godded.Add(id); else _godded.Remove(id);
            SaveData();
            if (target != null)
            {
                if (want) ApplyGodMetabolism(target);
            }
            return $"God mode {(want ? "ENABLED" : "DISABLED")} for {name}{(target == null ? " [offline]" : "")}{(currently == want ? " (unchanged)" : "")}.";
        }

        private string ListText()
        {
            if (_godded.Count == 0) return "No players currently have god mode.";
            var lines = new List<string> { $"God mode active ({_godded.Count}):" };
            foreach (var id in _godded.OrderBy(i => i))
            {
                var p = BasePlayer.FindByID(id) ?? BasePlayer.FindSleeping(id);
                var online = BasePlayer.FindByID(id)?.IsConnected == true ? "online" : "offline";
                lines.Add($"  {id} {(p != null ? p.displayName : "")} [{online}]");
            }
            return string.Join("\n", lines.ToArray());
        }

        private string StatusText(ulong id, string name) => $"God mode for {name} ({id}): {(_godded.Contains(id) && IsEligible(id) ? "ENABLED" : "DISABLED")}.";

        private static bool? ParseToggle(string s)
        {
            switch (s.ToLower())
            {
                case "on": case "enable": case "enabled": case "1": case "true": return true;
                case "off": case "disable": case "disabled": case "0": case "false": return false;
                default: return null;
            }
        }

        #endregion

        #region Commands

        [ChatCommand("god")]
        private void CmdGodChat(BasePlayer player, string command, string[] args)
        {
            if (!HasAccess(player))
            {
                SendReply(player, "You don't have permission to use /god.");
                return;
            }

            if (args.Length == 0)
            {
                SendReply(player, SetGod((ulong)player.userID, player, null));
                return;
            }

            if (args[0].Equals("status", StringComparison.OrdinalIgnoreCase))
            {
                SendReply(player, StatusText((ulong)player.userID, player.displayName));
                return;
            }
            if (args[0].Equals("list", StringComparison.OrdinalIgnoreCase))
            {
                SendReply(player, ListText());
                return;
            }

            // Grammar: /god | /god on|off | /god status | /god list | /god <name|steamid> [on|off|status]
            bool? toggle = ParseToggle(args[0]);
            if (toggle.HasValue && args.Length == 1)
            {
                SendReply(player, SetGod((ulong)player.userID, player, toggle));
                return;
            }
            if (toggle.HasValue)
            {
                SendReply(player, "Usage: /god [on|off] | /god <name|steamid> [on|off|status] | /god status | /god list");
                return;
            }

            string who = args[0];
            bool? want = null;
            bool statusOnly = false;
            if (args.Length >= 2)
            {
                if (args[1].Equals("status", StringComparison.OrdinalIgnoreCase)) statusOnly = true;
                else
                {
                    want = ParseToggle(args[1]);
                    if (!want.HasValue)
                    {
                        SendReply(player, $"Unknown option '{args[1]}'. Use on, off or status.");
                        return;
                    }
                }
            }
            if (args.Length > 2)
            {
                SendReply(player, "Usage: /god [on|off] | /god <name|steamid> [on|off|status] | /god status | /god list");
                return;
            }

            ulong id;
            BasePlayer target = null;
            if (ulong.TryParse(who, out id) && who.Length >= 17)
                target = BasePlayer.FindByID(id) ?? BasePlayer.FindSleeping(id);
            else
            {
                var matches = BasePlayer.allPlayerList
                    .Where(p => p != null && p.displayName != null && p.displayName.IndexOf(who, StringComparison.OrdinalIgnoreCase) >= 0)
                    .ToList();
                if (matches.Count == 0) { SendReply(player, $"No player matching '{who}'."); return; }
                var exactMatches = matches.Where(p => p.displayName.Equals(who, StringComparison.OrdinalIgnoreCase)).ToList();
                if (exactMatches.Count > 1 || (exactMatches.Count == 0 && matches.Count > 1))
                {
                    var show = exactMatches.Count > 1 ? exactMatches : matches;
                    SendReply(player, $"Multiple players match '{who}', use the SteamID: {string.Join(", ", show.Select(p => $"{p.displayName} ({(ulong)p.userID})").ToArray())}");
                    return;
                }
                target = exactMatches.Count == 1 ? exactMatches[0] : matches[0];
                id = (ulong)target.userID;
            }
            if (id != (ulong)player.userID && (player.Connection == null || player.Connection.authLevel < 2))
            {
                SendReply(player, ManageDenied);
                return;
            }
            if (statusOnly) { SendReply(player, StatusText(id, target != null ? target.displayName : id.ToString())); return; }
            SendReply(player, SetGod(id, target, want));
        }

        [ConsoleCommand("admingod")]
        private void CmdGodConsole(ConsoleSystem.Arg arg)
        {
            var caller = arg.Connection?.player as BasePlayer;
            if (arg.Connection != null && !(arg.Connection.authLevel >= 1 || (caller != null && permission.UserHasPermission(caller.UserIDString, PermUse))))
            {
                arg.ReplyWith("Not allowed.");
                return;
            }

            var args = arg.Args == null ? new string[0] : arg.Args.Select(a => a.ToString()).ToArray();
            if (args.Length == 0 || args[0].Equals("list", StringComparison.OrdinalIgnoreCase))
            {
                arg.ReplyWith(ListText());
                return;
            }

            ulong id;
            BasePlayer target = null;
            if (ulong.TryParse(args[0], out id) && args[0].Length >= 17)
                target = BasePlayer.FindByID(id) ?? BasePlayer.FindSleeping(id);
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

            if (args.Length >= 2 && args[1].Equals("status", StringComparison.OrdinalIgnoreCase))
            {
                arg.ReplyWith(StatusText(id, target != null ? target.displayName : id.ToString()));
                return;
            }
            bool? want = args.Length >= 2 ? ParseToggle(args[1]) : null;
            if (args.Length >= 2 && !want.HasValue) { arg.ReplyWith("Usage: admingod [list] | admingod <steamid|name> [on|off|status]"); return; }
            if (arg.Connection != null && arg.Connection.authLevel < 2 && (caller == null || id != (ulong)caller.userID))
            {
                arg.ReplyWith(ManageDenied);
                return;
            }
            arg.ReplyWith(SetGod(id, target, want));
        }

        #endregion
    }
}
