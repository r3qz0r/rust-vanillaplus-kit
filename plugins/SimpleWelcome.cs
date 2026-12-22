// SPDX-License-Identifier: MIT
// Copyright (c) 2026 r3qz0r

using System;
using System.Collections.Generic;
using System.Linq;
using Oxide.Core.Plugins;

namespace Oxide.Plugins
{
    [Info("Simple Welcome", "r3qz0r", "1.2.1")]
    [Description("Brief join welcome, /rules, and a scannable /info command list, plus /home help|set|cancel aliases.")]
    public class SimpleWelcome : RustPlugin
    {
        private const string Header = "<color=#ff8c1a>VANILLA+ RUST</color> <color=#cccccc>- Vanilla+ Solo/Duo/Trio (max 3)</color>";
        private const string C = "<color=#7fd4ff>";
        private const string E = "</color>";

        private readonly HashSet<ulong> welcomed = new HashSet<ulong>();
        private readonly HashSet<ulong> pending = new HashSet<ulong>();

        private void Init()
        {
            cmd.AddChatCommand("rules", this, nameof(CmdRules));
            cmd.AddChatCommand("info", this, nameof(CmdInfo));
            cmd.AddChatCommand("help", this, nameof(CmdInfo));
            cmd.AddChatCommand("commands", this, nameof(CmdInfo));
        }

        private void OnServerInitialized()
        {
            foreach (var player in BasePlayer.activePlayerList)
                if (player != null && !player.IsSleeping())
                    welcomed.Add(player.userID);
        }

        private void Unload()
        {
            welcomed.Clear();
            pending.Clear();
        }

        private void OnPlayerConnected(BasePlayer player)
        {
            if (player == null) return;
            welcomed.Remove(player.userID);
            pending.Add(player.userID);
        }

        private void OnPlayerSleepEnded(BasePlayer player)
        {
            if (player == null || !player.userID.IsSteamId()) return;
            if (!pending.Remove(player.userID)) return;
            if (!welcomed.Add(player.userID)) return;
            timer.Once(2f, () =>
            {
                if (player != null && player.IsConnected)
                    SendWelcome(player);
            });
        }

        private void OnPlayerDisconnected(BasePlayer player, string reason)
        {
            if (player == null) return;
            welcomed.Remove(player.userID);
            pending.Remove(player.userID);
        }

        // Adds /home help, /home set <name> and /home cancel without registering /home
        // (NTeleportation owns /home). Returning non-null stops the command reaching NTeleportation.
        private object OnPlayerCommand(BasePlayer player, string command, string[] args)
        {
            if (player == null || args == null || args.Length == 0) return null;
            if (!command.Equals("home", StringComparison.OrdinalIgnoreCase)) return null;
            if (plugins.Find("NTeleportation") == null) return null; // no teleport plugin: don't swallow /home

            var sub = args[0].ToString().ToLowerInvariant();
            switch (sub)
            {
                case "help":
                    SendHomeHelp(player);
                    return true;
                case "set":
                    if (args.Length < 2)
                    {
                        player.ChatMessage($"Usage: {C}/home set <name>{E} (same as {C}/sethome <name>{E})");
                        return true;
                    }
                    var homeName = args[1].ToString();
                    if (homeName.Length > 32 || !homeName.All(c => char.IsLetterOrDigit(c) || c == '_' || c == '-'))
                    {
                        player.ChatMessage("Home names may only use letters, digits, - and _ (max 32 characters).");
                        return true;
                    }
                    Forward(player, "sethome", homeName);
                    return true;
                case "cancel":
                    Forward(player, "tpc", null);
                    return true;
            }
            return null;
        }

        private void Forward(BasePlayer player, string target, string argument)
        {
            var text = argument == null ? "/" + target : "/" + target + " " + argument;
            NextTick(() =>
            {
                if (player != null && player.IsConnected)
                    player.SendConsoleCommand("chat.say", text);
            });
        }

        private void CmdRules(BasePlayer player, string command, string[] args)
        {
            if (player == null) return;
            SendRules(player);
        }

        private void CmdInfo(BasePlayer player, string command, string[] args)
        {
            if (player == null) return;
            SendInfo(player);
        }

        private string QolLine()
        {
            var parts = new List<string>();
            if (plugins.Find("QuickSort") != null) parts.Add("QuickSort");
            if (plugins.Find("FurnaceSplitter") != null) parts.Add("Furnace Splitter");
            if (plugins.Find("RemoverTool") != null) parts.Add("/remove");
            parts.Add("30-min hammer demolish");
            var auth = plugins.Find("AutomaticAuthorization") != null;
            var bp = plugins.Find("BlueprintShare") != null;
            if (auth && bp) parts.Add("Team Auto-Auth & BP Sharing");
            else if (auth) parts.Add("Team Auto-Auth");
            else if (bp) parts.Add("Team BP Sharing");
            if (plugins.Find("InventorySort") != null) parts.Add("Inventory Sort");
            if (plugins.Find("NTeleportation") != null) parts.Add("Home TP");
            return parts.Count == 0 ? "vanilla" : string.Join(", ", parts);
        }

        private void SendWelcome(BasePlayer player)
        {
            var lines = new List<string>
            {
                "<color=#ffffff>Welcome to</color> " + Header,
                "<color=#ffd27f>Gather:</color> 2x mining & wood | 5,000 raw resource stacks",
            };
            if (plugins.Find("WeekendRaid") != null)
                lines.Add("<color=#ffd27f>Raiding:</color> Weekend-only - " + C + "/raid" + E + " for the schedule and status");
            lines.AddRange(new[]
            {
                "<color=#ffd27f>Wipe:</color> Monthly force wipe (first Thursday) - blueprints preserved",
                "<color=#cccccc>Type " + C + "/rules" + E + " for all rules | " + C + "/info" + E + " for server commands</color>"
            });
            player.ChatMessage(string.Join("\n", lines));
        }

        private void SendRules(BasePlayer player)
        {
            var lines = new List<string>
            {
                Header,
                "<color=#ffd27f>Gather & Stacks:</color> 2x mining & wood | 5,000 raw resource stacks",
            };
            if (plugins.Find("WeekendRaid") != null)
                lines.Add("<color=#ffd27f>Raiding:</color> Weekend-only - type " + C + "/raid" + E + " for the schedule and status");
            lines.AddRange(new[]
            {
                "<color=#ffd27f>Nights:</color> Half-length nights (~7 min)",
                "<color=#ffd27f>Prison Wallet:</color> 4-slot keep-on-death pouch (HUD icon, raid items blocked, persists across wipes)",
                "<color=#ffd27f>Wipe:</color> Monthly force wipe (first Thursday) - map wipes, blueprints preserved",
                "<color=#ffd27f>QoL:</color> " + QolLine(),
                "<color=#cccccc>Type " + C + "/info" + E + " for server commands</color>"
            });
            player.ChatMessage(string.Join("\n", lines));
        }

        private void SendInfo(BasePlayer player)
        {
            var lines = new List<string> { "<color=#ff8c1a>Server commands</color> <color=#cccccc>- type " + C + "/rules" + E + " for server rules</color>" };
            if (plugins.Find("WeekendRaid") != null) lines.Add(C + "/raid" + E + " - raid window status");
            if (plugins.Find("NTeleportation") != null) lines.Add(C + "/home" + E + " - home teleport, 1 home (" + C + "/home help" + E + ")");
            if (plugins.Find("RemoverTool") != null) lines.Add(C + "/remove" + E + " - remove tool (" + C + "/remove help" + E + ")");
            if (plugins.Find("FurnaceSplitter") != null) lines.Add(C + "/fs" + E + " - furnace splitter on/off");
            if (plugins.Find("AutomaticAuthorization") != null) lines.Add(C + "/autoauth" + E + " - team auto-auth (" + C + "/autoauth help" + E + ")");
            if (plugins.Find("ServerAudit") != null) lines.Add(C + "/report" + E + " - report a player or issue (" + C + "/report help" + E + ")");
            player.ChatMessage(string.Join("\n", lines));
        }

        private void SendHomeHelp(BasePlayer player)
        {
            var lines = new List<string>
            {
                "<color=#ff8c1a>Home teleport</color> <color=#cccccc>- 1 home, 15s countdown, 5 min cooldown</color>",
                C + "/home set <name>" + E + " or " + C + "/sethome <name>" + E + " - save home (foundation/floor, TC authorised)",
                C + "/home <name>" + E + " - teleport home",
                C + "/home list" + E + " or " + C + "/listhomes" + E + " - show your home",
                C + "/home remove <name>" + E + " or " + C + "/removehome <name>" + E + " - delete home",
                C + "/home cancel" + E + " or " + C + "/tpc" + E + " - cancel a running teleport"
            };
            player.ChatMessage(string.Join("\n", lines));
        }
    }
}
