using System;
using System.Collections.Generic;
using ExitGames.Client.Photon;
using Photon.Pun;
using Photon.Realtime;
using UnityEngine;

namespace WebcamMasks
{
    internal struct Placement
    {
        public int Shape;
        public int Mode;          // 0 = flat mask, 1 = webcam wrapped on a stretched head
        public float Stretch;     // head mode: how much taller the head gets
        public float Size, OffsetX, OffsetY, Depth;
        public bool HideCosmetics;  // the owner's choice; frames from old versions (no trailer) mean "hide"

        // byte 1 of the packet: bits 0-1 shape, bits 2-5 head length (0.1 steps), bits 6-7 style
        // (0 flat mask, 1 screen head, 2 head texture). Old 1.1 clients just see a square mask.
        public byte PackShapeByte()
        {
            int st = Mode != 0 ? Mathf.Clamp(Mathf.RoundToInt((Stretch - 1f) / 0.1f), 0, 15) : 0;
            return (byte)((Shape & 3) | (st << 2) | ((Mode & 3) << 6));
        }

        public void UnpackShapeByte(byte b)
        {
            Shape = b & 3;
            Stretch = 1f + ((b >> 2) & 15) * 0.1f;
            Mode = (b >> 6) & 3;
        }
    }

    internal class Feed
    {
        public Texture2D Display;      // RGBA, alpha-masked, shown on masks
        public Texture2D Decode;       // remote only: JPEG decode target
        public Placement Placement;
        public float LastFrameTime = -100f;
        public bool Fresh => Time.unscaledTime - LastFrameTime < 2.5f;
    }

    internal class WebcamManager : MonoBehaviour
    {
        internal static WebcamManager Instance;
        internal const byte EventCode = 87;
        private const byte PacketVersion = 1;
        private const byte TrailerMagic = 0xA7;
        internal const int LocalActor = -1;

        internal static readonly List<FaceScreen> Screens = new List<FaceScreen>();
        private float nextScan;

        private readonly Dictionary<int, Feed> remoteFeeds = new Dictionary<int, Feed>();
        private readonly Feed localFeed = new Feed();

        // webcam capture
        private WebCamTexture cam;
        private string camOpenedName;
        private Color32[] camBuffer;
        private Color32[] outPixels;
        private Color32[] maskedPixels;
        private Texture2D sendTex;
        private float nextProcessTime;
        private float nextSendTime;
        private float camRetryTime, camStartTime;
        private int camMode, camReplays;
        private float camReplayTime;
        private static readonly int[][] CamModes = { new[] { 640, 480, 30 }, new[] { 1280, 720, 30 }, new[] { 0, 0, 0 }, new[] { 640, 360, 30 }, new[] { 1920, 1080, 30 } };
        private string camError = "";

        // auto framing
        private FaceTracker tracker;
        private float nextDetect;
        private bool autoInit;
        private float autoZoom = 1.4f, autoPanX, autoPanY;

        // alpha masks cache
        private readonly Dictionary<long, byte[]> alphaCache = new Dictionary<long, byte[]>();

        // stats
        private int sentFrames, recvFrames;
        private int lastPacketBytes;

        // UI
        internal bool SetupOpen;
        private Rect windowRect = new Rect(40, 40, 760, 728);
        private Texture2D whiteTex, darkTex;
        private GUIStyle headerStyle;

        private void Awake()
        {
            Instance = this;
            whiteTex = MakeTex(Color.white);
            darkTex = MakeTex(new Color(0.08f, 0.08f, 0.1f, 1f));
        }

        private void OnEnable()
        {
            PhotonNetwork.NetworkingClient.EventReceived += OnEvent;
        }

        private void OnDisable()
        {
            if (PhotonNetwork.NetworkingClient != null)
                PhotonNetwork.NetworkingClient.EventReceived -= OnEvent;
            StopCam();
        }

        private static Texture2D MakeTex(Color c)
        {
            var t = new Texture2D(1, 1, TextureFormat.RGBA32, false);
            t.SetPixel(0, 0, c);
            t.Apply();
            t.hideFlags = HideFlags.HideAndDontSave;
            return t;
        }

        // ---------------------------------------------------------------- public API for displays

        internal Feed GetFeed(int actor)
        {
            if (actor == LocalActor)
            {
                localFeed.Placement = LocalPlacement();
                return Plugin.WebcamEnabled.Value && Plugin.Wearing.Value ? localFeed : null;
            }
            remoteFeeds.TryGetValue(actor, out var f);
            return f;
        }

        internal static Placement LocalPlacement()
        {
            return new Placement
            {
                Shape = Plugin.Shape.Value,
                HideCosmetics = Plugin.HideHeadCosmetics.Value,
                Mode = Mathf.Clamp(Plugin.HeadMode.Value, 0, 2),
                Stretch = Mathf.Clamp(Plugin.HeadStretch.Value, 1f, 2.5f),
                Size = Plugin.DisplaySize.Value,
                OffsetX = Plugin.DisplayOffsetX.Value,
                OffsetY = Plugin.DisplayOffsetY.Value,
                Depth = Plugin.DisplayDepth.Value
            };
        }

        private bool LocalMaskEquipped(bool inGameOnly) => Plugin.Wearing.Value;

        private void ScanRobots()
        {
            foreach (var v in FindObjectsOfType<PlayerAvatarVisuals>())
            {
                if (!v || v.GetComponent<FaceScreen>()) continue;
                if (v.isMenuAvatar && v.playerAvatarMenu && v.playerAvatarMenu.iconMakerAvatar) continue;
                v.gameObject.AddComponent<FaceScreen>().Init(v);
            }
        }

        // ---------------------------------------------------------------- update loop

        private void Update()
        {
            if (Input.GetKeyDown(Plugin.SetupKey.Value)) ToggleSetup();
            if (Input.GetKeyDown(Plugin.WearKey.Value))
            {
                Plugin.Wearing.Value = !Plugin.Wearing.Value;
                Plugin.SaveConfig();
            }
            if (Input.GetKeyDown(KeyCode.F10))
            {
                Plugin.Log.LogInfo($"DIAG cam={(cam != null)} playing={(cam != null && cam.isPlaying)} size={(cam != null ? cam.width + "x" + cam.height : "-")} localFresh={localFeed.Fresh} wearing={Plugin.Wearing.Value} screens={Screens.Count}");
                foreach (var sc in Screens) if (sc) Plugin.Log.LogInfo("DIAG " + sc.Describe());
            }
            if (Time.unscaledTime >= nextScan)
            {
                Plugin.ReloadIfChangedOutside();
                nextScan = Time.unscaledTime + 1f;
                ScanRobots();
            }

            bool wantCam = Plugin.WebcamEnabled.Value && (SetupOpen || LocalMaskEquipped(false));
            if (wantCam) EnsureCam(); else StopCam();

            if (cam != null && cam.isPlaying && cam.width > 16 && cam.didUpdateThisFrame)
            {
                float now = Time.unscaledTime;
                float processRate = SetupOpen ? 30f : Mathf.Max(Plugin.SendFps.Value, 10);
                if (now >= nextProcessTime)
                {
                    nextProcessTime = now + 1f / processRate;
                    ProcessFrame();
                    if (now >= nextSendTime)
                    {
                        nextSendTime = now + 1f / Mathf.Clamp(Plugin.SendFps.Value, 2, 30);
                        TrySend();
                    }
                }
            }

            if (SetupOpen) KeepCursorFree();

            // drop feeds of players that stopped sending long ago
            if (Time.frameCount % 300 == 0)
            {
                List<int> dead = null;
                foreach (var kv in remoteFeeds)
                    if (Time.unscaledTime - kv.Value.LastFrameTime > 60f) (dead ??= new List<int>()).Add(kv.Key);
                if (dead != null)
                    foreach (var k in dead)
                    {
                        var f = remoteFeeds[k];
                        if (f.Display) Destroy(f.Display);
                        if (f.Decode) Destroy(f.Decode);
                        remoteFeeds.Remove(k);
                    }
            }
        }

        private void ToggleSetup()
        {
            SetupOpen = !SetupOpen;
            if (!SetupOpen)
            {
                Plugin.SaveConfig();
                Cursor.visible = false;
            }
        }

        private void KeepCursorFree()
        {
            try
            {
                if (CursorManager.instance) CursorManager.instance.Unlock(0.25f);
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
                if (InputManager.instance) InputManager.instance.DisableAiming(0.25f);
            }
            catch { }
        }

        // ---------------------------------------------------------------- webcam

        private void EnsureCam()
        {
            string wanted = Plugin.CameraName.Value ?? "";
            if (cam != null && camOpenedName == wanted)
            {
                // camera stopped by itself (driver hiccup, other app, scene change): start it again
                if (!cam.isPlaying && Time.unscaledTime >= camReplayTime)
                {
                    camReplayTime = Time.unscaledTime + 2f;
                    camReplays++;
                    Plugin.Log.LogWarning($"Webcam stopped, restarting it (#{camReplays}).");
                    if (camReplays % 3 == 0) { StopCam(); camRetryTime = 0; return; }
                    try { cam.Play(); } catch { }
                    return;
                }
                // camera never delivered a frame: try the next capture mode
                if (cam.width <= 16 && Time.unscaledTime - camStartTime > 4f)
                {
                    Plugin.Log.LogWarning($"Webcam gave no picture in mode {camMode} (playing={cam.isPlaying}), trying another mode.");
                    camError = "Webcam not responding, retrying...";
                    StopCam();
                    camMode = (camMode + 1) % CamModes.Length;
                    camRetryTime = 0;
                }
                return;
            }
            if (cam != null) StopCam();
            if (Time.unscaledTime < camRetryTime) return;
            camRetryTime = Time.unscaledTime + 5f;
            try
            {
                var devices = WebCamTexture.devices;
                if (devices.Length == 0) { camError = "No webcam found."; return; }
                string use = devices[0].name;
                foreach (var d in devices) if (d.name == wanted) use = d.name;
                var m = CamModes[camMode];
                cam = m[0] > 0 ? new WebCamTexture(use, m[0], m[1], m[2]) : new WebCamTexture(use);
                cam.Play();
                camStartTime = Time.unscaledTime;
                camOpenedName = wanted;
                camError = "";
                Plugin.Log.LogInfo($"Webcam started: {use} (mode {camMode})");
            }
            catch (Exception e)
            {
                camError = "Webcam error: " + e.Message;
                Plugin.Log.LogError(camError);
                cam = null;
            }
        }

        private void StopCam()
        {
            if (cam == null) return;
            try { cam.Stop(); Destroy(cam); } catch { }
            cam = null;
            camOpenedName = null;
        }

        private string CurrentCamDevice()
        {
            return cam != null ? cam.deviceName : (string.IsNullOrEmpty(Plugin.CameraName.Value) ? "(default)" : Plugin.CameraName.Value);
        }

        /// <summary>Zoom and pan actually used: manual sliders, or the face tracker when auto-frame is on.</summary>
        private void GetCrop(out float zoom, out float panX, out float panY)
        {
            if (Plugin.AutoFrame.Value && autoInit)
            {
                zoom = autoZoom; panX = autoPanX; panY = autoPanY;
            }
            else
            {
                zoom = Plugin.Zoom.Value; panX = Plugin.PanX.Value; panY = Plugin.PanY.Value;
            }
        }

        private void UpdateAutoFrame(int w, int h)
        {
            if (!Plugin.AutoFrame.Value) { autoInit = false; return; }
            if (tracker == null) tracker = new FaceTracker();
            if (!tracker.Loaded) return;
            float now = Time.unscaledTime;
            if (now >= nextDetect)
            {
                nextDetect = now + 0.15f;
                tracker.Detect(camBuffer, w, h, cam.videoVerticallyMirrored);
            }
            if (!tracker.HasFace && now - tracker.LastSeen > 0.6f)
            {
                if (!autoInit) { autoZoom = Plugin.Zoom.Value; autoPanX = Plugin.PanX.Value; autoPanY = Plugin.PanY.Value; autoInit = true; }
                return; // hold the last framing when the face is lost
            }
            // crop square ~2.1 face sizes wide; tightness makes the face bigger/smaller
            float side = tracker.FaceSize * 2.1f / Mathf.Max(0.3f, Plugin.AutoTightness.Value);
            float tz = Mathf.Clamp(Mathf.Min(w, h) / Mathf.Max(8f, side), 0.6f, 4f);
            float cySide = Mathf.Min(w, h) / tz;
            float tx = (tracker.FaceX - w * 0.5f) / (w * 0.5f);
            float ty = (tracker.FaceY - Plugin.AutoHeight.Value * cySide * 0.5f - h * 0.5f) / (h * 0.5f);
            if (!autoInit) { autoZoom = tz; autoPanX = tx; autoPanY = ty; autoInit = true; return; }
            float k = 1f - Mathf.Exp(-Time.unscaledDeltaTime * 4f);
            autoZoom = Mathf.Lerp(autoZoom, tz, k);
            autoPanX = Mathf.Lerp(autoPanX, tx, k);
            autoPanY = Mathf.Lerp(autoPanY, ty, k);
        }

        private void ProcessFrame()
        {
            int w = cam.width, h = cam.height;
            if (camBuffer == null || camBuffer.Length != w * h) camBuffer = new Color32[w * h];
            cam.GetPixels32(camBuffer);
            UpdateAutoFrame(w, h);
            GetCrop(out float cZoom, out float cPanX, out float cPanY);

            int res = Mathf.Clamp(Plugin.Resolution.Value, 64, 256);
            if (outPixels == null || outPixels.Length != res * res)
            {
                outPixels = new Color32[res * res];
                maskedPixels = new Color32[res * res];
            }

            float zoom = Mathf.Max(0.5f, cZoom);
            float side = Mathf.Min(w, h) / zoom;
            float cx = w * 0.5f + cPanX * w * 0.5f;
            float cy = h * 0.5f + cPanY * h * 0.5f;
            float rad = Plugin.Rotation.Value * Mathf.Deg2Rad;
            float cs = Mathf.Cos(rad), sn = Mathf.Sin(rad);
            bool mirror = Plugin.Mirror.Value;
            bool vflip = cam.videoVerticallyMirrored;
            float bright = Mathf.Clamp(Plugin.Brightness.Value, 0.2f, 3f);

            for (int y = 0; y < res; y++)
            {
                float ny = (y + 0.5f) / res - 0.5f;
                for (int x = 0; x < res; x++)
                {
                    float nx = (x + 0.5f) / res - 0.5f;
                    if (mirror) nx = -nx;
                    float rx = nx * cs - ny * sn;
                    float ry = nx * sn + ny * cs;
                    float sx = cx + rx * side - 0.5f;
                    float sy = cy + ry * side - 0.5f;
                    if (vflip) sy = h - 1 - sy;
                    outPixels[y * res + x] = Sample(camBuffer, w, h, sx, sy, bright);
                }
            }

            if (!sendTex || sendTex.width != res)
            {
                if (sendTex) Destroy(sendTex);
                sendTex = new Texture2D(res, res, TextureFormat.RGB24, false) { hideFlags = HideFlags.HideAndDontSave };
            }
            sendTex.SetPixels32(outPixels);
            sendTex.Apply(false);

            ApplyAlpha(outPixels, maskedPixels, res, Plugin.Shape.Value);
            EnsureDisplayTex(localFeed, res);
            localFeed.Display.SetPixels32(maskedPixels);
            localFeed.Display.Apply(false);
            localFeed.LastFrameTime = Time.unscaledTime;
        }

        private static Color32 Sample(Color32[] buf, int w, int h, float x, float y, float bright)
        {
            if (x < -1 || y < -1 || x > w || y > h) return new Color32(0, 0, 0, 255);
            int x0 = Mathf.Clamp(Mathf.FloorToInt(x), 0, w - 1);
            int y0 = Mathf.Clamp(Mathf.FloorToInt(y), 0, h - 1);
            int x1 = Mathf.Min(x0 + 1, w - 1), y1 = Mathf.Min(y0 + 1, h - 1);
            float fx = Mathf.Clamp01(x - x0), fy = Mathf.Clamp01(y - y0);
            Color32 a = buf[y0 * w + x0], b = buf[y0 * w + x1], c = buf[y1 * w + x0], d = buf[y1 * w + x1];
            float r = Lerp2(a.r, b.r, c.r, d.r, fx, fy) * bright;
            float g = Lerp2(a.g, b.g, c.g, d.g, fx, fy) * bright;
            float bl = Lerp2(a.b, b.b, c.b, d.b, fx, fy) * bright;
            return new Color32((byte)Mathf.Min(255f, r), (byte)Mathf.Min(255f, g), (byte)Mathf.Min(255f, bl), 255);
        }

        private static float Lerp2(byte a, byte b, byte c, byte d, float fx, float fy)
        {
            float top = a + (b - a) * fx;
            float bot = c + (d - c) * fx;
            return top + (bot - top) * fy;
        }

        private void EnsureDisplayTex(Feed f, int res)
        {
            if (f.Display && f.Display.width == res) return;
            if (f.Display) Destroy(f.Display);
            f.Display = new Texture2D(res, res, TextureFormat.RGBA32, false)
            {
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear
            };
        }

        private byte[] GetAlpha(int res, int shape)
        {
            long key = ((long)res << 8) | (uint)shape;
            if (alphaCache.TryGetValue(key, out var a)) return a;
            a = new byte[res * res];
            float feather = 1.5f / res + 0.01f;
            for (int y = 0; y < res; y++)
                for (int x = 0; x < res; x++)
                {
                    float u = (x + 0.5f) / res - 0.5f, v = (y + 0.5f) / res - 0.5f;
                    float dist; // signed distance-ish, <0 inside
                    switch (shape)
                    {
                        case 1: dist = Mathf.Sqrt(u * u + v * v) - 0.49f; break;
                        case 2:
                        {
                            float r = 0.14f, hx = 0.49f - r;
                            float qx = Mathf.Max(Mathf.Abs(u) - hx, 0f), qy = Mathf.Max(Mathf.Abs(v) - hx, 0f);
                            dist = Mathf.Sqrt(qx * qx + qy * qy) - r;
                            break;
                        }
                        case 3: dist = -1f; break;
                        default:
                        {
                            float ex = u / 0.40f, ey = v / 0.49f;
                            dist = (Mathf.Sqrt(ex * ex + ey * ey) - 1f) * 0.45f;
                            break;
                        }
                    }
                    a[y * res + x] = (byte)(Mathf.Clamp01(0.5f - dist / feather) * 255f);
                }
            alphaCache[key] = a;
            return a;
        }

        private void ApplyAlpha(Color32[] src, Color32[] dst, int res, int shape)
        {
            var alpha = GetAlpha(res, shape);
            for (int i = 0; i < src.Length; i++)
            {
                var c = src[i];
                c.a = alpha[i];
                dst[i] = c;
            }
        }

        // ---------------------------------------------------------------- network

        private void TrySend()
        {
            if (!PhotonNetwork.InRoom || PhotonNetwork.CurrentRoom == null || PhotonNetwork.CurrentRoom.PlayerCount < 2) return;
            if (!LocalMaskEquipped(true)) return;
            try
            {
                byte[] jpg = sendTex.EncodeToJPG(Mathf.Clamp(Plugin.JpegQuality.Value, 20, 95));
                var p = LocalPlacement();
                // [ver][shape byte][4 floats][jpeg][flags][0xA7]: the 2-byte trailer sits after the JPEG end marker,
                // so older versions still decode the picture and simply ignore it
                byte[] packet = new byte[2 + 16 + jpg.Length + 2];
                packet[packet.Length - 2] = (byte)(p.HideCosmetics ? 1 : 0);
                packet[packet.Length - 1] = TrailerMagic;
                packet[0] = PacketVersion;
                packet[1] = p.PackShapeByte();
                WriteFloat(packet, 2, p.Size);
                WriteFloat(packet, 6, p.OffsetX);
                WriteFloat(packet, 10, p.OffsetY);
                WriteFloat(packet, 14, p.Depth);
                Buffer.BlockCopy(jpg, 0, packet, 18, jpg.Length);
                lastPacketBytes = packet.Length;
                PhotonNetwork.RaiseEvent(EventCode, packet,
                    new RaiseEventOptions { Receivers = ReceiverGroup.Others },
                    new SendOptions { Reliability = false, Channel = 0 });
                sentFrames++;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("Send failed: " + e.Message);
            }
        }

        private void OnEvent(EventData ev)
        {
            if (ev.Code != EventCode) return;
            try
            {
                if (!(ev.CustomData is byte[] data) || data.Length < 19 || data[0] != PacketVersion) return;
                int actor = ev.Sender;
                if (PhotonNetwork.LocalPlayer != null && actor == PhotonNetwork.LocalPlayer.ActorNumber) return;
                if (!remoteFeeds.TryGetValue(actor, out var feed))
                {
                    feed = new Feed();
                    remoteFeeds[actor] = feed;
                }
                var pl = new Placement
                {
                    Size = Mathf.Clamp(ReadFloat(data, 2), 0.1f, 5f),
                    OffsetX = Mathf.Clamp(ReadFloat(data, 6), -3f, 3f),
                    OffsetY = Mathf.Clamp(ReadFloat(data, 10), -3f, 3f),
                    Depth = Mathf.Clamp(ReadFloat(data, 14), -2f, 2f),
                };
                pl.UnpackShapeByte(data[1]);
                int jpgLen = data.Length - 18;
                pl.HideCosmetics = true;
                if (data[data.Length - 1] == TrailerMagic && jpgLen > 2)
                {
                    pl.HideCosmetics = (data[data.Length - 2] & 1) != 0;
                    jpgLen -= 2;
                }
                feed.Placement = pl;
                byte[] jpg = new byte[jpgLen];
                Buffer.BlockCopy(data, 18, jpg, 0, jpg.Length);
                if (!feed.Decode)
                    feed.Decode = new Texture2D(2, 2, TextureFormat.RGB24, false) { hideFlags = HideFlags.HideAndDontSave };
                if (!feed.Decode.LoadImage(jpg, false)) return;
                int res = feed.Decode.width;
                if (res != feed.Decode.height || res < 16 || res > 512) return;
                var px = feed.Decode.GetPixels32();
                var outPx = new Color32[px.Length];
                ApplyAlpha(px, outPx, res, feed.Placement.Shape);
                EnsureDisplayTex(feed, res);
                feed.Display.SetPixels32(outPx);
                feed.Display.Apply(false);
                feed.LastFrameTime = Time.unscaledTime;
                recvFrames++;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("Receive failed: " + e.Message);
            }
        }

        private static unsafe void WriteFloat(byte[] b, int o, float v)
        {
            uint u = *(uint*)&v;
            b[o] = (byte)u; b[o + 1] = (byte)(u >> 8); b[o + 2] = (byte)(u >> 16); b[o + 3] = (byte)(u >> 24);
        }

        private static unsafe float ReadFloat(byte[] b, int o)
        {
            uint u = (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24));
            return *(float*)&u;
        }

        // ---------------------------------------------------------------- setup window

        private void OnGUI()
        {
            if (!SetupOpen) return;
            if (headerStyle == null)
            {
                headerStyle = new GUIStyle(GUI.skin.label) { fontStyle = FontStyle.Bold, fontSize = 14 };
            }
            GUI.depth = -1000;
            float sc = Mathf.Max(1f, Screen.height / 1080f);
            GUI.matrix = Matrix4x4.Scale(new Vector3(sc, sc, 1f));
            windowRect = GUI.Window(0x5EB0CA, windowRect, DrawWindow, "Webcam Masks - face setup  (" + Plugin.SetupKey.Value + " to close)");
        }

        private void DrawWindow(int id)
        {
            const float pad = 10f;
            // ---- left: previews
            var outRect = new Rect(pad, 30, 300, 300);
            GUI.DrawTexture(outRect, darkTex);
            if (localFeed.Display && cam != null) GUI.DrawTexture(outRect, localFeed.Display, ScaleMode.ScaleToFit, true);
            else GUI.Label(new Rect(outRect.x + 10, outRect.y + 10, 280, 60), string.IsNullOrEmpty(camError) ? (Plugin.WebcamEnabled.Value ? "Starting webcam..." : "Webcam is off.") : camError);
            GUI.Label(new Rect(pad, 332, 300, 20), "What everyone sees on your mask");

            var rawRect = new Rect(pad, 356, 300, 168);
            GUI.DrawTexture(rawRect, darkTex);
            if (cam != null && cam.width > 16)
            {
                // fit raw cam into rawRect
                float aspect = (float)cam.width / cam.height;
                float dw = rawRect.width, dh = dw / aspect;
                if (dh > rawRect.height) { dh = rawRect.height; dw = dh * aspect; }
                var r = new Rect(rawRect.x + (rawRect.width - dw) / 2, rawRect.y + (rawRect.height - dh) / 2, dw, dh);
                // GUI y is down, texture v is up
                GUI.DrawTextureWithTexCoords(r, cam, cam.videoVerticallyMirrored ? new Rect(0, 1, 1, -1) : new Rect(0, 0, 1, 1));
                DrawCropBox(r);
            }
            GUI.Label(new Rect(pad, 526, 300, 20), "Full webcam (yellow box = what is sent)");

            // ---- right: controls
            float x = 330, y = 30, wdt = 410;
            GUI.Label(new Rect(x, y, wdt, 22), "Your face (move it inside the shape)", headerStyle); y += 26;
            Plugin.AutoFrame.Value = GUI.Toggle(new Rect(x, y, wdt, 22), Plugin.AutoFrame.Value, " Auto-frame my face (follows you)" + AutoStatus());
            y += 26;
            if (Plugin.AutoFrame.Value)
            {
                Plugin.AutoTightness.Value = Slider(ref y, x, wdt, "Face size", Plugin.AutoTightness.Value, 0.5f, 2f);
                Plugin.AutoHeight.Value = Slider(ref y, x, wdt, "Face height", Plugin.AutoHeight.Value, -0.6f, 0.6f);
                y += 24;
            }
            else
            {
                Plugin.Zoom.Value = Slider(ref y, x, wdt, "Zoom", Plugin.Zoom.Value, 0.6f, 4f);
                Plugin.PanX.Value = Slider(ref y, x, wdt, "Left / Right", Plugin.PanX.Value, -1f, 1f);
                Plugin.PanY.Value = Slider(ref y, x, wdt, "Down / Up", Plugin.PanY.Value, -1f, 1f);
            }
            Plugin.Rotation.Value = Slider(ref y, x, wdt, "Tilt", Plugin.Rotation.Value, -45f, 45f);
            Plugin.Brightness.Value = Slider(ref y, x, wdt, "Brightness", Plugin.Brightness.Value, 0.4f, 2.5f);
            Plugin.Mirror.Value = GUI.Toggle(new Rect(x, y, 200, 20), Plugin.Mirror.Value, " Mirror picture");
            y += 26;
            GUI.Label(new Rect(x, y, 60, 22), "Shape");
            string[] shapes = { "Oval", "Circle", "Rounded", "Square" };
            Plugin.Shape.Value = GUI.Toolbar(new Rect(x + 70, y, wdt - 70, 22), Mathf.Clamp(Plugin.Shape.Value, 0, 3), shapes);
            y += 34;

            GUI.Label(new Rect(x, y, wdt, 22), "Placement on the mask", headerStyle); y += 26;
            GUI.Label(new Rect(x, y, 60, 22), "Style");
            // shown order: Head texture, Flat mask, Screen head (stored values stay 2, 0, 1 for network compatibility)
            int[] styleOrder = { 2, 0, 1 };
            int shown = System.Array.IndexOf(styleOrder, Mathf.Clamp(Plugin.HeadMode.Value, 0, 2));
            shown = GUI.Toolbar(new Rect(x + 70, y, wdt - 70, 22), Mathf.Max(0, shown), new[] { "Head texture", "Flat mask", "Screen head" });
            Plugin.HeadMode.Value = styleOrder[shown];
            y += 28;
            if (Plugin.HeadMode.Value >= 1)
                Plugin.HeadStretch.Value = Slider(ref y, x, wdt, "Head length", Plugin.HeadStretch.Value, 1f, 2.5f);
            Plugin.DisplaySize.Value = Slider(ref y, x, wdt, "Size", Plugin.DisplaySize.Value, 0.2f, 3f);
            Plugin.DisplayOffsetX.Value = Slider(ref y, x, wdt, "Left / Right", Plugin.DisplayOffsetX.Value, -1.5f, 1.5f);
            Plugin.DisplayOffsetY.Value = Slider(ref y, x, wdt, "Down / Up", Plugin.DisplayOffsetY.Value, -1.5f, 1.5f);
            Plugin.DisplayDepth.Value = Slider(ref y, x, wdt, "Forward / Back", Plugin.DisplayDepth.Value, -1f, 1f);
            y += 6;

            // camera + on/off
            Plugin.Wearing.Value = GUI.Toggle(new Rect(x, y, wdt, 22), Plugin.Wearing.Value, " Wear the webcam mask (" + Plugin.WearKey.Value + ")");
            y += 26;
            Plugin.HideHeadCosmetics.Value = GUI.Toggle(new Rect(x, y, wdt, 22), Plugin.HideHeadCosmetics.Value, " Hide head cosmetics while wearing it");
            y += 26;
            bool on = GUI.Toggle(new Rect(x, y, 150, 22), Plugin.WebcamEnabled.Value, " Webcam on");
            if (on != Plugin.WebcamEnabled.Value) Plugin.WebcamEnabled.Value = on;
            if (GUI.Button(new Rect(x + 160, y, wdt - 160, 22), "Camera: " + Trim(CurrentCamDevice(), 34))) CycleCamera();
            y += 30;
            Plugin.SendFps.Value = Mathf.RoundToInt(Slider(ref y, x, wdt, "Smoothness (fps)", Plugin.SendFps.Value, 2f, 30f));
            y += 4;
            if (GUI.Button(new Rect(x, y, 130, 24), "Reset face")) ResetFace();
            if (GUI.Button(new Rect(x + 140, y, 130, 24), "Reset placement")) ResetPlacement();
            if (GUI.Button(new Rect(x + 280, y, wdt - 280, 24), "Save & close")) ToggleSetup();
            y += 32;

            int players = PhotonNetwork.InRoom && PhotonNetwork.CurrentRoom != null ? PhotonNetwork.CurrentRoom.PlayerCount : 1;
            string status = Plugin.Wearing.Value ? "Wearing the webcam mask." : "Not wearing the mask (" + Plugin.WearKey.Value + " to put it on).";
            status += $"\nPlayers in room: {players}.  Sent: {sentFrames} frames ({lastPacketBytes / 1024f:0.0} KB each).  Received: {recvFrames}.";
            GUI.Label(new Rect(x, y, wdt, 44), status);

            GUI.DragWindow(new Rect(0, 0, 10000, 24));
        }

        private string AutoStatus()
        {
            if (!Plugin.AutoFrame.Value) return "";
            if (tracker == null || !tracker.Loaded) return "  - starting";
            return Time.unscaledTime - tracker.LastSeen < 0.6f ? "  - face found" : "  - looking for your face";
        }

        private float Slider(ref float y, float x, float w, string label, float value, float min, float max)
        {
            GUI.Label(new Rect(x, y, 100, 20), label);
            float v = GUI.HorizontalSlider(new Rect(x + 105, y + 5, w - 160, 16), value, min, max);
            GUI.Label(new Rect(x + w - 48, y, 48, 20), v.ToString("0.00"));
            y += 24;
            return v;
        }

        private static string Trim(string s, int n) => s.Length > n ? s.Substring(0, n - 1) + "…" : s;

        private void DrawCropBox(Rect r)
        {
            if (cam == null) return;
            int w = cam.width, h = cam.height;
            GetCrop(out float cZoom, out float cPanX, out float cPanY);
            float zoom = Mathf.Max(0.5f, cZoom);
            float side = Mathf.Min(w, h) / zoom;
            float cx = w * 0.5f + cPanX * w * 0.5f;
            float cy = h * 0.5f + cPanY * h * 0.5f;
            float rad = Plugin.Rotation.Value * Mathf.Deg2Rad;
            float cs = Mathf.Cos(rad), sn = Mathf.Sin(rad);
            Vector2 P(float nx, float ny)
            {
                if (Plugin.Mirror.Value) nx = -nx;
                float sx = cx + (nx * cs - ny * sn) * side;
                float sy = cy + (nx * sn + ny * cs) * side;
                // sy is texture space (up); GUI is down
                return new Vector2(r.x + sx / w * r.width, r.y + r.height - sy / h * r.height);
            }
            var c = new[] { P(-.5f, -.5f), P(.5f, -.5f), P(.5f, .5f), P(-.5f, .5f) };
            var old = GUI.color;
            GUI.color = Color.yellow;
            for (int i = 0; i < 4; i++)
            {
                Vector2 a = c[i], b = c[(i + 1) % 4];
                for (int s = 0; s <= 40; s++)
                {
                    var p = Vector2.Lerp(a, b, s / 40f);
                    if (r.Contains(p)) GUI.DrawTexture(new Rect(p.x - 1, p.y - 1, 2, 2), whiteTex);
                }
            }
            GUI.color = old;
        }

        private void CycleCamera()
        {
            var devices = WebCamTexture.devices;
            if (devices.Length == 0) return;
            int idx = -1;
            for (int i = 0; i < devices.Length; i++) if (cam != null && devices[i].name == cam.deviceName) idx = i;
            Plugin.CameraName.Value = devices[(idx + 1) % devices.Length].name;
            camRetryTime = 0;
        }

        private void ResetFace()
        {
            Plugin.Zoom.Value = (float)Plugin.Zoom.DefaultValue;
            Plugin.PanX.Value = 0; Plugin.PanY.Value = 0; Plugin.Rotation.Value = 0;
            Plugin.Brightness.Value = 1; Plugin.Mirror.Value = false;
        }

        private void ResetPlacement()
        {
            Plugin.DisplaySize.Value = 1; Plugin.DisplayOffsetX.Value = 0; Plugin.DisplayOffsetY.Value = 0; Plugin.DisplayDepth.Value = 0;
        }
    }
}
