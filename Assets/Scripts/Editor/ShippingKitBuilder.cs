using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// The shipping batch: Simple Packager + Landing Dock (buildings) and the Merchant Ship + Package
/// (not buildings). Turns the three hand-made root objects in World.unity — the packager sprite
/// with its entry / 0…0 (4) / Exit children, the landing dock sprite, and ShipBase with ShipPower
/// and the four compartments — into prefabs, adds everything the scripts need ON the prefabs
/// (nothing visible is built at runtime), and wires the two buildings into the build menu.
///
///   Tools/Shipping Kit/1 — Build Prefabs   (idempotent; existing parts are left as authored)
///     Package.prefab        the crate (the Tiny Store's sprite) + four glow motes in its well, on
///                           the white glow material; Package.SetType swaps the motes' material.
///     Merchant Ship.prefab  a new root over the hand-made ShipBase: Shadow (the hull silhouette,
///                           black), the hull on the era glow material with ShipPower and the
///                           compartments (each typed from the sprite it was given, wearing its
///                           colour's dim glow, with one Seat child per package it holds), and
///                           three flame particle systems on the era Bright glow material —
///                           Thrust under the rim, Wash across the pad, Burst at touchdown / lift-off.
///                           (Delete a Seat or a flame child on the prefab and re-run to get the
///                           kit's default back.)
///     Simple Packager.prefab  the SimplePackager script (ghost-disabled, 1×1, ore 4), the 39
///                           press frames, Entry / Position 0..4 / Exit (the authored children,
///                           renamed), the Raw heap of chip pips over position 0 and the Dense
///                           nugget the pushers move, the four type materials and tile icons.
///     Landing Dock.prefab   the LandingDock script (ghost-disabled, 2×2, ore 8), the Pad and
///                           the four ports (Port N/E/S/W on the edge midpoints, facing in).
///   Tools/Shipping Kit/2 — Wire Into World Scene   (a new palette row "Simple Packager, Landing
///        Dock" under the Bundler's row + defaultBuildings; removes the root-level previews)
///
/// Art is found THROUGH the objects (whatever strip their sprite renderer points at), so moving
/// the PNGs never breaks a re-run. Run from the menu, or in ONE call against the open editor
/// (eval_file calling BuildAll — or set the SessionState flag and refresh).
/// Headless: Unity -batchmode -quit -projectPath . -executeMethod ShippingKitBuilder.BuildAll
/// </summary>
public static class ShippingKitBuilder
{
    public const string PackagerPath = "Assets/Prefabs/Buildings/Simple Packager.prefab";
    public const string DockPath = "Assets/Prefabs/Buildings/Landing Dock.prefab";
    public const string ShipFolder = "Assets/Prefabs/Shipping";
    public const string ShipPath = ShipFolder + "/Merchant Ship.prefab";
    public const string PackagePath = ShipFolder + "/Package.prefab";
    const string Tag = "ShippingKit";
    /// <summary>SessionState flag: set it (same editor session) and refresh — the kit runs after the reload.</summary>
    public const string PendingKey = "ShippingKit.runOnLoad";

    const string TinyStorePath = "Assets/Prefabs/Misc/Rand/TinyStore.prefab";
    const string TinyStoreSpritePath = "Assets/Sprites/TinyEmberStore.png";
    const string MoteSpritePath = "Assets/Sprites/EParticle.png";
    const string ChipArtPath = "Assets/Resources/OreChips.png";       // slices 0..3 = the small chips
    const string FlameArtPath = "Assets/Resources/JLVisual.png";      // the 8-frame lick every glow particle uses
    const string GlowBrightPath = "Assets/Resources/Glow/Glow Bright.mat";
    const string GlowSuperPath = "Assets/Resources/Glow/Glow Super.mat";
    const string AfterPrefabPath = "Assets/Prefabs/Buildings/Bundler.prefab";
    const string FallbackAfterPath = "Assets/Prefabs/Buildings/Chip Charger.prefab";

    // per PackageType: white, green, blue, red
    static readonly string[] BodyMatPaths =
    {
        "Assets/Resources/OreMats/LitWhite.mat", "Assets/Resources/OreMats/LitGreen.mat",
        "Assets/Resources/OreMats/LitBlue.mat", "Assets/Resources/OreMats/LitRed.mat",
    };
    static readonly string[] DimMatPaths =
    {
        "Assets/Lighting/Materials/UnlitWhite.mat", "Assets/Lighting/Materials/UnlitGreen.mat",
        "Assets/Lighting/Materials/UnlitBlue.mat", "Assets/Lighting/Materials/UnlitRed.mat",
    };
    static readonly string[] BrightMatPaths =
    {
        "Assets/Lighting/Materials/UnlitWhiteHighIntensity.mat", "Assets/Lighting/Materials/UnlitGreenHigher.mat",
        "Assets/Lighting/Materials/UnlitBlueHigher.mat", "Assets/Lighting/Materials/UnlitRedHighr.mat",
    };
    static readonly int[] DefaultCapacity = { 2, 4, 4, 4 };
    static readonly string[] CompartmentNames = { "Compartment", "CompartmentE", "CompartmentS", "CompartmentW" };   // N, E, S, W
    static readonly string[] PortNames = { "Port N", "Port E", "Port S", "Port W" };

    const int PackagerOre = 4, DockOre = 8;
    const float PipScale = 0.6f;

    /// <summary>Everything: the prefab pass, then the scene wiring (which runs the prefab pass first).</summary>
    public static void BuildAll() => WireScene();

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

    // ================================================================== prefabs

    [MenuItem("Tools/Shipping Kit/1 — Build Prefabs")]
    public static void BuildPrefabs()
    {
        if (Application.isPlaying) { Debug.LogWarning($"[{Tag}] Stop play mode first."); return; }
        if (!AssetDatabase.IsValidFolder(ShipFolder)) AssetDatabase.CreateFolder("Assets/Prefabs", "Shipping");
        AdoptSceneObjects();
        BuildPackage();
        if (AssetDatabase.LoadAssetAtPath<GameObject>(ShipPath) != null) UpgradeShip();
        else Debug.LogError($"[{Tag}] No ship: neither {ShipPath} nor a root 'ShipBase' object in the World scene.");
        if (AssetDatabase.LoadAssetAtPath<GameObject>(PackagerPath) != null) UpgradePackager();
        else Debug.LogError($"[{Tag}] No packager: neither {PackagerPath} nor a root SimplePackager object in the World scene.");
        if (AssetDatabase.LoadAssetAtPath<GameObject>(DockPath) != null) UpgradeDock();
        else Debug.LogError($"[{Tag}] No dock: neither {DockPath} nor a root LandingDock object in the World scene.");
        AssetDatabase.SaveAssets();
    }

    /// <summary>First run: the hand-made root objects become the prefabs (connected, so the
    /// scene copies are instances — the previews WireScene removes). The ship gets a new root
    /// over ShipBase, so the hull can fly while its shadow and pad exhaust stay on the ground.</summary>
    static void AdoptSceneObjects()
    {
        bool needShip = AssetDatabase.LoadAssetAtPath<GameObject>(ShipPath) == null;
        bool needPackager = AssetDatabase.LoadAssetAtPath<GameObject>(PackagerPath) == null;
        bool needDock = AssetDatabase.LoadAssetAtPath<GameObject>(DockPath) == null;
        if (!needShip && !needPackager && !needDock) return;

        var scene = ChipTransportKitUtil.OpenWorld(out bool wasOpen);
        bool dirty = false;
        if (needPackager)
        {
            var src = FindRoot(scene, "SimplePackager", "SimplePackager_0", "Simple Packager");
            if (src != null && PrefabUtility.SaveAsPrefabAssetAndConnect(src, PackagerPath, InteractionMode.AutomatedAction) != null)
            {
                dirty = true;
                Debug.Log($"[{Tag}] Scene '{src.name}' saved as {PackagerPath} (connected).");
            }
        }
        if (needDock)
        {
            var src = FindRoot(scene, "LandingDock", "LandingDock_0", "Landing Dock");
            if (src != null && PrefabUtility.SaveAsPrefabAssetAndConnect(src, DockPath, InteractionMode.AutomatedAction) != null)
            {
                dirty = true;
                Debug.Log($"[{Tag}] Scene '{src.name}' saved as {DockPath} (connected).");
            }
        }
        if (needShip)
        {
            var src = FindRoot(scene, "ShipBase", "ShipBase", "ShipBase_0");
            if (src != null)
            {
                var wrap = new GameObject("Merchant Ship");
                SceneManager.MoveGameObjectToScene(wrap, scene);
                wrap.transform.position = src.transform.position;
                src.transform.SetParent(wrap.transform, true);
                src.transform.localPosition = Vector3.zero;
                if (PrefabUtility.SaveAsPrefabAssetAndConnect(wrap, ShipPath, InteractionMode.AutomatedAction) != null)
                {
                    dirty = true;
                    Debug.Log($"[{Tag}] Scene 'ShipBase' wrapped in 'Merchant Ship' and saved as {ShipPath} (connected).");
                }
            }
        }
        ChipTransportKitUtil.CloseWorld(scene, wasOpen, dirty, Tag);
    }

    /// <summary>A root object that isn't already a prefab instance: by the strip its sprite
    /// renderer shows (survives a rename), else by name.</summary>
    static GameObject FindRoot(Scene scene, string textureName, params string[] names)
    {
        GameObject byName = null;
        foreach (var go in scene.GetRootGameObjects())
        {
            if (go == null || PrefabUtility.IsPartOfAnyPrefab(go)) continue;
            var sr = go.GetComponent<SpriteRenderer>();
            if (sr != null && sr.sprite != null && sr.sprite.texture != null && sr.sprite.texture.name == textureName) return go;
            if (byName == null && System.Array.IndexOf(names, go.name) >= 0) byName = go;
        }
        return byName;
    }

    // ------------------------------------------------------------------ package

    static void BuildPackage()
    {
        bool exists = AssetDatabase.LoadAssetAtPath<GameObject>(PackagePath) != null;
        var root = exists ? PrefabUtility.LoadPrefabContents(PackagePath) : new GameObject("Package");
        try
        {
            var log = new List<string>();
            int orbs = SortingLayer.NameToID("Orbs");   // where chips sort: above buildings and belts
            var tiny = AssetDatabase.LoadAssetAtPath<GameObject>(TinyStorePath);
            var tinySR = tiny != null ? tiny.GetComponent<SpriteRenderer>() : null;
            var mats = LoadMats(DimMatPaths);

            var sr = root.GetComponent<SpriteRenderer>();
            if (sr == null)
            {
                sr = root.AddComponent<SpriteRenderer>();
                sr.sprite = tinySR != null && tinySR.sprite != null ? tinySR.sprite : AssetDatabase.LoadAssetAtPath<Sprite>(TinyStoreSpritePath);
                if (tinySR != null) sr.sharedMaterial = tinySR.sharedMaterial;   // the regular sprite material
                sr.sortingLayerID = orbs;
                sr.sortingOrder = 0;
                log.Add("crate sprite");
            }

            var motes = new List<SpriteRenderer>();
            foreach (Transform c in root.transform) if (c.name.StartsWith("Mote") && c.GetComponent<SpriteRenderer>() != null) motes.Add(c.GetComponent<SpriteRenderer>());
            if (motes.Count == 0)
            {
                // four glow motes INSIDE the crate (its 3×3 well), the brightest slice of the ember-mote strip:
                // the Tiny Store's own motes rest on the dimmest slice and sit on the rim — they don't read as cargo
                const float o = 1f / 32f;
                var spots = new[] { new Vector3(o, o), new Vector3(-o, -o), new Vector3(o, -o), new Vector3(-o, o) };
                var moteFrames = ChipTransportKitUtil.LoadFrames(MoteSpritePath);
                Sprite moteSprite = moteFrames.Length > 0 ? moteFrames[0] : null;
                if (moteSprite == null) Debug.LogWarning($"[{Tag}] No mote slices at {MoteSpritePath} — the package glow will be blank.");
                for (int k = 0; k < spots.Length; k++)
                {
                    var m = new GameObject($"Mote {k + 1}");
                    m.transform.SetParent(root.transform, false);
                    m.transform.localPosition = new Vector3(spots[k].x, spots[k].y, 0f);
                    var msr = m.AddComponent<SpriteRenderer>();
                    msr.sprite = moteSprite;
                    if (mats[0] != null) msr.sharedMaterial = mats[0];
                    msr.sortingLayerID = orbs;
                    msr.sortingOrder = 1;
                    motes.Add(msr);
                }
                log.Add($"{spots.Length} glow motes");
            }

            var package = root.GetComponent<Package>();
            if (package == null) { package = root.AddComponent<Package>(); log.Add("Package script"); }
            package.sr = sr;
            var so = new SerializedObject(package);
            SetArray(so, "glow", motes.ToArray());
            SetArray(so, "typeMaterials", mats);
            so.ApplyModifiedPropertiesWithoutUndo();

            PrefabUtility.SaveAsPrefabAsset(root, PackagePath);
            Debug.Log($"[{Tag}] {PackagePath}: " + (log.Count > 0 ? string.Join(", ", log) : "already complete — refs refreshed"));
        }
        finally
        {
            if (exists) PrefabUtility.UnloadPrefabContents(root);
            else Object.DestroyImmediate(root);
        }
    }

    // ------------------------------------------------------------------ merchant ship

    static void UpgradeShip()
    {
        var donor = AssetDatabase.LoadAssetAtPath<GameObject>(ChipTransportKitUtil.DonorPath);
        var donorSR = donor != null ? donor.GetComponent<SpriteRenderer>() : null;
        int ground = donorSR != null ? donorSR.sortingLayerID : SortingLayer.NameToID("Buildings");
        var glowBright = AssetDatabase.LoadAssetAtPath<Material>(GlowBrightPath);
        var flame = ChipTransportKitUtil.LoadFrames(FlameArtPath);
        var dim = LoadMats(DimMatPaths);
        var bright = LoadMats(BrightMatPaths);

        var root = PrefabUtility.LoadPrefabContents(ShipPath);
        try
        {
            var log = new List<string>();
            root.name = "Merchant Ship";
            root.transform.position = Vector3.zero;
            root.transform.rotation = Quaternion.identity;

            Transform hull = root.transform.Find("ShipBase");
            if (hull == null)
                foreach (Transform c in root.transform)
                    if (c.GetComponent<SpriteRenderer>() != null && c.name != "Shadow") { hull = c; break; }
            if (hull == null) { Debug.LogError($"[{Tag}] {ShipPath} has no hull (a 'ShipBase' child with a SpriteRenderer)."); return; }
            var hullSR = hull.GetComponent<SpriteRenderer>();
            var powerT = hull.Find("ShipPower");
            var powerSR = powerT != null ? powerT.GetComponent<SpriteRenderer>() : null;
            var hullFrames = FramesOf(hullSR);
            var powerFrames = FramesOf(powerSR);

            var ship = root.GetComponent<MerchantShip>();
            bool fresh = ship == null;
            if (fresh)
            {
                ship = root.AddComponent<MerchantShip>();
                // era art: the hull and the power lines wear the era glow, like all ember art
                if (glowBright != null)
                {
                    hullSR.sharedMaterial = glowBright;
                    if (powerSR != null) powerSR.sharedMaterial = glowBright;
                }
                log.Add("MerchantShip script; hull + power on the era glow material");
            }

            // sorting on the pad: shadow 1, flame 2, hull 3, power 4, hatches 5 (packages sort on Orbs, above)
            hullSR.sortingLayerID = ground; hullSR.sortingOrder = 3;
            if (hullFrames.Length > 0) hullSR.sprite = hullFrames[0];
            if (powerSR != null)
            {
                powerSR.sortingLayerID = ground; powerSR.sortingOrder = 4;
                if (powerFrames.Length > 0) powerSR.sprite = powerFrames[powerFrames.Length - 1];   // it arrives charged
            }

            // the shadow: the hull's own silhouette, black, on the ground under it
            var shadowT = root.transform.Find("Shadow");
            if (shadowT == null)
            {
                shadowT = new GameObject("Shadow").transform;
                shadowT.SetParent(root.transform, false);
                shadowT.SetAsFirstSibling();
                var ssr = shadowT.gameObject.AddComponent<SpriteRenderer>();
                ssr.sprite = hullFrames.Length > 0 ? hullFrames[0] : hullSR.sprite;
                if (donorSR != null) ssr.sharedMaterial = donorSR.sharedMaterial;
                ssr.color = new Color(0f, 0f, 0f, 0.5f);
                log.Add("Shadow");
            }
            var shadow = shadowT.GetComponent<SpriteRenderer>();
            shadow.sortingLayerID = ground; shadow.sortingOrder = 1;

            // compartments N, E, S, W — typed from the hatch sprite each was given
            var existing = new SerializedObject(ship).FindProperty("compartments");
            Sprite[] hatchSprites = null;
            var comps = new SpriteRenderer[CompartmentNames.Length];
            var types = new CompartmentType[CompartmentNames.Length];
            var seats = new Transform[CompartmentNames.Length][];
            for (int i = 0; i < CompartmentNames.Length; i++)
            {
                var ct = hull.Find(CompartmentNames[i]);
                comps[i] = ct != null ? ct.GetComponent<SpriteRenderer>() : null;
                if (comps[i] == null)
                {
                    types[i] = CompartmentType.Blocked;   // nothing there to load into
                    Debug.LogWarning($"[{Tag}] Ship has no '{CompartmentNames[i]}' compartment.");
                    continue;
                }
                if (hatchSprites == null) hatchSprites = FramesOf(comps[i]);
                int slice = System.Array.IndexOf(hatchSprites, comps[i].sprite);
                types[i] = !fresh && existing != null && i < existing.arraySize
                    ? (CompartmentType)existing.GetArrayElementAtIndex(i).FindPropertyRelative("type").enumValueIndex
                    : slice >= 0 && slice <= (int)CompartmentType.Blocked ? (CompartmentType)slice : CompartmentType.Blocked;
                comps[i].sortingLayerID = ground; comps[i].sortingOrder = 5;
                int k = (int)types[i];
                if (types[i] != CompartmentType.Blocked && fresh && dim[k] != null) comps[i].sharedMaterial = dim[k];
                seats[i] = EnsureSeats(comps[i].transform, types[i] == CompartmentType.Blocked ? 0 : DefaultCapacity[k], log);
            }

            // the flame: the era Bright glow (the ore/ember glow), so purple now, yellow and orange in the later eras —
            // one material for all three, so the exhaust is ONE hue (the Super glow dimmed down reads blue, not purple)
            bool made;
            var thrust = EnsureFx(hull, "Thrust", log, out made);
            if (made) ConfigureFlame(thrust, flame, glowBright, ground, 2, true, 190f, 0,
                new Vector2(0.3f, 0.6f), new Vector2(0.9f, 2f), new Vector2(0.4f, 0.75f), new Vector2(0.75f, 1f), 0.9f, 0.12f, 0f);
            var wash = EnsureFx(root.transform, "Wash", log, out made);
            if (made) ConfigureFlame(wash, flame, glowBright, ground, 2, true, 170f, 0,
                new Vector2(0.35f, 0.7f), new Vector2(1.8f, 3.4f), new Vector2(0.3f, 0.6f), new Vector2(0.6f, 1f), 0.95f, 0.05f, 0.1f);
            var burst = EnsureFx(root.transform, "Burst", log, out made);
            if (made) ConfigureFlame(burst, flame, glowBright, ground, 2, false, 0f, 90,
                new Vector2(0.4f, 0.85f), new Vector2(3f, 5.5f), new Vector2(0.4f, 0.7f), new Vector2(0.8f, 1f), 0.9f, 0.05f, 0.12f);

            var so = new SerializedObject(ship);
            so.FindProperty("hull").objectReferenceValue = hull;
            so.FindProperty("hullSR").objectReferenceValue = hullSR;
            so.FindProperty("powerSR").objectReferenceValue = powerSR;
            so.FindProperty("shadow").objectReferenceValue = shadow;
            SetArray(so, "hullFrames", hullFrames);
            SetArray(so, "powerFrames", powerFrames);
            if (hatchSprites != null) SetArray(so, "compartmentSprites", hatchSprites);
            if (fresh)
            {
                SetArray(so, "dimMaterials", dim);
                SetArray(so, "brightMaterials", bright);
            }
            var cp = so.FindProperty("compartments");
            cp.arraySize = CompartmentNames.Length;
            for (int i = 0; i < CompartmentNames.Length; i++)
            {
                var el = cp.GetArrayElementAtIndex(i);
                el.FindPropertyRelative("type").enumValueIndex = (int)types[i];
                el.FindPropertyRelative("sr").objectReferenceValue = comps[i];
                var sp = el.FindPropertyRelative("slots");
                var list = seats[i] ?? new Transform[0];
                sp.arraySize = list.Length;
                for (int k = 0; k < list.Length; k++) sp.GetArrayElementAtIndex(k).objectReferenceValue = list[k];
            }
            so.FindProperty("thrust").objectReferenceValue = thrust;
            so.FindProperty("wash").objectReferenceValue = wash;
            so.FindProperty("burst").objectReferenceValue = burst;
            so.ApplyModifiedPropertiesWithoutUndo();

            PrefabUtility.SaveAsPrefabAsset(root, ShipPath);
            Debug.Log($"[{Tag}] {ShipPath}: compartments N/E/S/W = {types[0]}/{types[1]}/{types[2]}/{types[3]}; "
                      + (log.Count > 0 ? string.Join(", ", log) : "already complete — refs refreshed"));
        }
        finally
        {
            PrefabUtility.UnloadPrefabContents(root);
        }
    }

    /// <summary>One "Seat n" child per package the compartment holds, laid out to fit the
    /// diamond (2 = side by side, 4 = a plus). Existing seats are left where they were put.</summary>
    static Transform[] EnsureSeats(Transform compartment, int count, List<string> log)
    {
        const float px = 1f / 32f;
        var seats = new Transform[count];
        int added = 0;
        for (int k = 0; k < count; k++)
        {
            string name = $"Seat {k + 1}";
            var t = compartment.Find(name);
            if (t == null)
            {
                t = new GameObject(name).transform;
                t.SetParent(compartment, false);
                Vector2 p;
                if (count == 1) p = Vector2.zero;
                else if (count == 2) p = new Vector2(k == 0 ? -3f : 3f, 0f) * px;
                else if (count <= 4)
                {
                    switch (k)
                    {
                        case 0: p = new Vector2(-3f, 0f) * px; break;
                        case 1: p = new Vector2(3f, 0f) * px; break;
                        case 2: p = new Vector2(0f, 3f) * px; break;
                        default: p = new Vector2(0f, -3f) * px; break;
                    }
                }
                else
                {
                    float a = k / (float)count * Mathf.PI * 2f;
                    p = new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * (3.5f * px);
                }
                t.localPosition = p;
                added++;
            }
            seats[k] = t;
        }
        if (added > 0) log.Add($"{compartment.name}: {added} seat(s)");
        return seats;
    }

    static ParticleSystem EnsureFx(Transform parent, string name, List<string> log, out bool made)
    {
        var t = parent.Find(name);
        made = false;
        if (t == null)
        {
            t = new GameObject(name).transform;
            t.SetParent(parent, false);
        }
        var ps = t.GetComponent<ParticleSystem>();
        if (ps == null)
        {
            ps = t.gameObject.AddComponent<ParticleSystem>();
            made = true;
            log.Add($"{name} flame");
        }
        return ps;
    }

    /// <summary>A ring of glow licks thrown outward: the JLVisual frames played once over each
    /// grain's life (the look every glow particle in the game uses), greyscale grains — the
    /// material brings the era colour. <paramref name="grey"/> = grain brightness range,
    /// <paramref name="thickness"/> = how far in from the rim grains
    /// start, <paramref name="drag"/> = how hard they brake.</summary>
    static void ConfigureFlame(ParticleSystem ps, Sprite[] frames, Material mat, int layer, int order, bool loop, float rate, int burst,
        Vector2 life, Vector2 speed, Vector2 size, Vector2 grey, float radius, float thickness, float drag)
    {
        ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
        var main = ps.main;
        main.duration = 1f;
        main.loop = loop;
        main.playOnAwake = loop;
        main.startLifetime = new ParticleSystem.MinMaxCurve(life.x, life.y);
        main.startSpeed = new ParticleSystem.MinMaxCurve(speed.x, speed.y);
        main.startSize = new ParticleSystem.MinMaxCurve(size.x, size.y);
        main.startRotation = new ParticleSystem.MinMaxCurve(0f, Mathf.PI * 2f);
        main.startColor = new ParticleSystem.MinMaxGradient(new Color(grey.x, grey.x, grey.x, 1f), new Color(grey.y, grey.y, grey.y, 1f));
        main.simulationSpace = ParticleSystemSimulationSpace.World;
        main.scalingMode = ParticleSystemScalingMode.Hierarchy;   // the flame grows with the hull as it nears the camera
        main.gravityModifier = 0f;
        main.maxParticles = 600;

        var em = ps.emission;
        em.enabled = true;
        em.rateOverTime = rate;
        if (burst > 0) em.SetBursts(new[] { new ParticleSystem.Burst(0f, (short)burst) });

        var sh = ps.shape;
        sh.enabled = true;
        sh.shapeType = ParticleSystemShapeType.Circle;
        sh.radius = radius;
        sh.radiusThickness = thickness;
        sh.arc = 360f;

        var lim = ps.limitVelocityOverLifetime;
        lim.enabled = drag > 0f;
        lim.limit = 0.3f;
        lim.dampen = drag;

        var sol = ps.sizeOverLifetime;
        sol.enabled = true;
        sol.size = new ParticleSystem.MinMaxCurve(1f, new AnimationCurve(new Keyframe(0f, 0.45f), new Keyframe(0.15f, 1f), new Keyframe(1f, 0f)));

        var col = ps.colorOverLifetime;
        col.enabled = true;
        var g = new Gradient();
        g.SetKeys(
            new[] { new GradientColorKey(Color.white, 0f), new GradientColorKey(Color.white, 1f) },
            new[] { new GradientAlphaKey(0f, 0f), new GradientAlphaKey(1f, 0.08f), new GradientAlphaKey(1f, 0.6f), new GradientAlphaKey(0f, 1f) });
        col.color = new ParticleSystem.MinMaxGradient(g);

        if (frames != null && frames.Length > 0)
        {
            var tsa = ps.textureSheetAnimation;
            tsa.enabled = true;
            tsa.mode = ParticleSystemAnimationMode.Sprites;
            while (tsa.spriteCount > 0) tsa.RemoveSprite(0);
            for (int i = 0; i < frames.Length; i++) tsa.AddSprite(frames[i]);
            tsa.frameOverTime = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.Linear(0f, 0f, 1f, 1f));
            tsa.cycleCount = 1;
        }

        var r = ps.GetComponent<ParticleSystemRenderer>();
        r.renderMode = ParticleSystemRenderMode.Billboard;
        if (mat != null) r.sharedMaterial = mat;
        r.sortingLayerID = layer;
        r.sortingOrder = order;
    }

    // ------------------------------------------------------------------ simple packager

    static void UpgradePackager()
    {
        var donor = AssetDatabase.LoadAssetAtPath<GameObject>(ChipTransportKitUtil.DonorPath);
        var donorSR = donor != null ? donor.GetComponent<SpriteRenderer>() : null;
        var packagePrefab = AssetDatabase.LoadAssetAtPath<GameObject>(PackagePath);
        var bodyMats = LoadMats(BodyMatPaths);
        var chipSprites = ChipTransportKitUtil.LoadFrames(ChipArtPath);
        var rawMat = AssetDatabase.LoadAssetAtPath<Material>(GlowBrightPath);     // the ore glow (hue = the era)
        var denseMat = AssetDatabase.LoadAssetAtPath<Material>(GlowSuperPath);    // packed chip burns hotter

        var root = PrefabUtility.LoadPrefabContents(PackagerPath);
        try
        {
            var log = new List<string>();
            root.name = "Simple Packager";
            root.transform.position = Vector3.zero;
            root.transform.rotation = Quaternion.identity;
            if (donor != null) root.layer = donor.layer;

            var sr = root.GetComponent<SpriteRenderer>();
            if (sr == null) { Debug.LogError($"[{Tag}] {PackagerPath} has no SpriteRenderer."); return; }
            var frames = FramesOf(sr);
            if (frames.Length > 0) sr.sprite = frames[0];
            if (donorSR != null) { sr.sortingLayerID = donorSR.sortingLayerID; sr.sortingOrder = donorSR.sortingOrder; }

            // the authored children: entry, Exit, and the bare transforms between them = the positions
            Transform entry = FindAny(root.transform, "Entry", "entry");
            Transform exit = FindAny(root.transform, "Exit", "exit");
            var positions = new List<Transform>();
            foreach (Transform c in root.transform)
            {
                if (c == entry || c == exit) continue;
                bool bare = c.GetComponents<Component>().Length == 1;   // just the Transform
                if (!bare) continue;
                if (c.name.StartsWith("Position ") || c.name.StartsWith("0")) positions.Add(c);
            }
            if (entry == null) { entry = NewChild(root.transform, "Entry", new Vector3(-0.125f, 0.5f), 180f); log.Add("Entry created"); }
            if (exit == null) { exit = NewChild(root.transform, "Exit", new Vector3(0.125f, -0.5f), 180f); log.Add("Exit created"); }
            entry.name = "Entry";
            exit.name = "Exit";
            Vector3[] fallback =
            {
                new Vector3(-0.125f, -0.0375f), new Vector3(0.369f, -0.0375f), new Vector3(0.311f, 0.248f),
                new Vector3(0.065f, 0.187f), new Vector3(0.112f, -0.391f),
            };
            while (positions.Count < fallback.Length)
            {
                positions.Add(NewChild(root.transform, "Position", fallback[positions.Count], 0f));
                log.Add("a position created");
            }
            for (int i = 0; i < positions.Count; i++) positions[i].name = $"Position {i}";

            var existing = root.GetComponent<SimplePackager>();
            int chips = existing != null ? Mathf.Max(1, existing.chipsPerPackage) : 25;
            var raw = EnsureLoad(root, "Raw", positions[0].localPosition, chips, false, chipSprites, rawMat, sr, log);
            var dense = EnsureLoad(root, "Dense", positions[0].localPosition, chips, true, chipSprites, denseMat, sr, log);
            var life = ChipTransportKitUtil.EnsurePhysic(root, 0.95f, log);

            var packager = existing;
            if (packager == null)
            {
                packager = root.AddComponent<SimplePackager>();
                packager.enabled = false;            // ghost-disabled: the intended unbuilt state
                packager.size = Vector2.one;         // 32×32 @ 32 ppu
                packager.maxHealth = 10f;
                packager.builtBlasts = 2;
                packager.oreRequired = PackagerOre;
                packager.canOpen = true;             // the panel picks the package type
                packager.rotatable = true;           // entry and exit turn with it
                packager.multiDrag = false;
                packager.noBody = false;
                if (bodyMats[0] != null) sr.sharedMaterial = bodyMats[0];   // white until the panel says otherwise
                log.Add("SimplePackager script (ghost-disabled, 1×1)");
            }
            packager.sr = sr;
            packager.icon = sr.sprite;
            packager.physic = life;
            packager.frames = frames;

            var so = new SerializedObject(packager);
            so.FindProperty("entry").objectReferenceValue = entry;
            so.FindProperty("exit").objectReferenceValue = exit;
            SetArray(so, "positions", positions.ToArray());
            so.FindProperty("raw").objectReferenceValue = raw;
            so.FindProperty("dense").objectReferenceValue = dense;
            so.FindProperty("packagePrefab").objectReferenceValue = packagePrefab != null ? packagePrefab.GetComponent<Package>() : null;
            SetArray(so, "typeMaterials", bodyMats);
            SetArray(so, "typeIcons", HatchIcons());
            so.ApplyModifiedPropertiesWithoutUndo();
            ChipTransportKitUtil.StampIcon(packager, Vector3.zero, 0.75f);   // the yellow / no-energy sign, mid-machine

            PrefabUtility.SaveAsPrefabAsset(root, PackagerPath);
            Debug.Log($"[{Tag}] {PackagerPath}: {frames.Length} frames, {positions.Count} positions; "
                      + (log.Count > 0 ? string.Join(", ", log) : "already complete — refs refreshed"));
        }
        finally
        {
            PrefabUtility.UnloadPrefabContents(root);
        }
    }

    /// <summary>The load visual (inactive until the script shows it): <paramref name="pips"/> small
    /// ore-chip sprites under one container at position 0. Loose = the RAW heap: four ragged
    /// columns stacked from the channel floor up into the chute, in fill order (child 0 lands
    /// first, at the bottom). Tight = the DENSE nugget: the same chips wound into a small disc.
    /// An existing one is left exactly as authored.</summary>
    static GameObject EnsureLoad(GameObject root, string name, Vector3 at, int pips, bool tight, Sprite[] chipSprites, Material mat,
        SpriteRenderer bodySR, List<string> log)
    {
        var existing = root.transform.Find(name);
        if (existing != null) return existing.gameObject;

        var go = new GameObject(name);
        go.layer = root.layer;
        go.transform.SetParent(root.transform, false);
        go.transform.localPosition = at;
        var rng = new System.Random(tight ? 97 : 31);
        float Jit(float r) => ((float)rng.NextDouble() * 2f - 1f) * r;
        for (int k = 0; k < pips; k++)
        {
            var pip = new GameObject($"Chip {k + 1}");
            pip.layer = root.layer;
            pip.transform.SetParent(go.transform, false);
            Vector3 p;
            if (tight)
            {
                float r = 0.055f * Mathf.Sqrt((k + 0.5f) / pips), a = k * 2.39996f;   // golden-angle disc
                p = new Vector3(Mathf.Cos(a) * r, Mathf.Sin(a) * r, 0f);
            }
            else p = new Vector3((k % 4 - 1.5f) * 0.058f + Jit(0.012f), -0.06f + (k / 4) * 0.05f + Jit(0.012f), 0f);
            pip.transform.localPosition = p;
            pip.transform.localRotation = Quaternion.Euler(0f, 0f, (float)rng.NextDouble() * 360f);
            pip.transform.localScale = Vector3.one * PipScale;
            var psr = pip.AddComponent<SpriteRenderer>();
            if (chipSprites.Length >= 4) psr.sprite = chipSprites[rng.Next(4)];
            if (mat != null) psr.sharedMaterial = mat;
            psr.sortingLayerID = bodySR.sortingLayerID;
            psr.sortingOrder = bodySR.sortingOrder + 2;   // above the machine
        }
        go.SetActive(false);
        log.Add($"{name} load ({pips} pips)");
        return go;
    }

    /// <summary>The four coloured hatch sprites, as the packager's type tile icons.</summary>
    static Sprite[] HatchIcons()
    {
        var icons = new Sprite[4];
        var ship = AssetDatabase.LoadAssetAtPath<GameObject>(ShipPath);
        if (ship == null) return icons;
        foreach (var sr in ship.GetComponentsInChildren<SpriteRenderer>(true))
        {
            if (!sr.name.StartsWith("Compartment")) continue;
            var frames = FramesOf(sr);
            for (int i = 0; i < icons.Length && i < frames.Length; i++) icons[i] = frames[i];
            break;
        }
        return icons;
    }

    // ------------------------------------------------------------------ landing dock

    static void UpgradeDock()
    {
        var donor = AssetDatabase.LoadAssetAtPath<GameObject>(ChipTransportKitUtil.DonorPath);
        var donorSR = donor != null ? donor.GetComponent<SpriteRenderer>() : null;
        var shipPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(ShipPath);

        var root = PrefabUtility.LoadPrefabContents(DockPath);
        try
        {
            var log = new List<string>();
            root.name = "Landing Dock";
            root.transform.position = Vector3.zero;
            root.transform.rotation = Quaternion.identity;
            if (donor != null) root.layer = donor.layer;

            var sr = root.GetComponent<SpriteRenderer>();
            if (sr == null || sr.sprite == null) { Debug.LogError($"[{Tag}] {DockPath} has no sprite."); return; }
            if (donorSR != null) { sr.sortingLayerID = donorSR.sortingLayerID; sr.sortingOrder = donorSR.sortingOrder; }
            Vector2 size = sr.sprite.bounds.size;            // 64×64 @ 32 ppu = 2×2
            float hx = size.x * 0.5f, hy = size.y * 0.5f;

            var pad = root.transform.Find("Pad");
            if (pad == null) { pad = NewChild(root.transform, "Pad", Vector3.zero, 0f); log.Add("Pad"); }
            // ports on the edge midpoints, each with its up pointing INTO the dock: N, E, S, W
            Vector3[] at = { new Vector3(0f, hy), new Vector3(hx, 0f), new Vector3(0f, -hy), new Vector3(-hx, 0f) };
            float[] turn = { 180f, 90f, 0f, -90f };
            var ports = new Transform[PortNames.Length];
            for (int i = 0; i < PortNames.Length; i++)
            {
                ports[i] = root.transform.Find(PortNames[i]);
                if (ports[i] != null) continue;
                ports[i] = NewChild(root.transform, PortNames[i], at[i], turn[i]);
                log.Add(PortNames[i]);
            }

            var life = root.GetComponentInChildren<LifeScript>(true);
            if (life == null)
            {
                life = ChipTransportKitUtil.EnsurePhysic(root, 1f, log);
                var bc = life != null ? life.GetComponent<BoxCollider2D>() : null;
                if (bc != null) { bc.size = size - Vector2.one * 0.1f; bc.offset = Vector2.zero; }
            }

            var dock = root.GetComponent<LandingDock>();
            if (dock == null)
            {
                dock = root.AddComponent<LandingDock>();
                dock.enabled = false;                // ghost-disabled: the intended unbuilt state
                dock.size = size;
                dock.maxHealth = 20f;
                dock.builtBlasts = 2;
                dock.oreRequired = DockOre;
                dock.canOpen = false;                // nothing to open: the ship tells the story
                dock.rotatable = true;               // R turns which side each compartment faces
                dock.multiDrag = false;
                dock.noBody = false;
                log.Add($"LandingDock script (ghost-disabled, {size.x}×{size.y})");
            }
            dock.sr = sr;
            dock.icon = sr.sprite;
            dock.physic = life;

            var so = new SerializedObject(dock);
            so.FindProperty("shipPrefab").objectReferenceValue = shipPrefab != null ? shipPrefab.GetComponent<MerchantShip>() : null;
            so.FindProperty("pad").objectReferenceValue = pad;
            SetArray(so, "ports", ports);
            so.ApplyModifiedPropertiesWithoutUndo();

            PrefabUtility.SaveAsPrefabAsset(root, DockPath);
            Debug.Log($"[{Tag}] {DockPath}: " + (log.Count > 0 ? string.Join(", ", log) : "already complete — refs refreshed"));
        }
        finally
        {
            PrefabUtility.UnloadPrefabContents(root);
        }
    }

    // ================================================================== scene wiring

    [MenuItem("Tools/Shipping Kit/2 — Wire Into World Scene")]
    public static void WireScene()
    {
        if (Application.isPlaying) { Debug.LogWarning($"[{Tag}] Stop play mode first."); return; }
        BuildPrefabs();
        var packager = AssetDatabase.LoadAssetAtPath<GameObject>(PackagerPath);
        var dock = AssetDatabase.LoadAssetAtPath<GameObject>(DockPath);
        var ship = AssetDatabase.LoadAssetAtPath<GameObject>(ShipPath);
        if (packager == null || dock == null) { Debug.LogError($"[{Tag}] Packager / dock prefab missing — prefab pass failed?"); return; }
        var after = AssetDatabase.LoadAssetAtPath<GameObject>(AfterPrefabPath);
        if (after == null) after = AssetDatabase.LoadAssetAtPath<GameObject>(FallbackAfterPath);

        var scene = ChipTransportKitUtil.OpenWorld(out bool wasOpen);
        bool dirty = false;
        dirty |= AddRow(scene, after, packager, dock);
        dirty |= ChipTransportKitUtil.AddDefault(scene, packager, Tag);
        dirty |= ChipTransportKitUtil.AddDefault(scene, dock, Tag);
        dirty |= ChipTransportKitUtil.RemovePreviews(scene, packager, Tag);
        dirty |= ChipTransportKitUtil.RemovePreviews(scene, dock, Tag);
        if (ship != null) dirty |= ChipTransportKitUtil.RemovePreviews(scene, ship, Tag);
        ChipTransportKitUtil.CloseWorld(scene, wasOpen, dirty, Tag);
    }

    /// <summary>A new palette row holding the given prefabs, at the end of the category that
    /// holds <paramref name="inCategoryOf"/> (a null entry starts a row). Prefabs already in a
    /// palette anywhere are left where the user put them.</summary>
    static bool AddRow(Scene scene, GameObject inCategoryOf, params GameObject[] prefabs)
    {
        DaddyBuildingTile home = null;
        var missing = new List<GameObject>(prefabs);
        foreach (var root in scene.GetRootGameObjects())
        {
            foreach (var daddy in root.GetComponentsInChildren<DaddyBuildingTile>(true))
            {
                if (daddy.buildings == null) continue;
                foreach (var b in daddy.buildings) missing.Remove(b);
                if (home == null && inCategoryOf != null && System.Array.IndexOf(daddy.buildings, inCategoryOf) >= 0) home = daddy;
            }
        }
        if (missing.Count == 0) return false;
        if (home == null) { Debug.LogWarning($"[{Tag}] No palette category holds {(inCategoryOf != null ? inCategoryOf.name : "(null)")} — not slotted."); return false; }
        var list = new List<GameObject>(home.buildings);
        if (missing.Count == prefabs.Length) list.Add(null);   // a row of their own
        list.AddRange(missing);
        home.buildings = list.ToArray();
        EditorUtility.SetDirty(home);
        Debug.Log($"[{Tag}] {string.Join(" + ", missing.ConvertAll(g => g.name))} added to '{home.name}' on a new row.");
        return true;
    }

    // ================================================================== helpers

    /// <summary>Every slice of the strip a sprite renderer is showing, in order.</summary>
    static Sprite[] FramesOf(SpriteRenderer sr)
    {
        if (sr == null || sr.sprite == null) return new Sprite[0];
        string path = AssetDatabase.GetAssetPath(sr.sprite);
        var frames = string.IsNullOrEmpty(path) ? new Sprite[0] : ChipTransportKitUtil.LoadFrames(path);
        return frames.Length > 0 ? frames : new[] { sr.sprite };
    }

    static Material[] LoadMats(string[] paths)
    {
        var mats = new Material[paths.Length];
        for (int i = 0; i < paths.Length; i++)
        {
            mats[i] = AssetDatabase.LoadAssetAtPath<Material>(paths[i]);
            if (mats[i] == null) Debug.LogWarning($"[{Tag}] No material at {paths[i]}.");
        }
        return mats;
    }

    static Transform FindAny(Transform parent, params string[] names)
    {
        foreach (var n in names)
        {
            var t = parent.Find(n);
            if (t != null) return t;
        }
        return null;
    }

    static Transform NewChild(Transform parent, string name, Vector3 localPos, float zDegrees)
    {
        var t = new GameObject(name).transform;
        t.SetParent(parent, false);
        t.localPosition = localPos;
        t.localRotation = Quaternion.Euler(0f, 0f, zDegrees);
        return t;
    }

    static void SetArray<T>(SerializedObject so, string prop, T[] values) where T : Object
    {
        var p = so.FindProperty(prop);
        if (p == null) { Debug.LogWarning($"[{Tag}] No serialized field '{prop}' on {so.targetObject.GetType().Name}."); return; }
        p.arraySize = values.Length;
        for (int i = 0; i < values.Length; i++) p.GetArrayElementAtIndex(i).objectReferenceValue = values[i];
    }
}
