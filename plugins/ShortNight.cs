// SPDX-License-Identifier: MIT
// Copyright (c) 2026 r3qz0r

using System;
using Oxide.Core;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("Short Night", "r3qz0r", "1.1.0")]
    [Description("Makes night half as long without changing daytime: doubles the time progression speed only while it is night (hour < sunrise or hour >= sunset). Restores the original day length on unload.")]
    public class ShortNight : RustPlugin
    {
        private const float NightSpeedMultiplier = 2f;
        private const float CheckInterval = 2f;

        private float _baseDayLength = -1f;
        private float _lastApplied = -1f;
        private Timer _timer;
        private bool _frozenWarned;
        private int _initAttempts;

        private TOD_Time TimeComp()
        {
            var sky = TOD_Sky.Instance;
            return sky != null && sky.Components != null ? sky.Components.Time : null;
        }

        private static bool IsNightNow(TOD_Sky sky)
        {
            float h = sky.Cycle.Hour;
            return h < sky.SunriseTime || h >= sky.SunsetTime;
        }

        private void OnServerInitialized() => TryInit();

        private void TryInit()
        {
            var t = TimeComp();
            if (t == null)
            {
                if (++_initAttempts <= 30)
                {
                    if (_initAttempts == 1) PrintWarning("TOD_Sky not ready; retrying Short Night startup.");
                    timer.Once(2f, TryInit);
                }
                else PrintWarning("TOD_Sky still unavailable after 60s; Short Night inactive until reload.");
                return;
            }
            _baseDayLength = t.DayLengthInMinutes;
            _lastApplied = _baseDayLength;
            Apply();
            _timer = timer.Every(CheckInterval, Apply);
            Puts(StatusText());
        }

        private void Apply()
        {
            var sky = TOD_Sky.Instance;
            var t = TimeComp();
            if (sky == null || t == null || _baseDayLength <= 0f) return;

            // If someone changed env.daylength externally, adopt it as the new baseline.
            if (_lastApplied > 0f && Math.Abs(t.DayLengthInMinutes - _lastApplied) > 0.001f)
            {
                _baseDayLength = t.DayLengthInMinutes;
                Puts($"Day length changed externally to {_baseDayLength}; using it as the daytime baseline.");
            }

            float target = IsNightNow(sky) ? _baseDayLength / NightSpeedMultiplier : _baseDayLength;
            if (Math.Abs(t.DayLengthInMinutes - target) > 0.001f)
            {
                t.DayLengthInMinutes = target;
                Puts($"{(IsNightNow(sky) ? "Night" : "Day")} at hour {sky.Cycle.Hour:0.00}: DayLengthInMinutes {target:0.##}");
            }
            _lastApplied = target;
            if (!t.ProgressTime && !_frozenWarned)
            {
                _frozenWarned = true;
                PrintWarning("env.progresstime is False; time is frozen.");
            }
            else if (t.ProgressTime) _frozenWarned = false;
        }

        private void Unload()
        {
            _timer?.Destroy();
            var t = TimeComp();
            // Only restore if the current value is still the one this plugin applied.
            if (t != null && _baseDayLength > 0f && Math.Abs(t.DayLengthInMinutes - _lastApplied) <= 0.001f)
                t.DayLengthInMinutes = _baseDayLength;
        }

        private string StatusText()
        {
            var sky = TOD_Sky.Instance;
            var t = TimeComp();
            if (sky == null || t == null) return "TOD_Sky not available.";
            return $"Hour={sky.Cycle.Hour:0.###} Sunrise={sky.SunriseTime:0.###} Sunset={sky.SunsetTime:0.###} IsNight={IsNightNow(sky)} " +
                   $"DayLengthInMinutes={t.DayLengthInMinutes:0.###} baseline={_baseDayLength:0.###} nightMultiplier={NightSpeedMultiplier} " +
                   $"ProgressTime={t.ProgressTime} UseTimeCurve={t.UseTimeCurve}";
        }

        [ConsoleCommand("shortnight")]
        private void CmdConsole(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null && arg.Connection.authLevel < 1) { arg.ReplyWith("Not allowed."); return; }
            arg.ReplyWith(StatusText());
        }

        [ChatCommand("shortnight")]
        private void CmdChat(BasePlayer player, string command, string[] args)
        {
            if (player == null || !(player.IsAdmin || player.Connection?.authLevel >= 1)) return;
            SendReply(player, StatusText());
        }
    }
}
