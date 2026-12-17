using System;
using System.IO;
using AdofaiSimHand.Mod.Input;
using AdofaiSimHand.Mod.Runtime;
using AdofaiSimHand.Mod.UI;
using HarmonyLib;
using UnityEngine;
using UnityModManagerNet;

namespace AdofaiSimHand.Mod
{
    /// <summary>
    /// Unity Mod Manager (UMM 0.34+) entry point for AdofaiSimHand.
    /// </summary>
    public static class Main
    {
        public static UnityModManager.ModEntry ModEntry { get; private set; }
        public static ModSettings Settings { get; private set; }
        public static string ModDir { get; private set; }
        public static bool Enabled { get; private set; }

        private static Harmony _harmony;
        private static GameObject _runnerGo;
        private static SimHandController _controller;

        public static bool Load(UnityModManager.ModEntry modEntry)
        {
            ModEntry = modEntry;
            ModDir = modEntry.Path;
            Settings = ModSettings.Load(ModDir);

            modEntry.OnToggle = OnToggle;
            modEntry.OnGUI = OnGUI;
            modEntry.OnSaveGUI = OnSaveGUI;

            Log("AdofaiSimHand loaded.");
            return true;
        }

        private static bool OnToggle(UnityModManager.ModEntry modEntry, bool value)
        {
            Enabled = value;
            if (value)
            {
                try
                {
                    _harmony = new Harmony(modEntry.Info.Id);

                    // 1. Install SafeInternalDriver hooks
                    SafeInternalDriver.InstallPatches(_harmony);

                    // 2. Create persistent runtime runner + HUD + Lifecycle hooks
                    _runnerGo = new GameObject("AdofaiSimHand_Runtime");
                    UnityEngine.Object.DontDestroyOnLoad(_runnerGo);
                    _controller = _runnerGo.AddComponent<SimHandController>();
                    _controller.Initialize(_harmony);

                    Log("AdofaiSimHand enabled.");
                }
                catch (Exception ex)
                {
                    LogWarning("Failed to enable AdofaiSimHand: " + ex);
                    Teardown();
                    return false;
                }
            }
            else
            {
                Teardown();
                Log("AdofaiSimHand disabled.");
            }
            return true;
        }

        private static void Teardown()
        {
            try { _controller?.Shutdown(); } catch { }
            try { SafeInternalDriver.SetActive(false); } catch { }
            try { _harmony?.UnpatchAll(ModEntry?.Info?.Id); } catch { }
            _harmony = null;

            if (_runnerGo != null)
            {
                UnityEngine.Object.Destroy(_runnerGo);
                _runnerGo = null;
                _controller = null;
            }
        }

        private static void OnGUI(UnityModManager.ModEntry modEntry)
        {
            ModSettingsGui.Draw();
        }

        private static void OnSaveGUI(UnityModManager.ModEntry modEntry)
        {
            ModSettingsGui.FlushPendingChanges();
            Settings?.Save(ModDir);
        }

        public static void Log(string msg)
        {
            ModEntry?.Logger?.Log(msg);
        }

        public static void LogWarning(string msg)
        {
            ModEntry?.Logger?.Warning(msg);
        }
    }
}
