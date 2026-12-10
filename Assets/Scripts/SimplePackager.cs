using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// The Simple Packager — the Bundler's simpler sibling: ONE press turns a full load of chip into
/// a package for a merchant ship. It takes <see cref="chipsPerPackage"/> (25) chips, collects
/// <see cref="energyPerPackage"/> (5) energy over <see cref="chargeSeconds"/> (5 s), runs its
/// 39-frame press once and puts a package out — <see cref="packagesPerDay"/> (1) a day.
///
/// Getting chip in: ONE slot, the <see cref="entry"/> child on the top edge (just left of centre,
/// facing in). A Belt whose exit cell is the cell under the entry hands chip straight in
/// (<see cref="TakeDelivered"/>); a belt ending anywhere else on the footprint is not this
/// building's end (<see cref="AcceptsHandoverAt"/>) and stacks up. A Collector whose footprint
/// covers the cell just OUTSIDE the entry feeds its pile in the same way; one standing against
/// any other side is refused. Loose chip at rest in the entry cell (the Hoover's spray) is taken
/// on a short cadence. Never the drone fleet. Every chip counts as ONE; each travels in through
/// the entry and settles on the heap at position 0. Loading needs NO power: an unpowered
/// packager still fills to capacity, it just can't press.
///
/// The press: once full (and with today's package still unmade, and the exit clear) it draws the
/// energy at an even rate — a weak grid takes longer, never a refusal — while the heap packs
/// down into a nugget and the lights heat up; then the strip plays once and the nugget rides
/// the pushers through the authored <see cref="positions"/> 0 → 1 → 2 → 3 → 4, each leg timed to
/// the frames its pusher moves on (<see cref="legStartFrame"/>/<see cref="legEndFrame"/>). At
/// position 4 it becomes a <see cref="Package"/> of the chosen <see cref="packageType"/> and
/// slides out of the <see cref="exit"/> on the bottom edge. A Belt tile in the cell outside the
/// exit takes it; with none there it waits in the exit (and the next press waits for it to go).
///
/// The type — white / green / blue / red — is picked on the building's panel; it re-materials
/// the machine (<see cref="typeMaterials"/>) and decides which compartment the package fits.
///
/// Everything visible is authored on the prefab by Tools/Shipping Kit: the heap pips (Raw), the
/// nugget (Dense), the positions, entry and exit. The script only shows, hides and moves them.
/// </summary>
public class SimplePackager : Building, IChipConsumer
{
    [Header("Simple Packager")]
    [Tooltip("Chips one package is pressed from (every chip counts as one, whatever its size).")]
    public int chipsPerPackage = 25;
    [Tooltip("Energy collected before the press runs.")]
    public float energyPerPackage = 5f;
    [Tooltip("Seconds the energy is drawn over (an even rate; a weak grid just takes longer).")]
    public float chargeSeconds = 5f;
    [Tooltip("Packages it may press per day (the day rolls when the wave is beaten).")]
    public int packagesPerDay = 1;
    [Tooltip("What the next package holds. Changed in play from the building's panel.")]
    public PackageType packageType = PackageType.White;
    [Tooltip("Loose chips at rest within this radius of the entry cell are taken in; a belt must hand over inside it.")]
    public float intakeRadius = 0.14f;
    [Tooltip("Seconds a chip takes from the entry to its place on the heap.")]
    public float intakeSeconds = 0.4f;

    [Header("The press (SimplePackager strip)")]
    [Tooltip("The 39 press frames, assigned by Tools/Shipping Kit. Frame 0 = at rest.")]
    public Sprite[] frames;
    [Tooltip("Frames per second while pressing.")]
    public float fps = 12f;
    [Tooltip("Per leg (0→1, 1→2, 2→3, 3→4): the frame its pusher starts moving the load on.")]
    public int[] legStartFrame = { 1, 8, 18, 24 };
    [Tooltip("Per leg: the frame the load has reached the next position by.")]
    public int[] legEndFrame = { 7, 14, 23, 29 };
    [Tooltip("The frame the finished package leaves position 4 for the exit.")]
    public int releaseFrame = 30;
    [Tooltip("Frames the package takes from position 4 to the exit.")]
    public int releaseFrames = 5;
    [Tooltip("How small the nugget is by position 4, against its authored size.")]
    [Range(0.2f, 1f)] public float pressedScale = 0.6f;
    [Tooltip("Extra glow on the machine's lights while it charges and presses (thecolor × (1 + this)).")]
    [Range(0f, 6f)] public float workRadiance = 2f;

    [Header("Authored parts (Tools/Shipping Kit)")]
    [Tooltip("The top slot: chip comes in here. Its up points INTO the building.")]
    [SerializeField] private Transform entry;
    [Tooltip("The bottom slot: packages leave here. Its up points OUT of the building.")]
    [SerializeField] private Transform exit;
    [Tooltip("Where the load sits between pushes: position 0 (under the entry) … position 4 (above the exit).")]
    [SerializeField] private Transform[] positions;
    [Tooltip("The loose heap at position 0 — its children are the chip pips, shown one per chip held (child 0 first).")]
    [SerializeField] private GameObject raw;
    [Tooltip("The packed nugget the pushers move (inactive until the charge completes).")]
    [SerializeField] private GameObject dense;
    [Tooltip("The package it makes.")]
    [SerializeField] private Package packagePrefab;
    [Tooltip("The machine's material per type, in PackageType order: white, green, blue, red.")]
    [SerializeField] private Material[] typeMaterials;
    [Tooltip("Panel tile icon per type, in PackageType order.")]
    [SerializeField] private Sprite[] typeIcons;

    [HideInInspector] public int inboundChipSpace;

    enum Stage { Loading, Charging, Pressing }

    class Flight
    {
        public OreChip chip;
        public Vector2 from;
        public int pip;
        public float t;
        public bool viaEntry;
    }

    // state — survives death/rebuild (the component stays on the wreck)
    Stage stage = Stage.Loading;
    int held;       // chips taken, in flight included
    int landed;     // chips on the heap
    float bucket;   // energy collected toward this press
    int madeDay = int.MinValue, madeToday;
    Package outPackage;      // pressed, in the exit, waiting for a belt
    bool releasing;          // still sliding from position 4 to the exit
    float frameT, entryT, outT, glow;
    readonly List<Flight> flights = new List<Flight>();
    Vector3 rawHome, rawScale, denseScale;
    bool posesRead;
    Material bodyMat;
    Color bodyCol = Color.white;
    static readonly int TheColorId = Shader.PropertyToID("thecolor");

    static readonly int[] Free = new int[4];   // zero cost shared by the type tiles
    static readonly Color TypeActiveCol = new Color(0.30f, 0.85f, 0.45f, 0.85f);
    readonly List<(BaseTile tile, PackageType type)> typeTiles = new List<(BaseTile, PackageType)>();
    readonly Dictionary<BaseTile, Color> typeBaseCols = new Dictionary<BaseTile, Color>();

    int Cap => Mathf.Max(1, chipsPerPackage);
    int Room => Mathf.Max(0, Cap - held);
    float ChargeRate => Mathf.Max(0f, energyPerPackage) / Mathf.Max(0.05f, chargeSeconds);
    Transform Entry => entry != null ? entry : transform;
    Transform Exit => exit != null ? exit : transform;

    public override float PeakEnergyDemand => ChargeRate;
    public override bool ShowsEnergyIcons => true;

    /// <summary>Chips taken so far toward the next package.</summary>
    public int Held => held;
    /// <summary>Has today's quota of presses been used?</summary>
    public bool DoneForToday => madeDay == SpawnManager.day && madeToday >= Mathf.Max(1, packagesPerDay);

    public override void Start()
    {
        base.Start();
        if (typeTiles.Count == 0) WireTypeTiles();
    }

    public override void OnDestroy()
    {
        if (!GS.qutting) FlushFlights();
        if (bodyMat != null) Destroy(bodyMat);
        base.OnDestroy();
    }

    protected override void BEnable()
    {
        ChipConsumers.Register(this);
        ReadPoses();
        ApplyType();
        if (stage == Stage.Pressing) frameT = 0f;   // a press cut short by a death starts over (already paid for)
        this.QA(RefreshLoad, 0f);   // after SwitchMonos has whitened every renderer (it tints AFTER BEnable)
    }

    protected override void BDisable()
    {
        ChipConsumers.Unregister(this);
        FlushFlights();
        ShowFrame(0);
        RefreshLoad();
        ShowOreProgress(0, 0, false);
        ClearEnergyStatusImmediate();
    }

    void ReadPoses()
    {
        if (posesRead) return;
        posesRead = true;
        if (raw != null) { rawHome = raw.transform.localPosition; rawScale = raw.transform.localScale; }
        if (dense != null) denseScale = dense.transform.localScale;
    }

    // ------------------------------------------------------------------ the type (panel tiles)

    void WireTypeTiles()
    {
        AddType("Package: White", PackageType.White);
        AddType("Package: Green", PackageType.Green);
        AddType("Package: Blue", PackageType.Blue);
        AddType("Package: Red", PackageType.Red);
        OnOpen += RefreshTypeTiles;
        RefreshTypeTiles();
    }

    void AddType(string nam, PackageType t)
    {
        int i = (int)t;
        Sprite spr = typeIcons != null && i < typeIcons.Length && typeIcons[i] != null ? typeIcons[i] : icon;
        AddSlot(Free, nam, spr, false, () => SetType(t));
        BaseTile tile = tiles[^1];
        typeTiles.Add((tile, t));
        typeBaseCols[tile] = tile.init;
    }

    /// <summary>Choose what the NEXT package holds; the machine wears that colour at once.</summary>
    public void SetType(PackageType t)
    {
        packageType = t;
        ApplyType();
        RefreshTypeTiles();
    }

    void RefreshTypeTiles()
    {
        foreach ((BaseTile tile, PackageType t) in typeTiles)
        {
            if (tile == null) continue;
            Color c = t == packageType ? Color.Lerp(typeBaseCols[tile], TypeActiveCol, 0.75f) : typeBaseCols[tile];
            tile.init = c;
            tile.background.color = c;
        }
    }

    /// <summary>The type's material on the body, as a runtime copy so the work glow can drive
    /// its `thecolor` without touching the shared asset.</summary>
    void ApplyType()
    {
        if (sr == null || typeMaterials == null) return;
        int i = (int)packageType;
        var src = i >= 0 && i < typeMaterials.Length ? typeMaterials[i] : null;
        if (src == null) return;
        if (bodyMat != null) Destroy(bodyMat);
        bodyMat = new Material(src);
        bodyCol = bodyMat.HasProperty(TheColorId) ? bodyMat.GetColor(TheColorId) : Color.white;
        sr.sharedMaterial = bodyMat;
        ApplyGlow();
    }

    void ApplyGlow()
    {
        if (bodyMat != null && bodyMat.HasProperty(TheColorId))
            bodyMat.SetColor(TheColorId, bodyCol * (1f + workRadiance * glow));
    }

    // ------------------------------------------------------------------ chip intake (IChipConsumer)

    public bool ChipIntakeActive => builtYet && enabled && !MarkedForDemolition;
    /// <summary>The cell under the entry — the only place chip gets in.</summary>
    public Vector2 ChipDropPoint => (Vector2)Entry.position + (Vector2)Entry.up * (BaseCell.Cs * 0.5f);
    public float ChipIntakeRadius => intakeRadius;
    /// <summary>Never bids against anyone for chip: nothing hauls here, so nothing is owed dibs.</summary>
    public int ChipAppeal(int sizeClass, int element) => 0;
    /// <summary>Chip-counting: quoted as 2 per chip whatever its size (a belt's tail lets go one
    /// chip per 2 of budget).</summary>
    public float ChipDemandSpace => ChipIntakeActive ? Room * 2f : 0f;
    public int InboundChipSpace { get => inboundChipSpace; set => inboundChipSpace = value; }
    /// <summary>Any chip, while the load has room — powered or not.</summary>
    public bool AcceptsChip(int sizeClass, int element) => Room > 0;
    /// <summary>Plumbing-fed: the fleet never fetches for it or detours to dump here.</summary>
    public bool OnDroneBoard => false;
    /// <summary>Only the entry: a belt ending elsewhere on the footprint is not this building's end.</summary>
    public bool AcceptsHandoverAt(Vector2 p) => InEntry(p);

    /// <summary>A Belt letting go in the entry cell, or a Collector standing against the entry
    /// pushing its pile — taken in at once. A handover from anywhere else is refused and the chip
    /// stays where it is.</summary>
    public bool TakeDelivered(OreChip chip)
    {
        if (chip == null || chip is Package || chip.Absorbing || chip.Fading || chip.Stored || !ChipIntakeActive) return false;
        Vector2 p = chip.transform.position;
        if (!InEntry(p) && !InEntryCollectorPile(p)) return false;
        return Load(chip);
    }

    bool InEntry(Vector2 p)
    {
        float r = Mathf.Max(0f, intakeRadius) + 0.05f;   // a belt's slot spread (0.065) sits inside the entry cell
        return (ChipDropPoint - p).sqrMagnitude <= r * r;
    }

    /// <summary>Is this point in the pile of a Collector "at the right entry point" — one whose
    /// footprint covers the cell just outside the entry?</summary>
    bool InEntryCollectorPile(Vector2 p)
    {
        Vector2 feeder = (Vector2)Entry.position - (Vector2)Entry.up * (BaseCell.Cs * 0.5f);
        var cols = Collector.All;
        for (int k = 0; k < cols.Count; k++)
        {
            var col = cols[k];
            if (col == null || !col.builtYet || !ChipConsumers.FootprintContains(col, feeder)) continue;
            float h = col.holdRadius * 1.5f;
            if (((Vector2)col.transform.position - p).sqrMagnitude <= h * h) return true;
        }
        return false;
    }

    /// <summary>One chip in: counted at once, then it travels — to the entry first if it comes
    /// from outside (a Collector's pile), then down onto its place on the heap, where its pip
    /// shows as it lands.</summary>
    bool Load(OreChip chip)
    {
        if (Room <= 0) return false;
        Vector2 from = chip.transform.position;
        chip.Store(this);   // ours from here: off every registry, body parked
        flights.Add(new Flight
        {
            chip = chip, from = from, pip = held,
            viaEntry = Vector2.Dot(from - (Vector2)Entry.position, Entry.up) < 0f,   // still outside the slot
        });
        held++;
        RefreshReadout();
        return true;
    }

    Vector2 PipPoint(int k)
    {
        if (raw == null) return positions != null && positions.Length > 0 && positions[0] != null ? (Vector2)positions[0].position : (Vector2)transform.position;
        var t = raw.transform;
        return k >= 0 && k < t.childCount ? (Vector2)t.GetChild(k).position : (Vector2)t.position;
    }

    void TickFlights(float dt)
    {
        if (flights.Count == 0) return;
        float dur = Mathf.Max(0.05f, intakeSeconds);
        bool any = false;
        for (int k = flights.Count - 1; k >= 0; k--)
        {
            var f = flights[k];
            f.t += dt / dur;
            if (f.chip == null || f.t >= 1f)
            {
                if (f.chip != null) Destroy(f.chip.gameObject);
                flights.RemoveAt(k);
                landed++;
                any = true;
                continue;
            }
            Vector2 to = PipPoint(f.pip), p;
            if (f.viaEntry)
            {
                const float Split = 0.45f;   // to the slot, then down the chute
                Vector2 slot = Entry.position;
                p = f.t < Split ? Vector2.Lerp(f.from, slot, Mathf.SmoothStep(0f, 1f, f.t / Split))
                                : Vector2.Lerp(slot, to, Mathf.SmoothStep(0f, 1f, (f.t - Split) / (1f - Split)));
            }
            else p = Vector2.Lerp(f.from, to, Mathf.SmoothStep(0f, 1f, f.t));
            var ct = f.chip.transform;
            ct.position = new Vector3(p.x, p.y, ct.position.z);
            f.chip.scaleMul = Mathf.Lerp(1f, 0.7f, f.t);   // down to pip size as it settles
        }
        if (any) RefreshLoad();
    }

    /// <summary>Chips still on their way in land at once (the building is going down or away).</summary>
    void FlushFlights()
    {
        for (int k = 0; k < flights.Count; k++)
        {
            if (flights[k].chip != null) Destroy(flights[k].chip.gameObject);
            landed++;
        }
        flights.Clear();
    }

    /// <summary>Loose chip at rest in the entry cell (the Hoover's spray, a nudge) gets in — on
    /// the building's own footprint, so no fleet dibs apply. Never a chip a drone has claimed or
    /// that is still being pulled across.</summary>
    void TickEntry(float dt)
    {
        entryT -= dt;
        if (entryT > 0f) return;
        entryT = 0.25f;
        if (Room <= 0) return;
        Vector2 pos = ChipDropPoint;
        float r2 = Mathf.Max(0f, intakeRadius) * Mathf.Max(0f, intakeRadius);
        for (int k = OreChip.all.Count - 1; k >= 0; k--)
        {
            var chip = OreChip.all[k];
            if (chip == null || chip.Absorbing || chip.Fading || chip.Stored) continue;
            if (chip.claimedBy != null || chip.PulledByPlayer || chip.PulledByCollector) continue;   // crossing, not landing
            if (chip.Age < 0.35f) continue;                                                      // let fresh drops pop in first
            if (chip.transform.InDungeon()) continue;
            if (((Vector2)chip.transform.position - pos).sqrMagnitude > r2) continue;
            if (!Load(chip)) break;
        }
    }

    // ------------------------------------------------------------------ charge → press → package

    void Update()
    {
        if (!builtYet) return;
        float dt = Time.deltaTime;
        if (bodyMat != null && sr != null && sr.sharedMaterial != bodyMat) sr.sharedMaterial = bodyMat;   // a rebuild's blueprint fill handed the authored one back
        TickEntry(dt);
        TickFlights(dt);
        TickOutput(dt);

        float glowTarget = 0f;
        switch (stage)
        {
            case Stage.Loading:
                // full, today's package not made, the exit clear, every chip landed → collect the energy
                if (held >= Cap && landed >= Cap && !DoneForToday && outPackage == null) stage = Stage.Charging;
                ReportEnergyDraw(0f);   // idle: the "no energy" sign only while the supply is empty
                break;

            case Stage.Charging:
            {
                float need = Mathf.Max(0f, energyPerPackage);
                if (bucket + 1e-4f < need)
                {
                    float step = Mathf.Min(Mathf.Min(ChargeRate * dt, Power.MaxDrawThisFrame(dt)), Mathf.Min(Power.Energy, need - bucket));
                    if (step > 0f && Power.Use(step)) bucket += step;
                    ReportEnergyDraw(ChargeRate);
                }
                float k = need > 1e-4f ? Mathf.Clamp01(bucket / need) : 1f;
                glowTarget = k;
                SqueezeHeap(k);
                if (bucket + 1e-4f >= need) BeginPress();
                break;
            }

            case Stage.Pressing:
                glowTarget = 1f;
                TickPress(dt);
                break;
        }
        glow = Mathf.MoveTowards(glow, glowTarget, dt / 0.35f);
        ApplyGlow();
    }

    /// <summary>The heap packs down toward position 0 as the charge builds.</summary>
    void SqueezeHeap(float k)
    {
        if (raw == null) return;
        float e = Mathf.SmoothStep(0f, 1f, k);
        Vector3 to = positions != null && positions.Length > 0 && positions[0] != null ? positions[0].localPosition : rawHome;
        raw.transform.localPosition = Vector3.Lerp(rawHome, to, e);
        raw.transform.localScale = rawScale * Mathf.Lerp(1f, 0.45f, e);
    }

    void BeginPress()
    {
        bucket = 0f;
        frameT = 0f;
        stage = Stage.Pressing;
        ClearEnergyStatus();
        RefreshLoad();
    }

    void ShowFrame(int i)
    {
        if (sr == null || frames == null || frames.Length == 0) return;
        sr.sprite = frames[Mathf.Clamp(i, 0, frames.Length - 1)];
    }

    /// <summary>Where the load is at a (fractional) frame: resting on a position, or riding the
    /// pusher between two. Also how far through the four legs it is (0..1).</summary>
    Vector3 LoadPoint(float f, out float progress)
    {
        int legs = positions != null ? positions.Length - 1 : 0;
        progress = 0f;
        if (legs <= 0) return positions != null && positions.Length > 0 && positions[0] != null ? positions[0].localPosition : Vector3.zero;
        for (int i = 0; i < legs; i++)
        {
            float a = i < legStartFrame.Length ? legStartFrame[i] : 0f;
            float b = i < legEndFrame.Length ? legEndFrame[i] : a + 1f;
            if (f <= a) { progress = i / (float)legs; return positions[i].localPosition; }
            if (f < b)
            {
                float u = Mathf.SmoothStep(0f, 1f, (f - a) / Mathf.Max(0.01f, b - a));
                progress = (i + u) / legs;
                return Vector3.Lerp(positions[i].localPosition, positions[i + 1].localPosition, u);
            }
        }
        progress = 1f;
        return positions[legs].localPosition;
    }

    void TickPress(float dt)
    {
        int n = frames != null ? frames.Length : 0;
        if (n == 0) { FinishPress(); return; }
        frameT += dt * Mathf.Max(0.1f, fps);
        ShowFrame(Mathf.Min((int)frameT, n - 1));

        if (frameT < releaseFrame)
        {
            if (dense != null)
            {
                dense.transform.localPosition = LoadPoint(frameT, out float prog);
                dense.transform.localScale = denseScale * Mathf.Lerp(1f, pressedScale, prog);
            }
        }
        else
        {
            if (outPackage == null && !releasing) Release();
            if (releasing && outPackage != null)
            {
                float u = Mathf.Clamp01((frameT - releaseFrame) / Mathf.Max(1f, releaseFrames));
                Vector3 from = positions != null && positions.Length > 0 ? positions[^1].position : transform.position;
                Vector3 p = Vector3.Lerp(from, Exit.position, Mathf.SmoothStep(0f, 1f, u));
                var pt = outPackage.transform;
                pt.position = new Vector3(p.x, p.y, pt.position.z);
                if (u >= 1f) releasing = false;
            }
        }
        if (frameT >= n) FinishPress();
    }

    /// <summary>The nugget becomes the package, at position 4.</summary>
    void Release()
    {
        if (dense != null) dense.SetActive(false);
        if (packagePrefab == null) return;
        Vector3 at = positions != null && positions.Length > 0 && positions[^1] != null ? positions[^1].position : transform.position;
        outPackage = Instantiate(packagePrefab, at, Quaternion.identity, GS.FindParent(GS.Parent.loot));
        outPackage.SetType(packageType);
        outPackage.Store(this);   // held in the machine until a belt takes it
        releasing = true;
    }

    void FinishPress()
    {
        if (outPackage == null && !releasing) Release();   // a strip shorter than releaseFrame still delivers
        if (outPackage != null)
        {
            var pt = outPackage.transform;
            pt.position = new Vector3(Exit.position.x, Exit.position.y, pt.position.z);
        }
        releasing = false;
        stage = Stage.Loading;
        held = 0;
        landed = 0;
        frameT = 0f;
        if (madeDay != SpawnManager.day) { madeDay = SpawnManager.day; madeToday = 0; }
        madeToday++;
        ShowFrame(0);
        RefreshLoad();
        RefreshReadout();
    }

    /// <summary>The waiting package goes onto a Belt tile in the cell outside the exit — any
    /// tile with room that doesn't push straight back in.</summary>
    void TickOutput(float dt)
    {
        if (outPackage == null || releasing) return;
        outT -= dt;
        if (outT > 0f) return;
        outT = 0.15f;
        var tile = Belt.At(BaseCell.Of((Vector2)Exit.position + (Vector2)Exit.up * (BaseCell.Cs * 0.5f)));
        if (tile == null || !tile.HasRoom) return;
        if (ChipConsumers.FootprintContains(this, BaseCell.Centre(tile.FrontCell))) return;
        outPackage.Unstore();
        if (tile.TryLoad(outPackage)) outPackage = null;
        else outPackage.Store(this);
    }

    // ------------------------------------------------------------------ visuals

    /// <summary>Snap the load's visuals to the state: the heap at position 0 (one pip per chip
    /// landed) while loading and charging, the nugget once the press runs.</summary>
    void RefreshLoad()
    {
        ReadPoses();
        bool pressing = stage == Stage.Pressing && builtYet;
        if (raw != null)
        {
            bool on = !pressing && landed > 0;
            if (stage != Stage.Charging)
            {
                raw.transform.localPosition = rawHome;
                raw.transform.localScale = rawScale;
            }
            var t = raw.transform;
            for (int k = 0; k < t.childCount; k++)
            {
                var pip = t.GetChild(k).gameObject;
                bool show = k < landed;
                if (pip.activeSelf != show) pip.SetActive(show);
            }
            if (raw.activeSelf != on) raw.SetActive(on);
        }
        if (dense != null)
        {
            bool on = pressing && frameT < releaseFrame && outPackage == null;
            if (on && positions != null && positions.Length > 0 && positions[0] != null && frameT <= 0f)
            {
                dense.transform.localPosition = positions[0].localPosition;
                dense.transform.localScale = denseScale;
            }
            if (dense.activeSelf != on) dense.SetActive(on);
        }
    }

    /// <summary>"n/25" over the machine while it still wants chip.</summary>
    void RefreshReadout() => ShowOreProgress(held, Cap, builtYet && enabled && stage == Stage.Loading && held < Cap);
}
