using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;

namespace WebcamMasks
{
    [BepInPlugin(Guid, Name, Version)]
    public class Plugin : BaseUnityPlugin
    {
        public const string Guid = "webcammasks.repo";
        public const string Name = "WebcamMasks";
        public const string Version = "1.3.1";

        internal static Plugin Instance;
        internal static ManualLogSource Log;

        // General
        internal static ConfigEntry<bool> WebcamEnabled;
        internal static ConfigEntry<string> CameraName;
        internal static ConfigEntry<KeyCode> SetupKey;
        internal static ConfigEntry<bool> Wearing;
        internal static ConfigEntry<KeyCode> WearKey;
        internal static ConfigEntry<bool> HideHeadCosmetics;
        internal static ConfigEntry<int> HeadMode;
        internal static ConfigEntry<float> HeadStretch;

        // Network
        internal static ConfigEntry<int> SendFps;
        internal static ConfigEntry<int> Resolution;
        internal static ConfigEntry<int> JpegQuality;

        // Face framing (what part of your webcam picture is sent)
        internal static ConfigEntry<bool> AutoFrame;
        internal static ConfigEntry<float> AutoTightness;
        internal static ConfigEntry<float> AutoHeight;
        internal static ConfigEntry<float> Zoom;
        internal static ConfigEntry<float> PanX;
        internal static ConfigEntry<float> PanY;
        internal static ConfigEntry<float> Rotation;
        internal static ConfigEntry<bool> Mirror;
        internal static ConfigEntry<float> Brightness;
        internal static ConfigEntry<int> Shape;

        // Placement on the mask (synced, so others see it the same way)
        internal static ConfigEntry<float> DisplaySize;
        internal static ConfigEntry<float> DisplayOffsetX;
        internal static ConfigEntry<float> DisplayOffsetY;
        internal static ConfigEntry<float> DisplayDepth;

        private static System.DateTime configStamp;

        /// <summary>Save settings and remember the file time, so our own saves don't count as outside edits.</summary>
        internal static void SaveConfig()
        {
            Instance.Config.Save();
            try { configStamp = System.IO.File.GetLastWriteTimeUtc(Instance.Config.ConfigFilePath); } catch { }
        }

        /// <summary>Settings edited outside the game (e.g. r2modman's config editor) are picked up while it runs.</summary>
        internal static void ReloadIfChangedOutside()
        {
            try
            {
                var t = System.IO.File.GetLastWriteTimeUtc(Instance.Config.ConfigFilePath);
                if (t == configStamp) return;
                configStamp = t;
                Instance.Config.Reload();
                Log.LogInfo("Settings reloaded (changed outside the game).");
            }
            catch (System.Exception e) { Log.LogWarning("Settings reload failed: " + e.Message); }
        }

        private void Awake()
        {
            Instance = this;
            Log = Logger;
            Config.SaveOnConfigSet = false;

            WebcamEnabled = Config.Bind("General", "WebcamEnabled", true, "Turn your webcam on/off. When off, nothing is captured or sent.");
            CameraName = Config.Bind("General", "CameraName", "", "Webcam device name. Empty = first camera found. Can be changed in the in-game setup window.");
            SetupKey = Config.Bind("General", "SetupKey", KeyCode.F8, "Key that opens the face setup window.");
            Wearing = Config.Bind("General", "WearingMask", true, "Whether you wear the webcam mask.");
            HideHeadCosmetics = Config.Bind("General", "HideHeadCosmetics", true, "While the webcam mask is on, hide hats, ears, glasses, face items and custom head shapes (normal robot head is shown).");
            HeadMode = Config.Bind("General", "HeadMode", 2, "0 = flat webcam mask in front of the face, 1 = screen head: the head gets taller and the webcam wraps around its front, 2 = head texture: the webcam is painted onto the head itself.");
            HeadStretch = Config.Bind("General", "HeadStretch", 1f, "Screen head / Head texture: how much taller the head gets (1 = the game's normal head).");
            WearKey = Config.Bind("General", "WearKey", KeyCode.F9, "Key that puts the webcam mask on or takes it off.");

            SendFps = Config.Bind("Network", "SendFps", 15, new ConfigDescription("Webcam frames sent per second (Smoothness in F8). Higher = smoother faces, more network traffic.", new AcceptableValueRange<int>(2, 30)));
            Resolution = Config.Bind("Network", "Resolution", 128, new ConfigDescription("Size of the square picture that is sent.", new AcceptableValueRange<int>(64, 256)));
            JpegQuality = Config.Bind("Network", "JpegQuality", 60, new ConfigDescription("JPEG quality of sent frames.", new AcceptableValueRange<int>(20, 95)));

            AutoFrame = Config.Bind("Face", "AutoFrame", false, "Find your face in the webcam and keep it centered in the mask automatically.");
            AutoTightness = Config.Bind("Face", "AutoTightness", 1f, "Auto-frame: how big your face is inside the mask.");
            AutoHeight = Config.Bind("Face", "AutoHeight", 0f, "Auto-frame: move your face up/down inside the mask.");
            Zoom = Config.Bind("Face", "Zoom", 1.4f, "");
            PanX = Config.Bind("Face", "PanX", 0f, "");
            PanY = Config.Bind("Face", "PanY", 0f, "");
            Rotation = Config.Bind("Face", "Rotation", 0f, "");
            Mirror = Config.Bind("Face", "Mirror", false, "");
            Brightness = Config.Bind("Face", "Brightness", 1f, "");
            Shape = Config.Bind("Face", "Shape", 0, "0 = oval, 1 = circle, 2 = rounded square, 3 = square");

            DisplaySize = Config.Bind("Placement", "Size", 1f, "");
            DisplayOffsetX = Config.Bind("Placement", "OffsetX", 0f, "");
            DisplayOffsetY = Config.Bind("Placement", "OffsetY", 0f, "");
            DisplayDepth = Config.Bind("Placement", "Depth", 0f, "");

            SaveConfig();

            var go = new GameObject("WebcamMasks.Manager");
            DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideAndDontSave;
            go.AddComponent<WebcamManager>();

            Log.LogInfo($"{Name} {Version} loaded. {WearKey.Value} = put mask on/off, {SetupKey.Value} = face setup.");
        }

    }
}
