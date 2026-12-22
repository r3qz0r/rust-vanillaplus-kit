// SPDX-License-Identifier: MIT
// Copyright (c) 2026 r3qz0r

using System;

namespace Oxide.Plugins
{
    [Info("Silent Give", "r3qz0r", "1.1.0")]
    [Description("Stops the global chat broadcast when admins spawn items (inventory.give/giveid/giveall/giveto/giveequip/givearm/giveBp). The action is still written to the server log.")]
    public class SilentGive : RustPlugin
    {
        // Rust 2638: Chat.BroadcastPlayerAction(...) calls OnPlayerActionBroadcast first; a non-null
        // return skips the chat broadcast. RecordPlayerAction still runs only when not skipped, so we log here.
        private object OnPlayerActionBroadcast(BasePlayer subject, string action, BasePlayer target = null, string suffix = null)
        {
            if (string.IsNullOrEmpty(action)) return null;
            if (action.StartsWith("gave themselves ", StringComparison.Ordinal) ||
                action.StartsWith("gave everyone ", StringComparison.Ordinal))
            {
                Log(subject, (subject != null ? subject.displayName : "SERVER") + " " + action);
                return true;
            }
            if (action == " gave ")
            {
                Log(subject, (subject != null ? subject.displayName : "SERVER") + action + (target != null ? target.displayName : "SERVER") + (suffix ?? ""));
                return true;
            }
            return null;
        }

        private void Log(BasePlayer subject, string message)
        {
            var id = subject != null ? subject.UserIDString : "0";
            Puts("[SilentGive] " + message + " (" + id + ")");
            LogToFile("gives", DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss") + " UTC " + message + " (" + id + ")", this);
        }
    }
}
