using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEditorInternal;
using UnityEngine;

/// <summary>
/// Turns the hand-made Bundler (the root-level "Bundler" GameObject in World.unity: the tray
/// sprite off Bundler.png with seven empty lane children along its bottom) into the bundling
/// building and wires it into the World scene.
///   Tools/Bundler Kit/1 — Upgrade Prefab   (idempotent: the first run saves the scene object as
///        Assets/Prefabs/Buildings/Bundler.prefab (connected, so the usual preview removal finds
///        it), then every run adds what's missing — the Bundler script (ghost-disabled, 2.5×1
///        footprint, ore 6, no rotate / multi-drag), a nested Physic box, the Intake hopper at the
///        top middle, the lanes list in SIBLING order (the authored children, renamed Lane 1..7,
///        any missing ones created on the standard spread) and the three STAGE visuals under each
///        lane, all inactive until the script shows them: Raw — a loose heap of small ore-chip
///        pips at the TOP of the lane (one per chip held; the ore glow material); Dense — the same
///        pips packed into a tight nugget at the lane's CENTRE (the hotter glow); Bundle — the
///        finished bundle at the lane's END: the Tiny Store's exact look (its sprite renderer
///        copied: sprite, glow material, sorting) plus its four ember motes, at FULL size.
///        Existing stages are left as authored — move/restyle them on the prefab freely.)
///   Tools/Bundler Kit/2 — Wire Into World Scene   (palette slot after the Chip Charger in the
///        Utility row + defaultBuildings; removes the root-level preview instance)
/// Run from the menu, or from the shell in ONE call against the open editor (eval_file calling
/// BuildAll — or set the SessionState flag below and refresh: the kit runs itself after the reload).
/// Headless: Unity -batchmode -quit -projectPath . -executeMethod BundlerKitBuilder.BuildAll
/// </summary>
public static class BundlerKitBuilder
{
    public const string PrefabPath = "Assets/Prefabs/Buildings/Bundler.prefab";
    const string ArtPath = "Assets/Bundler.png";
    const string TinyStorePath = "Assets/Prefabs/Misc/Rand/TinyStore.prefab";
    const string TinyStoreSpritePath = "Assets/Sprites/TinyEmberStore.png";
    const string AfterPrefabPath = "Assets/Prefabs/Buildings/Chip Charger.prefab";
    const string FallbackAfterPath = "Assets/Prefabs/Buildings/Chip Factory.prefab";
    const string SceneObjectName = "Bundler";
    const string Tag = "BundlerKit";
    /// <summary>SessionState flag: set it (same editor session) and refresh — the kit runs after the reload.</summary>
    public const string PendingKey = "BundlerKit.runOnLoad";

    const string ChipArtPath = "Assets/Resources/OreChips.png";          // slices 0..3 = the small chips
    const string RawMatPath = "Assets/Resources/Glow/Glow Bright.mat";   // the ore glow (hue = the era global)
    const string DenseMatPath = "Assets/Resources/Glow/Glow Super.mat";  // packed chip burns hotter

    const int LaneCount = 7;
    const float BundleScale = 1f;            // the Tiny Store at its real size: 5 px in the 6 px scallop
    const float OldBundleScale = 0.3f;       // the first kit's size (1.5 px — all but invisible): migrated
    const float PipScale = 0.7f;             // a small chip's ~3 px of rock, fifteen to a 9 px lane
    const float RawY = 0.63f;                // lane-local: the heap's centre, top of the lane
    const float DenseY = 0.315f;             // lane-local: the nugget, halfway down to the end
    const int OreCost = 6;                   // 10 cells; the Refiner/Chip Factory pay 5
    static readonly Vector2 Size = new Vector2(2.5f, 1f);        // 80×32 @ 32 ppu
    static readonly Vector2 BodyBox = new Vector2(2.4f, 0.9f);
    static readonly Vector3 IntakePos = new Vector3(0f, 0.45f, 0f);   // the notch at the top middle
    static readonly float[] LaneX = { 0f, -0.35f, 0.35f, -0.675f, 0.675f, -1.025f, 1.025f };   // the authored spread, centre first
    const float LaneY = -0.4f;

    public static void BuildAll()
    {
        UpgradePrefab();
        WireScene();
    }

    [InitializeOnLoadMethod]
    static void RunIfPending()
    {
        if (!SessionState.GetBool(PendingKey, false)) return;
        SessionState.SetBool(PendingKey, false);
        EditorApplication.update += RunOnce;
    }

    static void RunOnce()
    {
        if (EditorApplication.isCompiling || EditorApplication.isUpdating) return;
        EditorApplication.update -= RunOnce;
        if (Application.isPlaying) { Debug.LogWarning($"[{Tag}] Pending run skipped — in play mode."); return; }
        Debug.Log($"[{Tag}] Pending run (SessionState) — BuildAll.");
        BuildAll();
    }

    [MenuItem("Tools/Bundler Kit/1 — Upgrade Prefab")]
    public static void UpgradePrefab()
    {
        if (Application.isPlaying) { Debug.LogWarning($"[{Tag}] Stop play mode first."); return; }
        if (!EnsurePrefab()) return;

        var frames = ChipTransportKitUtil.LoadFrames(ArtPath);
        var sprite = frames.Length > 0 ? frames[0] : AssetDatabase.LoadAssetAtPath<Sprite>(ArtPath);
        if (sprite == null) { Debug.LogError($"[{Tag}] No sprite at {ArtPath}."); return; }
        var donor = AssetDatabase.LoadAssetAtPath<GameObject>(ChipTransportKitUtil.DonorPath);
        var donorSR = donor != null ? donor.GetComponent<SpriteRenderer>() : null;
        var tiny = AssetDatabase.LoadAssetAtPath<GameObject>(TinyStorePath);
        if (tiny == null) Debug.LogWarning($"[{Tag}] No Tiny Store at {TinyStorePath} — bundle visuals fall back to the bare sprite.");

        var root = PrefabUtility.LoadPrefabContents(PrefabPath);
        try
        {
            var log = new List<string>();
            root.name = "Bundler";
            root.transform.position = Vector3.zero;
            root.transform.rotation = Quaternion.identity;
            if (donor != null) root.layer = donor.layer;

            var sr = root.GetComponent<SpriteRenderer>();
            if (sr == null) { sr = root.AddComponent<SpriteRenderer>(); log.Add("SpriteRenderer added"); }
            sr.sprite = sprite;
            sr.drawMode = SpriteDrawMode.Simple;
            if (donorSR != null)
            {
                sr.sortingLayerID = donorSR.sortingLayerID;
                sr.sortingOrder = donorSR.sortingOrder;
            }
            // material stays what the object was authored with (the regular sprite material)

            var lanes = CollectLanes(root, log);
            var intake = EnsureChild(root.transform, "Intake", IntakePos, log);
            var life = EnsurePhysic(root, log);
            var bundles = new GameObject[lanes.Count];
            for (int i = 0; i < lanes.Count; i++) bundles[i] = EnsureBundle(root, lanes[i], tiny, sr, log);

            var existingBundler = root.GetComponent<Bundler>();
            int pips = existingBundler != null ? Mathf.Max(1, existingBundler.chipsPerBundle) : 15;
            var chipSprites = ChipTransportKitUtil.LoadFrames(ChipArtPath);
            var rawMat = AssetDatabase.LoadAssetAtPath<Material>(RawMatPath);
            var denseMat = AssetDatabase.LoadAssetAtPath<Material>(DenseMatPath);
            if (chipSprites.Length < 4) Debug.LogWarning($"[{Tag}] No small-chip slices at {ChipArtPath} — the lane pips will be blank.");
            bool stagesAdded = false;
            var raws = new GameObject[lanes.Count];
            var denses = new GameObject[lanes.Count];
            for (int i = 0; i < lanes.Count; i++)
            {
                raws[i] = EnsureStage(root, lanes[i], "Raw", new Vector3(0f, RawY, 0f), pips, false, i, chipSprites, rawMat, sr, log, ref stagesAdded);
                denses[i] = EnsureStage(root, lanes[i], "Dense", new Vector3(0f, DenseY, 0f), pips, true, i, chipSprites, denseMat, sr, log, ref stagesAdded);
            }

            var bundler = root.GetComponent<Bundler>();
            if (bundler == null)
            {
                bundler = root.AddComponent<Bundler>();
                bundler.enabled = false;             // ghost-disabled: the intended unbuilt state
                bundler.size = Size;
                bundler.maxHealth = 12f;
                bundler.builtBlasts = 2;
                bundler.oreRequired = OreCost;
                bundler.canOpen = false;             // nothing to open: the lanes tell the story
                bundler.rotatable = false;           // the hopper is the top; belts come down into it
                bundler.multiDrag = false;
                bundler.noBody = false;
                log.Add("Bundler script added (ghost-disabled, 2.5×1)");
            }
            if (stagesAdded && bundler.daysPerBundle == 3)
            {
                bundler.daysPerBundle = 2;           // top → centre → end: two feeds (the staged model)
                log.Add("daysPerBundle 3 → 2");
            }
            bundler.sr = sr;
            bundler.icon = sprite;
            bundler.physic = life;

            var so = new SerializedObject(bundler);
            so.FindProperty("intake").objectReferenceValue = intake;
            var lanesProp = so.FindProperty("lanes");
            lanesProp.arraySize = lanes.Count;
            for (int i = 0; i < lanes.Count; i++) lanesProp.GetArrayElementAtIndex(i).objectReferenceValue = lanes[i];
            SetArray(so, "raws", raws);
            SetArray(so, "denses", denses);
            var bundlesProp = so.FindProperty("bundles");
            bundlesProp.arraySize = bundles.Length;
            for (int i = 0; i < bundles.Length; i++) bundlesProp.GetArrayElementAtIndex(i).objectReferenceValue = bundles[i];
            so.ApplyModifiedPropertiesWithoutUndo();
            ChipTransportKitUtil.StampIcon(bundler, Vector3.zero, 0.75f);   // the yellow / no-energy sign, mid-tray

            PrefabUtility.SaveAsPrefabAsset(root, PrefabPath);
            AssetDatabase.SaveAssets();
            Debug.Log($"[{Tag}] {PrefabPath} upgraded: {lanes.Count} lanes; "
                      + (log.Count > 0 ? string.Join(", ", log) : "already complete — refs refreshed"));
        }
        finally
        {
            PrefabUtility.UnloadPrefabContents(root);
        }
    }

    /// <summary>The prefab exists afterwards: already there, or saved from the hand-made scene
    /// object (connected — the scene copy becomes an instance, which WireScene removes as the
    /// usual root-level preview), or, with neither, built bare from the art.</summary>
    static bool EnsurePrefab()
    {
        if (AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath) != null) return true;

        var scene = ChipTransportKitUtil.OpenWorld(out bool wasOpen);
        GameObject src = null;
        foreach (var go in scene.GetRootGameObjects())
        {
            if (go == null || go.name != SceneObjectName) continue;
            if (PrefabUtility.IsPartOfAnyPrefab(go)) continue;   // a placed instance of something else
            src = go;
            break;
        }
        bool dirty = false;
        if (src != null)
        {
            var saved = PrefabUtility.SaveAsPrefabAssetAndConnect(src, PrefabPath, InteractionMode.AutomatedAction);
            if (saved == null) { Debug.LogError($"[{Tag}] Could not save the scene '{SceneObjectName}' as {PrefabPath}."); ChipTransportKitUtil.CloseWorld(scene, wasOpen, false, Tag); return false; }
            dirty = true;
            Debug.Log($"[{Tag}] Scene '{SceneObjectName}' saved as {PrefabPath} (connected).");
        }
        ChipTransportKitUtil.CloseWorld(scene, wasOpen, dirty, Tag);
        if (src != null) return true;

        var art = AssetDatabase.LoadAssetAtPath<Sprite>(ArtPath);
        var bare = new GameObject("Bundler");
        try
        {
            var sr = bare.AddComponent<SpriteRenderer>();
            sr.sprite = art;
            PrefabUtility.SaveAsPrefabAsset(bare, PrefabPath);
            Debug.Log($"[{Tag}] No scene '{SceneObjectName}' — built {PrefabPath} bare from {ArtPath}.");
        }
        finally
        {
            Object.DestroyImmediate(bare);
        }
        return AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath) != null;
    }

    /// <summary>The lanes in SIBLING order (= fill order, Lane 1 first): the authored empty
    /// children (anything that is a bare transform, or already a "Lane n"), renamed, topped up
    /// to seven on the standard spread if any are missing.</summary>
    static List<Transform> CollectLanes(GameObject root, List<string> log)
    {
        var lanes = new List<Transform>();
        foreach (Transform c in root.transform)
        {
            if (c.name == "Intake" || c.name.StartsWith("Physic") || c.name == "EnergyStatus") continue;
            bool bare = c.GetComponents<Component>().Length == 1;   // just the Transform
            if (!bare && !c.name.StartsWith("Lane ")) continue;
            lanes.Add(c);
        }
        int made = 0;
        while (lanes.Count < LaneCount)
        {
            int i = lanes.Count;
            var lane = new GameObject("Lane").transform;
            lane.SetParent(root.transform, false);
            lane.localPosition = new Vector3(LaneX[Mathf.Min(i, LaneX.Length - 1)], LaneY, 0f);
            lanes.Add(lane);
            made++;
        }
        if (made > 0) log.Add($"{made} lane(s) created");
        int renamed = 0;
        for (int i = 0; i < lanes.Count; i++)
        {
            string name = $"Lane {i + 1}";
            if (lanes[i].name == name) continue;
            lanes[i].name = name;
            renamed++;
        }
        if (renamed > 0) log.Add($"{renamed} lane(s) renamed Lane 1..{lanes.Count}");
        return lanes;
    }

    static Transform EnsureChild(Transform parent, string name, Vector3 localPos, List<string> log)
    {
        var t = parent.Find(name);
        if (t != null) return t;
        t = new GameObject(name).transform;
        t.SetParent(parent, false);
        t.localPosition = localPos;
        log.Add($"{name} added");
        return t;
    }

    /// <summary>A nested Physic body boxed to the tray (Building.Start memorises the authored dims).</summary>
    static LifeScript EnsurePhysic(GameObject root, List<string> log)
    {
        var life = root.GetComponentInChildren<LifeScript>(true);
        if (life == null)
        {
            var physicPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(ChipTransportKitUtil.PhysicPath);
            if (physicPrefab == null) { Debug.LogError($"[{Tag}] No physic prefab at {ChipTransportKitUtil.PhysicPath}."); return null; }
            var physic = (GameObject)PrefabUtility.InstantiatePrefab(physicPrefab, root.transform);
            physic.transform.localPosition = Vector3.zero;
            life = physic.GetComponent<LifeScript>();
            log.Add("Physic body added");
        }
        var bc = life.GetComponent<BoxCollider2D>();
        if (bc != null) { bc.size = BodyBox; bc.offset = Vector2.zero; }
        return life;
    }

    /// <summary>The lane's Bundle child: the Tiny Store's look — its sprite renderer's values
    /// pasted over (sprite, glow material, sorting, colour) and its four ember motes cloned —
    /// scaled to the lane pitch, drawn above the tray, inactive until the lane holds chip.</summary>
    static GameObject EnsureBundle(GameObject root, Transform lane, GameObject tiny, SpriteRenderer traySR, List<string> log)
    {
        var existing = lane.Find("Bundle");
        if (existing != null)
        {
            // the first kit's 0.3 was the Tiny Store at a third of its size — finished bundles were specks
            if (Mathf.Abs(existing.localScale.x - OldBundleScale) < 1e-3f)
            {
                existing.localScale = Vector3.one * BundleScale;
                log.Add($"{lane.name} bundle {OldBundleScale} → full size");
            }
            return existing.gameObject;
        }

        var go = new GameObject("Bundle");
        go.layer = root.layer;
        go.transform.SetParent(lane, false);
        go.transform.localScale = Vector3.one * BundleScale;
        var dst = go.AddComponent<SpriteRenderer>();
        var srcSR = tiny != null ? tiny.GetComponent<SpriteRenderer>() : null;
        if (srcSR != null && ComponentUtility.CopyComponent(srcSR)) ComponentUtility.PasteComponentValues(dst);
        else dst.sprite = AssetDatabase.LoadAssetAtPath<Sprite>(TinyStoreSpritePath);
        dst.sortingLayerID = traySR.sortingLayerID;
        dst.sortingOrder = traySR.sortingOrder + 2;   // above the tray
        dst.color = Color.white;

        if (tiny != null)
        {
            foreach (Transform c in tiny.transform)
            {
                if (!c.name.StartsWith("Particle_") || c.GetComponent<EmberParticle>() == null) continue;
                var mote = Object.Instantiate(c.gameObject, go.transform);
                mote.name = c.name;
                SetLayerRecursive(mote, root.layer);
                var mp = mote.GetComponent<EmberParticle>();
                if (mp != null) { mp.isStatic = true; mp.eb = null; }
            }
        }
        go.SetActive(false);
        log.Add($"{lane.name} bundle visual added");
        return go;
    }

    /// <summary>A lane's chip stage (inactive until the script shows it): <paramref name="pips"/>
    /// small ore-chip sprites under one container. Loose = the RAW heap: three ragged columns
    /// stacked from the bottom up, in fill order (child 0 lands first, at the bottom). Tight = the
    /// DENSE nugget: the same chips wound into a 3 px disc. Seeded per lane, so a re-run lays the
    /// same heap. An existing stage is left exactly as authored.</summary>
    static GameObject EnsureStage(GameObject root, Transform lane, string name, Vector3 localPos, int pips, bool tight,
        int seed, Sprite[] chipSprites, Material mat, SpriteRenderer traySR, List<string> log, ref bool added)
    {
        var existing = lane.Find(name);
        if (existing != null) return existing.gameObject;

        var go = new GameObject(name);
        go.layer = root.layer;
        go.transform.SetParent(lane, false);
        go.transform.localPosition = localPos;
        var rng = new System.Random(seed * 31 + (tight ? 7 : 0));
        float Jit(float r) => ((float)rng.NextDouble() * 2f - 1f) * r;
        for (int k = 0; k < pips; k++)
        {
            var pip = new GameObject($"Chip {k + 1}");
            pip.layer = root.layer;
            pip.transform.SetParent(go.transform, false);
            Vector3 p;
            if (tight)
            {
                float r = 0.05f * Mathf.Sqrt((k + 0.5f) / pips), a = k * 2.39996f;   // golden-angle disc
                p = new Vector3(Mathf.Cos(a) * r, Mathf.Sin(a) * r, 0f);
            }
            else p = new Vector3((k % 3 - 1) * 0.085f + Jit(0.022f), -0.12f + (k / 3) * 0.06f + Jit(0.015f), 0f);
            pip.transform.localPosition = p;
            pip.transform.localRotation = Quaternion.Euler(0f, 0f, (float)rng.NextDouble() * 360f);
            pip.transform.localScale = Vector3.one * PipScale;
            var psr = pip.AddComponent<SpriteRenderer>();
            if (chipSprites.Length >= 4) psr.sprite = chipSprites[rng.Next(4)];
            if (mat != null) psr.sharedMaterial = mat;
            psr.sortingLayerID = traySR.sortingLayerID;
            psr.sortingOrder = traySR.sortingOrder + 2;   // above the tray
        }
        go.SetActive(false);
        added = true;
        log.Add($"{lane.name} {name} stage added");
        return go;
    }

    static void SetArray(SerializedObject so, string prop, GameObject[] values)
    {
        var p = so.FindProperty(prop);
        p.arraySize = values.Length;
        for (int i = 0; i < values.Length; i++) p.GetArrayElementAtIndex(i).objectReferenceValue = values[i];
    }

    static void SetLayerRecursive(GameObject go, int layer)
    {
        go.layer = layer;
        foreach (Transform c in go.transform) SetLayerRecursive(c.gameObject, layer);
    }

    [MenuItem("Tools/Bundler Kit/2 — Wire Into World Scene")]
    public static void WireScene()
    {
        if (Application.isPlaying) { Debug.LogWarning($"[{Tag}] Stop play mode first."); return; }
        UpgradePrefab();
        var bundler = AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath);
        if (bundler == null) { Debug.LogError($"[{Tag}] Bundler prefab missing — prefab pass failed?"); return; }
        var after = AssetDatabase.LoadAssetAtPath<GameObject>(AfterPrefabPath);
        if (after == null) after = AssetDatabase.LoadAssetAtPath<GameObject>(FallbackAfterPath);

        var scene = ChipTransportKitUtil.OpenWorld(out bool wasOpen);
        bool dirty = false;
        dirty |= ChipTransportKitUtil.SlotAfter(scene, bundler, after, Tag);
        dirty |= ChipTransportKitUtil.AddDefault(scene, bundler, Tag);
        dirty |= ChipTransportKitUtil.RemovePreviews(scene, bundler, Tag);
        ChipTransportKitUtil.CloseWorld(scene, wasOpen, dirty, Tag);
    }
}
