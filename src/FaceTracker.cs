using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace WebcamMasks
{
    /// <summary>
    /// Tiny face detector: C# port of pico / picojs (MIT license, Nenad Markus).
    /// Finds the biggest face in a downscaled grayscale webcam frame.
    /// </summary>
    internal class FaceTracker
    {
        private int tdepth, ntrees;
        private sbyte[] tcodes;
        private float[] tpreds, thresh;
        internal bool Loaded { get; private set; }

        private byte[] gray;
        private int gw, gh, scaleDown;
        private readonly List<float[]>[] memory = { new List<float[]>(), new List<float[]>(), new List<float[]>(), new List<float[]>(), new List<float[]>() };
        private int memIdx;

        // last result in webcam texture coordinates (x right, y up, upright picture)
        internal bool HasFace;
        internal float FaceX, FaceY, FaceSize, Score;
        internal float LastSeen = -100f;

        internal FaceTracker()
        {
            try
            {
                using (var s = typeof(FaceTracker).Assembly.GetManifestResourceStream("WebcamMasks.facefinder"))
                {
                    if (s == null) { Plugin.Log.LogWarning("Face finder data missing."); return; }
                    var ms = new MemoryStream();
                    s.CopyTo(ms);
                    Unpack(ms.ToArray());
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("Face finder load failed: " + e.Message);
            }
        }

        private void Unpack(byte[] b)
        {
            int p = 8;
            tdepth = BitConverter.ToInt32(b, p); p += 4;
            ntrees = BitConverter.ToInt32(b, p); p += 4;
            int pow2 = 1 << tdepth;
            tcodes = new sbyte[ntrees * 4 * pow2];
            tpreds = new float[ntrees * pow2];
            thresh = new float[ntrees];
            for (int t = 0; t < ntrees; t++)
            {
                int baseC = t * 4 * pow2;
                // first 4 codes of every tree are zero (node 0 unused)
                for (int i = 0; i < 4 * pow2 - 4; i++) tcodes[baseC + 4 + i] = (sbyte)b[p + i];
                p += 4 * pow2 - 4;
                for (int i = 0; i < pow2; i++) { tpreds[t * pow2 + i] = BitConverter.ToSingle(b, p); p += 4; }
                thresh[t] = BitConverter.ToSingle(b, p); p += 4;
            }
            Loaded = true;
        }

        private float Classify(int r, int c, int s)
        {
            r *= 256; c *= 256;
            int root = 0, pow2 = 1 << tdepth;
            float o = 0f;
            byte[] px = gray;
            int ldim = gw;
            for (int i = 0; i < ntrees; i++)
            {
                int idx = 1;
                for (int j = 0; j < tdepth; j++)
                {
                    int k = root + 4 * idx;
                    int a = ((r + tcodes[k] * s) >> 8) * ldim + ((c + tcodes[k + 1] * s) >> 8);
                    int bb = ((r + tcodes[k + 2] * s) >> 8) * ldim + ((c + tcodes[k + 3] * s) >> 8);
                    idx = 2 * idx + (px[a] <= px[bb] ? 1 : 0);
                }
                o += tpreds[pow2 * i + idx - pow2];
                if (o <= thresh[i]) return -1f;
                root += 4 * pow2;
            }
            return o - thresh[ntrees - 1];
        }

        /// <summary>Run detection on a webcam frame (Unity buffer, bottom row first unless vflip).</summary>
        internal void Detect(Color32[] buf, int w, int h, bool vflip)
        {
            if (!Loaded) return;
            scaleDown = Mathf.Max(1, Mathf.RoundToInt(Mathf.Min(w, h) / 120f));
            int nw = w / scaleDown, nh = h / scaleDown;
            if (gray == null || gw != nw || gh != nh) { gw = nw; gh = nh; gray = new byte[gw * gh]; }

            // grayscale, top row first, averaged over each scaleDown x scaleDown block (just sample center for speed)
            int half = scaleDown / 2;
            for (int r = 0; r < gh; r++)
            {
                int srcRowFromTop = r * scaleDown + half;
                int bufRow = vflip ? srcRowFromTop : (h - 1 - srcRowFromTop);
                int rowOff = bufRow * w;
                int o = r * gw;
                for (int c = 0; c < gw; c++)
                {
                    var px = buf[rowOff + c * scaleDown + half];
                    gray[o + c] = (byte)((px.r * 77 + px.g * 150 + px.b * 29) >> 8);
                }
            }

            var dets = new List<float[]>();
            float minsize = Mathf.Max(20f, gh * 0.18f), maxsize = gh * 1.0f;
            for (float scale = minsize; scale <= maxsize; scale *= 1.1f)
            {
                int si = (int)scale;
                int step = Mathf.Max((int)(0.1f * scale), 1);
                int offset = (int)(scale / 2 + 1);
                for (int r = offset; r <= gh - offset; r += step)
                    for (int c = offset; c <= gw - offset; c += step)
                    {
                        float q = Classify(r, c, si);
                        if (q > 0f) dets.Add(new[] { (float)r, c, scale, q });
                    }
            }

            // temporal smoothing like picojs (last 5 frames)
            memory[memIdx] = dets;
            memIdx = (memIdx + 1) % memory.Length;
            var all = new List<float[]>();
            foreach (var m in memory) all.AddRange(m);

            var clusters = Cluster(all, 0.2f);
            float[] best = null;
            foreach (var cl in clusters)
                if (cl[3] > 50f && (best == null || cl[2] * Mathf.Sqrt(cl[3]) > best[2] * Mathf.Sqrt(best[3]))) best = cl;

            if (best != null)
            {
                HasFace = true;
                Score = best[3];
                FaceSize = best[2] * scaleDown;
                FaceX = best[1] * scaleDown + half;
                FaceY = h - (best[0] * scaleDown + half); // texture space: y up
                LastSeen = Time.unscaledTime;
            }
            else HasFace = false;
        }

        private static List<float[]> Cluster(List<float[]> dets, float iouThr)
        {
            dets.Sort((a, b) => b[3].CompareTo(a[3]));
            var assigned = new bool[dets.Count];
            var clusters = new List<float[]>();
            for (int i = 0; i < dets.Count; i++)
            {
                if (assigned[i]) continue;
                float r = 0, c = 0, s = 0, q = 0; int n = 0;
                for (int j = i; j < dets.Count; j++)
                {
                    if (Iou(dets[i], dets[j]) > iouThr)
                    {
                        assigned[j] = true;
                        r += dets[j][0]; c += dets[j][1]; s += dets[j][2]; q += dets[j][3]; n++;
                    }
                }
                clusters.Add(new[] { r / n, c / n, s / n, q });
            }
            return clusters;
        }

        private static float Iou(float[] a, float[] b)
        {
            float overr = Mathf.Max(0, Mathf.Min(a[0] + a[2] / 2, b[0] + b[2] / 2) - Mathf.Max(a[0] - a[2] / 2, b[0] - b[2] / 2));
            float overc = Mathf.Max(0, Mathf.Min(a[1] + a[2] / 2, b[1] + b[2] / 2) - Mathf.Max(a[1] - a[2] / 2, b[1] - b[2] / 2));
            return overr * overc / (a[2] * a[2] + b[2] * b[2] - overr * overc);
        }
    }
}
