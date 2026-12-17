using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using AdofaiSimHand.Core.Layout;

namespace AdofaiSimHand.Mod.Input
{
    public readonly struct SendInputResult
    {
        public bool Succeeded { get; }
        public bool IsTemporaryPause { get; }
        public uint Expected { get; }
        public uint Sent { get; }
        public string FailureReason { get; }

        public SendInputResult(bool succeeded, uint expected, uint sent, string failureReason = null, bool isTemporaryPause = false)
        {
            Succeeded = succeeded;
            IsTemporaryPause = isTemporaryPause;
            Expected = expected;
            Sent = sent;
            FailureReason = failureReason;
        }
    }

    /// <summary>
    /// M3-gated restricted Win32 SendInput driver:
    /// - Requires upfront safe layout (zero lock/modifier keys; NEVER silently drops keys at send time);
    /// - Strictly foreground-gated against ADOFAI's own process window;
    /// - Checks physically held OS modifier keys before emitting;
    /// - Verifies exact SendInput return count: on partial send, aborts subsequent presses, releases the
    ///   sent subset, and trips emergency halt;
    /// - On focus loss, immediately releases held keys and NEVER auto-resumes on refocus.
    /// </summary>
    public sealed class SafeMappedSendInputDriver
    {
        private const uint INPUT_KEYBOARD = 1;
        private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private const uint KEYEVENTF_SCANCODE = 0x0008;

        private const int VK_SHIFT = 0x10;
        private const int VK_CONTROL = 0x11;
        private const int VK_MENU = 0x12;
        private const int VK_LWIN = 0x5B;
        private const int VK_RWIN = 0x5C;

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public InputUnion U;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
            [FieldOffset(0)] public HARDWAREINPUT hi;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx, dy;
            public uint mouseData, dwFlags, time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HARDWAREINPUT
        {
            public uint uMsg;
            public ushort wParamL;
            public ushort wParamH;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, [In] INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        private readonly uint _ownProcessId;
        private readonly HashSet<VirtualKeyCode> _activeHeldKeys = new HashSet<VirtualKeyCode>();
        private readonly HashSet<VirtualKeyCode> _unconfirmedReleaseKeys = new HashSet<VirtualKeyCode>();
        private bool _armed;
        private bool _trippedByFocusOrError;
        private string _tripReason;

        public bool IsArmed => _armed && !_trippedByFocusOrError && _unconfirmedReleaseKeys.Count == 0;
        public bool IsTripped => _trippedByFocusOrError;
        public string TripReason => _tripReason;
        public int HeldKeyCount => _activeHeldKeys.Count;
        public bool HasUnconfirmedReleasedKeys => _unconfirmedReleaseKeys.Count > 0;

        public string FormatUnconfirmedHeldKeys()
        {
            if (_unconfirmedReleaseKeys.Count == 0) return string.Empty;
            var labels = new List<string>(_unconfirmedReleaseKeys.Count);
            foreach (var vk in _unconfirmedReleaseKeys)
                labels.Add(VirtualKeyCodeInfo.ToShortLabel(vk));
            return string.Join(", ", labels);
        }

        public SafeMappedSendInputDriver()
        {
            _ownProcessId = (uint)Process.GetCurrentProcess().Id;
        }

        public void Arm()
        {
            if (_activeHeldKeys.Count > 0 || _unconfirmedReleaseKeys.Count > 0)
            {
                if (!ReleaseAllHeldKeys())
                {
                    _armed = false;
                    return;
                }
            }
            _trippedByFocusOrError = false;
            _tripReason = null;
            _armed = true;
        }

        /// <summary>
        /// Cleanly disarms and releases keys for normal pause / retry / checkpoint without permanently tripping.
        /// </summary>
        public void DisarmForPause()
        {
            _armed = false;
            ReleaseAllHeldKeys();
        }

        /// <summary>
        /// Hard-trips the driver on focus loss or SendInput failure; will NOT auto-resume on refocus.
        /// </summary>
        public void DisarmAndReleaseAll(string reason = null)
        {
            _armed = false;
            if (!string.IsNullOrEmpty(reason))
            {
                _trippedByFocusOrError = true;
                _tripReason = reason;
            }
            ReleaseAllHeldKeys();
        }

        public void OnFocusLost()
        {
            if (_armed || _activeHeldKeys.Count > 0 || _unconfirmedReleaseKeys.Count > 0)
            {
                DisarmAndReleaseAll("窗口失焦：已立即停止 SendInput 并松开全部按键（切回焦点后不会自动续发）。");
            }
        }

        public bool IsAdofaiForeground()
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            GetWindowThreadProcessId(fg, out uint pid);
            return pid == _ownProcessId;
        }

        public bool ArePhysicalModifiersHeld()
        {
            return (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0
                || (GetAsyncKeyState(VK_MENU) & 0x8000) != 0
                || (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0
                || (GetAsyncKeyState(VK_LWIN) & 0x8000) != 0
                || (GetAsyncKeyState(VK_RWIN) & 0x8000) != 0;
        }

        /// <summary>
        /// Dispatches a batch of (Key, IsDown) events atomically while verifying return count.
        /// If a partial send occurs, immediately stops, releases only the actually-sent downs, and trips emergency halt.
        /// </summary>
        public SendInputResult DispatchBatch(IReadOnlyList<(VirtualKeyCode Key, bool IsDown)> batch)
        {
            if (batch == null || batch.Count == 0)
                return new SendInputResult(true, 0, 0);

            if (HasUnconfirmedReleasedKeys)
            {
                ReleaseAllHeldKeys();
                if (HasUnconfirmedReleasedKeys)
                    return new SendInputResult(false, (uint)batch.Count, 0,
                        $"存在未确认释放按键 ({FormatUnconfirmedHeldKeys()})，已禁止发送新按键。");
            }

            if (!IsArmed)
                return new SendInputResult(false, (uint)batch.Count, 0, "Driver not armed or tripped.");

            if (!IsAdofaiForeground())
            {
                OnFocusLost();
                return new SendInputResult(false, (uint)batch.Count, 0, "ADOFAI window is not foreground.");
            }

            if (ArePhysicalModifiersHeld())
            {
                // Release held keys immediately so no OS shortcut (Ctrl+W / Alt+F4 / Shift+Tab) can fire,
                // but treat physical Ctrl/Alt/Shift (e.g. Ctrl+R restart or Ctrl+F10 UMM) as a temporary pause
                // rather than permanently overwriting RunMode to CoachOverlayOnly (unless release itself fails!).
                bool releasedAll = ReleaseAllHeldKeys();
                if (!releasedAll)
                {
                    return new SendInputResult(false, (uint)batch.Count, 0, _tripReason, isTemporaryPause: false);
                }
                return new SendInputResult(false, (uint)batch.Count, 0,
                    "检测到物理修饰键 (Ctrl/Alt/Shift/Win) 正被按住：已暂停本拍 SendInput 并松开按键。",
                    isTemporaryPause: true);
            }

            // Upfront safety validation: NEVER silently drop a key mid-batch!
            var inputs = new INPUT[batch.Count];
            for (int i = 0; i < batch.Count; i++)
            {
                var (vk, isDown) = batch[i];
                if (VirtualKeyCodeInfo.IsUnsafeForSendInput(vk) || !VirtualKeyCodeInfo.TryGetScanCode(vk, out var sc))
                {
                    DisarmAndReleaseAll($"SendInput 拒绝发送不安全/无扫描码键 {vk}，请先切换安全映射。");
                    return new SendInputResult(false, (uint)batch.Count, 0, _tripReason);
                }

                uint flags = KEYEVENTF_SCANCODE;
                if (sc.IsExtended) flags |= KEYEVENTF_EXTENDEDKEY;
                if (!isDown) flags |= KEYEVENTF_KEYUP;

                inputs[i] = new INPUT
                {
                    type = INPUT_KEYBOARD,
                    U = new InputUnion
                    {
                        ki = new KEYBDINPUT
                        {
                            wVk = 0,
                            wScan = sc.ScanCode,
                            dwFlags = flags,
                            time = 0,
                            dwExtraInfo = IntPtr.Zero
                        }
                    }
                };
            }

            uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUT)));
            int sentCount = (int)Math.Min(sent, (uint)inputs.Length);

            // Track exact subset that was ACTUALLY enqueued into the OS input stream
            for (int i = 0; i < sentCount; i++)
            {
                if (batch[i].IsDown) _activeHeldKeys.Add(batch[i].Key);
                else _activeHeldKeys.Remove(batch[i].Key);
            }

            if (sent < (uint)inputs.Length)
            {
                int err = Marshal.GetLastWin32Error();
                string msg = $"SendInput 部分发送 ({sent}/{inputs.Length}, Win32Error={err})：已中止后续按下并释放已送出按键。";
                Main.LogWarning(msg);
                DisarmAndReleaseAll(msg);
                return new SendInputResult(false, (uint)inputs.Length, sent, msg);
            }

            return new SendInputResult(true, (uint)inputs.Length, sent);
        }

        /// <summary>
        /// Releases all tracked held / previously-unconfirmed keys. Only removes keys actually confirmed by
        /// Win32 SendInput's return count; any unsent keys remain tracked, block new presses, and allow limited retries.
        /// Returns true iff all tracked keys are confirmed released.
        /// </summary>
        public bool ReleaseAllHeldKeys(int maxAttempts = 2)
        {
            if (_activeHeldKeys.Count == 0 && _unconfirmedReleaseKeys.Count == 0)
                return true;

            var pendingSet = new HashSet<VirtualKeyCode>(_activeHeldKeys);
            foreach (var vk in _unconfirmedReleaseKeys)
                pendingSet.Add(vk);

            var remainingKeys = new List<VirtualKeyCode>(pendingSet.Count);
            var remainingInputs = new List<INPUT>(pendingSet.Count);

            foreach (var vk in pendingSet)
            {
                if (VirtualKeyCodeInfo.IsLockKey(vk) || !VirtualKeyCodeInfo.TryGetScanCode(vk, out var sc))
                {
                    // Lock keys / unmappable keys are never sent down by DispatchBatch; drop from tracking.
                    _activeHeldKeys.Remove(vk);
                    _unconfirmedReleaseKeys.Remove(vk);
                    continue;
                }

                uint flags = KEYEVENTF_SCANCODE | KEYEVENTF_KEYUP;
                if (sc.IsExtended) flags |= KEYEVENTF_EXTENDEDKEY;
                remainingKeys.Add(vk);
                remainingInputs.Add(new INPUT
                {
                    type = INPUT_KEYBOARD,
                    U = new InputUnion
                    {
                        ki = new KEYBDINPUT { wVk = 0, wScan = sc.ScanCode, dwFlags = flags }
                    }
                });
            }

            if (remainingInputs.Count == 0)
                return true;

            int attempts = Math.Max(1, maxAttempts);
            int lastErr = 0;

            for (int attempt = 0; attempt < attempts && remainingInputs.Count > 0; attempt++)
            {
                uint sent = SendInput((uint)remainingInputs.Count, remainingInputs.ToArray(), Marshal.SizeOf(typeof(INPUT)));
                int sentCount = (int)Math.Min(sent, (uint)remainingInputs.Count);

                for (int i = 0; i < sentCount; i++)
                {
                    var releasedVk = remainingKeys[i];
                    _activeHeldKeys.Remove(releasedVk);
                    _unconfirmedReleaseKeys.Remove(releasedVk);
                }

                if (sentCount >= remainingInputs.Count)
                {
                    remainingKeys.Clear();
                    remainingInputs.Clear();
                    break;
                }

                lastErr = Marshal.GetLastWin32Error();
                if (sentCount > 0)
                {
                    remainingKeys.RemoveRange(0, sentCount);
                    remainingInputs.RemoveRange(0, sentCount);
                }
            }

            if (remainingKeys.Count > 0)
            {
                foreach (var stuckVk in remainingKeys)
                {
                    _activeHeldKeys.Add(stuckVk);
                    _unconfirmedReleaseKeys.Add(stuckVk);
                }
                _armed = false;
                _trippedByFocusOrError = true;
                _tripReason = $"松键未完全送达 (Win32Error={lastErr})，仍有未确认释放按键: {FormatUnconfirmedHeldKeys()}；已禁止新按键发送，请切回窗口按 F11 重试或手动轻按对应键。";
                Main.LogWarning(_tripReason);
                return false;
            }

            return true;
        }
    }
}
