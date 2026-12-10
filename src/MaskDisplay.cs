using UnityEngine;
using UnityEngine.Rendering;

namespace WebcamMasks
{
    /// <summary>
    /// Lives on every robot (PlayerAvatarVisuals). Holds a flat webcam "mask" screen in front of the robot's face.
    /// Shown while that player wears the webcam mask and their frames are arriving.
    /// </summary>
    internal class FaceScreen : MonoBehaviour
    {
        private static Shader shader;
        private static Mesh quadMesh;

        private PlayerAvatarVisuals visuals;
        private Transform anchor;
        private Renderer layerSource;
        private GameObject quad;
        private MeshRenderer quadRenderer;
        private Material material;

        private bool geometryReady;
        private Vector3 center, normal, up, right;
        private float baseSize, nextTry;

        internal bool IsLocalOwner { get; private set; }
        internal bool IsMenuAvatar { get; private set; }

        internal void Init(PlayerAvatarVisuals v)
        {
            visuals = v;
            IsMenuAvatar = v.isMenuAvatar;
            WebcamManager.Screens.Add(this);
        }

        // ---- override: while the webcam mask is on, hide the eyes and every head cosmetic so nothing covers it.
        // Head shape cosmetics (mesh switches) are swapped back to the normal robot head meanwhile.
        private readonly System.Collections.Generic.List<Renderer> hidden = new System.Collections.Generic.List<Renderer>();
        private readonly System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<GameObject, Cosmetic>> reactivated = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<GameObject, Cosmetic>>();
        private bool faceHidden;
        private int hiddenKey;

        private static readonly SemiFunc.CosmeticType[] HeadTypes =
        {
            SemiFunc.CosmeticType.Hat, SemiFunc.CosmeticType.Ears, SemiFunc.CosmeticType.Eyewear,
            SemiFunc.CosmeticType.FaceTop, SemiFunc.CosmeticType.FaceBottom, SemiFunc.CosmeticType.HeadBottom,
            SemiFunc.CosmeticType.HeadTopMesh, SemiFunc.CosmeticType.HeadBottomMesh,
            SemiFunc.CosmeticType.HeadTopOverlay, SemiFunc.CosmeticType.HeadBottomOverlay,
            SemiFunc.CosmeticType.EyeLidLeftMesh, SemiFunc.CosmeticType.EyeLidRightMesh
        };

        // cosmetics hidden even when the owner wants to keep theirs: only what would break the picture
        private static readonly SemiFunc.CosmeticType[] KeepFlatTypes =
        {
            SemiFunc.CosmeticType.EyeLidLeftMesh, SemiFunc.CosmeticType.EyeLidRightMesh
        };
        private static readonly SemiFunc.CosmeticType[] KeepHeadTypes =
        {
            // the face is mapped onto the normal head shape, so custom head shapes swap back to it
            SemiFunc.CosmeticType.HeadTopMesh, SemiFunc.CosmeticType.HeadBottomMesh,
            SemiFunc.CosmeticType.EyeLidLeftMesh, SemiFunc.CosmeticType.EyeLidRightMesh
        };
        private bool hideCosmetics = true;
        private int hideStyle;

        private int EquippedKey()
        {
            int k = 17;
            var pc = visuals ? visuals.playerCosmetics : null;
            if (pc) foreach (var c in pc.cosmeticEquipped) k = k * 31 + (c ? c.GetInstanceID() : 0);
            return (k * 31 + (hideCosmetics ? 1 : 0)) * 31 + hideStyle;
        }

        private void RestoreFace()
        {
            foreach (var r in hidden) if (r) r.forceRenderingOff = false;
            hidden.Clear();
            // only hide the normal head part again if the head-shape cosmetic is still worn
            foreach (var kv in reactivated) if (kv.Key && kv.Value) kv.Key.SetActive(false);
            reactivated.Clear();
        }

        private void SetFaceHidden(bool hide)
        {
            if (!hide)
            {
                if (!faceHidden) return;
                RestoreFace();
                faceHidden = false;
                return;
            }
            int key = EquippedKey();
            if (faceHidden && key == hiddenKey) return; // nothing changed
            RestoreFace();
            hiddenKey = key;

            var eyes = visuals.playerEyes;
            if (eyes)
            {
                if (eyes.eyeLeft) hidden.AddRange(eyes.eyeLeft.GetComponentsInChildren<Renderer>(true));
                if (eyes.eyeRight) hidden.AddRange(eyes.eyeRight.GetComponentsInChildren<Renderer>(true));
            }
            var types = hideCosmetics ? HeadTypes : hideStyle >= 1 ? KeepHeadTypes : KeepFlatTypes;
            var pc = visuals.playerCosmetics;
            if (pc)
            {
                foreach (var c in pc.cosmeticEquipped)
                {
                    if (!c || System.Array.IndexOf(types, c.type) < 0) continue;
                    foreach (var mp in c.meshParents)
                        if (mp) hidden.AddRange(mp.GetComponentsInChildren<Renderer>(true));
                    // head shape swaps: bring back the normal robot head part
                    if (c.cosmeticTypeAsset && c.cosmeticTypeAsset.meshSwitch && c.cosmeticParent != null)
                        foreach (var bm in c.cosmeticParent.baseMeshes)
                            if (bm && !bm.gameObject.activeSelf) { bm.gameObject.SetActive(true); reactivated.Add(new System.Collections.Generic.KeyValuePair<GameObject, Cosmetic>(bm.gameObject, c)); }
                }
            }
            hidden.RemoveAll(r => !r || r == quadRenderer);
            foreach (var r in hidden) r.forceRenderingOff = true;
            faceHidden = true;
        }

        private void OnDisable()
        {
            SetOverlaysVisible(false); texActive = false;
            SetFaceHidden(false);
            if (headActive) StopHeadMode();
        }

        private void OnDestroy()
        {
            SetFaceHidden(false);
            if (headActive) StopHeadMode();
            WebcamManager.Screens.Remove(this);
            if (quad) Destroy(quad);
            if (headScreen) Destroy(headScreen);
            foreach (var o in overlays) { if (o.Go) Destroy(o.Go); if (o.Mesh) Destroy(o.Mesh); }
            if (headMesh) Destroy(headMesh);
            if (material) Destroy(material);
        }

        private int ResolveOwner()
        {
            IsLocalOwner = false;
            if (!visuals) return int.MinValue;
            if (IsMenuAvatar) { IsLocalOwner = true; return WebcamManager.LocalActor; }
            var avatar = visuals.playerAvatar;
            if (!avatar) return int.MinValue;
            if (!SemiFunc.IsMultiplayer() || !avatar.photonView || avatar.photonView.IsMine)
            {
                IsLocalOwner = true;
                return WebcamManager.LocalActor;
            }
            var owner = avatar.photonView.Owner;
            return owner != null ? owner.ActorNumber : int.MinValue;
        }

        private void LateUpdate()
        {
            if (!visuals) return;
            int actor = ResolveOwner();
            var mgr = WebcamManager.Instance;
            Feed feed = (mgr && actor != int.MinValue) ? mgr.GetFeed(actor) : null;
            bool show = feed != null && feed.Display && feed.Fresh;

            if (show && !geometryReady && Time.unscaledTime >= nextTry)
            {
                nextTry = Time.unscaledTime + 0.5f;
                TrySetupGeometry();
            }
            if (!quad) { SetFaceHidden(false); return; }

            bool headVisible = !layerSource || (layerSource.enabled && layerSource.gameObject.activeInHierarchy);
            show &= headVisible && anchor && anchor.gameObject.activeInHierarchy;
            int style = show ? feed.Placement.Mode : 0;
            bool headMode = show && style >= 1;          // screen head or head texture: both may stretch the head
            quadRenderer.enabled = show && !headMode;
            hideCosmetics = !show || feed.Placement.HideCosmetics;
            hideStyle = style;
            SetFaceHidden(show);
            UpdateHeadMode(headMode, feed, style == 1);
            UpdateHeadTexture(show && style == 2, feed);
            if (!show || headMode) return;

            if (material.mainTexture != feed.Display) material.mainTexture = feed.Display;
            int ql = DisplayLayer(layerSource ? layerSource.gameObject.layer : quad.layer);
            if (quad.layer != ql) quad.layer = ql;
            if (Time.unscaledTime >= nextClearance)
            {
                nextClearance = Time.unscaledTime + 1f;
                clearanceTarget = ComputeClearance(feed.Placement);
            }
            clearance = Mathf.MoveTowards(clearance, clearanceTarget, baseSize * 0.5f * Time.unscaledDeltaTime);
            ApplyPlacement(feed.Placement);
        }

        // ================================================================ head texture mode
        // A copy of the real head meshes (head top + jaw) is laid over the head, with new UVs that project the
        // webcam picture from the front. It fades out towards the sides/back, so the face looks painted on.

        private class Overlay
        {
            public MeshRenderer Source;
            public GameObject Go;
            public Mesh Mesh;
            public Vector3[] Pos, Nrm;
        }

        private readonly System.Collections.Generic.List<Overlay> overlays = new System.Collections.Generic.List<Overlay>();
        private bool texActive, texFailed;
        private string texKey;

        private void SetOverlaysVisible(bool on)
        {
            foreach (var o in overlays) if (o.Go) o.Go.SetActive(on);
        }

        private void UpdateHeadTexture(bool on, Feed feed)
        {
            if (!on)
            {
                if (texActive) { SetOverlaysVisible(false); texActive = false; }
                return;
            }
            if (overlays.Count == 0 && !texFailed && !BuildOverlays()) { texFailed = true; return; }
            if (overlays.Count == 0) return;
            if (!texActive) { SetOverlaysVisible(true); texActive = true; texKey = null; }
            if (material.mainTexture != feed.Display) material.mainTexture = feed.Display;
            foreach (var o in overlays)
                if (o.Go && o.Source) { int ol = DisplayLayer(o.Source.gameObject.layer); if (o.Go.layer != ol) o.Go.layer = ol; }
            UpdateOverlayUVs(feed.Placement);
        }

        private bool BuildOverlays()
        {
            var pc = visuals.playerCosmetics;
            if (!pc || pc.cosmeticParents == null || !geometryReady) return false;
            int made = 0;
            foreach (var type in new[] { SemiFunc.CosmeticType.HeadTopMesh, SemiFunc.CosmeticType.HeadBottomMesh })
            {
                var cp = pc.cosmeticParents.Find(x => x.cosmeticType == type);
                if (cp == null || cp.baseMeshes == null) continue;
                foreach (var bm in cp.baseMeshes)
                {
                    if (!bm) continue;
                    foreach (var mr in bm.GetComponentsInChildren<MeshRenderer>(true))
                    {
                        var mf = mr.GetComponent<MeshFilter>();
                        if (!mf || !mf.sharedMesh) continue;
                        if (!ReadMesh(mf.sharedMesh, out var pos, out var nrm, out var tris)) continue;
                        // push the copy slightly outwards so it sits on top of the head surface
                        float eps = mf.sharedMesh.bounds.size.magnitude * 0.006f;
                        var v = new Vector3[pos.Length];
                        for (int i = 0; i < v.Length; i++) v[i] = pos[i] + nrm[i] * eps;
                        var mesh = new Mesh { name = "WebcamHeadTexture" };
                        if (v.Length > 65000) mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
                        mesh.vertices = v;
                        mesh.normals = nrm;
                        mesh.uv = new Vector2[v.Length];
                        mesh.colors = new Color[v.Length];
                        mesh.triangles = tris;
                        mesh.RecalculateBounds();
                        var go = new GameObject("WebcamHeadTexture");
                        go.transform.SetParent(mr.transform, false);
                        go.layer = mr.gameObject.layer;
                        go.AddComponent<MeshFilter>().sharedMesh = mesh;
                        var r = go.AddComponent<MeshRenderer>();
                        r.sharedMaterial = material;
                        r.shadowCastingMode = ShadowCastingMode.Off;
                        r.receiveShadows = false;
                        r.lightProbeUsage = LightProbeUsage.Off;
                        r.reflectionProbeUsage = ReflectionProbeUsage.Off;
                        go.SetActive(false);
                        overlays.Add(new Overlay { Source = mr, Go = go, Mesh = mesh, Pos = pos, Nrm = nrm });
                        made++;
                    }
                }
            }
            Plugin.Log.LogInfo($"Head texture: {made} head mesh(es) copied on {(IsLocalOwner ? "own" : "other")} robot.");
            return made > 0;
        }

        private void UpdateOverlayUVs(Placement p)
        {
            string key = $"{p.Size:0.000}|{p.OffsetX:0.000}|{p.OffsetY:0.000}";
            if (key == texKey) return;
            texKey = key;
            float S = baseSize * Mathf.Max(0.05f, p.Size);
            Vector3 c = center + right * (p.OffsetX * baseSize) + up * (p.OffsetY * baseSize);
            Vector3 fR = right, fU = up, fN = normal;
            // measure on the normal (unstretched) head, so the picture stretches together with a longer head
            bool restretch = headActive && lastStretch != 1f;
            if (restretch) ApplyStretch(1f);
            foreach (var o in overlays)
            {
                if (!o.Go || !o.Source) continue;
                Matrix4x4 m = anchor.worldToLocalMatrix * o.Source.transform.localToWorldMatrix;
                var uv = new Vector2[o.Pos.Length];
                var col = new Color[o.Pos.Length];
                for (int i = 0; i < uv.Length; i++)
                {
                    Vector3 q = m.MultiplyPoint3x4(o.Pos[i]) - c;
                    float u = 0.5f + Vector3.Dot(q, fR) / S;
                    float v = 0.5f + Vector3.Dot(q, fU) / S;
                    float facing = Vector3.Dot(m.MultiplyVector(o.Nrm[i]).normalized, fN);
                    float a = Mathf.Clamp01((facing - 0.1f) / 0.35f);
                    if (u < -0.02f || u > 1.02f || v < -0.02f || v > 1.02f) a = 0f;
                    uv[i] = new Vector2(Mathf.Clamp01(u), Mathf.Clamp01(v));
                    col[i] = new Color(1f, 1f, 1f, a);
                }
                o.Mesh.uv = uv;
                o.Mesh.colors = col;
            }
            if (restretch) ApplyStretch(lastStretch);
        }

        /// <summary>Positions, normals and triangles of a mesh, even when the game made it CPU-unreadable (GPU readback).</summary>
        private static bool ReadMesh(Mesh m, out Vector3[] pos, out Vector3[] nrm, out int[] tris)
        {
            pos = null; nrm = null; tris = null;
            try
            {
                if (m.isReadable)
                {
                    pos = m.vertices; nrm = m.normals; tris = m.triangles;
                }
                else
                {
                    int n = m.vertexCount;
                    pos = ReadAttribute(m, VertexAttribute.Position, n);
                    nrm = m.HasVertexAttribute(VertexAttribute.Normal) ? ReadAttribute(m, VertexAttribute.Normal, n) : null;
                    using (var ib = m.GetIndexBuffer())
                    {
                        var all = new int[ib.count];
                        if (m.indexFormat == IndexFormat.UInt16)
                        {
                            var sh = new ushort[ib.count]; ib.GetData(sh);
                            for (int i = 0; i < sh.Length; i++) all[i] = sh[i];
                        }
                        else ib.GetData(all);
                        var list = new System.Collections.Generic.List<int>();
                        for (int sm = 0; sm < m.subMeshCount; sm++)
                        {
                            var d = m.GetSubMesh(sm);
                            if (d.topology != MeshTopology.Triangles) continue;
                            for (int i = 0; i < d.indexCount; i++) list.Add(all[d.indexStart + i] + d.baseVertex);
                        }
                        tris = list.ToArray();
                    }
                }
                if (pos == null || tris == null || pos.Length == 0 || tris.Length == 0) return false;
                if (nrm == null || nrm.Length != pos.Length) nrm = ComputeNormals(pos, tris);
                return true;
            }
            catch (System.Exception e)
            {
                Plugin.Log.LogWarning($"Head texture: could not read mesh '{m.name}': {e.Message}");
                return false;
            }
        }

        private static Vector3[] ReadAttribute(Mesh m, VertexAttribute attr, int n)
        {
            if (m.GetVertexAttributeFormat(attr) != VertexAttributeFormat.Float32 || m.GetVertexAttributeDimension(attr) < 3)
                throw new System.Exception(attr + " is not float3");
            int stream = m.GetVertexAttributeStream(attr);
            int offset = m.GetVertexAttributeOffset(attr);
            int stride = m.GetVertexBufferStride(stream);
            var raw = new byte[n * stride];
            using (var vb = m.GetVertexBuffer(stream)) vb.GetData(raw);
            var r = new Vector3[n];
            for (int i = 0; i < n; i++)
            {
                int o = i * stride + offset;
                r[i] = new Vector3(System.BitConverter.ToSingle(raw, o), System.BitConverter.ToSingle(raw, o + 4), System.BitConverter.ToSingle(raw, o + 8));
            }
            return r;
        }

        private static Vector3[] ComputeNormals(Vector3[] pos, int[] tris)
        {
            var n = new Vector3[pos.Length];
            for (int i = 0; i + 2 < tris.Length; i += 3)
            {
                var f = Vector3.Cross(pos[tris[i + 1]] - pos[tris[i]], pos[tris[i + 2]] - pos[tris[i]]);
                n[tris[i]] += f; n[tris[i + 1]] += f; n[tris[i + 2]] += f;
            }
            for (int i = 0; i < n.Length; i++) n[i] = n[i].normalized;
            return n;
        }

        // ================================================================ screen head mode
        // The head top gets taller and the webcam picture is wrapped around its front like a curved screen.

        private class StretchPart
        {
            public Transform T;
            public Vector3 OrigScale, OrigPos;
            public int Axis;
            public float PivotUp, MinUp;
        }

        private readonly System.Collections.Generic.List<StretchPart> parts = new System.Collections.Generic.List<StretchPart>();
        private bool headActive;
        private Transform screenParent;
        private Vector3 hN, hU, hR, hAxisC;
        private float hMinUp, hMaxUp, hRadius;
        private GameObject headScreen;
        private MeshRenderer headRenderer;
        private Mesh headMesh;
        private string headMeshKey;

        private float lastStretch = 1f;
        private float headWantSince = -1f;


        private void UpdateHeadMode(bool on, Feed feed, bool screen)
        {
            if (!on)
            {
                if (headActive) StopHeadMode();
                headWantSince = -1f;
                return;
            }
            var p = feed.Placement;
            float s = Mathf.Clamp(p.Stretch, 1f, 2.5f);
            // wait until the robot has settled (Customize animates it in), then measure the normal head
            if (!headActive)
            {
                if (headWantSince < 0f) headWantSince = Time.unscaledTime;
                if (Time.unscaledTime - headWantSince < 1f || !StartHeadMode()) return;
            }
            else if (Mathf.Abs(s - lastStretch) > 0.001f)
            {
                // Head length changed: go back to the normal head and measure again from there
                StopHeadMode();
                if (!StartHeadMode()) return;
            }
            lastStretch = s;
            ApplyStretch(s);
            if (!screen) { if (headRenderer) headRenderer.enabled = false; return; }
            BuildHeadMesh(p, s);
            if (headRenderer)
            {
                headRenderer.enabled = true;
                if (material.mainTexture != feed.Display) material.mainTexture = feed.Display;
                int hl = DisplayLayer(layerSource ? layerSource.gameObject.layer : headScreen.layer);
                if (headScreen.layer != hl) headScreen.layer = hl;
            }
        }

        private bool StartHeadMode()
        {
            var pc = visuals.playerCosmetics;
            if (!pc || pc.cosmeticParents == null || !geometryReady) return false;
            var cp = pc.cosmeticParents.Find(x => x.cosmeticType == SemiFunc.CosmeticType.HeadTopMesh);
            if (cp == null || cp.baseMeshes == null) return false;

            parts.Clear();
            foreach (var bm in cp.baseMeshes)
                if (bm && bm.gameObject.activeInHierarchy) parts.Add(new StretchPart { T = bm, OrigScale = bm.localScale, OrigPos = bm.localPosition });
            if (parts.Count == 0) return false;

            CollectLifted();

            // screen must not live under a part we stretch, or it would be stretched too
            screenParent = anchor;
            bool moved = true;
            while (moved && screenParent)
            {
                moved = false;
                foreach (var pt in parts)
                    if (screenParent == pt.T || screenParent.IsChildOf(pt.T)) { screenParent = pt.T.parent; moved = true; break; }
            }
            if (!screenParent) return false;

            hN = screenParent.InverseTransformDirection(anchor.TransformDirection(normal)).normalized;
            hU = screenParent.InverseTransformDirection(anchor.TransformDirection(up)).normalized;
            hR = screenParent.InverseTransformDirection(anchor.TransformDirection(right)).normalized;

            Vector3 worldUp = anchor.TransformDirection(up).normalized;

            // head size from the unstretched meshes
            bool any = false;
            Vector3 cSum = Vector3.zero; int cN = 0;
            float minN = float.MaxValue, maxN = float.MinValue, minR = float.MaxValue, maxR = float.MinValue;
            hMinUp = float.MaxValue; hMaxUp = float.MinValue;
            foreach (var pt in parts)
            {
                pt.MinUp = float.MaxValue;
                pt.PivotUp = Vector3.Dot(screenParent.InverseTransformPoint(pt.T.position), hU);
                // which local axis of this part points up
                Vector3 lu = Quaternion.Inverse(pt.T.rotation) * worldUp;
                pt.Axis = 0;
                for (int i = 1; i < 3; i++) if (Mathf.Abs(lu[i]) > Mathf.Abs(lu[pt.Axis])) pt.Axis = i;

                foreach (var mf in pt.T.GetComponentsInChildren<MeshFilter>(true))
                {
                    if (!mf.sharedMesh || mf.gameObject == quad) continue;
                    var b = mf.sharedMesh.bounds;
                    Matrix4x4 m = screenParent.worldToLocalMatrix * mf.transform.localToWorldMatrix;
                    for (int i = 0; i < 8; i++)
                    {
                        var c = m.MultiplyPoint3x4(b.center + Vector3.Scale(b.extents, new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1)));
                        float u = Vector3.Dot(c, hU);
                        hMinUp = Mathf.Min(hMinUp, u); hMaxUp = Mathf.Max(hMaxUp, u);
                        pt.MinUp = Mathf.Min(pt.MinUp, u);
                        float n = Vector3.Dot(c, hN), r = Vector3.Dot(c, hR);
                        minN = Mathf.Min(minN, n); maxN = Mathf.Max(maxN, n); minR = Mathf.Min(minR, r); maxR = Mathf.Max(maxR, r);
                        cSum += c; cN++; any = true;
                    }
                }
            }
            if (!any || hMaxUp - hMinUp < 1e-4f) return false;
            Vector3 center = cSum / cN;
            hAxisC = center - hU * Vector3.Dot(center, hU);
            hRadius = 0.25f * ((maxN - minN) + (maxR - minR));

            if (!headScreen)
            {
                headScreen = new GameObject("WebcamHeadScreen");
                headMesh = new Mesh { name = "WebcamHeadScreen" };
                headScreen.AddComponent<MeshFilter>().sharedMesh = headMesh;
                headRenderer = headScreen.AddComponent<MeshRenderer>();
                headRenderer.sharedMaterial = material;
                headRenderer.shadowCastingMode = ShadowCastingMode.Off;
                headRenderer.receiveShadows = false;
                headRenderer.lightProbeUsage = LightProbeUsage.Off;
                headRenderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
            }
            headScreen.transform.SetParent(screenParent, false);
            headScreen.transform.localPosition = Vector3.zero;
            headScreen.transform.localRotation = Quaternion.identity;
            headScreen.transform.localScale = Vector3.one;
            headMeshKey = null;
            headActive = true;
            Plugin.Log.LogInfo($"Screen head on {(IsLocalOwner ? "own" : "other")} robot: {parts.Count} part(s), radius {hRadius:0.000}, height {hMaxUp - hMinUp:0.000}");
            return true;
        }

        // hats sit on top of the head: when the head grows, lift them by the same amount instead of letting them sink in
        private readonly System.Collections.Generic.List<StretchPart> lifted = new System.Collections.Generic.List<StretchPart>();

        private void CollectLifted()
        {
            lifted.Clear();
            var pc = visuals.playerCosmetics;
            if (!pc || pc.cosmeticParents == null) return;
            foreach (var cp in pc.cosmeticParents)
            {
                if (cp == null || cp.cosmeticType != SemiFunc.CosmeticType.Hat || !cp.parent) continue;
                bool underPart = false;
                foreach (var pt in parts) if (pt.T && (cp.parent == pt.T || cp.parent.IsChildOf(pt.T))) underPart = true;
                if (underPart) continue;
                lifted.Add(new StretchPart { T = cp.parent, OrigPos = cp.parent.localPosition });
            }
        }

        private void ApplyStretch(float s)
        {
            float grow = (hMaxUp - hMinUp) * (s - 1f);
            foreach (var lp in lifted)
            {
                if (!lp.T) continue;
                Vector3 w = screenParent.TransformVector(hU * grow);
                lp.T.localPosition = lp.OrigPos + (lp.T.parent ? lp.T.parent.InverseTransformVector(w) : w);
            }
            foreach (var pt in parts)
            {
                if (!pt.T) continue;
                var sc = pt.OrigScale; sc[pt.Axis] *= s;
                pt.T.localScale = sc;
                // keep the bottom of the head top where it was, grow upwards
                float newMin = pt.PivotUp + (pt.MinUp - pt.PivotUp) * s;
                Vector3 shiftWorld = screenParent.TransformVector(hU * (pt.MinUp - newMin));
                pt.T.localPosition = pt.OrigPos + (pt.T.parent ? pt.T.parent.InverseTransformVector(shiftWorld) : shiftWorld);
            }
        }

        private void StopHeadMode()
        {
            foreach (var pt in parts)
                if (pt.T) { pt.T.localScale = pt.OrigScale; pt.T.localPosition = pt.OrigPos; }
            parts.Clear();
            foreach (var lp in lifted) if (lp.T) lp.T.localPosition = lp.OrigPos;
            lifted.Clear();
            if (headRenderer) headRenderer.enabled = false;
            headActive = false;
        }

        private void BuildHeadMesh(Placement p, float s)
        {
            float headH = hMaxUp - hMinUp;
            float top = hMinUp + headH * s;
            float r = hRadius * 1.04f + p.Depth * headH;
            float H = (top - hMinUp) * 0.9f * Mathf.Max(0.1f, p.Size);
            float midY = (hMinUp + top) * 0.5f + p.OffsetY * headH * 0.5f;
            float A = Mathf.Min(H / Mathf.Max(1e-4f, r), 2.6f);
            float uRange = A * r / H;
            float rotOff = p.OffsetX * 0.8f;
            string key = $"{r:0.0000}|{H:0.0000}|{midY:0.0000}|{rotOff:0.000}";
            if (key == headMeshKey) return;
            headMeshKey = key;

            const int cols = 24;
            var v = new Vector3[(cols + 1) * 2];
            var uv = new Vector2[v.Length];
            var tri = new int[cols * 6];
            for (int i = 0; i <= cols; i++)
            {
                float t = i / (float)cols;
                float a = -A / 2 + A * t;
                float ang = a + rotOff;
                Vector3 dir = Mathf.Cos(ang) * hN + Mathf.Sin(ang) * hR;
                Vector3 basePt = hAxisC + dir * r;
                v[i * 2] = basePt + hU * (midY - H / 2);
                v[i * 2 + 1] = basePt + hU * (midY + H / 2);
                float u = 0.5f + (t - 0.5f) * uRange;
                uv[i * 2] = new Vector2(u, 0);
                uv[i * 2 + 1] = new Vector2(u, 1);
            }
            for (int i = 0; i < cols; i++)
            {
                int k = i * 6, b = i * 2;
                tri[k] = b; tri[k + 1] = b + 1; tri[k + 2] = b + 2;
                tri[k + 3] = b + 1; tri[k + 4] = b + 3; tri[k + 5] = b + 2;
            }
            headMesh.Clear();
            headMesh.vertices = v;
            headMesh.uv = uv;
            headMesh.triangles = tri;
            headMesh.RecalculateNormals();
            headMesh.RecalculateBounds();
        }

        // ---- keep the screen in front of whatever head shape / cosmetics the robot has
        private static readonly System.Collections.Generic.Dictionary<Mesh, Vector3[]> vertCache = new System.Collections.Generic.Dictionary<Mesh, Vector3[]>();
        private static readonly Vector3[] cornerBuf = new Vector3[8];
        private float clearance, clearanceTarget, nextClearance;
        private static readonly System.Collections.Generic.HashSet<Mesh> unreadable = new System.Collections.Generic.HashSet<Mesh>();
        private bool loggedClearance;

        private static Vector3[] GetVerts(Mesh m)
        {
            if (vertCache.TryGetValue(m, out var v)) return v;
            if (!m.isReadable) unreadable.Add(m);
            if (m.isReadable)
            {
                try { v = m.vertices; } catch { v = null; }
            }
            if (v == null || v.Length == 0)
            {
                var b = m.bounds;
                v = new Vector3[8];
                for (int i = 0; i < 8; i++)
                    v[i] = b.center + Vector3.Scale(b.extents, new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1));
            }
            vertCache[m] = v;
            return v;
        }

        // Only the head itself (head top shape + head cosmetics). Arms, grabber, body and jaw are ignored:
        // they move in front of the face while grabbing, crouching or talking and made the screen jump.
        private static readonly SemiFunc.CosmeticType[] ClearanceTypes =
        {
            SemiFunc.CosmeticType.HeadTopMesh, SemiFunc.CosmeticType.HeadTopOverlay, SemiFunc.CosmeticType.Hat,
            SemiFunc.CosmeticType.Ears, SemiFunc.CosmeticType.Eyewear, SemiFunc.CosmeticType.FaceTop,
            SemiFunc.CosmeticType.EyeLidLeftMesh, SemiFunc.CosmeticType.EyeLidRightMesh
        };

        private readonly System.Collections.Generic.HashSet<Renderer> headRendererSet = new System.Collections.Generic.HashSet<Renderer>();

        private System.Collections.Generic.IEnumerable<Renderer> HeadRenderers()
        {
            headRendererSet.Clear();
            var pc = visuals.playerCosmetics;
            if (!pc) return headRendererSet;
            if (pc.cosmeticParents != null)
                foreach (var cp in pc.cosmeticParents)
                {
                    if (cp == null || System.Array.IndexOf(ClearanceTypes, cp.cosmeticType) < 0 || cp.baseMeshes == null) continue;
                    foreach (var bm in cp.baseMeshes)
                        if (bm && bm.gameObject.activeInHierarchy)
                            foreach (var r in bm.GetComponentsInChildren<Renderer>(false)) headRendererSet.Add(r);
                }
            foreach (var c in pc.cosmeticEquipped)
            {
                if (!c || System.Array.IndexOf(ClearanceTypes, c.type) < 0) continue;
                foreach (var mp in c.meshParents)
                    if (mp) foreach (var r in mp.GetComponentsInChildren<Renderer>(false)) headRendererSet.Add(r);
            }
            return headRendererSet;
        }

        private float ComputeClearance(Placement p)
        {
            float half = baseSize * Mathf.Max(0.05f, p.Size) * 0.5f;
            Vector3 c0 = center + right * (p.OffsetX * baseSize) + up * (p.OffsetY * baseSize);
            float plane = Vector3.Dot(center, normal) + p.Depth * baseSize;
            // footprint of the visible picture, slightly shrunk
            float rx, ry;
            switch (p.Shape)
            {
                case 0: rx = 0.80f * half * 0.95f; ry = 0.98f * half * 0.95f; break;
                case 1: rx = ry = 0.98f * half * 0.95f; break;
                default: rx = ry = half * 0.93f; break;
            }
            bool ellipse = p.Shape <= 1;
            float maxD = float.MinValue;
            foreach (var r in HeadRenderers())
            {
                if (!r || r == quadRenderer || r.forceRenderingOff || !r.enabled) continue;
                Mesh mesh = null;
                if (r is MeshRenderer) { var mf = r.GetComponent<MeshFilter>(); if (mf) mesh = mf.sharedMesh; }
                else if (r is SkinnedMeshRenderer smr) mesh = smr.sharedMesh;
                if (!mesh) continue;
                var verts = GetVerts(mesh);
                Matrix4x4 m = anchor.worldToLocalMatrix * r.transform.localToWorldMatrix;
                if (unreadable.Contains(mesh))
                {
                    // only a bounding box is known: count it if it overlaps the picture at all
                    float minX = float.MaxValue, maxX = float.MinValue, minY = float.MaxValue, maxY = float.MinValue, maxN = float.MinValue;
                    for (int i = 0; i < verts.Length; i++)
                    {
                        Vector3 v = m.MultiplyPoint3x4(verts[i]);
                        Vector3 d = v - c0;
                        float lx = Vector3.Dot(d, right), ly = Vector3.Dot(d, up);
                        minX = Mathf.Min(minX, lx); maxX = Mathf.Max(maxX, lx); minY = Mathf.Min(minY, ly); maxY = Mathf.Max(maxY, ly);
                        maxN = Mathf.Max(maxN, Vector3.Dot(v, normal));
                    }
                    if (maxX > -rx * 0.5f && minX < rx * 0.5f && maxY > -ry * 0.5f && minY < ry * 0.5f && maxN > maxD) maxD = maxN;
                    continue;
                }
                for (int i = 0; i < verts.Length; i++)
                {
                    Vector3 v = m.MultiplyPoint3x4(verts[i]);
                    Vector3 d = v - c0;
                    float lx = Vector3.Dot(d, right) / rx, ly = Vector3.Dot(d, up) / ry;
                    bool inside = ellipse ? (lx * lx + ly * ly < 1f) : (Mathf.Abs(lx) < 1f && Mathf.Abs(ly) < 1f);
                    if (!inside) continue;
                    float dn = Vector3.Dot(v, normal);
                    if (dn > maxD) maxD = dn;
                }
            }
            if (maxD == float.MinValue) return 0f;
            float need = Mathf.Clamp(maxD + baseSize * 0.03f - plane, 0f, baseSize * 0.8f);
            if (!loggedClearance)
            {
                loggedClearance = true;
                Plugin.Log.LogInfo($"Face screen clearance {(IsMenuAvatar ? "menu" : IsLocalOwner ? "own" : "other")} robot: {need / baseSize:0.00} x size (unreadable meshes so far: {unreadable.Count})");
            }
            return need;
        }

        // Your own robot in first person: put everything we draw on the game's "local body" layer, which your own
        // camera skips. Otherwise the curved screen of Screen head wraps around your camera and fills your view.
        private static int localLayer = -2;
        private int DisplayLayer(int fallback)
        {
            if (!IsLocalOwner || IsMenuAvatar) return fallback;
            if (localLayer == -2) localLayer = LayerMask.NameToLayer("PlayerVisualsLocal");
            return localLayer >= 0 ? localLayer : fallback;
        }

        internal string Describe()
        {
            int actor = ResolveOwner();
            var feed = WebcamManager.Instance ? WebcamManager.Instance.GetFeed(actor) : null;
            string q = quad ? $"quadPos={quad.transform.position} lossy={quad.transform.lossyScale} layer={LayerMask.LayerToName(quad.layer)} active={quad.activeInHierarchy} rend={quadRenderer.enabled} tex={(material.mainTexture ? material.mainTexture.name + material.mainTexture.width : "none")}" : "no quad";
            string eyes = visuals && visuals.playerEyes && visuals.playerEyes.eyeLeft ? $"eyeL={visuals.playerEyes.eyeLeft.position} eyeR={visuals.playerEyes.eyeRight.position}" : "no eyes";
            string cams = "";
            foreach (var c in Camera.allCameras)
                if (quad && (c.cullingMask & (1 << quad.layer)) != 0) cams += c.name + "@" + c.transform.position + " ";
            return $"{(IsMenuAvatar ? "MENU" : "ROBOT")} actor={actor} feed={(feed != null)} fresh={(feed != null && feed.Fresh)} ready={geometryReady} {q} {eyes} normalLocal={normal} upLocal={up} camsSeeing=[{cams}] layerSrc={(layerSource ? layerSource.name + ":" + layerSource.enabled + ":" + layerSource.gameObject.activeInHierarchy : "null")}";
        }

        private void ApplyPlacement(Placement p)
        {
            float size = baseSize * Mathf.Max(0.05f, p.Size);
            Vector3 pos = center
                          + normal * (p.Depth * baseSize + clearance)
                          + right * (p.OffsetX * baseSize)
                          + up * (p.OffsetY * baseSize);
            var t = quad.transform;
            t.localPosition = pos;
            t.localRotation = Quaternion.LookRotation(normal, up);
            t.localScale = new Vector3(size, size, size);
        }

        private static Vector3 Snap(Vector3 v)
        {
            // rigs are usually axis aligned: snap to the nearest local axis when close enough
            int best = 0;
            for (int i = 1; i < 3; i++) if (Mathf.Abs(v[i]) > Mathf.Abs(v[best])) best = i;
            if (Mathf.Abs(v[best]) < 0.85f) return v.normalized;
            var r = Vector3.zero; r[best] = Mathf.Sign(v[best]);
            return r;
        }

        private void TrySetupGeometry()
        {
            var eyes = visuals.playerEyes;
            if (!eyes || !eyes.eyeLeft || !eyes.eyeRight) return;

            anchor = null;
            var pc = visuals.playerCosmetics;
            if (pc && pc.cosmeticParents != null)
            {
                var cp = pc.cosmeticParents.Find(x => x.cosmeticType == SemiFunc.CosmeticType.FaceTop);
                if (cp != null && cp.parent) anchor = cp.parent;
            }
            if (!anchor) anchor = eyes.eyeLeft.parent ? eyes.eyeLeft.parent : visuals.headUpTransform;
            if (!anchor) return;
            Vector3 ls = anchor.lossyScale;
            if (Mathf.Abs(ls.x * ls.y * ls.z) < 1e-9f) return;

            Vector3 eyeL = anchor.InverseTransformPoint(eyes.eyeLeft.position);
            Vector3 eyeR = anchor.InverseTransformPoint(eyes.eyeRight.position);
            Vector3 eyeAxis = eyeR - eyeL;
            float eyeDist = eyeAxis.magnitude;
            if (eyeDist < 1e-5f) return;

            Transform body = visuals.transform;
            Vector3 fwd = Snap(anchor.InverseTransformDirection(body.forward));
            Vector3 upL = anchor.InverseTransformDirection(body.up);
            // make forward perpendicular to the eye line, then up perpendicular to both
            fwd = Vector3.ProjectOnPlane(fwd, eyeAxis.normalized).normalized;
            upL = Vector3.ProjectOnPlane(Vector3.ProjectOnPlane(upL, fwd), eyeAxis.normalized);
            if (upL.sqrMagnitude < 1e-6f) upL = Vector3.Cross(fwd, eyeAxis).normalized;
            upL = Snap(upL.normalized);
            fwd = Snap(fwd);

            normal = fwd;
            up = upL;
            right = Quaternion.LookRotation(normal, up) * Vector3.left;

            // eyeballs: radius estimate from their renderer size, so the screen sits just in front of them
            float eyeRadius = eyeDist * 0.35f;
            var er = eyes.eyeLeft.GetComponentInChildren<Renderer>(true);
            if (er)
            {
                Vector3 ext = er.bounds.extents;
                float worldR = Mathf.Max(ext.x, Mathf.Max(ext.y, ext.z));
                float localR = anchor.InverseTransformVector(new Vector3(worldR, 0, 0)).magnitude;
                if (localR > 1e-5f && localR < eyeDist * 2f) eyeRadius = localR;
                layerSource = er;
            }

            center = (eyeL + eyeR) * 0.5f + normal * (eyeRadius * 1.15f);
            baseSize = eyeDist * 2.2f;

            CreateQuad();
            geometryReady = true;
            Plugin.Log.LogInfo($"Face screen ready on {(IsMenuAvatar ? "menu robot" : "robot")} '{anchor.name}' size {baseSize:0.000} local={IsLocalOwner}");
        }

        private void CreateQuad()
        {
            if (!shader)
            {
                foreach (var n in new[] { "Sprites/Default", "UI/Default", "Unlit/Transparent", "Legacy Shaders/Transparent/Diffuse" })
                {
                    shader = Shader.Find(n);
                    if (shader) { Plugin.Log.LogInfo("Using shader " + n); break; }
                }
            }
            if (!quadMesh)
            {
                quadMesh = new Mesh { name = "WebcamMaskQuad" };
                // front faces +Z; picture reads correctly when looking at it from +Z
                quadMesh.vertices = new[] { new Vector3(-0.5f, -0.5f, 0), new Vector3(0.5f, -0.5f, 0), new Vector3(0.5f, 0.5f, 0), new Vector3(-0.5f, 0.5f, 0) };
                quadMesh.uv = new[] { new Vector2(1, 0), new Vector2(0, 0), new Vector2(0, 1), new Vector2(1, 1) };
                quadMesh.triangles = new[] { 0, 2, 1, 0, 3, 2 };
                quadMesh.normals = new[] { Vector3.forward, Vector3.forward, Vector3.forward, Vector3.forward };
                quadMesh.RecalculateBounds();
                quadMesh.hideFlags = HideFlags.HideAndDontSave;
            }
            if (quad) Destroy(quad);
            quad = new GameObject("WebcamMaskScreen");
            quad.transform.SetParent(anchor, false);
            quad.layer = layerSource ? layerSource.gameObject.layer : anchor.gameObject.layer;
            quad.AddComponent<MeshFilter>().sharedMesh = quadMesh;
            quadRenderer = quad.AddComponent<MeshRenderer>();
            if (!material) material = new Material(shader) { renderQueue = 3990 }; // after every other transparent (overlays, glass), still hidden by walls
            quadRenderer.sharedMaterial = material;
            quadRenderer.shadowCastingMode = ShadowCastingMode.Off;
            quadRenderer.receiveShadows = false;
            quadRenderer.lightProbeUsage = LightProbeUsage.Off;
            quadRenderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
            quadRenderer.enabled = false;
        }
    }
}
