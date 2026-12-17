using System;
using System.Collections.Generic;
using AdofaiSimHand.Core.Layout;
using SkyHook;
using UnityEngine;

namespace AdofaiSimHand.Mod.Game
{
    /// <summary>
    /// Converts between Core VirtualKeyCode, Unity KeyCode, SkyHook.KeyLabel, and native Win32/Async key codes.
    /// </summary>
    public static class KeyCodeBridge
    {
        private static readonly Dictionary<VirtualKeyCode, KeyLabel> ToLabelMap = new Dictionary<VirtualKeyCode, KeyLabel>();
        private static readonly Dictionary<ushort, VirtualKeyCode> ScanToVkMap = new Dictionary<ushort, VirtualKeyCode>();

        static KeyCodeBridge()
        {
            foreach (VirtualKeyCode vk in Enum.GetValues(typeof(VirtualKeyCode)))
            {
                if (vk == VirtualKeyCode.None) continue;
                if (VirtualKeyCodeInfo.TryGetScanCode(vk, out var sc))
                {
                    ushort encoded = sc.IsExtended ? (ushort)(0xE000 | sc.ScanCode) : sc.ScanCode;
                    if (!ScanToVkMap.ContainsKey(encoded))
                        ScanToVkMap[encoded] = vk;
                    if (!sc.IsExtended && !ScanToVkMap.ContainsKey(sc.ScanCode))
                        ScanToVkMap[sc.ScanCode] = vk;
                }
                if (TryResolveKeyLabel(vk, out var lbl))
                    ToLabelMap[vk] = lbl;
            }
        }

        public static KeyCode ToUnityKeyCode(VirtualKeyCode vk)
        {
            int iv = (int)vk;
            return Enum.IsDefined(typeof(KeyCode), iv) ? (KeyCode)iv : KeyCode.None;
        }

        public static VirtualKeyCode ToVirtualKeyCode(KeyCode kc)
        {
            int iv = (int)kc;
            return Enum.IsDefined(typeof(VirtualKeyCode), iv) ? (VirtualKeyCode)iv : VirtualKeyCode.None;
        }

        public static KeyLabel ToSkyHookLabel(VirtualKeyCode vk)
        {
            var kc = ToUnityKeyCode(vk);
            if (kc != KeyCode.None)
            {
                try
                {
                    var mapped = SkyHookKeyMapper.UnityKeyToSkyHookKey(kc);
                    if (mapped != KeyLabel.Unknown)
                        return mapped;
                }
                catch { }
            }
            return ToLabelMap.TryGetValue(vk, out var lbl) ? lbl : KeyLabel.Unknown;
        }

        public static ushort ToSkyHookNativeKeyCode(VirtualKeyCode vk)
        {
            var lbl = ToSkyHookLabel(vk);
            if (lbl != KeyLabel.Unknown)
            {
                try
                {
                    ushort native = SkyHookKeyMapper.KeyLabelToNativeKeyCode(lbl);
                    if (native != 0) return native;
                }
                catch { }
            }
            if (VirtualKeyCodeInfo.TryGetScanCode(vk, out var sc))
                return sc.IsExtended ? (ushort)(0xE000 | sc.ScanCode) : sc.ScanCode;
            return 0;
        }

        public static VirtualKeyCode FromNativeScanCode(ushort rawCode)
        {
            try
            {
                var lbl = SkyHookKeyMapper.NativeKeyCodeToKeyLabel(rawCode);
                if (lbl != KeyLabel.Unknown)
                {
                    var kc = SkyHookKeyMapper.SkyHookKeyToUnityKey(lbl);
                    var vk0 = ToVirtualKeyCode(kc);
                    if (vk0 != VirtualKeyCode.None) return vk0;
                }
            }
            catch { }

            if (ScanToVkMap.TryGetValue(rawCode, out var vk))
                return vk;
            ushort masked = (ushort)(rawCode & 0x00FF);
            if (ScanToVkMap.TryGetValue(masked, out var vk2))
                return vk2;
            return VirtualKeyCode.None;
        }

        private static bool TryResolveKeyLabel(VirtualKeyCode vk, out KeyLabel label)
        {
            // Direct name matches cover most letters/digits/modifiers
            string name = vk.ToString();
            if (Enum.TryParse(name, true, out label))
                return true;

            // Verified against SkyHook.KeyLabel enum (docs/api_audit_asyncclock.md)
            switch (vk)
            {
                case VirtualKeyCode.Return: label = KeyLabel.Enter; return true;
                case VirtualKeyCode.Equals: label = KeyLabel.Equal; return true;
                case VirtualKeyCode.Period: label = KeyLabel.Dot; return true;
                case VirtualKeyCode.Backslash: label = KeyLabel.BackSlash; return true;
                case VirtualKeyCode.Quote: label = KeyLabel.Apostrophe; return true;
                case VirtualKeyCode.LeftBracket: label = KeyLabel.LeftBrace; return true;
                case VirtualKeyCode.RightBracket: label = KeyLabel.RightBrace; return true;
                case VirtualKeyCode.BackQuote: label = KeyLabel.Grave; return true;
                case VirtualKeyCode.LeftShift: label = KeyLabel.LShift; return true;
                case VirtualKeyCode.RightShift: label = KeyLabel.RShift; return true;
                case VirtualKeyCode.LeftControl: label = KeyLabel.LControl; return true;
                case VirtualKeyCode.RightControl: label = KeyLabel.RControl; return true;
                case VirtualKeyCode.LeftAlt: label = KeyLabel.LAlt; return true;
                case VirtualKeyCode.RightAlt: label = KeyLabel.RAlt; return true;
                case VirtualKeyCode.Numlock: label = KeyLabel.NumLock; return true;
                case VirtualKeyCode.Pause: label = KeyLabel.PauseBreak; return true;
                case VirtualKeyCode.UpArrow: label = KeyLabel.ArrowUp; return true;
                case VirtualKeyCode.DownArrow: label = KeyLabel.ArrowDown; return true;
                case VirtualKeyCode.LeftArrow: label = KeyLabel.ArrowLeft; return true;
                case VirtualKeyCode.RightArrow: label = KeyLabel.ArrowRight; return true;
                case VirtualKeyCode.KeypadPeriod: label = KeyLabel.KeypadDot; return true;
                case VirtualKeyCode.KeypadDivide: label = KeyLabel.KeypadSlash; return true;
                case VirtualKeyCode.KeypadMultiply: label = KeyLabel.KeypadAsterisk; return true;
                default:
                    label = KeyLabel.Unknown;
                    return false;
            }
        }
    }
}
