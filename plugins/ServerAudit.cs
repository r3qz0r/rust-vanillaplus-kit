// SPDX-License-Identifier: MIT
// Copyright (c) 2026 r3qz0r

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Oxide.Core;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("Server Audit", "r3qz0r", "1.3.3")]
    [Description("Silent telemetry logger: F7 reports, antihack violations, other-player stash reveals, looting of other players' containers. Writes daily JSONL files. Adds team-limit (3) auth cap, other-team stash-expose alerts, and /report.")]
    public class ServerAudit : RustPlugin
    {
        // UTC offset (hours) used only for human-readable report timestamps and report file dates. JSONL logs always use UTC.
        private const double ReportUtcOffsetHours = 0;

        private const float StashDebounce = 60f;
        private const float LootDebounce = 30f;
        private const float ViolationBurstWindow = 10f;
        private const int ViolationBurstMax = 15;
        private const int MaxFieldLength = 500;          // per string field written to the JSONL log
        private static readonly int KeepLogDays = 30;               // daily audit/report files older than this are deleted (0 = keep forever)
        private const float BlockedNotifyCooldown = 30f;  // per player+entity, for team-limit logs and admin alerts
        private const float StashAlertCooldown = 30f;     // per player, for stash-exposed admin alerts

        private string _dir;
        private readonly Dictionary<string, int> _todayCounts = new Dictionary<string, int>();
        private string _countsDay;

        private readonly Dictionary<string, float> _stashSeen = new Dictionary<string, float>();
        private readonly Dictionary<string, float> _lootSeen = new Dictionary<string, float>();
        private readonly Dictionary<string, Burst> _bursts = new Dictionary<string, Burst>();
        private int _writeErrors;
        private long _todayLines;
        private Timer _maintTimer;

        private class Burst
        {
            public float Start;
            public int Logged;
            public int Suppressed;
            public float MaxAmount;
        }

        private void Init()
        {
            InitEnforcement();
            _dir = Path.Combine(Interface.Oxide.DataDirectory, "ServerAudit");
            try { Directory.CreateDirectory(_dir); }
            catch (Exception ex) { PrintError($"Could not create {_dir}: {ex.Message}"); }
        }

        private void OnServerInitialized()
        {
            ApplyNativeAuthCap();
            ReconcileAll();
            PruneOldFiles();
            _maintTimer = timer.Every(MaintenanceInterval, ReconcileAll);
            timer.Every(30f, PruneState);
            timer.Every(3600f, PruneOldFiles);
        }

        private void Unload()
        {
            _maintTimer?.Destroy();
            RestoreNativeAuthCap();
            // Flush suppressed violation bursts
            foreach (var kv in _bursts)
            {
                if (kv.Value.Suppressed > 0) WriteBurstSummary(kv.Key, kv.Value);
            }
            _bursts.Clear();
        }

        #region Helpers

        private static string UtcStamp(DateTime utc) => utc.ToString("yyyy-MM-dd HH:mm:ss");

        private string LogPath(DateTime utc) => Path.Combine(_dir, $"audit_{utc:yyyy-MM-dd}.jsonl");

        private void Write(string type, Dictionary<string, object> fields)
        {
            try
            {
                var utc = DateTime.UtcNow;
                var day = utc.ToString("yyyy-MM-dd");
                if (_countsDay != day) { _countsDay = day; _todayCounts.Clear(); _todayLines = 0; }

                var rec = new Dictionary<string, object>
                {
                    ["ts_utc"] = utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"),
                    ["ts_local"] = utc.AddHours(ReportUtcOffsetHours).ToString("yyyy-MM-dd HH:mm:ss"),
                    ["event"] = type
                };
                foreach (var kv in fields) rec[kv.Key] = kv.Value is string ? Clip((string)kv.Value) : kv.Value;

                var line = JsonConvert.SerializeObject(rec, Formatting.None).Replace("\r", " ").Replace("\n", " ");
                if (!Directory.Exists(_dir)) Directory.CreateDirectory(_dir);
                File.AppendAllText(LogPath(utc), line + "\n");
                _todayLines++;

                int c;
                _todayCounts.TryGetValue(type, out c);
                _todayCounts[type] = c + 1;
            }
            catch (Exception ex)
            {
                _writeErrors++;
                if (_writeErrors <= 5) PrintWarning($"Audit write failed: {ex.Message}");
            }
        }

        private static object Pos(Vector3 p) => new[] { Math.Round(p.x, 1), Math.Round(p.y, 1), Math.Round(p.z, 1) };

        // Uses the game's own grid helper so the label matches the in-game map on every world size.
        private static string Grid(Vector3 p)
        {
            try { return MapHelper.PositionToString(p) ?? ""; }
            catch { return ""; }
        }

        // Bounds stored player-supplied text and strips control characters.
        private static string Clip(string s, int max = MaxFieldLength)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new System.Text.StringBuilder(Math.Min(s.Length, max));
            foreach (var c in s)
            {
                if (sb.Length >= max) break;
                sb.Append(char.IsControl(c) ? ' ' : c);
            }
            return sb.ToString();
        }

        private static string EscapeAngles(string s) => string.IsNullOrEmpty(s) ? "" : s.Replace("<", "‹").Replace(">", "›");

        // Makes player-supplied text safe to show in rich-text chat: no tags, no line breaks.
        private static string SafeText(string s)
        {
            return Clip(s).Replace("<", "‹").Replace(">", "›");
        }

        private static bool Debounced(Dictionary<string, float> map, string key, float window)
        {
            float now = Time.realtimeSinceStartup;
            float last;
            if (map.TryGetValue(key, out last) && now - last < window) return true;
            map[key] = now;
            if (map.Count > MaxDebounceEntries) Prune(map, window, now);
            if (map.Count > MaxDebounceEntries) map.Clear();
            return false;
        }

        private const int MaxDebounceEntries = 5000;

        private static void Prune(Dictionary<string, float> map, float window, float now)
        {
            var stale = new List<string>();
            foreach (var kv in map) if (now - kv.Value >= window) stale.Add(kv.Key);
            foreach (var k in stale) map.Remove(k);
        }

        private static string TzLabel() => ReportUtcOffsetHours == 0 ? "UTC" : $"UTC{ReportUtcOffsetHours:+0.##;-0.##}";

        private string NameOf(ulong id)
        {
            var p = BasePlayer.FindByID(id) ?? BasePlayer.FindSleeping(id);
            if (p != null) return p.displayName;
            var ip = covalence.Players.FindPlayerById(id.ToString());
            return ip != null ? ip.Name : "";
        }

        private static bool SameTeam(BasePlayer player, ulong other)
        {
            if (player == null || other == 0 || player.currentTeam == 0) return false;
            var team = RelationshipManager.ServerInstance?.FindPlayersTeam(other);
            return team != null && team.teamID == player.currentTeam;
        }

        #endregion

        #region Hooks

        private void OnPlayerReported(BasePlayer reporter, string targetName, string targetId, string subject, string message, string type)
        {
            Write("f7_report", new Dictionary<string, object>
            {
                ["reporter_id"] = reporter != null ? reporter.UserIDString : "",
                ["reporter_name"] = reporter != null ? reporter.displayName : "",
                ["target_id"] = targetId ?? "",
                ["target_name"] = targetName ?? "",
                ["subject"] = Clip(subject),
                ["message"] = Clip(message),
                ["type"] = Clip(type, 64),
                ["reporter_pos"] = reporter != null ? Pos(reporter.transform.position) : null
            });
        }

        private void OnPlayerViolation(BasePlayer player, AntiHackType type, float amount)
        {
            if (player == null || amount <= 0f) return;
            string key = $"{(ulong)player.userID}|{type}";
            float now = Time.realtimeSinceStartup;
            Burst b;
            if (!_bursts.TryGetValue(key, out b) || now - b.Start >= ViolationBurstWindow)
            {
                if (b != null && b.Suppressed > 0) WriteBurstSummary(key, b);
                b = new Burst { Start = now };
                _bursts[key] = b;
            }
            if (amount > b.MaxAmount) b.MaxAmount = amount;
            if (b.Logged >= ViolationBurstMax)
            {
                b.Suppressed++;
                return;
            }
            b.Logged++;
            Write("violation", new Dictionary<string, object>
            {
                ["player_id"] = player.UserIDString,
                ["player_name"] = player.displayName,
                ["violation"] = type.ToString(),
                ["amount"] = Math.Round(amount, 3),
                ["violation_level"] = Math.Round(player.ViolationLevel, 2),
                ["pos"] = Pos(player.transform.position),
                ["grid"] = Grid(player.transform.position)
            });
        }

        private void WriteBurstSummary(string key, Burst b)
        {
            var parts = key.Split('|');
            Write("violation_burst", new Dictionary<string, object>
            {
                ["player_id"] = parts[0],
                ["violation"] = parts.Length > 1 ? parts[1] : "",
                ["logged"] = b.Logged,
                ["suppressed"] = b.Suppressed,
                ["max_amount"] = Math.Round(b.MaxAmount, 3),
                ["window_s"] = ViolationBurstWindow
            });
            b.Suppressed = 0;
        }

        // Read-only: always returns null so stash visibility is never changed.
        private object CanSeeStash(BasePlayer player, StashContainer stash)
        {
            try
            {
                if (player == null || stash == null) return null;
                ulong owner = stash.OwnerID;
                ulong pid = (ulong)player.userID;
                if (owner == 0 || owner == pid) return null;
                if (stash.net == null) return null;
                if (Debounced(_stashSeen, $"{pid}|{stash.net.ID.Value}", StashDebounce)) return null;
                Write("stash_reveal", new Dictionary<string, object>
                {
                    ["player_id"] = player.UserIDString,
                    ["player_name"] = player.displayName,
                    ["stash_owner_id"] = owner.ToString(),
                    ["stash_owner_name"] = NameOf(owner),
                    ["stash_id"] = stash.net.ID.Value,
                    ["same_team"] = SameTeam(player, owner),
                    ["items"] = stash.inventory != null ? stash.inventory.itemList.Count : -1,
                    ["pos"] = Pos(stash.transform.position),
                    ["grid"] = Grid(stash.transform.position)
                });
            }
            catch { }
            return null;
        }

        private void OnLootEntity(BasePlayer player, BaseEntity entity)
        {
            try
            {
                if (player == null || entity == null || entity.net == null) return;
                ulong pid = (ulong)player.userID;
                string kind;
                ulong owner;

                var corpse = entity as LootableCorpse;
                if (entity is StorageContainer || entity is ContainerIOEntity || entity is MiningQuarry || corpse != null)
                {
                    owner = entity.OwnerID;
                    if (corpse != null && corpse.playerSteamID.IsSteamId()) owner = corpse.playerSteamID;
                    kind = entity.ShortPrefabName;
                }
                else return;

                if (owner == 0 || owner == pid) return;
                if (Debounced(_lootSeen, $"{pid}|{entity.net.ID.Value}", LootDebounce)) return;

                Write("loot", new Dictionary<string, object>
                {
                    ["player_id"] = player.UserIDString,
                    ["player_name"] = player.displayName,
                    ["owner_id"] = owner.ToString(),
                    ["owner_name"] = NameOf(owner),
                    ["entity"] = kind,
                    ["entity_id"] = entity.net.ID.Value,
                    ["same_team"] = SameTeam(player, owner),
                    ["pos"] = Pos(entity.transform.position),
                    ["grid"] = Grid(entity.transform.position)
                });
            }
            catch { }
        }

        #endregion

        [ConsoleCommand("serveraudit.status")]
        private void CmdStatus(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null && arg.Connection.authLevel < 1) { arg.ReplyWith("Not allowed."); return; }
            var utc = DateTime.UtcNow;
            var day = utc.ToString("yyyy-MM-dd");
            if (_countsDay != day) { _countsDay = day; _todayCounts.Clear(); _todayLines = 0; }
            var path = LogPath(utc);
            long bytes = 0;
            try { if (File.Exists(path)) bytes = new FileInfo(path).Length; }
            catch { }
            var parts = new List<string>();
            int total = 0;
            foreach (var kv in _todayCounts) { parts.Add($"{kv.Key}={kv.Value}"); total += kv.Value; }
            int pending = 0;
            foreach (var b in _bursts.Values) pending += b.Suppressed;
            arg.ReplyWith($"ServerAudit 1.3.1 | UTC day {day} (local {utc.AddHours(ReportUtcOffsetHours):yyyy-MM-dd HH:mm:ss} {TzLabel()}) | logged this session today: {total} [{string.Join(", ", parts.ToArray())}] | lines written this session today: {_todayLines}, bytes: {bytes} | pending burst summaries: {pending} | write errors: {_writeErrors} | path: oxide/data/ServerAudit/audit_{day}.jsonl");
        }

        #region 1.1.0 enforcement

        private const int TeamLimit = 3;
        private const float ReportCooldown = 60f;
        private const string PermAdmin = "serveraudit.admin";
        private readonly Dictionary<ulong, float> _reportCooldown = new Dictionary<ulong, float>();
        private readonly List<string> _recentReports = new List<string>();
        private string _reportsPath;

        private void InitEnforcement()
        {
            permission.RegisterPermission(PermAdmin, this);
            _reportsPath = Path.Combine(Interface.Oxide.LogDirectory, "ServerAudit");
            try { Directory.CreateDirectory(_reportsPath); } catch { }
            LoadRecentReports();
        }

        private bool IsStaff(BasePlayer p) => p != null && (p.IsAdmin || permission.UserHasPermission(p.UserIDString, PermAdmin));

        private void NotifyAdmins(string msg)
        {
            foreach (var p in BasePlayer.activePlayerList)
                if (p != null && p.IsAdmin) p.ChatMessage(msg);
        }

        private static bool IsAuthedOn(BuildingPrivlidge tc, ulong id) => tc.authorizedPlayers.Contains(id);

        // actor = the player performing the action (may be null); targetId = the player being authorised.
        private object CheckTeamLimit(BasePlayer actor, ulong targetId, string kind, BaseEntity ent, ICollection<ulong> authed)
        {
            if (ent == null || authed == null || targetId == 0) return null;
            if (actor != null && actor.IsAdmin) return null;
            if (authed.Contains(targetId)) return null;
            var unique = new HashSet<ulong>(authed);
            if (unique.Count < TeamLimit) return null;
            var pos = ent.transform.position;
            if (actor != null) actor.ChatMessage("<color=#ff5555>Team limit is 3 players max.</color>");
            bool noisy = !Debounced(_blockedSeen, $"{(actor != null ? actor.UserIDString : "0")}|{(ent.net != null ? ent.net.ID.Value : 0UL)}", BlockedNotifyCooldown);
            if (noisy)
            {
                Write("team_limit_blocked", new Dictionary<string, object>
                {
                    ["player_id"] = actor != null ? actor.UserIDString : "",
                    ["player_name"] = actor != null ? actor.displayName : "",
                    ["target_id"] = targetId.ToString(),
                    ["entity"] = kind,
                    ["entity_id"] = ent.net != null ? ent.net.ID.Value : 0UL,
                    ["owner_id"] = ent.OwnerID.ToString(),
                    ["authorized_count"] = unique.Count,
                    ["authorized"] = string.Join(";", unique.Select(x => x.ToString()).ToArray()),
                    ["pos"] = Pos(pos),
                    ["grid"] = Grid(pos)
                });
                NotifyAdmins($"<color=#ffaa00>[Audit]</color> Team limit blocked: {(actor != null ? SafeText(actor.displayName) + " (" + actor.UserIDString + ")" : "unknown")} tried to authorise {targetId} on {kind} at {Grid(pos)} ({unique.Count} authorised)");
            }
            return false;
        }

        private object CheckSelf(BasePlayer player, string kind, BaseEntity ent, ICollection<ulong> authed)
        {
            if (player == null) return null;
            return CheckTeamLimit(player, (ulong)player.userID, kind, ent, authed);
        }

        private object OnCupboardAuthorize(BuildingPrivlidge tc, BasePlayer player)
        {
            if (tc == null) return null;
            return CheckSelf(player, "tool_cupboard", tc, tc.authorizedPlayers);
        }

        private object OnTurretAuthorize(AutoTurret turret, BasePlayer player)
        {
            if (turret == null) return null;
            return CheckSelf(player, "auto_turret", turret, turret.authorizedPlayers);
        }

        private object OnCodeEntered(CodeLock codeLock, BasePlayer player, string code)
        {
            if (codeLock == null || player == null || string.IsNullOrEmpty(code)) return null;
            ulong pid = (ulong)player.userID;
            List<ulong> list = null;
            if (code == codeLock.code) list = codeLock.whitelistPlayers;
            else if (codeLock.hasGuestCode && code == codeLock.guestCode) list = codeLock.guestPlayers;
            if (list == null) return null; // wrong code: let vanilla handle it
            var authed = new HashSet<ulong>(codeLock.whitelistPlayers);
            if (codeLock.guestPlayers != null) authed.UnionWith(codeLock.guestPlayers);
            return CheckSelf(player, "code_lock", codeLock, authed);
        }

        // Assigning another player from the friends list. Oxide routes the cupboard "authorise friend" RPC
        // (IOnCupboardAuthorize with a different target) to this hook: (privilege, targetId, granter).
        private object OnCupboardAssign(BuildingPrivlidge tc, ulong targetId, BasePlayer player)
        {
            if (tc == null) return null;
            return CheckTeamLimit(player, targetId, "tool_cupboard", tc, tc.authorizedPlayers);
        }

        // AutoTurret.AssignToFriend: (turret, targetId, granter)
        private object OnTurretAssign(AutoTurret turret, ulong targetId, BasePlayer player)
        {
            if (turret == null) return null;
            return CheckTeamLimit(player, targetId, "auto_turret", turret, turret.authorizedPlayers);
        }

        // Changing a code resets only that code's list (main or guest) to the changer, so the combined
        // main + guest count can exceed the limit. Check the projected combined set before the change.
        private object CanChangeCode(BasePlayer player, CodeLock codeLock, string newCode, bool isGuest)
        {
            if (codeLock == null || player == null || player.IsAdmin) return null;
            var projected = new HashSet<ulong>();
            var kept = isGuest ? codeLock.whitelistPlayers : codeLock.guestPlayers;
            if (kept != null) projected.UnionWith(kept);
            projected.Add((ulong)player.userID);
            if (projected.Count <= TeamLimit) return null;
            player.ChatMessage("<color=#ff5555>Team limit is 3 players max.</color>");
            return true;
        }

        // Turret bulk friend authorisation (AddAuthorizeList) raises no hook and ignores
        // server.max_privilege_auths; check turrets shortly after any bulk-capable loot session ends.
        private void OnLootEntityEnd(BasePlayer player, BaseCombatEntity entity)
        {
            if (entity is AutoTurret) NextTick(ReconcileAll);
        }

        // Friend-list bulk authorisation (AddAuthorizeList) has no Oxide hook, so newly placed / loaded
        // entities get the native capacity flag refreshed, and a periodic sweep trims anything that
        // still exceeds the limit through an unhooked path.
        private void OnEntitySpawned(BaseNetworkable entity)
        {
            if (!_capApplied) return;
            if (entity is BuildingPrivlidge || entity is SimplePrivilege)
                NextTick(() => RefreshCapacity(entity as BaseEntity));
        }

        private void OnStashExposed(StashContainer stash, BasePlayer player)
        {
            try
            {
                if (stash == null || player == null || player.IsAdmin) return;
                ulong owner = stash.OwnerID;
                ulong pid = (ulong)player.userID;
                if (owner == 0 || owner == pid) return;
                if (SameTeam(player, owner)) return;
                var pos = stash.transform.position;
                bool alert = !Debounced(_stashAlerts, pid.ToString(), StashAlertCooldown);
                Write("stash_exposed", new Dictionary<string, object>
                {
                    ["player_id"] = player.UserIDString,
                    ["player_name"] = player.displayName,
                    ["stash_owner_id"] = owner.ToString(),
                    ["stash_owner_name"] = NameOf(owner),
                    ["stash_id"] = stash.net != null ? stash.net.ID.Value : 0UL,
                    ["pos"] = Pos(pos),
                    ["grid"] = Grid(pos)
                });
                if (alert)
                    NotifyAdmins($"<color=#ffaa00>[Audit]</color> Stash exposed: {SafeText(player.displayName)} ({player.UserIDString}) uncovered {SafeText(NameOf(owner))}'s ({owner}) stash at {Grid(pos)}");
            }
            catch { }
        }

        private void LoadRecentReports()
        {
            _recentReports.Clear();
            try
            {
                if (!Directory.Exists(_reportsPath)) return;
                var files = Directory.GetFiles(_reportsPath, "reports_*.txt").OrderBy(f => f).ToList();
                var all = new List<string>();
                foreach (var f in files.Skip(Math.Max(0, files.Count - 3)))
                {
                    // Keep only the tail in memory, however large the file is.
                    foreach (var l in File.ReadLines(f))
                    {
                        if (string.IsNullOrWhiteSpace(l)) continue;
                        all.Add(Clip(l, 600));
                        if (all.Count > 200) all.RemoveAt(0);
                    }
                }
                // Older files may predate rich-text escaping; escape on load (already escaped text is unaffected).
                _recentReports.AddRange(all.Skip(Math.Max(0, all.Count - 50)).Select(EscapeAngles));
            }
            catch { }
        }

        [ChatCommand("report")]
        private void CmdReport(BasePlayer player, string command, string[] args)
        {
            if (player == null) return;
            if (args == null || args.Length == 0 || args[0].ToString().Equals("help", StringComparison.OrdinalIgnoreCase))
            {
                player.ChatMessage("<color=#ff8c1a>Report</color>\n<color=#7fd4ff>/report <details></color> - report a player or issue, e.g. <color=#7fd4ff>/report PlayerName suspected ESP near G12</color>\nAdmins review every report.");
                return;
            }
            ulong pid = (ulong)player.userID;
            float now = Time.realtimeSinceStartup;
            float last;
            if (_reportCooldown.TryGetValue(pid, out last) && now - last < ReportCooldown)
            {
                player.ChatMessage($"Please wait {Math.Ceiling(ReportCooldown - (now - last))}s before sending another report.");
                return;
            }
            _reportCooldown[pid] = now;
            var details = Clip(string.Join(" ", args.Select(a => a.ToString()).ToArray()), 300).Trim();
            if (details.Length == 0) { player.ChatMessage("Report text was empty."); return; }
            var shown = SafeText(details);
            var pos = player.transform.position;
            var grid = Grid(pos);
            Write("player_report", new Dictionary<string, object>
            {
                ["reporter_id"] = player.UserIDString,
                ["reporter_name"] = player.displayName,
                ["details"] = details,
                ["pos"] = Pos(pos),
                ["grid"] = grid
            });
            // The reports file and /reports replay are shown in rich-text chat, so store the escaped form there.
            var line = $"{DateTime.UtcNow.AddHours(ReportUtcOffsetHours):yyyy-MM-dd HH:mm:ss} {TzLabel()} | {SafeText(player.displayName)} ({player.UserIDString}) @ {grid} | {shown}";
            try
            {
                Directory.CreateDirectory(_reportsPath);
                File.AppendAllText(Path.Combine(_reportsPath, $"reports_{DateTime.UtcNow.AddHours(ReportUtcOffsetHours):yyyy-MM-dd}.txt"), line + "\n");
            }
            catch (Exception ex) { PrintWarning($"Report file write failed: {ex.Message}"); }
            _recentReports.Add(line);
            if (_recentReports.Count > 50) _recentReports.RemoveAt(0);
            player.ChatMessage("<color=#9fdf9f>Thanks, your report was sent to the admins.</color>");
            NotifyAdmins($"<color=#ff5555>[Report]</color> {SafeText(player.displayName)} ({player.UserIDString}) @ {grid}: {shown}");
        }

        [ChatCommand("reports")]
        private void CmdReports(BasePlayer player, string command, string[] args)
        {
            if (player == null) return;
            if (!IsStaff(player)) { player.ChatMessage("You don't have permission to use /reports."); return; }
            if (_recentReports.Count == 0) { player.ChatMessage("No reports recorded."); return; }
            var last = _recentReports.Skip(Math.Max(0, _recentReports.Count - 10));
            player.ChatMessage("<color=#ff8c1a>Last reports</color>\n" + string.Join("\n", last.Select(EscapeAngles).ToArray()));
        }

        #endregion


        #region 1.2.0 hard cap: native limit + reconciliation

        private const float MaintenanceInterval = 5f;     // sweep interval; bounds the turret bulk-authorise window
        private readonly Dictionary<string, float> _blockedSeen = new Dictionary<string, float>();
        private readonly Dictionary<string, float> _stashAlerts = new Dictionary<string, float>();
        private bool _capApplied;
        private int _prevNativeCap;

        // Rust enforces server.max_privilege_auths on tool cupboards and vehicle privileges for every
        // authorisation path, including bulk friend-list adds that raise no hook.
        private void ApplyNativeAuthCap()
        {
            try
            {
                _prevNativeCap = ConVar.Server.max_privilege_auths;
                if (_prevNativeCap != TeamLimit)
                {
                    ConVar.Server.max_privilege_auths = TeamLimit;
                    Puts($"server.max_privilege_auths changed from {_prevNativeCap} to {TeamLimit} (team limit). It is restored on unload.");
                }
                _capApplied = true;
            }
            catch (Exception ex) { PrintWarning($"Could not set server.max_privilege_auths: {ex.Message}"); }
        }

        private void RestoreNativeAuthCap()
        {
            if (!_capApplied) return;
            _capApplied = false;
            try
            {
                if (ConVar.Server.max_privilege_auths == TeamLimit && _prevNativeCap != TeamLimit)
                    ConVar.Server.max_privilege_auths = _prevNativeCap;
                foreach (var net in BaseNetworkable.serverEntities) RefreshCapacity(net as BaseEntity);
            }
            catch { }
        }

        private static void RefreshCapacity(BaseEntity ent)
        {
            try
            {
                var bp = ent as BuildingPrivlidge;
                if (bp != null) { if (!bp.IsDestroyed) bp.UpdateMaxAuthCapacity(); return; }
                var sp = ent as SimplePrivilege;
                if (sp != null && !sp.IsDestroyed) sp.UpdateMaxAuthCapacity();
            }
            catch { }
        }

        // Removes ids beyond the limit, keeping the owner (if listed), then the entity's own order.
        private static List<ulong> PickRemovals(IEnumerable<ulong> ids, ulong owner)
        {
            var list = new List<ulong>(ids);
            int keep = TeamLimit;
            var remove = new List<ulong>();
            if (list.Count <= keep) return remove;
            var kept = new List<ulong>();
            if (owner != 0 && list.Contains(owner)) kept.Add(owner);
            foreach (var id in list)
            {
                if (kept.Count >= keep) break;
                if (!kept.Contains(id)) kept.Add(id);
            }
            foreach (var id in list) if (!kept.Contains(id)) remove.Add(id);
            return remove;
        }

        private void LogReconcile(BaseEntity ent, string kind, List<ulong> removed, int remaining)
        {
            var pos = ent.transform.position;
            Write("team_limit_reconciled", new Dictionary<string, object>
            {
                ["entity"] = kind,
                ["entity_id"] = ent.net != null ? ent.net.ID.Value : 0UL,
                ["owner_id"] = ent.OwnerID.ToString(),
                ["removed"] = string.Join(";", removed.Select(x => x.ToString()).ToArray()),
                ["authorized_count"] = remaining,
                ["pos"] = Pos(pos),
                ["grid"] = Grid(pos)
            });
            NotifyAdmins($"<color=#ffaa00>[Audit]</color> Team limit: removed {removed.Count} extra authorisation(s) from {kind} at {Grid(pos)}");
        }

        // Mirrors VehiclePrivilege.UpdatePrivilegeReceivers (private): boat deployables refresh their privilege state.
        private static void RefreshVehicleReceivers(SimplePrivilege sp, ulong userId)
        {
            try
            {
                var player = BasePlayer.FindByID(userId);
                var vp = sp as VehiclePrivilege;
                var boat = vp != null ? vp.ParentVehicle as PlayerBoat : null;
                if (player == null || boat == null || boat.Deployables == null) return;
                foreach (var item in boat.Deployables.Cached)
                    (item as IPrivilegeUpdateReceiver)?.OnPrivilegeUpdated(sp, player);
            }
            catch { }
        }

        private void ReconcileAll()
        {
            try
            {
                if (_capApplied && ConVar.Server.max_privilege_auths != TeamLimit)
                    ConVar.Server.max_privilege_auths = TeamLimit;

                foreach (var net in BaseNetworkable.serverEntities)
                {
                    var ent = net as BaseEntity;
                    if (ent == null || ent.IsDestroyed) continue;

                    var tc = ent as BuildingPrivlidge;
                    if (tc != null)
                    {
                        var rm = PickRemovals(tc.authorizedPlayers, tc.OwnerID);
                        foreach (var id in rm) tc.RemovePlayer(null, id); // keeps upkeep and privilege receivers in sync
                        tc.UpdateMaxAuthCapacity();
                        if (rm.Count > 0) { tc.SendNetworkUpdate(); LogReconcile(tc, "tool_cupboard", rm, tc.authorizedPlayers.Count); }
                        continue;
                    }

                    var sp = ent as SimplePrivilege;
                    if (sp != null)
                    {
                        var rm = PickRemovals(sp.authorizedPlayers, sp.OwnerID);
                        foreach (var id in rm)
                        {
                            sp.authorizedPlayers.Remove(id);
                            RefreshVehicleReceivers(sp, id);
                        }
                        sp.UpdateMaxAuthCapacity();
                        if (rm.Count > 0) { sp.SendNetworkUpdate(); LogReconcile(sp, "vehicle_privilege", rm, sp.authorizedPlayers.Count); }
                        continue;
                    }

                    var turret = ent as AutoTurret;
                    if (turret != null)
                    {
                        // Auto turrets ignore server.max_privilege_auths (hardcoded 200) and bulk adds raise no hook.
                        var rm = PickRemovals(turret.authorizedPlayers, turret.OwnerID);
                        if (rm.Count > 0)
                        {
                            foreach (var id in rm) turret.authorizedPlayers.Remove(id);
                            turret.UpdateMaxAuthCapacity();
                            turret.authDirty = true;
                            turret.SendNetworkUpdate();
                            LogReconcile(turret, "auto_turret", rm, turret.authorizedPlayers.Count);
                        }
                        continue;
                    }

                    var codeLock = ent as CodeLock;
                    if (codeLock != null && codeLock.whitelistPlayers != null)
                    {
                        var all = new HashSet<ulong>(codeLock.whitelistPlayers);
                        if (codeLock.guestPlayers != null) all.UnionWith(codeLock.guestPlayers);
                        if (all.Count <= TeamLimit) continue;
                        var parent = codeLock.GetParentEntity();
                        ulong owner = parent != null ? parent.OwnerID : codeLock.OwnerID;
                        var rm = PickRemovals(all, owner);
                        codeLock.whitelistPlayers.RemoveAll(x => rm.Contains(x));
                        codeLock.guestPlayers?.RemoveAll(x => rm.Contains(x));
                        codeLock.SendNetworkUpdate();
                        // Same follow-up the native code lock does after its lists change.
                        var lockParent = codeLock.GetParentEntity();
                        if (lockParent is DisplayingBoxStorage) lockParent.SendNetworkUpdate();
                        (lockParent as DecayEntity)?.GetBuildingPrivilege()?.RecalculateGroupUpkeep();
                        LogReconcile(codeLock, "code_lock", rm, all.Count - rm.Count);
                    }
                }
            }
            catch (Exception ex) { PrintWarning($"Team-limit sweep failed: {ex.Message}"); }
        }

        #endregion

        #region Housekeeping

        private void PruneState()
        {
            float now = Time.realtimeSinceStartup;
            Prune(_stashSeen, StashDebounce, now);
            Prune(_lootSeen, LootDebounce, now);
            Prune(_blockedSeen, BlockedNotifyCooldown, now);
            Prune(_stashAlerts, StashAlertCooldown, now);

            var staleReports = _reportCooldown.Where(kv => now - kv.Value >= ReportCooldown).Select(kv => kv.Key).ToList();
            foreach (var k in staleReports) _reportCooldown.Remove(k);

            foreach (var kv in _bursts.ToList())
            {
                if (now - kv.Value.Start < ViolationBurstWindow * 6f) continue;
                if (kv.Value.Suppressed > 0) WriteBurstSummary(kv.Key, kv.Value);
                _bursts.Remove(kv.Key);
            }
        }

        private void PruneOldFiles()
        {
            if (KeepLogDays <= 0) return;
            var cutoff = DateTime.UtcNow.AddDays(-KeepLogDays);
            DeleteOlderThan(_dir, "audit_*.jsonl", cutoff);
            DeleteOlderThan(_reportsPath, "reports_*.txt", cutoff.AddHours(ReportUtcOffsetHours));
        }

        private void DeleteOlderThan(string dir, string pattern, DateTime cutoff)
        {
            try
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
                foreach (var f in Directory.GetFiles(dir, pattern))
                {
                    if (File.GetLastWriteTimeUtc(f) < cutoff.ToUniversalTime()) File.Delete(f);
                }
            }
            catch (Exception ex) { PrintWarning($"Log cleanup failed: {ex.Message}"); }
        }

        #endregion
    }
}
