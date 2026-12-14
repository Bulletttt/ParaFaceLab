// FaceLabPhotoPose.cs —— 相机模式原生菜单「冻结实时姿势」开关
// 在 UpdateCharacterBoneDeformations.Update() 重置肩/臂缓存骨骼之前（帧前零 GC 滚动缓冲）捕获生活模式完整骨架姿势，
// 彻底根治进相机模式瞬间肩/臂被游戏默认姿态洗掉导致举手/鸡翅手的问题！
// 在官方相机模式右侧菜单中原生嵌入开关按钮，开启后 100% 还原实时姿势（含外部自定义动作模组），
// 且与 ParaFaceLab 骨骼精修、Ctrl+H 隐藏界面、拍照快门完全兼容！
using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace ParaFaceLab
{
    public static class FaceLabPhotoPose
    {
        private sealed class RollingLiveSnapshot
        {
            public Transform RigRoot;
            public int CachedChildSig;
            public Vector3 RootLocalPos;
            public Quaternion RootLocalRot;
            public Vector3 RootLocalScale = Vector3.one;
            public Vector3 RigRootLocalScale = Vector3.one;
            public bool HasHumanRigScale = false;
            public Vector3 HumanRigScale = Vector3.one;
            public readonly List<Transform> Bones = new List<Transform>(160);
            public readonly List<string> Paths = new List<string>(160);
            public readonly List<string> DeformNames = new List<string>(160);
            public readonly List<Vector3> Pos = new List<Vector3>(160);
            public readonly List<Quaternion> Rot = new List<Quaternion>(160);
        }

        private sealed class CapturedPose
        {
            public Vector3 RootLocalPos;
            public Quaternion RootLocalRot;
            public Vector3 RootLocalScale = Vector3.one;
            public Vector3 RigRootLocalScale = Vector3.one;
            public bool HasHumanRigScale = false;
            public Vector3 HumanRigScale = Vector3.one;
            public readonly Dictionary<string, Vector3> PathPos = new Dictionary<string, Vector3>();
            public readonly Dictionary<string, Quaternion> PathRot = new Dictionary<string, Quaternion>();
        }

        // 零 GC 滚动缓冲：每帧在 UpdateCharacterBoneDeformations.Update 重置骨骼前，记录屏幕上刚刚渲染完的 100% 真实姿势
        private static readonly Dictionary<ulong, RollingLiveSnapshot> RollingLive = new Dictionary<ulong, RollingLiveSnapshot>();
        private static readonly Dictionary<ulong, CapturedPose> LivePoses = new Dictionary<ulong, CapturedPose>();
        private static readonly Dictionary<int, Vector3> SavedVisualOrigScale = new Dictionary<int, Vector3>();
        private static readonly Dictionary<int, Vector3> SavedRigOrigScale = new Dictionary<int, Vector3>();

        private static bool _inPhotoMode = false;
        private static int _freezeMode = 0; // 0 = 关, 1 = 仅身体（放行面部骨骼，保留真实捏脸并兼容表情分离）, 2 = 全身含脸

        private static UIPhotoMode _boundUi = null;
        private static ParaButton _freezeBtn = null;
        private static TMP_Text _freezeLabel = null;
        private static Image _freezeBg = null;
        private static Color _origBtnColor = new Color(0.24f, 0.56f, 0.78f, 1f);
        private static bool _origColorSaved = false;

        private static FieldInfo _fiRigRoot;
        private static bool _fiRigChecked = false;

        public static bool FreezeActive { get { return _freezeMode != 0; } }
        public static int FreezeMode { get { return _freezeMode; } }

        private static Transform GetRigRootTransform(CharacterVisual vis)
        {
            if (vis == null) return null;
            if (!_fiRigChecked)
            {
                _fiRigChecked = true;
                _fiRigRoot = typeof(CharacterVisual).GetField("_rigRoot",
                    BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
            }
            GameObject go = _fiRigRoot != null ? (_fiRigRoot.GetValue(vis) as GameObject) : null;
            return go != null ? go.transform : vis.transform;
        }

        private static void RebuildRollingList(
            Transform cur,
            string prefix,
            Dictionary<Transform, string> trToDeformName,
            RollingLiveSnapshot snap)
        {
            if (cur == null) return;
            if (cur.name.StartsWith("__PFL_Proxy_", StringComparison.Ordinal)) return;

            string path = string.IsNullOrEmpty(prefix) ? cur.name : (prefix + "/" + cur.name);
            string dn = null;
            if (trToDeformName != null) trToDeformName.TryGetValue(cur, out dn);

            snap.Bones.Add(cur);
            snap.Paths.Add(path);
            snap.DeformNames.Add(dn);
            snap.Pos.Add(cur.localPosition);
            snap.Rot.Add(cur.localRotation);

            int cnt = cur.childCount;
            for (int i = 0; i < cnt; i++)
                RebuildRollingList(cur.GetChild(i), path, trToDeformName, snap);
        }

        // 在 UpdateCharacterBoneDeformations.Update() 重置肩/臂等缓存骨骼之前调用：
        // 零分配刷新屏幕上刚刚渲染完的真实生活模式姿势（含 ParaLove / ParaClips / 所有动画）
        public static void SnapshotLiveBeforeBoneReset()
        {
            if (_inPhotoMode || !FaceLabPlugin.OfficialModEnabled) return;

            CharacterManager cm = CharacterManager.Instance;
            if (cm == null || cm.LoadedCharacterVisuals == null || cm.LoadedCharacterVisuals.Count == 0) return;

            foreach (var kv in cm.LoadedCharacterVisuals)
            {
                CharacterVisual vis = kv.Value;
                if (vis == null || !vis.gameObject.activeInHierarchy) continue;

                Transform rigRoot = GetRigRootTransform(vis);
                if (rigRoot == null) continue;

                RollingLiveSnapshot snap;
                if (!RollingLive.TryGetValue(kv.Key, out snap) || snap == null)
                {
                    snap = new RollingLiveSnapshot();
                    RollingLive[kv.Key] = snap;
                }

                int childSig = rigRoot.childCount;
                if (snap.RigRoot != rigRoot || snap.Bones.Count == 0 || snap.CachedChildSig != childSig)
                {
                    snap.RigRoot = rigRoot;
                    snap.CachedChildSig = childSig;
                    snap.Bones.Clear();
                    snap.Paths.Clear();
                    snap.DeformNames.Clear();
                    snap.Pos.Clear();
                    snap.Rot.Clear();

                    Dictionary<Transform, string> trToDeformName = null;
                    if (vis.BoneTransformByName != null && vis.BoneTransformByName.Count > 0)
                    {
                        trToDeformName = new Dictionary<Transform, string>(vis.BoneTransformByName.Count);
                        foreach (var bkv in vis.BoneTransformByName)
                        {
                            if (bkv.Value != null && bkv.Value.Transform != null)
                                trToDeformName[bkv.Value.Transform] = bkv.Key;
                        }
                    }

                    RebuildRollingList(rigRoot, "", trToDeformName, snap);
                }

                snap.RootLocalPos = vis.transform.localPosition;
                snap.RootLocalRot = vis.transform.localRotation;
                snap.RootLocalScale = vis.transform.localScale;
                snap.RigRootLocalScale = rigRoot.localScale;
                snap.HasHumanRigScale = false;

                int visId = vis.GetInstanceID();
                if (vis.BoneTransformByName != null)
                {
                    BoneTransform hr;
                    if (vis.BoneTransformByName.TryGetValue("HumanRig", out hr) && hr != null && hr.Transform != null)
                    {
                        snap.HumanRigScale = FaceLabRuntime.GetPureBoneScale(visId, "HumanRig", hr.Transform);
                        snap.HasHumanRigScale = true;
                    }
                }

                int n = snap.Bones.Count;
                for (int i = 0; i < n; i++)
                {
                    Transform t = snap.Bones[i];
                    if (t == null) continue;
                    string dn = snap.DeformNames[i];
                    if (dn != null)
                    {
                        Vector3 p;
                        Quaternion r;
                        FaceLabRuntime.GetPureBonePosRot(visId, dn, t, out p, out r);
                        snap.Pos[i] = p;
                        snap.Rot[i] = r;
                    }
                    else
                    {
                        snap.Pos[i] = t.localPosition;
                        snap.Rot[i] = t.localRotation;
                    }
                }
            }
        }

        public static void LockLivePosesForPhotoMode()
        {
            LivePoses.Clear();
            _freezeMode = 0;
            _inPhotoMode = true;

            // 如果之前还没跑过滚动快照，先兜底拍一次
            if (RollingLive.Count == 0)
            {
                _inPhotoMode = false;
                SnapshotLiveBeforeBoneReset();
                _inPhotoMode = true;
            }

            foreach (var kv in RollingLive)
            {
                RollingLiveSnapshot src = kv.Value;
                if (src == null || src.Paths.Count == 0) continue;

                var pose = new CapturedPose
                {
                    RootLocalPos = src.RootLocalPos,
                    RootLocalRot = src.RootLocalRot,
                    RootLocalScale = src.RootLocalScale,
                    RigRootLocalScale = src.RigRootLocalScale,
                    HasHumanRigScale = src.HasHumanRigScale,
                    HumanRigScale = src.HumanRigScale
                };

                int n = src.Paths.Count;
                for (int i = 0; i < n; i++)
                {
                    pose.PathPos[src.Paths[i]] = src.Pos[i];
                    pose.PathRot[src.Paths[i]] = src.Rot[i];
                }
                LivePoses[kv.Key] = pose;
            }
        }

        private static void RestorePhotoVisualScales()
        {
            if (SavedVisualOrigScale.Count == 0 && SavedRigOrigScale.Count == 0) return;
            try
            {
                CharacterManager cm = CharacterManager.Instance;
                if (cm != null && cm.PhotoModeDuplicatedCharacterVisuals != null)
                {
                    foreach (var kv in cm.PhotoModeDuplicatedCharacterVisuals)
                    {
                        CharacterVisual vis = kv.Value;
                        if (vis == null) continue;
                        int vid = vis.GetInstanceID();
                        Vector3 origVisScale;
                        if (SavedVisualOrigScale.TryGetValue(vid, out origVisScale))
                            vis.transform.localScale = origVisScale;
                        Transform rr = GetRigRootTransform(vis);
                        Vector3 origRigScale;
                        if (rr != null && SavedRigOrigScale.TryGetValue(vid, out origRigScale))
                            rr.localScale = origRigScale;
                    }
                }
            }
            catch { }
            SavedVisualOrigScale.Clear();
            SavedRigOrigScale.Clear();
        }

        public static void ClearOnExitPhotoMode()
        {
            RestorePhotoVisualScales();
            _freezeMode = 0;
            _inPhotoMode = false;
            LivePoses.Clear();
            RefreshButtonVisual();
        }

        private static bool IsFacialBoneForBodyOnly(string boneName)
        {
            if (string.IsNullOrEmpty(boneName)) return false;
            return string.Equals(boneName, "FaceMaster", StringComparison.OrdinalIgnoreCase)
                || string.Equals(boneName, "Jaw", StringComparison.OrdinalIgnoreCase)
                || string.Equals(boneName, "JawDeformation", StringComparison.OrdinalIgnoreCase)
                || string.Equals(boneName, "Ear.L", StringComparison.OrdinalIgnoreCase)
                || string.Equals(boneName, "Ear.R", StringComparison.OrdinalIgnoreCase)
                || string.Equals(boneName, "Hair", StringComparison.OrdinalIgnoreCase);
        }

        private static void ApplyHierarchyRecursive(Transform cur, string prefix, CapturedPose pose, bool bodyOnly)
        {
            if (cur == null) return;
            if (cur.name.StartsWith("__PFL_Proxy_", StringComparison.Ordinal)) return;
            if (bodyOnly && IsFacialBoneForBodyOnly(cur.name)) return;

            string path = string.IsNullOrEmpty(prefix) ? cur.name : (prefix + "/" + cur.name);
            Vector3 p;
            if (pose.PathPos.TryGetValue(path, out p))
                cur.localPosition = p;
            Quaternion r;
            if (pose.PathRot.TryGetValue(path, out r))
                cur.localRotation = r;

            int cnt = cur.childCount;
            for (int i = 0; i < cnt; i++)
                ApplyHierarchyRecursive(cur.GetChild(i), path, pose, bodyOnly);
        }

        public static void ApplyFrozenPosesIfActive()
        {
            if (_freezeMode == 0 || !FaceLabPlugin.OfficialModEnabled || LivePoses.Count == 0) return;
            bool bodyOnly = (_freezeMode == 1);

            CharacterManager cm = CharacterManager.Instance;
            if (cm == null || cm.PhotoModeDuplicatedCharacterVisuals == null || cm.PhotoModeDuplicatedCharacterVisuals.Count == 0)
                return;

            foreach (var kv in cm.PhotoModeDuplicatedCharacterVisuals)
            {
                CharacterVisual vis = kv.Value;
                if (vis == null) continue;

                ulong guid = kv.Key != 0UL ? kv.Key : vis.CharacterGUID;
                CapturedPose pose;
                if (!LivePoses.TryGetValue(guid, out pose) || pose == null) continue;

                int vid = vis.GetInstanceID();
                if (!SavedVisualOrigScale.ContainsKey(vid))
                    SavedVisualOrigScale[vid] = vis.transform.localScale;

                vis.transform.localPosition = pose.RootLocalPos;
                vis.transform.localRotation = pose.RootLocalRot;
                vis.transform.localScale = pose.RootLocalScale;

                Transform rr = GetRigRootTransform(vis);
                if (rr != null)
                {
                    if (!SavedRigOrigScale.ContainsKey(vid))
                        SavedRigOrigScale[vid] = rr.localScale;
                    rr.localScale = pose.RigRootLocalScale;
                    ApplyHierarchyRecursive(rr, "", pose, bodyOnly);
                }

                // 同步对齐身高（兼容会改动 HumanRig.localScale 的外部自定义动画模组）
                if (pose.HasHumanRigScale && vis.BoneTransformByName != null)
                {
                    BoneTransform hr;
                    if (vis.BoneTransformByName.TryGetValue("HumanRig", out hr) && hr != null && hr.Transform != null)
                        hr.Transform.localScale = pose.HumanRigScale;
                }
            }
        }

        public static void EnsureNativePhotoModeButton(UIPhotoMode ui)
        {
            if (ui == null || !FaceLabPlugin.OfficialModEnabled) return;

            if (_freezeBtn != null && _boundUi == ui)
            {
                if (!_freezeBtn.gameObject.activeSelf)
                    _freezeBtn.gameObject.SetActive(true);
                RefreshButtonVisual();
                return;
            }

            try
            {
                ParaButton takeBtn = FindTakePhotoButton(ui);
                if (takeBtn == null || takeBtn.transform.parent == null)
                {
                    Debug.LogWarning("[ParaFaceLab] Could not find TakePhoto ParaButton in UIPhotoMode.");
                    return;
                }

                GameObject clone = UnityEngine.Object.Instantiate(takeBtn.gameObject, takeBtn.transform.parent);
                clone.name = "PFL_FreezeLivePoseButton";

                LayoutGroup lg = takeBtn.transform.parent.GetComponent<LayoutGroup>();
                if (lg != null)
                {
                    clone.transform.SetSiblingIndex(takeBtn.transform.GetSiblingIndex());
                }
                else
                {
                    clone.transform.SetAsLastSibling();
                    RectTransform srcRt = takeBtn.GetComponent<RectTransform>();
                    RectTransform dstRt = clone.GetComponent<RectTransform>();
                    if (srcRt != null && dstRt != null)
                    {
                        float h = srcRt.rect.height > 10f ? srcRt.rect.height : 44f;
                        // 挂在蓝色面板底边下方并留出约 16px 呼吸间距，既不遮挡「景深」展开的参数，也不贴面板底边，且随 Ctrl+H 与拍照自动隐藏
                        dstRt.anchoredPosition = new Vector2(srcRt.anchoredPosition.x, srcRt.anchoredPosition.y - h - 56f);
                    }
                }

                MonoBehaviour[] comps = clone.GetComponentsInChildren<MonoBehaviour>(true);
                for (int i = 0; i < comps.Length; i++)
                {
                    MonoBehaviour c = comps[i];
                    if (c == null) continue;
                    string tn = c.GetType().Name;
                    if (tn.IndexOf("Translat", StringComparison.OrdinalIgnoreCase) >= 0
                        || tn.IndexOf("Localiz", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        UnityEngine.Object.Destroy(c);
                    }
                }

                ParaButton btn = clone.GetComponent<ParaButton>();
                if (btn == null)
                {
                    UnityEngine.Object.Destroy(clone);
                    return;
                }

                btn.ButtonClick = new UnityEvent();
                btn.ButtonClick.AddListener(ToggleFreezePose);

                _boundUi = ui;
                _freezeBtn = btn;
                _freezeLabel = clone.GetComponentInChildren<TMP_Text>(true);
                _freezeBg = clone.GetComponent<Image>();
                if (_freezeBg == null) _freezeBg = clone.GetComponentInChildren<Image>(true);
                if (_freezeBg != null)
                {
                    _origBtnColor = _freezeBg.color;
                    _origColorSaved = true;
                }

                clone.SetActive(true);
                RefreshButtonVisual();
                Debug.Log("[ParaFaceLab] PhotoMode freeze button attached above '" + takeBtn.name + "' (layoutGroup=" + (lg != null) + ", capturedPoses=" + LivePoses.Count + ")");
            }
            catch (Exception e)
            {
                Debug.LogWarning("[ParaFaceLab] EnsureNativePhotoModeButton failed: " + e.Message);
            }
        }

        private static ParaButton FindTakePhotoButton(UIPhotoMode ui)
        {
            ParaButton[] btns = ui.GetComponentsInChildren<ParaButton>(true);
            if (btns == null || btns.Length == 0) return null;

            for (int i = 0; i < btns.Length; i++)
            {
                ParaButton b = btns[i];
                if (b == null || b.name == "PFL_FreezeLivePoseButton" || b.ButtonClick == null) continue;
                int cnt = b.ButtonClick.GetPersistentEventCount();
                for (int k = 0; k < cnt; k++)
                {
                    string m = b.ButtonClick.GetPersistentMethodName(k);
                    if (string.Equals(m, "TakePhoto", StringComparison.Ordinal))
                        return b;
                }
            }

            ParaButton best = null;
            float bestW = 0f;
            for (int i = 0; i < btns.Length; i++)
            {
                ParaButton b = btns[i];
                if (b == null || b.name == "PFL_FreezeLivePoseButton") continue;
                RectTransform rt = b.GetComponent<RectTransform>();
                if (rt != null && rt.rect.width > bestW)
                {
                    bestW = rt.rect.width;
                    best = b;
                }
            }
            return best;
        }

        private static void ToggleFreezePose()
        {
            if (LivePoses.Count == 0)
                LockLivePosesForPhotoMode();
            if (LivePoses.Count == 0)
            {
                _freezeMode = 0;
            }
            else
            {
                _freezeMode = (_freezeMode + 1) % 3; // 0(关) -> 1(仅身体) -> 2(全身含脸) -> 0(关)
            }
            if (_freezeMode == 0)
                RestorePhotoVisualScales();
            RefreshButtonVisual();
        }

        public static void RefreshButtonVisual()
        {
            if (_freezeLabel != null)
            {
                if (_freezeMode == 1)
                    _freezeLabel.text = FaceLabI18n.T("photo_freeze_body");
                else if (_freezeMode == 2)
                    _freezeLabel.text = FaceLabI18n.T("photo_freeze_on");
                else
                    _freezeLabel.text = FaceLabI18n.T("photo_freeze_off");
            }
            if (_freezeBg != null && _origColorSaved)
            {
                if (_freezeMode == 1)
                    _freezeBg.color = new Color(0.22f, 0.72f, 0.56f, 1f);
                else if (_freezeMode == 2)
                    _freezeBg.color = new Color(0.20f, 0.58f, 0.78f, 1f);
                else
                    _freezeBg.color = new Color(_origBtnColor.r * 0.62f, _origBtnColor.g * 0.66f, _origBtnColor.b * 0.74f, 0.92f);
            }
        }
    }

    // 在游戏每帧重置肩/臂缓存骨骼之前，无痕记录屏幕当前渲染的完整实时姿势
    [HarmonyPatch(typeof(UpdateCharacterBoneDeformations), "Update")]
    internal static class FaceLabPreBoneResetSnapshotPatch
    {
        private static void Prefix()
        {
            try { FaceLabPhotoPose.SnapshotLiveBeforeBoneReset(); }
            catch { }
        }
    }

    [HarmonyPatch(typeof(UIPhotoMode), "Init")]
    internal static class FaceLabPhotoModeInitPatch
    {
        private static void Prefix()
        {
            try
            {
                if (!FaceLabPlugin.OfficialModEnabled) return;
                FaceLabPhotoPose.LockLivePosesForPhotoMode();
            }
            catch { }
        }

        private static void Postfix(UIPhotoMode __instance)
        {
            try
            {
                if (!FaceLabPlugin.OfficialModEnabled) return;
                FaceLabPhotoPose.EnsureNativePhotoModeButton(__instance);
            }
            catch { }
        }
    }

    [HarmonyPatch(typeof(UIPhotoMode), "ExitPhotoMode")]
    internal static class FaceLabPhotoModeExitPatch
    {
        private static void Prefix()
        {
            try { FaceLabPhotoPose.ClearOnExitPhotoMode(); }
            catch { }
        }
    }

    [HarmonyPatch(typeof(UIPhotoMode), "Update")]
    internal static class FaceLabPhotoModeUpdatePatch
    {
        private static void Postfix(UIPhotoMode __instance)
        {
            try
            {
                if (!FaceLabPlugin.OfficialModEnabled || __instance == null || !__instance.PhotoModeActive) return;
                FaceLabPhotoPose.EnsureNativePhotoModeButton(__instance);
            }
            catch { }
        }
    }
}
