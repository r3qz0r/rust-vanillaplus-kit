// SPDX-License-Identifier: MIT
// Copyright (c) 2026 r3qz0r

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Oxide.Core;
using Oxide.Game.Rust.Cui;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("Inventory Sort", "r3qz0r", "1.3.1")]
    [Description("Adds a SORT button to the Tab inventory screen that sorts and merges the 24 main inventory slots only.")]
    public class InventorySort : RustPlugin
    {
        private const string PermUse = "inventorysort.use";
        private const string UiName = "InventorySort.Button";
        private const float SortCooldown = 1f;

        private readonly Dictionary<ulong, float> _lastSort = new Dictionary<ulong, float>();
        private readonly HashSet<ulong> _sorting = new HashSet<ulong>();

        private StoredData data;

        private class StoredData
        {
            public HashSet<ulong> Hidden = new HashSet<ulong>();
        }

        private class PluginConfig
        {
            [JsonProperty("Button Anchor Min")] public string AnchorMin = "0.5 0";
            [JsonProperty("Button Anchor Max")] public string AnchorMax = "0.5 0";
            [JsonProperty("Button Offset Min")] public string OffsetMin = "110 342";
            [JsonProperty("Button Offset Max")] public string OffsetMax = "178 364";
            [JsonProperty("Button Text")] public string Text = "SORT";
        }

        private PluginConfig config;

        protected override void LoadDefaultConfig() => config = new PluginConfig();

        private bool _configReadFailed;
        private bool _dataReadFailed;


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

        // Existing file must be a JSON object whose keys are spelled exactly (case-sensitive), with no duplicates
        // and no unknown keys, so a misspelled key is not silently replaced by a default and saved back.
        private static bool RawJsonOk(string path, out bool exists, string[] allowed, string required = null,
                                      Newtonsoft.Json.Linq.JTokenType requiredKind = Newtonsoft.Json.Linq.JTokenType.Array)
        {
            exists = false;
            try
            {
                exists = System.IO.File.Exists(path);
                if (!exists) return true;
                var raw = System.IO.File.ReadAllText(path);
                if (string.IsNullOrWhiteSpace(raw)) return false;
                if (HasDuplicateKeys(raw)) return false;
                var obj = Newtonsoft.Json.Linq.JObject.Parse(raw);
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                bool haveRequired = required == null;
                foreach (var pr in obj.Properties())
                {
                    if (!seen.Add(pr.Name)) return false;
                    if (!allowed.Contains(pr.Name)) return false;
                    if (required != null && pr.Name == required)
                    {
                        if (pr.Value.Type != requiredKind) return false;
                        haveRequired = true;
                    }
                }
                return haveRequired;
            }
            catch { return false; }
        }

        protected override void LoadConfig()
        {
            try { base.LoadConfig(); }
            catch (Exception ex) { PrintWarning("Could not create the default config: " + ex.Message); }
            bool exists;
            _configReadFailed = !RawJsonOk(Config.Filename, out exists, new[] { "Button Anchor Min", "Button Anchor Max", "Button Offset Min", "Button Offset Max", "Button Text" });
            if (!_configReadFailed)
            {
                try { config = Config.ReadObject<PluginConfig>() ?? new PluginConfig(); }
                catch { _configReadFailed = true; }
            }
            if (_configReadFailed)
            {
                config = new PluginConfig();
                PrintError("Could not read the InventorySort config (empty or invalid). Using defaults in memory; the config file was left unchanged.");
                return;
            }
            SaveConfig();
        }

        protected override void SaveConfig()
        {
            try { Config.WriteObject(config, true); }
            catch (Exception ex) { PrintWarning("Could not write the InventorySort config: " + ex.Message); }
        }

        private void Init()
        {
            permission.RegisterPermission(PermUse, this);
            bool exists;
            _dataReadFailed = !RawJsonOk(System.IO.Path.Combine(Interface.Oxide.DataFileSystem.Directory, Name + ".json"), out exists, new[] { "Hidden" }, "Hidden");
            if (!_dataReadFailed)
            {
                try { data = Interface.Oxide.DataFileSystem.ReadObject<StoredData>(Name) ?? new StoredData(); }
                catch { _dataReadFailed = true; }
            }
            if (_dataReadFailed)
            {
                data = new StoredData();
                PrintError("Could not read InventorySort data (empty or invalid). Using defaults in memory; the data file was left unchanged and will not be overwritten.");
            }
            if (data.Hidden == null) data.Hidden = new HashSet<ulong>();
        }

        private void OnServerInitialized()
        {
            foreach (var player in BasePlayer.activePlayerList)
                DrawButton(player);
        }

        private void Unload()
        {
            foreach (var player in BasePlayer.activePlayerList)
                CuiHelper.DestroyUi(player, UiName);
        }

        private void OnPlayerConnected(BasePlayer player) => DrawButton(player);

        private void OnPlayerRespawned(BasePlayer player) => DrawButton(player);

        private void OnPlayerDisconnected(BasePlayer player, string reason)
        {
            if (player == null) return;
            CuiHelper.DestroyUi(player, UiName);
            _lastSort.Remove(player.userID);
        }

        private bool CanUse(BasePlayer player) =>
            player != null && permission.UserHasPermission(player.UserIDString, PermUse);

        private void DrawButton(BasePlayer player)
        {
            if (player == null || !player.IsConnected) return;
            CuiHelper.DestroyUi(player, UiName);
            if (!CanUse(player) || data.Hidden.Contains(player.userID)) return;

            var c = new CuiElementContainer();
            c.Add(new CuiButton
            {
                Button = { Command = "inventorysort.sort", Color = "0.969 0.922 0.882 0.2" },
                RectTransform = { AnchorMin = config.AnchorMin, AnchorMax = config.AnchorMax, OffsetMin = config.OffsetMin, OffsetMax = config.OffsetMax },
                Text = { Text = config.Text, FontSize = 12, Align = UnityEngine.TextAnchor.MiddleCenter, Color = "0.969 0.922 0.882 0.8", Font = "robotocondensed-bold.ttf" }
            }, "Inventory", UiName);
            CuiHelper.AddUi(player, c);
        }

        [ConsoleCommand("inventorysort.sort")]
        private void CmdSortConsole(ConsoleSystem.Arg arg)
        {
            var player = arg.Connection?.player as BasePlayer;
            if (player == null) return;
            if (!CanUse(player)) { player.ChatMessage("You don't have permission to use inventory sorting."); return; }
            SortMain(player);
        }

        [ChatCommand("sort")]
        private void CmdSortAlias(BasePlayer player, string command, string[] args) => CmdSortChat(player, command, args);

        [ChatCommand("sortinv")]
        private void CmdSortChat(BasePlayer player, string command, string[] args)
        {
            if (player == null) return;
            if (!CanUse(player)) { player.ChatMessage("You don't have permission to use inventory sorting."); return; }
            if (args.Length > 0 && args[0].ToString().Equals("help", StringComparison.OrdinalIgnoreCase))
            {
                player.ChatMessage("<color=#ff8c1a>Inventory Sort</color>\n<color=#7fd4ff>/sort</color> - sort and merge your 24 main slots (belt and clothing untouched)\n<color=#7fd4ff>/sort toggle</color> - hide or show the SORT button on the inventory screen\n<color=#cccccc>Also: /sortinv, or bind a key: bind k inventorysort.sort</color>");
                return;
            }
            if (args.Length > 0 && args[0].ToString().Equals("toggle", StringComparison.OrdinalIgnoreCase))
            {
                if (!data.Hidden.Remove(player.userID)) data.Hidden.Add(player.userID);
                if (!_dataReadFailed) Interface.Oxide.DataFileSystem.WriteObject(Name, data);
                DrawButton(player);
                player.ChatMessage(data.Hidden.Contains(player.userID) ? "Sort button hidden." : "Sort button shown.");
                return;
            }
            SortMain(player);
        }

        // Sorting rearranges items directly, so refuse while the player could not move items normally.
        private bool CanSortNow(BasePlayer player, out string reason)
        {
            reason = null;
            if (player == null || !player.IsConnected) { reason = ""; return false; }
            if (!player.IsAlive() || player.IsDead() || player.IsWounded() || player.IsSleeping() || player.IsSpectating())
                reason = "You can't sort right now.";
            else if (player.IsRestrainedOrSurrendering)
                reason = "You can't sort while restrained or surrendering.";
            else if (player.IsTransferring() || !player.CanInteract())
                reason = "You can't sort right now.";
            else if (player.inventory == null || player.inventory.containerMain == null || player.inventory.containerMain.IsLocked() ||
                     player.inventory.containerMain.PlayerItemInputBlocked())
                reason = "Your inventory is locked.";
            return reason == null;
        }

        // Honours plugin restrictions (CanMoveItem) and container/game-mode restrictions (CanMoveItemsFrom).
        private bool ItemsMovable(BasePlayer player)
        {
            var main = player.inventory.containerMain;
            foreach (var item in main.itemList)
            {
                if (item == null) continue;
                if (Interface.CallHook("CanMoveItem", item, player.inventory, main.uid, item.position, 0, ItemMoveModifier.None) != null)
                    return false;
                if (!player.inventory.CanMoveItemsFrom(player, item).allowed) return false;
            }
            return true;
        }

        private void SortMain(BasePlayer player)
        {
            if (player == null) return;
            ulong pid = player.userID;
            float now = Time.realtimeSinceStartup;
            float last;
            if (_lastSort.TryGetValue(pid, out last) && now - last < SortCooldown) return;
            if (_sorting.Contains(pid)) return;
            string reason;
            if (!CanSortNow(player, out reason))
            {
                if (!string.IsNullOrEmpty(reason)) player.ChatMessage(reason);
                return;
            }
            if (!ItemsMovable(player))
            {
                player.ChatMessage("Some items can't be moved right now, so sorting is disabled.");
                return;
            }
            _sorting.Add(pid);
            _lastSort[pid] = now;
            try { SortMainCore(player); }
            catch (Exception ex) { PrintWarning("Sort failed: " + ex.Message); }
            finally { _sorting.Remove(pid); }
        }

        // True when an item carries per-instance state (attachments/contents or loaded ammunition)
        // that would be destroyed if the stack were consumed by a merge.
        private static bool HasInstanceState(Item item)
        {
            if (item == null) return true;
            if (item.contents != null && item.contents.itemList != null && item.contents.itemList.Count > 0) return true;
            var held = item.GetHeldEntity();
            var projectile = held as BaseProjectile;
            if (projectile != null && projectile.primaryMagazine != null && projectile.primaryMagazine.contents > 0) return true;
            // Chainsaws and flamethrowers keep loaded fuel in their own ammo field.
            var chainsaw = held as Chainsaw;
            if (chainsaw != null && chainsaw.ammo > 0) return true;
            var flame = held as FlameThrower;
            if (flame != null && flame.ammo > 0) return true;
            return false;
        }

        private void SortMainCore(BasePlayer player)
        {
            var main = player.inventory.containerMain;

            var original = main.itemList.Where(x => x != null && x.parent == main).ToList();
            var locked = new HashSet<Item>(original.Where(x => x.IsLocked()));

            // 1) Merge compatible stacks (locked items are left alone). Merging uses the normal stack path,
            //    so items stay inside the container; fully merged source stacks are consumed as usual.
            var movable = original.Where(x => !locked.Contains(x)).ToList();
            for (var i = 0; i < movable.Count; i++)
            {
                var target = movable[i];
                if (target.parent != main) continue;
                for (var j = i + 1; j < movable.Count; j++)
                {
                    var other = movable[j];
                    if (other.parent != main || other == target) continue;
                    if (target.amount >= target.MaxStackable()) break;
                    if (!target.CanStack(other)) continue;
                    // Rust's stack check ignores nested contents and loaded magazines, and a fully merged
                    // source stack is removed together with them. Never merge items that carry such state.
                    if (HasInstanceState(target) || HasInstanceState(other)) continue;
                    // Earlier merges raise callbacks (e.g. OnItemStacked) that may lock items or the container.
                    if (other.IsLocked() || target.IsLocked() || main.IsLocked()) continue;
                    if (!other.CanMoveTo(player, main, target.position) ||
                        Interface.CallHook("CanMoveItem", other, player.inventory, main.uid, target.position, 0, ItemMoveModifier.None) != null) continue;
                    if (main.PlayerItemInputBlocked()) break;
                    // The checks above raise plugin callbacks that may lock, move or replace either stack.
                    // Re-check everything they could have changed immediately before merging.
                    if (other.parent != main || target.parent != main) continue;
                    if (other.IsLocked() || target.IsLocked() || main.IsLocked()) continue;
                    if (target.amount >= target.MaxStackable() || !target.CanStack(other)) continue;
                    if (other.parent != main || target.parent != main) continue;
                    if (other.IsLocked() || target.IsLocked() || main.IsLocked() || main.PlayerItemInputBlocked()) continue;
                    other.MoveToContainer(main, target.position, true, false, player, false);
                }
            }

            // 2) Sort what remains: category, then name, then amount (largest first). Locked items keep their slots.
            //    Re-evaluate locks: a merge callback (e.g. OnItemStacked) may have locked items meanwhile.
            locked = new HashSet<Item>(main.itemList.Where(x => x != null && x.parent == main && x.IsLocked()));
            var remaining = main.itemList
                .Where(x => x != null && x.parent == main && !locked.Contains(x))
                .OrderBy(x => (int)x.info.category)
                .ThenBy(x => x.info.displayName.english ?? x.info.shortname, StringComparer.OrdinalIgnoreCase)
                .ThenByDescending(x => x.amount)
                .ToList();

            var occupied = new HashSet<int>(locked.Select(x => x.position));
            var freeSlots = new List<int>();
            for (var slot = 0; slot < main.capacity; slot++)
                if (!occupied.Contains(slot)) freeSlots.Add(slot);

            if (remaining.Count > freeSlots.Count)
            {
                // Should not happen; leave the merged layout untouched rather than detaching anything.
                main.MarkDirty();
                player.inventory.SendSnapshot();
                return;
            }

            // Validate every destination before changing anything.
            for (var i = 0; i < remaining.Count; i++)
            {
                var item = remaining[i];
                int dest = freeSlots[i];
                if (dest == item.position) continue;
                if (!item.CanMoveTo(player, main, dest) || main.IsSlotReserved(item, dest) ||
                    Interface.CallHook("CanMoveItem", item, player.inventory, main.uid, dest, 0, ItemMoveModifier.None) != null)
                {
                    player.ChatMessage("Some items can't be moved to their sorted slots, so sorting was skipped.");
                    main.MarkDirty();
                    player.inventory.SendSnapshot();
                    return;
                }
            }

            // Rearrangement only changes slot numbers. Items are never removed from the container, so nothing can be
            // dropped, moved to the belt or lost, and no item-added events fire. Surviving Item objects keep their
            // UID, skin, condition, ammo, attachments and contents.
            if (main.PlayerItemInputBlocked() || main.IsLocked())
            {
                player.ChatMessage("Your inventory is locked.");
                main.MarkDirty();
                player.inventory.SendSnapshot();
                return;
            }
            // The container must still hold exactly the planned items, and every locked item must still be
            // where it was; otherwise a destination may now be taken (e.g. a callback inserted an item).
            var planned = new HashSet<Item>(remaining);
            planned.UnionWith(locked);
            bool layoutOk = main.itemList.Count(x => x != null && x.parent == main) == planned.Count &&
                            main.itemList.Where(x => x != null && x.parent == main).All(x => planned.Contains(x));
            if (layoutOk)
                foreach (var x in locked)
                    if (x.parent != main || !x.IsLocked()) { layoutOk = false; break; }
            if (layoutOk)
                for (var i = 0; i < remaining.Count; i++)
                    if (locked.Any(x => x.position == freeSlots[i])) { layoutOk = false; break; }
            if (!layoutOk)
            {
                player.ChatMessage("Your inventory changed while sorting, so sorting was skipped.");
                main.MarkDirty();
                player.inventory.SendSnapshot();
                return;
            }

            // Final check without callbacks in between: every item must still be in this container and unlocked,
            // and locked items must still occupy their slots.
            foreach (var item in remaining)
                if (item.parent != main || item.IsLocked())
                {
                    player.ChatMessage("Your inventory changed while sorting, so sorting was skipped.");
                    main.MarkDirty();
                    player.inventory.SendSnapshot();
                    return;
                }
            foreach (var slot in occupied)
                if (!main.itemList.Any(x => x != null && x.position == slot && x.IsLocked()))
                {
                    player.ChatMessage("Your inventory changed while sorting, so sorting was skipped.");
                    main.MarkDirty();
                    player.inventory.SendSnapshot();
                    return;
                }
            for (var i = 0; i < remaining.Count; i++)
                remaining[i].position = freeSlots[i];

            main.MarkDirty();
            player.inventory.SendSnapshot();
        }
    }
}
