// MIT License
//
// Copyright (c) 2026 r3qz0r
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all
// copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
// SOFTWARE.

using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Oxide.Core;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("Slow Item Wear", "r3qz0r", "1.0.0")]
    [Description("Scales durability loss for ranged weapons (guns, bows, crossbows, launchers, flamethrowers) and their barrel attachments by a configurable multiplier (default 0.5 = last twice as long).")]
    public class SlowItemWear : RustPlugin
    {
        private const string MultiplierKey = "Wear multiplier (0.5 = items lose half as much condition and last 2x as long, 1 = vanilla)";
        private const string RangedKey = "Affect ranged weapons (auto-detected from the item's held-entity prefab: guns, bows, crossbows, launchers, flamethrowers; no melee, tools or armour)";
        private const string AttachmentsKey = "Also affect weapon barrel attachments that wear out (weapon.mod.* with condition: silencers, muzzle brake, muzzle boost)";
        private const string IncludedKey = "Extra item shortnames affected (added on top of the detected items)";
        private const string ExcludedKey = "Item shortnames never affected (exclusion always wins)";

        private class Configuration
        {
            [JsonProperty(MultiplierKey)]
            public float WearMultiplier = 0.5f;

            [JsonProperty(RangedKey)]
            public bool IncludeRangedWeapons = true;

            [JsonProperty(AttachmentsKey)]
            public bool IncludeWeaponAttachments = true;

            // Null until loaded; Replace stops Json.NET appending to an existing list on reload.
            [JsonProperty(IncludedKey, ObjectCreationHandling = ObjectCreationHandling.Replace)]
            public List<string> IncludedShortnames;

            [JsonProperty(ExcludedKey, ObjectCreationHandling = ObjectCreationHandling.Replace)]
            public List<string> ExcludedShortnames;
        }

        // Item ids affected. Rebuilt on load/reload and swapped in as a whole; read-only on the hot path.
        private HashSet<int> _affectedIds = new HashSet<int>();

        private Configuration _config;
        private float _multiplier = 0.5f;

        #region Config

        protected override void LoadDefaultConfig() => _config = new Configuration
        {
            IncludedShortnames = new List<string>(),
            ExcludedShortnames = new List<string>()
        };

        protected override void LoadConfig()
        {
            base.LoadConfig();
            try
            {
                _config = Config.ReadObject<Configuration>();
                if (_config == null) throw new JsonException("empty config");
            }
            catch (Exception ex)
            {
                PrintWarning($"Configuration file {Name}.json is invalid ({ex.Message}); running with defaults (0.5x wear; ranged weapons and barrel attachments). The file on disk is left unchanged.");
                LoadDefaultConfig();
                _multiplier = _config.WearMultiplier;
                return;
            }

            bool changed = false;
            if (_config.IncludedShortnames == null) { _config.IncludedShortnames = new List<string>(); changed = true; }
            if (_config.ExcludedShortnames == null) { _config.ExcludedShortnames = new List<string>(); changed = true; }

            float m = _config.WearMultiplier;
            if (float.IsNaN(m) || float.IsInfinity(m) || m < 0.01f || m > 10f)
            {
                PrintWarning($"'{MultiplierKey}' is {m}; must be between 0.01 and 10. Using 0.5.");
                _config.WearMultiplier = 0.5f;
                changed = true;
            }
            if (changed) SaveConfig();
            _multiplier = _config.WearMultiplier;
        }

        protected override void SaveConfig() => Config.WriteObject(_config, true);

        #endregion

        #region Lifecycle

        // ItemManager is not guaranteed to be populated at Init, so the id set is built once the server is up
        // (Oxide also calls this on a hot reload of a running server).
        private void OnServerInitialized() => BuildSet();

        private static bool IsRangedWeapon(ItemDefinition def)
        {
            ItemModEntity mod = def.GetComponent<ItemModEntity>();
            if (mod == null || mod.entityPrefab == null || !mod.entityPrefab.isValid) return false;
            GameObject prefab = mod.entityPrefab.Get();
            if (prefab == null) throw new InvalidOperationException("held-entity prefab not found");
            // BaseProjectile covers firearms, bows, crossbows, speargun, nailgun, launchers, minigun and eoka.
            // FlameThrower derives from AttackEntity, so it is checked separately.
            return prefab.GetComponent<BaseProjectile>() != null || prefab.GetComponent<FlameThrower>() != null;
        }

        private void BuildSet()
        {
            var affected = new HashSet<int>();
            List<ItemDefinition> defs = ItemManager.itemList;
            if (defs == null)
            {
                PrintWarning("ItemManager.itemList is not available; no items are affected.");
                _affectedIds = affected;
                return;
            }

            var included = ToShortnameSet(_config.IncludedShortnames, "included");
            var excluded = ToShortnameSet(_config.ExcludedShortnames, "excluded");

            var ranged = new List<string>();
            var attachments = new List<string>();
            var extra = new List<string>();
            int prefabErrors = 0;

            for (int i = 0; i < defs.Count; i++)
            {
                ItemDefinition def = defs[i];
                if (def == null || !def.condition.enabled || def.condition.max <= 0f) continue; // no condition, never wears
                string shortname = def.shortname;
                if (excluded.Contains(shortname)) continue;

                bool isAttachment = shortname.StartsWith("weapon.mod.", StringComparison.OrdinalIgnoreCase);
                bool isRanged = false;
                if (_config.IncludeRangedWeapons && !isAttachment)
                {
                    try { isRanged = IsRangedWeapon(def); }
                    catch (Exception ex)
                    {
                        prefabErrors++;
                        if (prefabErrors <= 5) PrintWarning($"Could not inspect '{shortname}': {ex.Message}");
                    }
                }

                if (isRanged) { affected.Add(def.itemid); ranged.Add(shortname); }
                else if (isAttachment && _config.IncludeWeaponAttachments) { affected.Add(def.itemid); attachments.Add(shortname); }
                else if (included.Contains(shortname)) { affected.Add(def.itemid); extra.Add(shortname); }
            }

            // Swap in the whole set so the hook never sees a half-built one.
            _affectedIds = affected;

            if (prefabErrors > 0) PrintWarning($"{prefabErrors} item(s) could not be inspected and were skipped.");
            if (_config.IncludeRangedWeapons && ranged.Count == 0) PrintWarning("No ranged weapons were detected; only attachments and included shortnames are affected.");
            ranged.Sort(StringComparer.Ordinal);
            attachments.Sort(StringComparer.Ordinal);
            Puts($"Item wear x{_multiplier}: {affected.Count} item types affected ({ranged.Count} ranged weapons, {attachments.Count} barrel attachments, {extra.Count} extra).");
            Puts("Ranged weapons: " + string.Join(", ", ranged));
            Puts("Attachments: " + string.Join(", ", attachments) + (extra.Count > 0 ? " | Extra: " + string.Join(", ", extra) : ""));
        }

        private HashSet<string> ToShortnameSet(List<string> list, string label)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string s in list)
            {
                if (string.IsNullOrWhiteSpace(s)) continue;
                string t = s.Trim();
                if (ItemManager.FindItemDefinition(t) == null) PrintWarning($"Unknown {label} shortname '{t}' ignored.");
                else set.Add(t);
            }
            return set;
        }

        #endregion

        #region Hook

        // Oxide's IOnLoseCondition reads the (possibly modified) amount back from the hook's argument array,
        // ignores this method's return value, and applies the condition change itself.
        // Only the amount is scaled; the item is never touched. Nothing is allocated here.
        private void OnLoseCondition(Item item, ref float amount)
        {
            if (amount <= 0f || item == null) return; // never touch zero / negative amounts
            ItemDefinition info = item.info;
            if (info == null) return;
            if (!_affectedIds.Contains(info.itemid)) return;
            amount *= _multiplier;
        }

        #endregion
    }
}
