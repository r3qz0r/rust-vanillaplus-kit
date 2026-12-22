// SPDX-License-Identifier: MIT
// Copyright (c) 2026 r3qz0r

using System;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace Oxide.Plugins
{
    [Info("Fast Craft", "r3qz0r", "1.0.0")]
    [Description("Speeds up crafting by a configurable multiplier (2 = 2x speed = half craft time). Restores vanilla craft times on unload.")]
    public class FastCraft : RustPlugin
    {
        private const string SpeedKey = "Crafting speed multiplier (2 = 2x speed = half craft time, 1 = vanilla)";

        private class Configuration
        {
            [JsonProperty(SpeedKey)]
            public float SpeedMultiplier = 2f;
        }

        private Configuration _config;

        private struct Backup
        {
            public float Time;
            public bool ForceThisCraftTime;
            public float[] OverrideCraftTimes; // original craftTime of every entry in bp.Overrides (all eras)
        }

        private readonly Dictionary<ItemBlueprint, Backup> _originals = new Dictionary<ItemBlueprint, Backup>();

        protected override void LoadDefaultConfig() => _config = new Configuration();

        protected override void LoadConfig()
        {
            base.LoadConfig();
            try
            {
                _config = Config.ReadObject<Configuration>();
                if (_config == null) throw new JsonException();
            }
            catch
            {
                PrintWarning($"Configuration file {Name}.json is invalid; using defaults (2x speed).");
                LoadDefaultConfig();
            }

            if (float.IsNaN(_config.SpeedMultiplier) || float.IsInfinity(_config.SpeedMultiplier) || _config.SpeedMultiplier < 0.01f || _config.SpeedMultiplier > 100f)
            {
                PrintWarning($"'{SpeedKey}' is {_config.SpeedMultiplier}; must be between 0.01 and 100. Using 2 (2x speed).");
                _config.SpeedMultiplier = 2f;
            }
            SaveConfig();
        }

        protected override void SaveConfig() => Config.WriteObject(_config, true);

        private void OnServerInitialized()
        {
            CaptureOriginals();
            Apply();
        }

        private void Unload() => Restore();

        private void CaptureOriginals()
        {
            foreach (var bp in ItemManager.GetBlueprints())
            {
                if (bp == null || _originals.ContainsKey(bp)) continue;
                float[] ovTimes = null;
                if (bp.Overrides != null)
                {
                    ovTimes = new float[bp.Overrides.Count];
                    for (int i = 0; i < ovTimes.Length; i++) ovTimes[i] = bp.Overrides[i].craftTime;
                }
                _originals[bp] = new Backup
                {
                    Time = bp.time,
                    ForceThisCraftTime = bp.ForceThisCraftTime,
                    OverrideCraftTimes = ovTimes
                };
            }
        }

        private void Restore()
        {
            foreach (var kv in _originals)
            {
                var bp = kv.Key;
                if (bp == null) continue;
                var o = kv.Value;
                bp.time = o.Time;
                bp.ForceThisCraftTime = o.ForceThisCraftTime;
                if (o.OverrideCraftTimes == null || bp.Overrides == null) continue;
                int n = Math.Min(o.OverrideCraftTimes.Length, bp.Overrides.Count);
                for (int i = 0; i < n; i++)
                {
                    var ov = bp.Overrides[i];
                    ov.craftTime = o.OverrideCraftTimes[i];
                    bp.Overrides[i] = ov;
                }
            }
        }

        // Vanilla effective time for a raw craft time, mirroring ItemBlueprint.GetCraftTime().
        private static float Effective(ItemBlueprint bp, float raw, bool force)
        {
            if (force) return raw;
            float cap = 5f;
            var def = bp.targetItem;
            if (def != null && (def.stackable == 1 || def.isHoldable || def.isWearable || def.isUsable || def.category == ItemCategory.Construction || def.category == ItemCategory.Traps))
                cap += Math.Max(bp.workbenchLevelRequired, 1) * 10f;
            return Math.Min(cap, raw);
        }

        private void Apply()
        {
            Restore(); // always start from vanilla values so reloads/config changes never stack
            float mult = _config.SpeedMultiplier;
            if (mult == 1f)
            {
                Puts("Crafting speed set to 1x (vanilla craft times).");
                return;
            }
            int changed = 0;
            foreach (var kv in _originals)
            {
                var bp = kv.Key;
                if (bp == null) continue;
                var o = kv.Value;

                // Scale the *effective* vanilla time (after the vanilla cap), then force it
                // so the cap is not applied a second time. Every era override is scaled too,
                // so a live server.era change keeps the configured speed.
                bp.time = Scale(Effective(bp, o.Time, o.ForceThisCraftTime), mult);
                if (o.OverrideCraftTimes != null && bp.Overrides != null)
                {
                    int n = Math.Min(o.OverrideCraftTimes.Length, bp.Overrides.Count);
                    for (int i = 0; i < n; i++)
                    {
                        if (o.OverrideCraftTimes[i] <= 0f) continue; // <= 0 means "use bp.time"
                        var ov = bp.Overrides[i];
                        ov.craftTime = Scale(Effective(bp, o.OverrideCraftTimes[i], o.ForceThisCraftTime), mult);
                        bp.Overrides[i] = ov;
                    }
                }
                bp.ForceThisCraftTime = true;
                changed++;
            }
            Puts($"Crafting speed set to {mult}x ({100f / mult:0.##}% of vanilla craft time) on {changed} blueprints. Workbench speed bonuses still apply on top.");
        }

        private static float Scale(float seconds, float mult)
        {
            float v = seconds / mult;
            if (float.IsNaN(v) || float.IsInfinity(v) || v < 0f) return 0f;
            return v;
        }
    }
}
