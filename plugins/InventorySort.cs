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
    [Info("Inventory Sort", "r3qz0r", "1.3.0")]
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

        protected override void LoadConfig()
        {
            base.LoadConfig();
            try { config = Config.ReadObject<PluginConfig>() ?? new PluginConfig(); }
            catch { config = new PluginConfig(); }
            SaveConfig();
        }

        protected override void SaveConfig() => Config.WriteObject(config, true);

        private void Init()
        {
            permission.RegisterPermission(PermUse, this);
            try { data = Interface.Oxide.DataFileSystem.ReadObject<StoredData>(Name) ?? new StoredData(); }
            catch { data = new StoredData(); }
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
                Interface.Oxide.DataFileSystem.WriteObject(Name, data);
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
            else if (player.inventory == null || player.inventory.containerMain == null || player.inventory.containerMain.IsLocked())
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
                    if (!other.CanMoveTo(player, main, target.position) ||
                        Interface.CallHook("CanMoveItem", other, player.inventory, main.uid, target.position, 0, ItemMoveModifier.None) != null) continue;
                    other.MoveToContainer(main, target.position, true, false, null, false);
                }
            }

            // 2) Sort what remains: category, then name, then amount (largest first). Locked items keep their slots.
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
            for (var i = 0; i < remaining.Count; i++)
                remaining[i].position = freeSlots[i];

            main.MarkDirty();
            player.inventory.SendSnapshot();
        }
    }
}
