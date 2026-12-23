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

namespace Oxide.Plugins
{
    [Info("Slow Lantern Fuel", "r3qz0r", "1.0.0")]
    [Description("Slows fuel burn on an explicit allowlist of fuel-burning lanterns. No other fuel-burning entity is affected.")]
    public class SlowLanternFuel : RustPlugin
    {
        private const string FactorKey = "Slowdown factor (20 = lantern fuel lasts 20x as long as vanilla, 1 = vanilla)";
        private const string PrefabsKey = "Lantern prefabs affected (ShortPrefabName allowlist; nothing else is ever changed)";

        private class Configuration
        {
            [JsonProperty(FactorKey)]
            public float SlowdownFactor = 100f;

            // Null until loaded; Replace stops Json.NET appending to an existing list.
            [JsonProperty(PrefabsKey, ObjectCreationHandling = ObjectCreationHandling.Replace)]
            public List<string> LanternPrefabs;
        }

        private static List<string> DefaultPrefabs() => new List<string>
        {
            "lantern.deployed",
            "tunalight.deployed",
            "tunalight.skull.deployed",
            "chineselantern.deployed",
            "chineselantern_white.deployed",
            "jackolantern.happy",
            "jackolantern.angry",
            "carvable.pumpkin"
        };

        // Completed vanilla burn cycles of the current fuel unit, keyed by lantern entity id.
        // Keyed by lantern (not fuel item) so splitting or merging fuel stacks cannot reset progress.
        private class StoredData
        {
            public float Factor = 100f;
            public long SaveCreatedTicks;
            public Dictionary<ulong, float> Progress = new Dictionary<ulong, float>();
        }

        private const string DataFile = "SlowLanternFuel";

        private Configuration _config;
        private StoredData _data = new StoredData();
        private readonly HashSet<string> _allow = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<ulong, BaseOven> _lanterns = new Dictionary<ulong, BaseOven>();
        private bool _dirty;
        private bool _newSave;

        #region Config

        protected override void LoadDefaultConfig() => _config = new Configuration { LanternPrefabs = DefaultPrefabs() };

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
                PrintWarning($"Configuration file {Name}.json is invalid ({ex.Message}); running with defaults (100x, default lantern list). The file on disk is left unchanged.");
                LoadDefaultConfig();
                BuildAllowlist();
                return;
            }

            bool changed = false;
            if (_config.LanternPrefabs == null)
            {
                _config.LanternPrefabs = DefaultPrefabs();
                changed = true;
            }

            float f = _config.SlowdownFactor;
            if (float.IsNaN(f) || float.IsInfinity(f) || f < 1f || f > 10000f)
            {
                PrintWarning($"'{FactorKey}' is {f}; must be between 1 and 10000. Using 100.");
                _config.SlowdownFactor = 100f;
                changed = true;
            }
            if (changed) SaveConfig();
            BuildAllowlist();
        }

        protected override void SaveConfig() => Config.WriteObject(_config, true);

        private void BuildAllowlist()
        {
            _allow.Clear();
            foreach (string s in _config.LanternPrefabs)
            {
                if (!string.IsNullOrWhiteSpace(s)) _allow.Add(s.Trim());
            }
        }

        #endregion

        #region Data

        private static long CurrentSaveTicks()
        {
            try { return SaveRestore.SaveCreatedTime.Ticks; }
            catch { return 0L; }
        }

        private void LoadData()
        {
            try
            {
                _data = Interface.Oxide.DataFileSystem.ReadObject<StoredData>(DataFile) ?? new StoredData();
            }
            catch (Exception ex)
            {
                PrintWarning($"Data file {DataFile}.json could not be read ({ex.Message}); starting with empty progress.");
                _data = new StoredData();
            }
            if (_data.Progress == null) _data.Progress = new Dictionary<ulong, float>();

            long save = CurrentSaveTicks();
            if (_newSave || (_data.SaveCreatedTicks != 0L && save != 0L && _data.SaveCreatedTicks != save))
            {
                // Map wipe: entity ids are reused, so old progress must not carry over.
                _data.Progress.Clear();
                _dirty = true;
            }
            _data.SaveCreatedTicks = save;

            // Drop invalid entries.
            var bad = new List<ulong>();
            foreach (var kv in _data.Progress)
            {
                if (float.IsNaN(kv.Value) || float.IsInfinity(kv.Value) || kv.Value <= 0f) bad.Add(kv.Key);
            }
            foreach (ulong k in bad) _data.Progress.Remove(k);
            if (bad.Count > 0) _dirty = true;

            // Progress counts vanilla burn cycles; rescale if the factor changed while unloaded.
            float f = _config.SlowdownFactor;
            if (_data.Factor > 0f && !float.IsNaN(_data.Factor) && Math.Abs(_data.Factor - f) > 0.0001f)
            {
                var keys = new List<ulong>(_data.Progress.Keys);
                foreach (ulong k in keys) _data.Progress[k] = _data.Progress[k] * f / _data.Factor;
                _dirty = true;
            }
            _data.Factor = f;
        }

        private void PruneStale()
        {
            if (_data.Progress.Count == 0) return;
            var stale = new List<ulong>();
            foreach (ulong id in _data.Progress.Keys)
            {
                BaseOven oven;
                if (!_lanterns.TryGetValue(id, out oven) || oven == null || oven.IsDestroyed) stale.Add(id);
            }
            foreach (ulong id in stale)
            {
                _data.Progress.Remove(id);
                _lanterns.Remove(id);
            }
            if (stale.Count > 0) _dirty = true;
        }

        private void SaveData()
        {
            if (!_dirty) return;
            try
            {
                Interface.Oxide.DataFileSystem.WriteObject(DataFile, _data);
                _dirty = false;
            }
            catch (Exception ex)
            {
                PrintWarning($"Could not write data file {DataFile}.json: {ex.Message}");
            }
        }

        #endregion

        #region Hooks

        private void Init() => LoadData();

        private void OnNewSave(string filename) => _newSave = true;

        private void OnServerInitialized()
        {
            foreach (BaseNetworkable n in BaseNetworkable.serverEntities)
            {
                BaseOven oven = n as BaseOven;
                if (oven == null || oven.net == null || !_allow.Contains(oven.ShortPrefabName)) continue;
                _lanterns[oven.net.ID.Value] = oven;
            }
            if (_newSave)
            {
                _data.Progress.Clear();
                _data.SaveCreatedTicks = CurrentSaveTicks();
                _dirty = true;
                _newSave = false;
            }
            PruneStale();
            SaveData();
            Puts($"Lantern fuel slowdown {(_config.SlowdownFactor <= 1f ? "off (vanilla)" : _config.SlowdownFactor + "x")}; allowlist: {string.Join(", ", _allow)}");
        }

        private void OnServerSave()
        {
            PruneStale();
            SaveData();
        }

        private void Unload() => SaveData();

        private void OnEntityKill(BaseOven oven)
        {
            if (oven == null || oven.net == null) return;
            ulong id = oven.net.ID.Value;
            _lanterns.Remove(id);
            if (_data.Progress.Remove(id)) _dirty = true;
        }

        // BaseOven.ConsumeFuel(Item fuel, ItemModBurnable burnable) calls
        // Interface.CallHook("OnFuelConsume", this, fuel, burnable) first and returns without
        // consuming anything (no UseItem, no byproduct) when the hook returns non-null.
        // It is only reached when fuel.fuel <= 0, and a cancelled call leaves fuel.fuel <= 0,
        // so it would be called again on every Cook tick. Resetting fuel.fuel to
        // burnable.fuelAmount gives the current fuel unit another full vanilla burn cycle.
        private object OnFuelConsume(BaseOven oven, Item fuel, ItemModBurnable burnable)
        {
            if (oven == null || fuel == null || burnable == null || oven.net == null) return null;

            float factor = _config.SlowdownFactor;
            if (factor <= 1f || _allow.Count == 0) return null;
            if (!_allow.Contains(oven.ShortPrefabName)) return null;
            if (burnable.fuelAmount <= 0f) return null;

            ulong id = oven.net.ID.Value;
            _lanterns[id] = oven;

            float progress;
            _data.Progress.TryGetValue(id, out progress);
            progress += 1f;
            _dirty = true;

            if (progress < factor - 0.0001f)
            {
                _data.Progress[id] = progress;
                // Carry the small overshoot (fuel.fuel is slightly below 0) so cycles don't drift longer.
                float refill = burnable.fuelAmount + fuel.fuel;
                fuel.fuel = refill > 0f ? refill : burnable.fuelAmount;
                return true; // skip this consumption; the lantern keeps burning
            }

            progress -= factor;
            if (progress > 0.0001f) _data.Progress[id] = progress;
            else _data.Progress.Remove(id);

            return null; // let vanilla consume exactly one fuel unit (and any byproduct) as normal
        }

        #endregion
    }
}
