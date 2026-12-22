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
    [Info("Weekend Raid", "r3qz0r", "1.4.0")]
    [Description("Weekend-only raiding: open Fri 18:00 - Sun 23:59 UTC, blocked otherwise. Schedule uses UTC, immune to host clock/DST and restarts.")]
    public class WeekendRaid : RustPlugin
    {
        private const string PermAdmin = "weekendraid.admin";
        private const string PermBypass = "weekendraid.bypass";

        private Configuration _config;
        private StoredData _data;
        private Timer _tick;
        private bool _lastOpen;
        private readonly Dictionary<ulong, float> _lastMsg = new Dictionary<ulong, float>();
        private readonly Dictionary<ulong, KeyValuePair<ulong, double>> _explosiveOwners = new Dictionary<ulong, KeyValuePair<ulong, double>>();
        private struct PendingExplosion
        {
            public ulong Owner;
            public Vector3 Pos;
            public uint PrefabId;
        }

        private BaseCombatEntity _damageTarget;
        private readonly List<PendingExplosion> _pendingExplosions = new List<PendingExplosion>();
        private int _pendingExplosionFrame = -1;
        private const float PendingExplosionRadius = 12f;
        private bool _scheduleValid = true;

        private const double ExplosiveMemorySeconds = 8 * 24 * 3600; // RF explosives can sit armed for days
        private const int ExplosiveMemoryMax = 5000;

        #region Config / Data

        private class Configuration
        {
            [JsonProperty("UTC offset for schedule (hours) - 0 = UTC")]
            public double UtcOffsetHours = 0;

            [JsonProperty("Raid window start (day of week)")]
            public string StartDay = "Friday";

            [JsonProperty("Raid window start (HH:mm)")]
            public string StartTime = "18:00";

            [JsonProperty("Raid window last day (day of week) - window stays open until the end of this day")]
            public string EndDay = "Sunday";

            [JsonProperty("Protect player-owned entities that are not covered by any tool cupboard")]
            public bool ProtectWithoutCupboard = true;

            [JsonProperty("Allow damage to twig building blocks")]
            public bool AllowTwigDamage = false;

            [JsonProperty("Message cooldown per player (seconds)")]
            public float MessageCooldown = 5f;

            [JsonProperty("Announce in global chat when the raid window opens/closes")]
            public bool AnnounceTransitions = true;

            [JsonProperty("Chat prefix")]
            public string Prefix = "<color=#ffcc00>[Raid Schedule]</color> ";

            [JsonProperty("Allow teammates of authorised players or of the entity owner to damage bases outside raid hours")]
            public bool AllowTeammateDamage = false;

            [JsonProperty("Block unattributed explosion and fire damage to protected bases outside raid hours")]
            public bool BlockUnattributedExplosiveDamage = true;
        }

        private class StoredData
        {
            public string Override = "auto"; // auto | open | closed
            public Dictionary<string, string> ExplosiveOwners = new Dictionary<string, string>(); // net id -> "owner|unix seconds"
            public string SaveId; // SaveRestore.WipeId the explosive memory belongs to (network ids are reused across saves)
        }

        protected override void LoadDefaultConfig() => _config = new Configuration();

        protected override void LoadConfig()
        {
            try { base.LoadConfig(); }
            catch (Exception ex) { PrintWarning("Could not create the default config: " + ex.Message); }
            bool existed = false;
            string raw = null;
            try { existed = System.IO.File.Exists(Config.Filename); if (existed) raw = System.IO.File.ReadAllText(Config.Filename); } catch { }
            try
            {
                _config = Config.ReadObject<Configuration>();
                if (_config == null) throw new Exception("configuration is empty");
                if (existed && string.IsNullOrWhiteSpace(raw)) throw new Exception("configuration file is empty");
            }
            catch (Exception ex)
            {
                // Fail closed: never replace an unreadable config with defaults that would open raiding.
                _config = new Configuration();
                _scheduleValid = false;
                PrintError($"Config could not be read ({ex.Message}). Scheduled raiding stays BLOCKED until the config is fixed and the plugin reloaded. The config file was left unchanged.");
                return;
            }
            ValidateConfig();
            if (_scheduleValid && existed) CheckSchema(raw);
            if (!_scheduleValid)
            {
                // The file was deserialized before validation, so wrong-typed values may have been coerced
                // (e.g. 0 -> false). Never act on them: use safe defaults (full protection) with raiding closed.
                _config = new Configuration();
                PrintWarning("WeekendRaid is using safe default protection settings in memory until the config is fixed and the plugin reloaded.");
            }
            // Only write defaults on first install or when the file is valid; never rewrite a broken config.
            if (!existed) { try { SaveConfig(); } catch (Exception ex) { PrintWarning($"Could not write default config: {ex.Message}"); } }
            else if (_scheduleValid) { try { SaveConfig(); } catch (Exception ex) { PrintWarning($"Could not update config: {ex.Message}"); } }
        }

        // Strict parsing: an invalid schedule must never open raiding all week.
        private void ValidateConfig()
        {
            var problems = new List<string>();
            DayOfWeek d;
            if (!TryParseDay(_config.StartDay, out d)) problems.Add($"invalid start day '{_config.StartDay}'");
            if (!TryParseDay(_config.EndDay, out d)) problems.Add($"invalid last day '{_config.EndDay}'");
            TimeSpan t;
            if (!TryParseTime(_config.StartTime, out t)) problems.Add($"invalid start time '{_config.StartTime}' (use HH:mm)");
            if (double.IsNaN(_config.UtcOffsetHours) || double.IsInfinity(_config.UtcOffsetHours) || _config.UtcOffsetHours < -14 || _config.UtcOffsetHours > 14)
                problems.Add($"invalid UTC offset '{_config.UtcOffsetHours}' (use -14 to 14)");
            if (_config.MessageCooldown < 0f || float.IsNaN(_config.MessageCooldown)) _config.MessageCooldown = 5f;
            _scheduleValid = problems.Count == 0;
            if (_scheduleValid && WindowLengthMinutes() <= 0)
                PrintWarning("Raid window start and end fall on the same moment, so the scheduled window has zero length and scheduled raiding stays closed. " +
                             "For an always-open server use 'weekendraid open'. To open from Monday 00:00, the window must start before the end of Sunday.");
            if (!_scheduleValid)
                PrintWarning("Invalid raid schedule in config: " + string.Join("; ", problems.ToArray()) +
                             ". Scheduled raiding stays BLOCKED until the config is fixed (admin overrides still work).");
        }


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

        // Newtonsoft matches property names case-insensitively and lets a later duplicate win, so
        // "override"/"Override" pairs or repeated keys could change the meaning of a file. Reject them.
        private static string DuplicateKeyProblem(Newtonsoft.Json.Linq.JObject obj)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pr in obj.Properties())
                if (!seen.Add(pr.Name)) return "duplicate key '" + pr.Name + "'";
            return null;
        }

        // Newtonsoft coerces values (e.g. the string "1,0" becomes 10, the number 2 becomes true),
        // which could shift or open the raid window. Require the JSON types the file is written with.
        private static string ValueTypeProblem(Newtonsoft.Json.Linq.JObject obj)
        {
            var numbers = new HashSet<string> { "UTC offset for schedule (hours) - 0 = UTC", "Message cooldown per player (seconds)" };
            var strings = new HashSet<string> { "Raid window start (day of week)", "Raid window start (HH:mm)", "Raid window last day (day of week) - window stays open until the end of this day", "Chat prefix" };
            var bools = new HashSet<string> { "Protect player-owned entities that are not covered by any tool cupboard", "Allow damage to twig building blocks", "Announce in global chat when the raid window opens/closes", "Allow teammates of authorised players or of the entity owner to damage bases outside raid hours", "Block unattributed explosion and fire damage to protected bases outside raid hours" };
            foreach (var pr in obj.Properties())
            {
                var t = pr.Value.Type;
                bool ok = true;
                if (numbers.Contains(pr.Name)) ok = t == Newtonsoft.Json.Linq.JTokenType.Integer || t == Newtonsoft.Json.Linq.JTokenType.Float;
                else if (strings.Contains(pr.Name)) ok = t == Newtonsoft.Json.Linq.JTokenType.String;
                else if (bools.Contains(pr.Name)) ok = t == Newtonsoft.Json.Linq.JTokenType.Boolean;
                if (!ok) return "'" + pr.Name + "' has the wrong value type (" + t + ")";
            }
            return null;
        }

        // Missing or misspelled schedule keys would silently fall back to defaults (e.g. a shortened
        // last-day key widens the window). Require every schedule key to be present in an existing file.
        private void CheckSchema(string raw)
        {
            try
            {
                var obj = Newtonsoft.Json.Linq.JObject.Parse(raw);
                if (HasDuplicateKeys(raw)) throw new Exception("duplicate key");
                string dup = DuplicateKeyProblem(obj);
                if (dup != null) throw new Exception(dup);
                var required = new[]
                {
                    "UTC offset for schedule (hours) - 0 = UTC",
                    "Raid window start (day of week)",
                    "Raid window start (HH:mm)",
                    "Raid window last day (day of week) - window stays open until the end of this day"
                };
                string typeProblem = ValueTypeProblem(obj);
                if (typeProblem != null) throw new Exception(typeProblem);
                var missing = required.Where(k => obj.Property(k) == null).ToList();
                var known = typeof(Configuration).GetFields().Select(f => f.GetCustomAttributes(typeof(JsonPropertyAttribute), true).Cast<JsonPropertyAttribute>().FirstOrDefault()?.PropertyName).Where(n => n != null).ToList();
                var unknown = obj.Properties().Select(pr => pr.Name).Where(n => !known.Contains(n)).ToList();
                if (missing.Count == 0 && unknown.Count == 0) return;
                _scheduleValid = false;
                PrintError("Config is missing or has misspelled schedule keys." +
                           (missing.Count > 0 ? " Missing: " + string.Join("; ", missing.ToArray()) + "." : "") +
                           (unknown.Count > 0 ? " Unknown: " + string.Join("; ", unknown.ToArray()) + "." : "") +
                           " Scheduled raiding stays BLOCKED until fixed. The config file was left unchanged.");
            }
            catch (Exception ex)
            {
                _scheduleValid = false;
                PrintError($"Config could not be checked ({ex.Message}). Scheduled raiding stays BLOCKED.");
            }
        }

        private static bool TryParseDay(string s, out DayOfWeek day)
        {
            day = DayOfWeek.Friday;
            if (string.IsNullOrWhiteSpace(s)) return false;
            s = s.Trim();
            foreach (DayOfWeek v in Enum.GetValues(typeof(DayOfWeek)))
            {
                if (string.Equals(v.ToString(), s, StringComparison.OrdinalIgnoreCase)) { day = v; return true; }
            }
            return false;
        }

        private static bool TryParseTime(string s, out TimeSpan time)
        {
            time = TimeSpan.Zero;
            if (string.IsNullOrWhiteSpace(s)) return false;
            DateTime dt;
            if (!DateTime.TryParseExact(s.Trim(), new[] { "HH:mm", "H:mm" }, System.Globalization.CultureInfo.InvariantCulture,
                                        System.Globalization.DateTimeStyles.None, out dt)) return false;
            time = dt.TimeOfDay;
            return true;
        }

        protected override void SaveConfig()
        {
            try { Config.WriteObject(_config); }
            catch (Exception ex) { PrintWarning("Could not write the WeekendRaid config: " + ex.Message); }
        }

        private bool _dataReadFailed;

        private static string DataPath() =>
            System.IO.Path.Combine(Interface.Oxide.DataFileSystem.Directory, "WeekendRaid.json");

        private static string CurrentSaveId()
        {
            try { return SaveRestore.WipeId ?? ""; } catch { return ""; }
        }

        private Dictionary<string, string> _pendingOwners;
        private bool _saveChecked;

        // Persisted explosive owners are only used once the current save identity is known and matches.
        // Returns true when the records may be used.
        private bool EnsureSaveChecked()
        {
            if (_saveChecked) return true;
            string cur = CurrentSaveId();
            if (string.IsNullOrEmpty(cur)) return false; // save identity not known yet: don't use persisted records
            _saveChecked = true;
            if (_data.SaveId != cur)
            {
                // Different save, or records written before save ids were stored: network ids may be reused.
                bool had = _pendingOwners != null && _pendingOwners.Count > 0;
                _explosiveOwners.Clear();
                _pendingOwners = null;
                if (had || _data.SaveId != null) Puts("Save changed or unknown: cleared remembered explosive owners.");
            }
            else if (_pendingOwners != null)
            {
                LoadOwners(_pendingOwners);
                _pendingOwners = null;
            }
            _data.SaveId = cur;
            return true;
        }

        private void LoadOwners(Dictionary<string, string> owners)
        {
            foreach (var kv in owners)
            {
                ulong netId, owner;
                var parts = (kv.Value ?? "").Split('|');
                double t;
                if (!ulong.TryParse(kv.Key, out netId) || parts.Length != 2 || !ulong.TryParse(parts[0], out owner)) continue;
                if (!double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out t)) continue;
                if (Now() - t > ExplosiveMemorySeconds) continue;
                _explosiveOwners[netId] = new KeyValuePair<ulong, double>(owner, t);
            }
        }

        private void LoadData()
        {
            _dataReadFailed = false;
            bool exists = false;
            try { exists = Interface.Oxide.DataFileSystem.ExistsDatafile(Name); } catch { exists = true; }
            try
            {
                if (exists)
                {
                    // Oxide's ReadObject silently replaces an empty / JSON null file (and a missing "Override")
                    // with defaults, which would lose a forced closure. Inspect the raw file first.
                    string rawData = System.IO.File.ReadAllText(DataPath());
                    if (string.IsNullOrWhiteSpace(rawData)) throw new Exception("data file is empty");
                    var obj = Newtonsoft.Json.Linq.JObject.Parse(rawData);
                    if (HasDuplicateKeys(rawData)) throw new Exception("duplicate key");
                    string dupData = DuplicateKeyProblem(obj);
                    if (dupData != null) throw new Exception(dupData);
                    var ov = obj.Properties().FirstOrDefault(pr => pr.Name == "Override");
                    if (ov == null || ov.Value.Type != Newtonsoft.Json.Linq.JTokenType.String)
                        throw new Exception("data file has no valid Override value");
                }
                _data = Interface.Oxide.DataFileSystem.ReadObject<StoredData>(Name);
                if (_data == null) throw new Exception("data file is empty");
            }
            catch (Exception ex)
            {
                _data = new StoredData();
                if (exists)
                {
                    // Could not establish the stored override (e.g. a forced closure): stay closed.
                    _dataReadFailed = true;
                    _data.Override = "closed";
                    PrintError($"Could not read {Name} data ({ex.Message}). Raiding stays BLOCKED until the data file is fixed or an admin sets an override.");
                }
            }
            if (_data.Override != "open" && _data.Override != "closed" && _data.Override != "auto")
            {
                PrintError($"Unknown override value '{_data.Override}' in {Name} data. Raiding stays BLOCKED.");
                _data.Override = "closed";
            }
            if (_data.Override == null) _data.Override = "auto";
            _explosiveOwners.Clear();
            _pendingOwners = _data.ExplosiveOwners != null ? new Dictionary<string, string>(_data.ExplosiveOwners) : null;
            _saveChecked = false;
            if (!EnsureSaveChecked() || _data.ExplosiveOwners == null) return;
        }

        private bool SaveData()
        {
            try { return SaveDataCore(); }
            catch (Exception ex)
            {
                PrintError("Could not save " + Name + " data: " + ex.Message + ". Will retry on the next periodic save.");
                return false;
            }
        }

        private bool SaveDataCore()
        {
            if (_dataReadFailed && _data.Override == "closed") return false; // don't overwrite a data file that failed to load
            if (string.IsNullOrEmpty(_data.SaveId)) _data.SaveId = CurrentSaveId();

            if (_data.ExplosiveOwners == null) _data.ExplosiveOwners = new Dictionary<string, string>();
            _data.ExplosiveOwners.Clear();
            double now = Now();
            if (!_saveChecked && _pendingOwners != null)
                foreach (var kv in _pendingOwners) _data.ExplosiveOwners[kv.Key] = kv.Value;
            foreach (var kv in _explosiveOwners)
                if (now - kv.Value.Value <= ExplosiveMemorySeconds)
                    _data.ExplosiveOwners[kv.Key.ToString()] = kv.Value.Key.ToString() + "|" + kv.Value.Value.ToString("0", System.Globalization.CultureInfo.InvariantCulture);
            Interface.Oxide.DataFileSystem.WriteObject(Name, _data);
            return true;
        }

        #endregion

        #region Schedule

        private double SafeOffset()
        {
            double off = _config.UtcOffsetHours;
            return double.IsNaN(off) || double.IsInfinity(off) || off < -14 || off > 14 ? 0 : off;
        }

        private DateTime ScheduleNow() => DateTime.UtcNow.AddHours(SafeOffset());

        private string TzLabel() => SafeOffset() == 0 ? "UTC" : $"UTC{SafeOffset():+0.##;-0.##}";


        // Minutes since Monday 00:00
        private static double WeekMinutes(DateTime t)
        {
            int dow = ((int)t.DayOfWeek + 6) % 7; // Monday = 0 ... Sunday = 6
            return dow * 1440.0 + t.TimeOfDay.TotalMinutes;
        }

        private double WindowLengthMinutes()
        {
            DayOfWeek sd, ed; TimeSpan st;
            if (!TryParseDay(_config.StartDay, out sd) || !TryParseDay(_config.EndDay, out ed) || !TryParseTime(_config.StartTime, out st)) return -1;
            double start = (((int)sd + 6) % 7) * 1440.0 + st.TotalMinutes;
            double end = ((((int)ed + 6) % 7) + 1) * 1440.0;
            const double week = 7 * 1440.0;
            return ((end - start) % week + week) % week;
        }

        private bool ScheduleOpen(DateTime local)
        {
            if (!_scheduleValid) return false; // fail closed
            DayOfWeek sd, ed; TimeSpan st;
            TryParseDay(_config.StartDay, out sd);
            TryParseDay(_config.EndDay, out ed);
            TryParseTime(_config.StartTime, out st);
            double start = (((int)sd + 6) % 7) * 1440.0 + st.TotalMinutes;
            double end = ((((int)ed + 6) % 7) + 1) * 1440.0; // 00:00 of the day after the last day
            double now = WeekMinutes(local);
            const double week = 7 * 1440.0;
            // Window length measured forward from start to end; equal boundaries mean a zero-length window.
            double length = ((end - start) % week + week) % week;
            if (length <= 0) return false;
            double since = ((now - start) % week + week) % week;
            return since < length;
        }

        private string WindowText()
        {
            if (!_scheduleValid) return "invalid schedule (raiding blocked)";
            return $"{_config.StartDay} {_config.StartTime} - {_config.EndDay} 23:59 {TzLabel()}";
        }

        private bool RaidingOpen()
        {
            if (_data.Override == "open") return true;
            if (_data.Override == "closed") return false;
            if (!_scheduleValid) return false; // fail closed before touching the configured offset
            return ScheduleOpen(ScheduleNow());
        }

        // Public status: schedule time and UTC only, never the host clock or admin override details.
        private string StateText()
        {
            var local = ScheduleNow();
            return $"Raiding is currently {(RaidingOpen() ? "OPEN" : "BLOCKED")}. " +
                   $"Window: {WindowText()}. " +
                   $"Now: {local:dddd yyyy-MM-dd HH:mm} {TzLabel()} (UTC {DateTime.UtcNow:HH:mm}).";
        }

        private string AdminStateText() => StateText() +
            $" Schedule says {(ScheduleOpen(ScheduleNow()) ? "OPEN" : "BLOCKED")}. Override: {_data.Override}." +
            (_scheduleValid ? "" : " Config schedule INVALID.");

        #endregion

        #region Hooks

        private void Init()
        {
            permission.RegisterPermission(PermAdmin, this);
            permission.RegisterPermission(PermBypass, this);
            LoadData();
        }

        private void OnServerInitialized()
        {
            EnsureSaveChecked();
            _lastOpen = RaidingOpen();
            Puts(StateText());
            _tick = timer.Every(10f, CheckTransition);
            timer.Every(60f, () => { PruneExplosiveOwners(false); SaveData(); });
            timer.Every(300f, PruneMessages);
        }

        private void Unload()
        {
            _tick?.Destroy();
            SaveData();
        }

        private void CheckTransition()
        {
            bool open = RaidingOpen();
            if (open == _lastOpen) return;
            _lastOpen = open;
            Puts($"Raid window {(open ? "OPENED" : "CLOSED")} at {ScheduleNow():dddd HH:mm} {TzLabel()}.");
            if (!_config.AnnounceTransitions) return;
            if (open)
                Server.Broadcast(_config.Prefix + (_data.Override == "open"
                    ? "<color=#7CFC00>Raiding has been OPENED by an admin.</color>"
                    : $"<color=#7CFC00>The raid window is now OPEN!</color> Raiding is enabled until the end of {_config.EndDay} ({TzLabel()})."));
            else
                Server.Broadcast(_config.Prefix + (_data.Override == "closed"
                    ? "<color=#ff5555>Raiding has been BLOCKED by an admin.</color>"
                    : $"<color=#ff5555>The raid window is now CLOSED.</color> Raiding is only enabled {WindowText()}."));
        }

        // Explosive ownership memory: explosive/fire entity net ID -> player who created it.
        // Needed because explosion damage is dealt by the creator player (creatorEntity), which is null when
        // that player is offline (e.g. RF explosives restored after a restart look the creator up online only).
        private static double Now() => DateTime.UtcNow.Subtract(new DateTime(1970, 1, 1)).TotalSeconds;

        private void OnExplosiveThrown(BasePlayer player, BaseEntity entity, ThrownWeapon item) => Remember(player, entity);
        private void OnExplosiveDropped(BasePlayer player, BaseEntity entity, ThrownWeapon item) => Remember(player, entity);
        private void OnRocketLaunched(BasePlayer player, BaseEntity entity) => Remember(player, entity);

        private void Remember(BasePlayer player, BaseEntity entity)
        {
            if (player == null || player.IsNpc || entity == null) return;
            RememberId((ulong)player.userID, entity);
        }

        private void RememberId(ulong owner, BaseEntity entity)
        {
            if (entity == null || entity.net == null || !owner.IsSteamId()) return;
            _explosiveOwners[entity.net.ID.Value] = new KeyValuePair<ulong, double>(owner, Now());
            if (_explosiveOwners.Count > ExplosiveMemoryMax) PruneExplosiveOwners(true);
        }

        private void OnEntitySpawned(BaseNetworkable networkable)
        {
            var ent = networkable as BaseEntity;
            if (ent == null || !(ent is TimedExplosive || ent is FireBall)) return;
            // Restored or inherited creator (fire, child explosives). Next tick so creatorEntity is set.
            NextTick(() =>
            {
                if (ent == null || ent.IsDestroyed) return;
                var creator = ent.creatorEntity as BasePlayer;
                if (creator != null && !creator.IsNpc) { RememberId((ulong)creator.userID, ent); return; }
                ulong known;
                if (ent.net != null && LookupOwner(ent.net.ID.Value, out known)) return;
                ulong rf = RfCreatorId(ent);
                if (rf.IsSteamId()) { RememberId(rf, ent); return; }
                if (ent.OwnerID.IsSteamId()) RememberId(ent.OwnerID, ent);
            });
        }

        private void OnFireBallSpread(FireBall source, BaseEntity spawned) => InheritOwner(source, spawned);

        // RF explosives keep their creator SteamID across saves; the field is private, so read it via reflection.
        private static readonly System.Reflection.FieldInfo RfCreatorField =
            typeof(RFTimedExplosive).GetField("creatorPlayerID", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        private static ulong RfCreatorId(BaseEntity ent)
        {
            var rf = ent as RFTimedExplosive;
            if (rf == null || RfCreatorField == null) return 0;
            try { return (ulong)RfCreatorField.GetValue(rf); }
            catch { return 0; }
        }

        private void InheritOwner(BaseEntity source, BaseEntity spawned)
        {
            if (source == null || spawned == null || source.net == null) return;
            ulong owner;
            if (LookupOwner(source.net.ID.Value, out owner)) { RememberId(owner, spawned); return; }
            var creator = source.creatorEntity as BasePlayer;
            if (creator != null && !creator.IsNpc) RememberId((ulong)creator.userID, spawned);
        }

        private bool LookupOwner(ulong netId, out ulong owner)
        {
            owner = 0;
            if (!EnsureSaveChecked()) return false;
            KeyValuePair<ulong, double> rec;
            if (!_explosiveOwners.TryGetValue(netId, out rec)) return false;
            if (Now() - rec.Value > ExplosiveMemorySeconds) { _explosiveOwners.Remove(netId); return false; }
            owner = rec.Key;
            return true;
        }

        private void PruneExplosiveOwners(bool force)
        {
            double now = Now();
            var stale = _explosiveOwners.Where(kv => now - kv.Value.Value > ExplosiveMemorySeconds).Select(kv => kv.Key).ToList();
            foreach (var k in stale) _explosiveOwners.Remove(k);
            if (force && _explosiveOwners.Count > ExplosiveMemoryMax)
            {
                foreach (var k in _explosiveOwners.OrderBy(kv => kv.Value.Value).Take(_explosiveOwners.Count - ExplosiveMemoryMax / 2).Select(kv => kv.Key).ToList())
                    _explosiveOwners.Remove(k);
            }
        }

        // Runs just before the explosion applies its damage, so unattributed splash can use the explosive's creator.
        private void OnTimedExplosiveExplode(TimedExplosive explosive, Vector3 pos)
        {
            int frame = UnityEngine.Time.frameCount;
            if (frame != _pendingExplosionFrame) { _pendingExplosions.Clear(); _pendingExplosionFrame = frame; }
            if (explosive == null) return;
            _pendingExplosions.Add(new PendingExplosion { Owner = ExplosionOwner(explosive), Pos = pos, PrefabId = explosive.prefabID });
        }

        private ulong ExplosionOwner(TimedExplosive explosive)
        {
            var creator = explosive.creatorEntity as BasePlayer;
            if (creator != null && !creator.IsNpc) return (ulong)creator.userID;
            ulong owner;
            if (explosive.net != null && LookupOwner(explosive.net.ID.Value, out owner)) return owner;
            ulong rfOwner = RfCreatorId(explosive);
            if (rfOwner.IsSteamId()) return rfOwner;
            if (explosive.OwnerID.IsSteamId()) return explosive.OwnerID;
            return 0;
        }

        // Attributes damage with no initiator to the explosion being processed, but only when that is unambiguous:
        // every explosion recorded this frame that is near the target and matches the damage's weapon prefab
        // must point to the same player. Otherwise the damage stays unattributed (and is blocked if configured).
        private ulong PendingExplosionOwner(HitInfo info, BaseCombatEntity target)
        {
            if (_pendingExplosions.Count == 0 || _pendingExplosionFrame != UnityEngine.Time.frameCount) return 0;
            if (!info.damageTypes.Has(Rust.DamageType.Explosion)) return 0;
            // Radius damage always carries the explosive prefab and the explosion centre (PointStart).
            // Without both, the damage cannot be tied to a recorded explosion: leave it unattributed.
            if (info.WeaponPrefab == null) return 0;
            uint weapon = info.WeaponPrefab.prefabID;
            ulong found = 0;
            foreach (var pe in _pendingExplosions)
            {
                if (pe.PrefabId != weapon) continue;
                // Radius damage carries the explosion centre in PointStart; direct parent hits leave it unset.
                if (info.PointStart != Vector3.zero && Vector3.Distance(info.PointStart, pe.Pos) > 1f) continue;
                bool near = (target != null && Vector3.Distance(target.transform.position, pe.Pos) <= PendingExplosionRadius) ||
                            (info.PointEnd != Vector3.zero && Vector3.Distance(info.PointEnd, pe.Pos) <= PendingExplosionRadius);
                if (!near) continue;
                if (pe.Owner == 0) return 0; // a nearby explosion with unknown owner: ambiguous
                if (found != 0 && found != pe.Owner) return 0; // nearby explosions from different players: ambiguous
                found = pe.Owner;
            }
            return found;
        }

        // Returns the responsible player ID, or 0 if no player is behind the damage.
        // environmental = true when a non-player entity (heli, Bradley, NPC, animal...) caused it.
        private ulong FindAttackerId(HitInfo info, out BasePlayer attacker, out bool environmental)
        {
            attacker = null;
            environmental = false;
            if (info.InitiatorPlayer != null)
            {
                if (info.InitiatorPlayer.IsNpc) { environmental = true; return 0; }
                attacker = info.InitiatorPlayer;
                return (ulong)attacker.userID;
            }
            var init = info.Initiator;
            if (init != null)
            {
                var bp = init as BasePlayer;
                if (bp != null)
                {
                    if (bp.IsNpc) { environmental = true; return 0; }
                    attacker = bp;
                    return (ulong)bp.userID;
                }
                ulong owner;
                if (init.net != null && LookupOwner(init.net.ID.Value, out owner)) return WithPlayer(owner, out attacker);
                var creator = init.creatorEntity as BasePlayer;
                if (creator != null && !creator.IsNpc) { attacker = creator; return (ulong)creator.userID; }
                if (init.OwnerID.IsSteamId()) return WithPlayer(init.OwnerID, out attacker);
                if (init.creatorEntity != null && !(init.creatorEntity is FireBall) && init.creatorEntity != init)
                {
                    environmental = true;
                    return 0;
                }
                if (!(init is TimedExplosive || init is FireBall)) { environmental = true; return 0; }
                return 0; // player explosive/fire whose creator is unknown
            }
            // No initiator: use the explosion that is currently being processed, if any.
            ulong pending = PendingExplosionOwner(info, _damageTarget);
            if (pending != 0) return WithPlayer(pending, out attacker);
            return 0;
        }

        private static ulong WithPlayer(ulong id, out BasePlayer p)
        {
            p = BasePlayer.FindByID(id) ?? BasePlayer.FindSleeping(id);
            return id;
        }

        private static bool IsProtectedType(BaseCombatEntity entity)
        {
            if (entity is BasePlayer || entity is BaseNpc || entity is BaseCorpse) return false;
            if (entity is BaseVehicle) return false;
            if (entity is DecayEntity) return true;          // building blocks, doors, TC, external walls, barricades...
            if (entity is BuildingBlock) return true;
            if (entity is Door) return true;
            if (entity is SimpleBuildingBlock) return true;
            if (entity is StorageContainer) return true;     // boxes, lockers, vending machines
            if (entity is BaseOven) return true;             // furnaces etc.
            if (entity is AutoTurret || entity is FlameTurret || entity is GunTrap) return true;
            if (entity is SleepingBag) return true;
            if (entity is Barricade) return true;
            if (entity is IOEntity) return true;
            if (entity is BaseMountable && entity.OwnerID.IsSteamId()) return true;
            string n = entity.ShortPrefabName ?? string.Empty;
            return n.Contains("deployed");
        }

        private object OnEntityTakeDamage(BaseCombatEntity entity, HitInfo info)
        {
            if (entity == null || info == null) return null;
            if (RaidingOpen()) return null;
            if (!IsProtectedType(entity)) return null;
            if (info.damageTypes.GetMajorityDamageType() == Rust.DamageType.Decay) return null;

            bool environmental;
            BasePlayer attacker;
            _damageTarget = entity;
            ulong attackerId = FindAttackerId(info, out attacker, out environmental);

            var priv = entity.GetBuildingPrivilege();

            // World / unowned structures that no cupboard covers are not player bases
            if (!entity.OwnerID.IsSteamId() && priv == null) return null;

            if (attackerId == 0)
            {
                if (environmental || !_config.BlockUnattributedExplosiveDamage) return null;
                var major = info.damageTypes.GetMajorityDamageType();
                bool explosiveOrFire = major == Rust.DamageType.Explosion || major == Rust.DamageType.Heat ||
                                       info.damageTypes.Has(Rust.DamageType.Explosion) || info.damageTypes.Has(Rust.DamageType.Heat) ||
                                       info.WeaponPrefab is TimedExplosive || info.WeaponPrefab is FireBall;
                if (!explosiveOrFire) return null; // other unattributed sources
                if (priv == null && !_config.ProtectWithoutCupboard) return null;
                return Block(info, null);
            }

            // Own stuff
            if (entity.OwnerID == attackerId) return null;
            if (permission.UserHasPermission(attackerId.ToString(), PermBypass)) return null;

            if (priv == null)
            {
                if (!_config.ProtectWithoutCupboard) return null;
            }
            else if (IsAuthedId(priv, attackerId)) return null;

            if (_config.AllowTeammateDamage)
            {
                var team = RelationshipManager.ServerInstance?.FindPlayersTeam(attackerId);
                if (team != null)
                {
                    if (priv != null)
                        foreach (var m in team.members)
                            if (IsAuthedId(priv, m)) return null;
                    if (team.members.Contains(entity.OwnerID)) return null;
                }
            }

            if (_config.AllowTwigDamage)
            {
                var bb = entity as BuildingBlock;
                if (bb != null && bb.grade == BuildingGrade.Enum.Twigs) return null;
            }

            return Block(info, attacker);
        }

        private object Block(HitInfo info, BasePlayer attacker)
        {
            info.damageTypes.Clear();
            info.DoHitEffects = false;
            if (attacker != null) NotifyBlocked(attacker);
            return true;
        }

        private static bool IsAuthedId(BuildingPrivlidge priv, ulong id)
        {
            if (priv.authorizedPlayers == null) return false;
            foreach (var a in priv.authorizedPlayers)
                if ((ulong)a == id) return true;
            return false;
        }

        private void PruneMessages()
        {
            float now = Time.realtimeSinceStartup;
            foreach (var k in _lastMsg.Where(kv => now - kv.Value > Math.Max(60f, _config.MessageCooldown * 4f)).Select(kv => kv.Key).ToList())
                _lastMsg.Remove(k);
        }

        private void NotifyBlocked(BasePlayer attacker)
        {
            if (attacker == null || !attacker.IsConnected) return;
            float now = Time.realtimeSinceStartup;
            float last;
            if (_lastMsg.TryGetValue((ulong)attacker.userID, out last) && now - last < _config.MessageCooldown) return;
            _lastMsg[(ulong)attacker.userID] = now;
            SendReply(attacker, _config.Prefix + (_data.Override == "closed" ? "Raiding is currently blocked by an admin." : $"Raiding is only enabled {WindowText()}."));
        }

        #endregion

        #region Commands

        private string HandleControl(string[] args, bool isAdmin)
        {
            if (args.Length == 0 || args[0].Equals("status", StringComparison.OrdinalIgnoreCase))
                return isAdmin ? AdminStateText() : StateText();
            if (!isAdmin) return "You don't have permission to change the raid schedule.";
            switch (args[0].ToLower())
            {
                case "open":
                case "on":
                    _data.Override = "open"; _dataReadFailed = false; { bool savedOk = SaveData(); CheckTransition();
                    return "Override set: raiding FORCED OPEN (persists across restarts until 'auto'). " + StateText() + (savedOk ? "" : " WARNING: could not save; this change may not survive a restart."); }
                case "close":
                case "closed":
                case "off":
                case "block":
                    _data.Override = "closed"; _dataReadFailed = false; { bool savedOk = SaveData(); CheckTransition();
                    return "Override set: raiding FORCED BLOCKED (persists across restarts until 'auto'). " + StateText() + (savedOk ? "" : " WARNING: could not save; this change may not survive a restart."); }
                case "auto":
                    _data.Override = "auto"; _dataReadFailed = false; { bool savedOk = SaveData(); CheckTransition();
                    return "Override cleared: following the weekend schedule. " + StateText() + (savedOk ? "" : " WARNING: could not save; this change may not survive a restart."); }
                default:
                    return "Usage: weekendraid [status|open|close|auto]";
            }
        }

        [ConsoleCommand("weekendraid")]
        private void CmdConsole(ConsoleSystem.Arg arg)
        {
            bool isAdmin = arg.Connection == null || arg.Connection.authLevel >= 1 ||
                           permission.UserHasPermission(arg.Connection.userid.ToString(), PermAdmin);
            var args = arg.Args == null ? new string[0] : Array.ConvertAll(arg.Args, a => a.ToString());
            arg.ReplyWith(HandleControl(args, isAdmin));
        }

        [ChatCommand("raid")]
        private void CmdChatStatus(BasePlayer player, string command, string[] args)
        {
            SendReply(player, _config.Prefix + StateText());
        }

        [ChatCommand("weekendraid")]
        private void CmdChatAdmin(BasePlayer player, string command, string[] args)
        {
            bool isAdmin = player.IsAdmin || permission.UserHasPermission(player.UserIDString, PermAdmin);
            SendReply(player, _config.Prefix + HandleControl(args, isAdmin));
        }

        #endregion
    }
}
