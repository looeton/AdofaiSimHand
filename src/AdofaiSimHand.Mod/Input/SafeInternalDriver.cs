using System;
using System.Collections.Generic;
using AdofaiSimHand.Core.Layout;
using AdofaiSimHand.Mod.Game;
using HarmonyLib;
using SkyHook;
using UnityEngine;

namespace AdofaiSimHand.Mod.Input
{
    /// <summary>
    /// M3-gated Safe Internal Input Driver (Alt-Tab safe, emits zero OS-level keystrokes).
    /// Supports both ADOFAI synchronous input (RDInput.GetMain / GetStateKeys Harmony Postfix)
    /// and asynchronous input (AsyncInputManager.keyQueue with sub-frame SkyHookEvent timestamps).
    /// </summary>
    public static class SafeInternalDriver
    {
        private static readonly object LockObj = new object();
        private static readonly HashSet<VirtualKeyCode> HeldKeys = new HashSet<VirtualKeyCode>();
        private static readonly List<VirtualKeyCode> FrameDownKeys = new List<VirtualKeyCode>();
        private static readonly List<VirtualKeyCode> FrameUpKeys = new List<VirtualKeyCode>();
        private static int _lastConsumedFrame = -1;
        private static bool _enabled;

        public static bool IsActive => _enabled;
        public static string LastEnqueueDebugInfo { get; private set; }

        public static void SetActive(bool active)
        {
            lock (LockObj)
            {
                _enabled = active;
                if (!active)
                {
                    HeldKeys.Clear();
                    FrameDownKeys.Clear();
                    FrameUpKeys.Clear();
                }
            }
        }

        public static void BeginFrame()
        {
            lock (LockObj)
            {
                if (_lastConsumedFrame != Time.frameCount)
                {
                    FrameDownKeys.Clear();
                    FrameUpKeys.Clear();
                    _lastConsumedFrame = Time.frameCount;
                }
            }
        }

        public static void EmitPress(VirtualKeyCode vk, double targetTime1xSec, double plannedProjectedSec, double currentProjectedSec)
        {
            if (!IsActive || vk == VirtualKeyCode.None) return;

            bool wasAlreadyVirtuallyHeld;
            lock (LockObj)
            {
                wasAlreadyVirtuallyHeld = !HeldKeys.Add(vk);
                FrameDownKeys.Add(vk);
            }

            if (TryIsAsyncInputActive())
                TryEnqueueAsyncSkyHookEvent(vk, pressed: true, targetTime1xSec, plannedProjectedSec, currentProjectedSec, clearStaleMask: !wasAlreadyVirtuallyHeld);
        }

        public static void EmitRelease(VirtualKeyCode vk, double targetTime1xSec, double plannedProjectedSec, double currentProjectedSec)
        {
            if (vk == VirtualKeyCode.None) return;

            bool wasHeld;
            lock (LockObj)
            {
                wasHeld = HeldKeys.Remove(vk);
                if (_enabled && wasHeld)
                    FrameUpKeys.Add(vk);
            }

            if (wasHeld && TryIsAsyncInputActive())
                TryEnqueueAsyncSkyHookEvent(vk, pressed: false, targetTime1xSec, plannedProjectedSec, currentProjectedSec, clearStaleMask: false);
        }

        public static void ReleaseAllHeld(double currentProjectedSec)
        {
            List<VirtualKeyCode> toRelease;
            lock (LockObj)
            {
                if (HeldKeys.Count == 0) return;
                toRelease = new List<VirtualKeyCode>(HeldKeys);
                HeldKeys.Clear();
                FrameDownKeys.Clear();
                if (_enabled) FrameUpKeys.AddRange(toRelease);
            }

            if (TryIsAsyncInputActive())
            {
                var ctrl = ADOBase.controller;
                bool activeGameplay = ctrl != null && !ctrl.paused && !ctrl.audioPaused && ctrl.state == States.PlayerControl;
                if (activeGameplay)
                {
                    double cur1x = LiveChartExtractor.GetLiveSongPosition1xSec();
                    foreach (var vk in toRelease)
                        TryEnqueueAsyncSkyHookEvent(vk, pressed: false, cur1x, currentProjectedSec, currentProjectedSec, clearStaleMask: false);
                }
                else
                {
                    // During pause / restart / scene transition, UpdateInput() is NOT running, so enqueuing KeyReleased
                    // into static AsyncInputManager.keyQueue would leave stale events across scene reload!
                    // Instead, directly clear our held keys from AsyncInputManager masks so the next attempt starts spotless.
                    try
                    {
                        foreach (var vk in toRelease)
                        {
                            var lbl = KeyCodeBridge.ToSkyHookLabel(vk);
                            ushort nat = KeyCodeBridge.ToSkyHookNativeKeyCode(vk);
                            var ak = new AsyncKeyCode(nat, lbl);
                            AsyncInputManager.keyMask?.Remove(ak);
                            AsyncInputManager.frameDependentKeyMask?.Remove(ak);
                        }
                    }
                    catch { }
                }
            }
        }

        public static bool IsKeyVirtuallyHeld(KeyCode unityKey)
        {
            var vk = KeyCodeBridge.ToVirtualKeyCode(unityKey);
            if (vk == VirtualKeyCode.None) return false;
            lock (LockObj)
            {
                return HeldKeys.Contains(vk) || FrameDownKeys.Contains(vk);
            }
        }

        public static void InstallPatches(Harmony harmony)
        {
            try
            {
                var getMain = AccessTools.Method(typeof(RDInput), nameof(RDInput.GetMain), new[] { typeof(ButtonState) });
                if (getMain != null)
                    harmony.Patch(getMain, postfix: new HarmonyMethod(typeof(SafeInternalDriver), nameof(RDInput_GetMain_Postfix)));

                var getStateKeys = AccessTools.Method(typeof(RDInput), nameof(RDInput.GetStateKeys), new[] { typeof(List<AnyKeyCode>), typeof(ButtonState) });
                if (getStateKeys != null)
                    harmony.Patch(getStateKeys, postfix: new HarmonyMethod(typeof(SafeInternalDriver), nameof(RDInput_GetStateKeys_Postfix)));
            }
            catch (Exception ex)
            {
                Main.LogWarning("SafeInternalDriver failed to patch RDInput: " + ex.Message);
            }
        }

        private static bool TryIsAsyncInputActive()
        {
            try { return AsyncInputManager.isActive; }
            catch { return false; }
        }

        private static readonly long UnixEpochTicks = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
        private static readonly System.Reflection.FieldInfo FTimeSec = typeof(SkyHookEvent).GetField("TimeSec");
        private static readonly System.Reflection.FieldInfo FTimeNano = typeof(SkyHookEvent).GetField("TimeSubsecNano");
        private static readonly System.Reflection.FieldInfo FType = typeof(SkyHookEvent).GetField("Type");
        private static readonly System.Reflection.FieldInfo FLabel = typeof(SkyHookEvent).GetField("Label");
        private static readonly System.Reflection.FieldInfo FKey = typeof(SkyHookEvent).GetField("Key");

        private static void TryEnqueueAsyncSkyHookEvent(VirtualKeyCode vk, bool pressed, double targetTime1xSec, double plannedProjectedSec, double currentProjectedSec, bool clearStaleMask)
        {
            try
            {
                if (AsyncInputManager.keyQueue == null) return;

                // Exact inverse of AsyncInputUtils.GetSongPosition (verified in docs/api_audit_asyncclock.md):
                // targetDspTime = AsyncInputUtils.GetSongPositionAt(conductor, targetTime1xSec)
                // eventTicks = AsyncInputManager.offsetTick + (long)(targetDspTime * 10_000_000)
                // Note: AsyncInputManager.currFrameTick uses DateTime.Now.Ticks (Local), and offsetTick absorbs that offset.
                long eventTicks;
                double targetDsp = 0.0;
                var cond = ADOBase.conductor;
                if (cond != null && cond.song != null && AsyncInputManager.offsetTick != 0)
                {
                    targetDsp = AsyncInputUtils.GetSongPositionAt(cond, targetTime1xSec);
                    eventTicks = AsyncInputManager.offsetTick + (long)Math.Round(targetDsp * TimeSpan.TicksPerSecond);
                }
                else
                {
                    double deltaSec = plannedProjectedSec - currentProjectedSec;
                    eventTicks = DateTime.Now.Ticks + (long)Math.Round(deltaSec * TimeSpan.TicksPerSecond);
                }

                long unixTicks = Math.Max(0L, eventTicks - UnixEpochTicks);
                long sec = unixTicks / TimeSpan.TicksPerSecond;
                uint nano = (uint)((unixTicks % TimeSpan.TicksPerSecond) * 100L);

                KeyLabel label = KeyCodeBridge.ToSkyHookLabel(vk);
                ushort nativeKey = KeyCodeBridge.ToSkyHookNativeKeyCode(vk);

                // Defensive anti-swallow guard: if a leftover physical press (e.g. "Press any key to start") left this
                // key in AsyncInputManager.keyMask, scrController.UpdateInput would skip KeyPressed on keyMask.Add()==false.
                if (pressed && clearStaleMask && AsyncInputManager.keyMask != null)
                {
                    var ak = new AsyncKeyCode(nativeKey, label);
                    AsyncInputManager.keyMask.Remove(ak);
                }

                object boxed = default(SkyHookEvent);
                FTimeSec?.SetValue(boxed, sec);
                FTimeNano?.SetValue(boxed, nano);
                FType?.SetValue(boxed, pressed ? SkyHook.EventType.KeyPressed : SkyHook.EventType.KeyReleased);
                FLabel?.SetValue(boxed, label);
                FKey?.SetValue(boxed, nativeKey);

                var unboxed = (SkyHookEvent)boxed;
                AsyncInputManager.keyQueue.Enqueue(unboxed);

                if (pressed)
                {
                    long rtTicks = unboxed.GetTimeInTicks();
                    double dtFromFrameMs = (rtTicks - AsyncInputManager.currFrameTick) / 10000.0;
                    LastEnqueueDebugInfo = $"lbl={unboxed.Label} nat={unboxed.Key} dsp={targetDsp:F4} dtFrame={dtFromFrameMs:+0.0;-0.0}ms tickMatch={(rtTicks == eventTicks)}";
                }
            }
            catch (Exception ex)
            {
                Main.LogWarning("Async SkyHookEvent enqueue failed: " + ex.Message);
            }
        }

        private static void RDInput_GetMain_Postfix(ButtonState state, ref int __result)
        {
            if (!IsActive || TryIsAsyncInputActive()) return;
            lock (LockObj)
            {
                switch (state)
                {
                    case ButtonState.WentDown:
                        __result += FrameDownKeys.Count;
                        break;
                    case ButtonState.WentUp:
                        __result += FrameUpKeys.Count;
                        break;
                    case ButtonState.IsDown:
                        __result += Math.Max(HeldKeys.Count, FrameDownKeys.Count);
                        break;
                }
            }
        }

        private static void RDInput_GetStateKeys_Postfix(List<AnyKeyCode> keys, ButtonState state)
        {
            if (!IsActive || TryIsAsyncInputActive() || keys == null) return;
            lock (LockObj)
            {
                IEnumerable<VirtualKeyCode> src = null;
                switch (state)
                {
                    case ButtonState.WentDown: src = FrameDownKeys; break;
                    case ButtonState.WentUp: src = FrameUpKeys; break;
                    case ButtonState.IsDown: src = HeldKeys; break;
                }
                if (src == null) return;
                foreach (var vk in src)
                {
                    var kc = KeyCodeBridge.ToUnityKeyCode(vk);
                    if (kc != KeyCode.None)
                        keys.Add(new AnyKeyCode(kc, typeof(KeyCode), null));
                }
            }
        }
    }
}
