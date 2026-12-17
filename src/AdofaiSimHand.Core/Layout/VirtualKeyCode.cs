using System;
using System.Collections.Generic;

namespace AdofaiSimHand.Core.Layout
{
    /// <summary>
    /// Platform-neutral virtual key codes aligned with Unity KeyCode naming and Windows hardware scan codes.
    /// </summary>
    public enum VirtualKeyCode
    {
        None = 0,
        Backspace = 8,
        Tab = 9,
        Return = 13,
        Pause = 19,
        Escape = 27,
        Space = 32,
        Quote = 39,
        Comma = 44,
        Minus = 45,
        Period = 46,
        Slash = 47,
        Alpha0 = 48,
        Alpha1 = 49,
        Alpha2 = 50,
        Alpha3 = 51,
        Alpha4 = 52,
        Alpha5 = 53,
        Alpha6 = 54,
        Alpha7 = 55,
        Alpha8 = 56,
        Alpha9 = 57,
        Semicolon = 59,
        Equals = 61,
        LeftBracket = 91,
        Backslash = 92,
        RightBracket = 93,
        BackQuote = 96,
        A = 97,
        B = 98,
        C = 99,
        D = 100,
        E = 101,
        F = 102,
        G = 103,
        H = 104,
        I = 105,
        J = 106,
        K = 107,
        L = 108,
        M = 109,
        N = 110,
        O = 111,
        P = 112,
        Q = 113,
        R = 114,
        S = 115,
        T = 116,
        U = 117,
        V = 118,
        W = 119,
        X = 120,
        Y = 121,
        Z = 122,
        Keypad0 = 256,
        Keypad1 = 257,
        Keypad2 = 258,
        Keypad3 = 259,
        Keypad4 = 260,
        Keypad5 = 261,
        Keypad6 = 262,
        Keypad7 = 263,
        Keypad8 = 264,
        Keypad9 = 265,
        KeypadPeriod = 266,
        KeypadDivide = 267,
        KeypadMultiply = 268,
        KeypadMinus = 269,
        KeypadPlus = 270,
        KeypadEnter = 271,
        UpArrow = 273,
        DownArrow = 274,
        RightArrow = 275,
        LeftArrow = 276,
        Insert = 277,
        Home = 278,
        End = 279,
        PageUp = 280,
        PageDown = 281,
        F1 = 282,
        F2 = 283,
        F3 = 284,
        F4 = 285,
        F5 = 286,
        F6 = 287,
        F7 = 288,
        F8 = 289,
        F9 = 290,
        F10 = 291,
        F11 = 292,
        F12 = 293,
        Numlock = 300,
        CapsLock = 301,
        ScrollLock = 302,
        RightShift = 303,
        LeftShift = 304,
        RightControl = 305,
        LeftControl = 306,
        RightAlt = 307,
        LeftAlt = 308
    }

    public readonly struct HardwareScanCode
    {
        public ushort ScanCode { get; }
        public bool IsExtended { get; }

        public HardwareScanCode(ushort scanCode, bool isExtended = false)
        {
            ScanCode = scanCode;
            IsExtended = isExtended;
        }
    }

    public static class VirtualKeyCodeInfo
    {
        private static readonly Dictionary<VirtualKeyCode, HardwareScanCode> ScanCodeMap = new Dictionary<VirtualKeyCode, HardwareScanCode>
        {
            { VirtualKeyCode.Escape, new HardwareScanCode(0x01) },
            { VirtualKeyCode.Alpha1, new HardwareScanCode(0x02) },
            { VirtualKeyCode.Alpha2, new HardwareScanCode(0x03) },
            { VirtualKeyCode.Alpha3, new HardwareScanCode(0x04) },
            { VirtualKeyCode.Alpha4, new HardwareScanCode(0x05) },
            { VirtualKeyCode.Alpha5, new HardwareScanCode(0x06) },
            { VirtualKeyCode.Alpha6, new HardwareScanCode(0x07) },
            { VirtualKeyCode.Alpha7, new HardwareScanCode(0x08) },
            { VirtualKeyCode.Alpha8, new HardwareScanCode(0x09) },
            { VirtualKeyCode.Alpha9, new HardwareScanCode(0x0A) },
            { VirtualKeyCode.Alpha0, new HardwareScanCode(0x0B) },
            { VirtualKeyCode.Minus, new HardwareScanCode(0x0C) },
            { VirtualKeyCode.Equals, new HardwareScanCode(0x0D) },
            { VirtualKeyCode.Backspace, new HardwareScanCode(0x0E) },
            { VirtualKeyCode.Tab, new HardwareScanCode(0x0F) },
            { VirtualKeyCode.Q, new HardwareScanCode(0x10) },
            { VirtualKeyCode.W, new HardwareScanCode(0x11) },
            { VirtualKeyCode.E, new HardwareScanCode(0x12) },
            { VirtualKeyCode.R, new HardwareScanCode(0x13) },
            { VirtualKeyCode.T, new HardwareScanCode(0x14) },
            { VirtualKeyCode.Y, new HardwareScanCode(0x15) },
            { VirtualKeyCode.U, new HardwareScanCode(0x16) },
            { VirtualKeyCode.I, new HardwareScanCode(0x17) },
            { VirtualKeyCode.O, new HardwareScanCode(0x18) },
            { VirtualKeyCode.P, new HardwareScanCode(0x19) },
            { VirtualKeyCode.LeftBracket, new HardwareScanCode(0x1A) },
            { VirtualKeyCode.RightBracket, new HardwareScanCode(0x1B) },
            { VirtualKeyCode.Return, new HardwareScanCode(0x1C) },
            { VirtualKeyCode.LeftControl, new HardwareScanCode(0x1D) },
            { VirtualKeyCode.A, new HardwareScanCode(0x1E) },
            { VirtualKeyCode.S, new HardwareScanCode(0x1F) },
            { VirtualKeyCode.D, new HardwareScanCode(0x20) },
            { VirtualKeyCode.F, new HardwareScanCode(0x21) },
            { VirtualKeyCode.G, new HardwareScanCode(0x22) },
            { VirtualKeyCode.H, new HardwareScanCode(0x23) },
            { VirtualKeyCode.J, new HardwareScanCode(0x24) },
            { VirtualKeyCode.K, new HardwareScanCode(0x25) },
            { VirtualKeyCode.L, new HardwareScanCode(0x26) },
            { VirtualKeyCode.Semicolon, new HardwareScanCode(0x27) },
            { VirtualKeyCode.Quote, new HardwareScanCode(0x28) },
            { VirtualKeyCode.BackQuote, new HardwareScanCode(0x29) },
            { VirtualKeyCode.LeftShift, new HardwareScanCode(0x2A) },
            { VirtualKeyCode.Backslash, new HardwareScanCode(0x2B) },
            { VirtualKeyCode.Z, new HardwareScanCode(0x2C) },
            { VirtualKeyCode.X, new HardwareScanCode(0x2D) },
            { VirtualKeyCode.C, new HardwareScanCode(0x2E) },
            { VirtualKeyCode.V, new HardwareScanCode(0x2F) },
            { VirtualKeyCode.B, new HardwareScanCode(0x30) },
            { VirtualKeyCode.N, new HardwareScanCode(0x31) },
            { VirtualKeyCode.M, new HardwareScanCode(0x32) },
            { VirtualKeyCode.Comma, new HardwareScanCode(0x33) },
            { VirtualKeyCode.Period, new HardwareScanCode(0x34) },
            { VirtualKeyCode.Slash, new HardwareScanCode(0x35) },
            { VirtualKeyCode.RightShift, new HardwareScanCode(0x36) },
            { VirtualKeyCode.KeypadMultiply, new HardwareScanCode(0x37) },
            { VirtualKeyCode.LeftAlt, new HardwareScanCode(0x38) },
            { VirtualKeyCode.Space, new HardwareScanCode(0x39) },
            { VirtualKeyCode.CapsLock, new HardwareScanCode(0x3A) },
            { VirtualKeyCode.F1, new HardwareScanCode(0x3B) },
            { VirtualKeyCode.F2, new HardwareScanCode(0x3C) },
            { VirtualKeyCode.F3, new HardwareScanCode(0x3D) },
            { VirtualKeyCode.F4, new HardwareScanCode(0x3E) },
            { VirtualKeyCode.F5, new HardwareScanCode(0x3F) },
            { VirtualKeyCode.F6, new HardwareScanCode(0x40) },
            { VirtualKeyCode.F7, new HardwareScanCode(0x41) },
            { VirtualKeyCode.F8, new HardwareScanCode(0x42) },
            { VirtualKeyCode.F9, new HardwareScanCode(0x43) },
            { VirtualKeyCode.F10, new HardwareScanCode(0x44) },
            { VirtualKeyCode.Numlock, new HardwareScanCode(0x45, true) },
            { VirtualKeyCode.ScrollLock, new HardwareScanCode(0x46) },
            { VirtualKeyCode.Keypad7, new HardwareScanCode(0x47) },
            { VirtualKeyCode.Keypad8, new HardwareScanCode(0x48) },
            { VirtualKeyCode.Keypad9, new HardwareScanCode(0x49) },
            { VirtualKeyCode.KeypadMinus, new HardwareScanCode(0x4A) },
            { VirtualKeyCode.Keypad4, new HardwareScanCode(0x4B) },
            { VirtualKeyCode.Keypad5, new HardwareScanCode(0x4C) },
            { VirtualKeyCode.Keypad6, new HardwareScanCode(0x4D) },
            { VirtualKeyCode.KeypadPlus, new HardwareScanCode(0x4E) },
            { VirtualKeyCode.Keypad1, new HardwareScanCode(0x4F) },
            { VirtualKeyCode.Keypad2, new HardwareScanCode(0x50) },
            { VirtualKeyCode.Keypad3, new HardwareScanCode(0x51) },
            { VirtualKeyCode.Keypad0, new HardwareScanCode(0x52) },
            { VirtualKeyCode.KeypadPeriod, new HardwareScanCode(0x53) },
            { VirtualKeyCode.F11, new HardwareScanCode(0x57) },
            { VirtualKeyCode.F12, new HardwareScanCode(0x58) },
            { VirtualKeyCode.KeypadEnter, new HardwareScanCode(0x1C, true) },
            { VirtualKeyCode.RightControl, new HardwareScanCode(0x1D, true) },
            { VirtualKeyCode.KeypadDivide, new HardwareScanCode(0x35, true) },
            { VirtualKeyCode.RightAlt, new HardwareScanCode(0x38, true) },
            { VirtualKeyCode.Home, new HardwareScanCode(0x47, true) },
            { VirtualKeyCode.UpArrow, new HardwareScanCode(0x48, true) },
            { VirtualKeyCode.PageUp, new HardwareScanCode(0x49, true) },
            { VirtualKeyCode.LeftArrow, new HardwareScanCode(0x4B, true) },
            { VirtualKeyCode.RightArrow, new HardwareScanCode(0x4D, true) },
            { VirtualKeyCode.End, new HardwareScanCode(0x4F, true) },
            { VirtualKeyCode.DownArrow, new HardwareScanCode(0x50, true) },
            { VirtualKeyCode.PageDown, new HardwareScanCode(0x51, true) },
            { VirtualKeyCode.Insert, new HardwareScanCode(0x52, true) },
        };

        public static bool TryGetScanCode(VirtualKeyCode key, out HardwareScanCode scanCode)
            => ScanCodeMap.TryGetValue(key, out scanCode);

        public static bool IsLockKey(VirtualKeyCode key)
            => key == VirtualKeyCode.CapsLock || key == VirtualKeyCode.Numlock || key == VirtualKeyCode.ScrollLock;

        public static bool IsModifierKey(VirtualKeyCode key)
            => key == VirtualKeyCode.LeftShift || key == VirtualKeyCode.RightShift
               || key == VirtualKeyCode.LeftControl || key == VirtualKeyCode.RightControl
               || key == VirtualKeyCode.LeftAlt || key == VirtualKeyCode.RightAlt;

        public static bool IsUnsafeForSendInput(VirtualKeyCode key)
            => key == VirtualKeyCode.None || IsLockKey(key) || IsModifierKey(key) || key == VirtualKeyCode.Escape;

        public static bool IsDefaultFootKey(VirtualKeyCode key)
            => key >= VirtualKeyCode.F1 && key <= VirtualKeyCode.F8;

        public static string ToShortLabel(VirtualKeyCode key)
        {
            switch (key)
            {
                case VirtualKeyCode.None: return "-";
                case VirtualKeyCode.Alpha0: return "0";
                case VirtualKeyCode.Alpha1: return "1";
                case VirtualKeyCode.Alpha2: return "2";
                case VirtualKeyCode.Alpha3: return "3";
                case VirtualKeyCode.Alpha4: return "4";
                case VirtualKeyCode.Alpha5: return "5";
                case VirtualKeyCode.Alpha6: return "6";
                case VirtualKeyCode.Alpha7: return "7";
                case VirtualKeyCode.Alpha8: return "8";
                case VirtualKeyCode.Alpha9: return "9";
                case VirtualKeyCode.Backspace: return "Bksp";
                case VirtualKeyCode.Backslash: return "\\";
                case VirtualKeyCode.Equals: return "=";
                case VirtualKeyCode.Minus: return "-";
                case VirtualKeyCode.Comma: return ",";
                case VirtualKeyCode.Period: return ".";
                case VirtualKeyCode.Slash: return "/";
                case VirtualKeyCode.Semicolon: return ";";
                case VirtualKeyCode.Quote: return "'";
                case VirtualKeyCode.LeftBracket: return "[";
                case VirtualKeyCode.RightBracket: return "]";
                case VirtualKeyCode.CapsLock: return "Caps";
                case VirtualKeyCode.LeftShift: return "LShf";
                case VirtualKeyCode.RightShift: return "RShf";
                case VirtualKeyCode.LeftControl: return "LCtl";
                case VirtualKeyCode.RightControl: return "RCtl";
                case VirtualKeyCode.LeftAlt: return "LAlt";
                case VirtualKeyCode.RightAlt: return "RAlt";
                case VirtualKeyCode.Return: return "Ent";
                case VirtualKeyCode.Space: return "Spc";
                default: return key.ToString();
            }
        }

        public static bool TryParseUnityKeyName(string name, out VirtualKeyCode key)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                key = VirtualKeyCode.None;
                return false;
            }
            if (Enum.TryParse(name.Trim(), true, out key))
                return true;
            if (int.TryParse(name.Trim(), out int code) && Enum.IsDefined(typeof(VirtualKeyCode), code))
            {
                key = (VirtualKeyCode)code;
                return true;
            }
            key = VirtualKeyCode.None;
            return false;
        }
    }
}
