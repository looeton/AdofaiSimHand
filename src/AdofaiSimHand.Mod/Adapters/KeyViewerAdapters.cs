using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using AdofaiSimHand.Core.Layout;
using AdofaiSimHand.Mod.Game;
using HarmonyLib;
using SkyHook;
using UnityEngine;

namespace AdofaiSimHand.Mod.Adapters
{
    public interface IKeyViewerAdapter
    {
        string Name { get; }
        bool IsAvailable { get; }
        void OnVirtualKeyEdge(VirtualKeyCode vk, bool pressed);
        void ReleaseAll();
    }

    /// <summary>
    /// Adapter for the locally installed JipperResourcePack 1.6.0.0 KeyViewer:
    /// Feeds KeyViewer/KeyEvent(SkyHook.KeyLabel, UInt16, Boolean, Int64) into KeyViewer.Instance._eventQueue
    /// (verified via metadata audit: JipperResourcePack.KeyViewerContents.KeyViewer).
    /// User explicitly approved allowing JRP's cumulative Count/TotalCount to increment during demos.
    /// </summary>
    public sealed class JipperResourcePackAdapter : IKeyViewerAdapter
    {
        private Type _kvType;
        private Type _keyEventType;
        private ConstructorInfo _keyEventCtor;
        private FieldInfo _instanceField;
        private FieldInfo _eventQueueField;
        private FieldInfo _eventSignalField;
        private MethodInfo _enqueueMethod;
        private MethodInfo _processSingleMethod;
        private Func<long> _getCurrentTicksDelegate;
        private readonly HashSet<VirtualKeyCode> _held = new HashSet<VirtualKeyCode>();

        public string Name => "JipperResourcePack 1.6";
        public bool IsAvailable { get; private set; }

        public JipperResourcePackAdapter()
        {
            TryBind();
        }

        public void EnsureBound()
        {
            if (!IsAvailable)
                TryBind();
        }

        private void TryBind()
        {
            try
            {
                // JALib loads JipperResourcePack from assembly_cache with a hashed filename (e.g. JipperResourcePack--1736539772),
                // so scan ALL loaded assemblies directly for the KeyViewer type rather than matching exact assembly Name!
                Type kvType = null;
                Assembly asm = null;
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    try
                    {
                        var t = a.GetType("JipperResourcePack.KeyViewerContents.KeyViewer", throwOnError: false);
                        if (t != null)
                        {
                            kvType = t;
                            asm = a;
                            break;
                        }
                    }
                    catch { }
                }
                if (kvType == null || asm == null) return;

                _kvType = kvType;
                _keyEventType = kvType.GetNestedType("KeyEvent", BindingFlags.Public | BindingFlags.NonPublic)
                    ?? asm.GetType("JipperResourcePack.KeyViewerContents.KeyViewer+KeyEvent", throwOnError: false);
                if (_keyEventType == null)
                {
                    Main.LogWarning("[Adapters] Found JRP KeyViewer but nested KeyEvent type was null.");
                    return;
                }

                _instanceField = _kvType.GetField("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                _eventQueueField = _kvType.GetField("_eventQueue", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _eventSignalField = _kvType.GetField("_eventSignal", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _keyEventCtor = _keyEventType.GetConstructor(
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null,
                    new[] { typeof(KeyLabel), typeof(ushort), typeof(bool), typeof(long) },
                    null);
                _processSingleMethod = _kvType.GetMethod("ProcessKeyEvent", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var currentTicksGetter = _kvType.GetMethod("get_CurrentTicks", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (currentTicksGetter != null && currentTicksGetter.ReturnType == typeof(long) && currentTicksGetter.GetParameters().Length == 0)
                {
                    try
                    {
                        _getCurrentTicksDelegate = (Func<long>)Delegate.CreateDelegate(typeof(Func<long>), currentTicksGetter);
                    }
                    catch { _getCurrentTicksDelegate = null; }
                }

                if (_eventQueueField != null)
                    _enqueueMethod = _eventQueueField.FieldType.GetMethod("Enqueue");

                IsAvailable = _instanceField != null && _keyEventCtor != null && (_enqueueMethod != null || _processSingleMethod != null);
                if (IsAvailable)
                    Main.Log($"[Adapters] Bound JipperResourcePack 1.6 KeyViewer adapter (asm={asm.GetName().Name}, signal={_eventSignalField != null}, clock={_getCurrentTicksDelegate != null}).");
                else
                    Main.LogWarning($"[Adapters] JRP bind incomplete: inst={_instanceField != null}, ctor={_keyEventCtor != null}, enq={_enqueueMethod != null}, proc={_processSingleMethod != null}");
            }
            catch (Exception ex)
            {
                Main.LogWarning("[Adapters] Failed binding JipperResourcePack: " + ex.Message);
                IsAvailable = false;
            }
        }

        /// <summary>
        /// Reads live key16 array directly from JipperResourcePack.KeyViewerContents.KeyViewer.Settings for 1-click import preview!
        /// </summary>
        public bool TryReadCurrentKey16(out VirtualKeyCode[] rawKey16, out string[] rawLabels)
        {
            rawKey16 = null;
            rawLabels = null;
            if (!IsAvailable || _kvType == null) return false;
            try
            {
                var settingsField = _kvType.GetField("Settings", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                object s = settingsField?.GetValue(null);
                if (s == null) return false;
                var k16 = s.GetType().GetField("key16")?.GetValue(s) as KeyCode[];
                if (k16 == null || k16.Length < 16) return false;
                rawKey16 = new VirtualKeyCode[16];
                for (int i = 0; i < 16; i++)
                    rawKey16[i] = KeyCodeBridge.ToVirtualKeyCode(k16[i]);
                rawLabels = s.GetType().GetField("key16Text")?.GetValue(s) as string[];
                return true;
            }
            catch
            {
                return false;
            }
        }

        public void OnVirtualKeyEdge(VirtualKeyCode vk, bool pressed)
        {
            if (!IsAvailable || vk == VirtualKeyCode.None) return;
            try
            {
                object inst = _instanceField.GetValue(null);
                if (inst == null) return;

                ushort rawScan = KeyCodeBridge.ToSkyHookNativeKeyCode(vk);
                KeyLabel lbl = KeyCodeBridge.ToSkyHookLabel(vk);
                // Verified from JRP KeyViewer.get_CurrentTicks() IL:
                // KeyViewer uses its own private Stopwatch (started at JRP init) in 100ns ticks, NOT raw OS Stopwatch.GetTimestamp()!
                // Passing raw OS QPC ticks breaks JRP's 1-second KPS window and RawRain age calculation.
                long jrpTicks = _getCurrentTicksDelegate != null ? _getCurrentTicksDelegate() : Stopwatch.GetTimestamp();
                object keyEv = _keyEventCtor.Invoke(new object[] { lbl, rawScan, pressed, jrpTicks });

                if (pressed) _held.Add(vk);
                else _held.Remove(vk);

                object q = _eventQueueField?.GetValue(inst);
                if (q != null && _enqueueMethod != null)
                {
                    _enqueueMethod.Invoke(q, new[] { keyEv });
                    if (_eventSignalField?.GetValue(inst) is SemaphoreSlim sem)
                        sem.Release();
                }
                else if (_processSingleMethod != null)
                {
                    _processSingleMethod.Invoke(inst, new[] { keyEv });
                }
            }
            catch (Exception ex)
            {
                Main.LogWarning("[Adapters] JipperResourcePack event dispatch error: " + ex.Message);
            }
        }

        public void ReleaseAll()
        {
            if (_held.Count == 0) return;
            var list = new List<VirtualKeyCode>(_held);
            _held.Clear();
            foreach (var vk in list)
                OnVirtualKeyEdge(vk, pressed: false);
        }
    }

    /// <summary>
    /// Optional adapter for standalone KeyViewer / JipperKeyViewer mods exposing KeyViewer.Core.Input.KeyInput.GetKey(KeyCode).
    /// Uses a 1-frame latch so sub-frame press+release edges are never missed by polling viewers.
    /// </summary>
    public sealed class StandaloneKeyViewerAdapter : IKeyViewerAdapter
    {
        private static readonly HashSet<KeyCode> HeldKeys = new HashSet<KeyCode>();
        private static readonly Dictionary<KeyCode, int> LatchFrame = new Dictionary<KeyCode, int>();
        private static bool _enabled;

        public string Name => "Standalone KeyViewer";
        public bool IsAvailable { get; private set; }

        public StandaloneKeyViewerAdapter(Harmony harmony)
        {
            try
            {
                Assembly kvAsm = null;
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (a.GetName().Name == "KeyViewer")
                    {
                        kvAsm = a;
                        break;
                    }
                }
                var mi = kvAsm?.GetType("KeyViewer.Core.Input.KeyInput")
                    ?.GetMethod("GetKey", new[] { typeof(KeyCode) });
                if (mi != null && mi.IsStatic)
                {
                    harmony.Patch(mi, postfix: new HarmonyMethod(typeof(StandaloneKeyViewerAdapter), nameof(GetKey_Postfix)));
                    IsAvailable = true;
                    _enabled = true;
                    Main.Log("[Adapters] Bound Standalone KeyViewer KeyInput.GetKey adapter.");
                }
            }
            catch (Exception ex)
            {
                Main.LogWarning("[Adapters] Standalone KeyViewer bind failed: " + ex.Message);
            }
        }

        public void OnVirtualKeyEdge(VirtualKeyCode vk, bool pressed)
        {
            if (!IsAvailable) return;
            var kc = KeyCodeBridge.ToUnityKeyCode(vk);
            if (kc == KeyCode.None) return;
            if (pressed)
            {
                HeldKeys.Add(kc);
                LatchFrame[kc] = Time.frameCount;
            }
            else
            {
                HeldKeys.Remove(kc);
            }
        }

        public void ReleaseAll()
        {
            HeldKeys.Clear();
            LatchFrame.Clear();
        }

        private static void GetKey_Postfix(KeyCode code, ref bool __result)
        {
            if (!_enabled || __result) return;
            if (HeldKeys.Contains(code))
            {
                __result = true;
                return;
            }
            if (LatchFrame.TryGetValue(code, out int f) && f == Time.frameCount)
                __result = true;
        }
    }
}
