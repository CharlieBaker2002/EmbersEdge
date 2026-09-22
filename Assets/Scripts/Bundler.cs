using System.Collections;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// The Bundler — packs ore chips into BUNDLES for the ship economy. Bundles do nothing yet: a
/// finished one just sits in its lane (user rule 2026-09-18). Seven lanes (the authored children;
/// fill order = the <see cref="lanes"/> list = sibling order, Lane 1 first); a lane holds
/// <see cref="chipsPerBundle"/> (15) chips and turns them into one bundle over
/// <see cref="daysPerBundle"/> (2) day ends.
///
/// Getting chip in: ONE hopper, the <see cref="intake"/> child at the top middle. A Belt whose
/// exit cell is the hopper hands chip straight in (<see cref="TakeDelivered"/>); a belt ending
/// anywhere else on the footprint is NOT this building's end (<see cref="AcceptsHandoverAt"/>)
/// and stacks up instead of spilling. Any loose chip that comes to rest in the hopper (the
/// Hoover's spray, a Tube box above it) is taken on the hopper's 0.25 s cadence. Never the
/// drone fleet (<see cref="OnDroneBoard"/> false — a belt-fed machine, like the Belt itself).
/// Every chip counts as ONE whatever its size; each is absorbed into its place in the heap at
/// the TOP of its lane (the visible "goes into its lane"). Lanes fill IN ORDER: the first lane that isn't full and
/// isn't finished takes every chip until it holds 15, then the next.
///
/// Building: at the END OF EACH DAY (SpawnManager.OnNewDay — the tick every daily system uses,
/// fired the moment the wave is beaten) every full, unfinished lane is FED:
/// <see cref="energyPerBundlePerDay"/> (1) energy per bundle, drawn from the adjacent grid over
/// <see cref="feedSeconds"/> (2 s). Two feeds finish a bundle. A short grid feeds what it can:
/// the bill is cut to as many WHOLE bundles as the sources can cover inside the window (banked
/// energy AND rate, surge pools included) — the furthest-along lanes first, then lane order —
/// and the rest wait a day, so limited energy means more days, never a refusal. Energy a feed
/// drew but couldn't turn into a whole bundle (the grid fell through mid-feed) is banked toward
/// the next one. The verdict shows AHEAD of time, all day: the yellow "insufficient" sign while
/// some bundles would be left waiting (the "no energy" sign while the supply is empty).
///
/// Visuals (authored by Tools/Bundler Kit, never built at runtime — the script only shows, hides
/// and slides them): each lane carries three stage children. RAW: a loose heap of chip pips at
/// the TOP of the lane, one pip per chip held. DENSE: after the first feed the heap slides down
/// to the lane's centre and packs into a tight, hotter nugget. BUNDLE: after the last feed it
/// slides to the END of the lane (the scallop) and becomes the finished bundle — the Tiny
/// Store's look at full size.
/// </summary>
public class Bundler : Building, IChipConsumer
{
    [Header("Bundler")]
    [Tooltip("Chips one lane packs into a bundle (every chip counts as one, whatever its size).")]
    public int chipsPerBundle = 15;
    [Tooltip("Day ends a full lane must be fed before its bundle is finished.")]
    public int daysPerBundle = 2;
    [Tooltip("Energy each building bundle takes at every day end.")]
    public float energyPerBundlePerDay = 1f;
    [Tooltip("Seconds the day-end feed is spread over. Only as many bundles as the grid can cover inside this window (banked energy AND rate) are fed; the rest wait a day.")]
    public float feedSeconds = 2f;
    [Tooltip("Seconds a lane's chip takes to slide down to its next stage after a feed.")]
    public float stageMoveSeconds = 0.9f;
    [Tooltip("Loose chips at rest within this radius of the hopper are taken in; a belt or tube must hand over inside it.")]
    public float intakeRadius = 0.3f;

    [Tooltip("The hopper at the top middle — where belts feed in. Falls back to the building centre.")]
    [SerializeField] private Transform intake;
    [Tooltip("The lanes, in FILL order (Lane 1 fills first). Chips are absorbed toward these.")]
    [SerializeField] private Transform[] lanes;
    [Tooltip("Per lane: the RAW heap at the top of the lane — its children are the chip pips, shown one per chip held (child 0 first).")]
    [SerializeField] private GameObject[] raws;
    [Tooltip("Per lane: the DENSE nugget at the lane's centre — what the heap packs into after the first feed.")]
    [SerializeField] private GameObject[] denses;
    [Tooltip("Per lane: the finished bundle at the END of the lane (inactive until done). Its authored scale is the finished size.")]
    [SerializeField] private GameObject[] bundles;

    [HideInInspector] public int inboundChipSpace;

    public static readonly List<Bundler> all = new List<Bundler>();

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetRegistry()   // no-domain-reload: statics survive play-stop
    {
        all.Clear();
    }

    /// <summary>Seconds past the window the feed may keep drawing before it is abandoned
    /// (the grid fell through mid-feed — a store died). Nothing is credited then.</summary>
    const float FeedGraceSeconds = 3f;

    // per-lane state (survives death/rebuild: the component stays on the wreck)
    int[] chips;
    int[] fed;
    Vector3[] rawHome, rawScale, denseHome, denseScale, bundleScale;   // the authored poses (lane-local)
    Coroutine[] moveCo;
    float hopperT, statusT;
    /// <summary>Energy already drawn toward the next bundle (a feed that fell through mid-draw) —
    /// comes off the next feed.</summary>
    float feedCarry;
    float feedPaid;   // drawn so far by the feed in flight
    bool feeding;
    Coroutine feedCo;
    readonly List<int> feedLanes = new List<int>();
    System.Action newDay;

    public override bool ShowsEnergyIcons => true;     // the yellow "insufficient" / "no energy" signs carry the verdict (no bar)

    int LaneCount => lanes != null ? lanes.Length : 0;
    Transform Hopper => intake != null ? intake : transform;

    public override void Start()
    {
        base.Start();
        EnsureState();
        newDay = OnNewDay;
        if (SpawnManager.instance != null) SpawnManager.instance.OnNewDay += newDay;
        RefreshAllLanes();
    }

    public override void OnDestroy()
    {
        base.OnDestroy();
        if (SpawnManager.instance != null && newDay != null) SpawnManager.instance.OnNewDay -= newDay;
    }

    void EnsureState()
    {
        int n = LaneCount;
        if (chips == null || chips.Length != n) chips = new int[n];
        if (fed == null || fed.Length != n) fed = new int[n];
        if (bundleScale == null || bundleScale.Length != n)
        {
            rawHome = new Vector3[n]; rawScale = new Vector3[n];
            denseHome = new Vector3[n]; denseScale = new Vector3[n];
            bundleScale = new Vector3[n];
            moveCo = new Coroutine[n];
            for (int i = 0; i < n; i++)
            {
                var r = Raw(i); var d = Dense(i); var b = Bundle(i);
                rawHome[i] = r != null ? r.transform.localPosition : Vector3.zero;
                rawScale[i] = r != null ? r.transform.localScale : Vector3.one;
                denseHome[i] = d != null ? d.transform.localPosition : Vector3.zero;
                denseScale[i] = d != null ? d.transform.localScale : Vector3.one;
                bundleScale[i] = b != null ? b.transform.localScale : Vector3.one;
            }
        }
    }

    protected override void BEnable()
    {
        if (!all.Contains(this)) all.Add(this);
        ChipConsumers.Register(this);
        EnsureState();
        this.QA(RefreshAllLanes, 0f);   // after SwitchMonos has whitened every renderer (it tints AFTER BEnable)
    }

    protected override void BDisable()
    {
        all.Remove(this);
        ChipConsumers.Unregister(this);
        StopFeed();
        RefreshAllLanes();   // any slide in flight snaps to where it was heading
        ClearEnergyStatusImmediate();
    }

    // ------------------------------------------------------------------ lanes

    public bool LaneFull(int i) => chips[i] >= Mathf.Max(1, chipsPerBundle);
    public bool LaneDone(int i) => fed[i] >= Mathf.Max(1, daysPerBundle);
    /// <summary>Chips in a lane (0..chipsPerBundle).</summary>
    public int LaneChips(int i) => chips[i];
    /// <summary>Day ends a lane's bundle has been fed (0..daysPerBundle).</summary>
    public int LaneFed(int i) => fed[i];

    /// <summary>The lane taking chip now: the first that isn't full and isn't finished. -1 = none.</summary>
    public int FillLane
    {
        get
        {
            for (int i = 0; i < LaneCount; i++) if (!LaneDone(i) && !LaneFull(i)) return i;
            return -1;
        }
    }

    /// <summary>Chips the lanes can still take, all lanes together (the belt keeps feeding
    /// while any lane has room — the hopper routes each chip to the lane in turn).</summary>
    public int WantedChips
    {
        get
        {
            int w = 0;
            for (int i = 0; i < LaneCount; i++) if (!LaneDone(i)) w += Mathf.Max(0, Mathf.Max(1, chipsPerBundle) - chips[i]);
            return w;
        }
    }

    /// <summary>Full, unfinished lanes — the bundles the next day end feeds.</summary>
    public int BundlesBuilding
    {
        get
        {
            int n = 0;
            for (int i = 0; i < LaneCount; i++) if (LaneFull(i) && !LaneDone(i)) n++;
            return n;
        }
    }

    /// <summary>Finished bundles, sitting in their lanes.</summary>
    public int BundlesDone
    {
        get
        {
            int n = 0;
            for (int i = 0; i < LaneCount; i++) if (LaneDone(i)) n++;
            return n;
        }
    }

    // ------------------------------------------------------------------ chip intake (IChipConsumer)

    public bool ChipIntakeActive => builtYet && enabled;
    /// <summary>The hopper — the only place chip gets in.</summary>
    public Vector2 ChipDropPoint => Hopper.position;
    public float ChipIntakeRadius => intakeRadius;
    /// <summary>Never bids against anyone for chip: nothing hauls here, so nothing is owed dibs.</summary>
    public int ChipAppeal(int sizeClass, int element) => 0;
    /// <summary>Chip-counting: quoted as 2 per chip whatever its size (a belt's tail lets go
    /// one chip per 2 of budget, a small chip never counts as half of one).</summary>
    public float ChipDemandSpace => ChipIntakeActive ? WantedChips * 2f : 0f;
    public int InboundChipSpace { get => inboundChipSpace; set => inboundChipSpace = value; }
    /// <summary>Any chip, while a lane has room.</summary>
    public bool AcceptsChip(int sizeClass, int element) => WantedChips > 0;
    /// <summary>Belt-fed: the fleet never fetches for it or detours to dump here.</summary>
    public bool OnDroneBoard => false;
    /// <summary>Only the hopper: a belt ending elsewhere on the tray is not this building's end.</summary>
    public bool AcceptsHandoverAt(Vector2 p) => InHopper(p);

    /// <summary>A Belt letting go at the hopper (or a Tube box above it) — taken into the lane
    /// in turn at once. A handover anywhere else (a Collector beside the tray, a belt into its
    /// side) is refused and the chip stays where it is.</summary>
    public bool TakeDelivered(OreChip chip)
    {
        if (chip == null || chip.Absorbing || chip.Fading || chip.Stored || !ChipIntakeActive) return false;
        if (!InHopper(chip.transform.position)) return false;
        return Load(chip);
    }

    bool InHopper(Vector2 p)
    {
        float r = Mathf.Max(0f, intakeRadius) + 0.05f;   // a belt's slot spread (0.065) sits inside the hopper cell
        return ((Vector2)Hopper.position - p).sqrMagnitude <= r * r;
    }

    /// <summary>One chip into the lane in turn: counted at once, and the chip eases toward its
    /// place in the heap at the TOP of the lane and shrinks away (OreChip.AbsorbInto — the visible
    /// "goes into its lane"); its pip shows as it lands.</summary>
    bool Load(OreChip chip)
    {
        int lane = FillLane;
        if (lane < 0 || lanes[lane] == null) return false;
        chips[lane]++;
        chip.AbsorbInto(PipSlot(lane, chips[lane] - 1), 0f);
        this.QA(() => RefreshLane(lane), 0.3f);   // the absorb takes 0.35 s
        return true;
    }

    /// <summary>Where a lane's k-th chip lands: its pip in the raw heap (the heap, then the lane,
    /// when the prefab has no such pip).</summary>
    Transform PipSlot(int lane, int k)
    {
        var raw = Raw(lane);
        if (raw == null) return lanes[lane];
        return k >= 0 && k < raw.transform.childCount ? raw.transform.GetChild(k) : raw.transform;
    }

    /// <summary>Loose chip at rest in the hopper (the Hoover's spray, a nudge) gets in — on the
    /// building's own footprint, so no fleet dibs apply (the Tube's on-top rule). Never a chip
    /// a drone has claimed or that is still being pulled across.</summary>
    void TickHopper(float dt)
    {
        hopperT -= dt;
        if (hopperT > 0f) return;
        hopperT = 0.25f;
        if (WantedChips <= 0) return;
        Vector2 pos = Hopper.position;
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

    // ------------------------------------------------------------------ the day-end feed

    float Window => Mathf.Max(0.05f, feedSeconds);
    float PerBundle => Mathf.Max(0f, energyPerBundlePerDay);

    /// <summary>How many of <paramref name="building"/> bundles the adjacent sources can feed
    /// INSIDE the window. Both must hold: the energy is banked, and the rate (plus any surge
    /// pool) can hand it over in the window — the lesser of the two is what the grid could
    /// actually pay in one feed. Whole bundles only; energy already banked toward one counts.</summary>
    int Affordable(int building)
    {
        float per = PerBundle;
        if (building <= 0 || per <= 1e-4f) return Mathf.Max(0, building);
        float budget = Mathf.Min(Power.Energy, Power.PeekMaxDraw(Window)) + feedCarry;
        return Mathf.Min(building, Mathf.FloorToInt((budget + 1e-4f) / per));
    }

    /// <summary>The day tick: feed as many full, unfinished lanes as the grid can cover in the
    /// window — the furthest along first (a bundle one feed from done beats a fresh one), then
    /// lane order. The rest wait a day (the sign has been up all day, see TickStatus).</summary>
    void OnNewDay()
    {
        if (!builtYet || !enabled || feeding) return;
        int k = Affordable(BundlesBuilding);
        if (k <= 0) return;
        feedLanes.Clear();
        for (int i = 0; i < LaneCount; i++) if (LaneFull(i) && !LaneDone(i)) feedLanes.Add(i);
        feedLanes.Sort((a, b) => fed[a] != fed[b] ? fed[b].CompareTo(fed[a]) : a.CompareTo(b));
        feedLanes.RemoveRange(k, feedLanes.Count - k);
        feedCo = StartCoroutine(FeedCo(Mathf.Max(0f, k * PerBundle - feedCarry)));
    }

    /// <summary>Draws the bill evenly across the window (paced against the grid's per-frame
    /// caps), then credits one day to the lanes on the bill — as many as were actually paid for.</summary>
    IEnumerator FeedCo(float need)
    {
        feeding = true;
        feedPaid = 0f;
        float t = 0f, window = Window;
        while (feedPaid + 1e-4f < need)
        {
            float dt = Time.deltaTime;
            t += dt;
            if (t > window + FeedGraceSeconds) break;   // the grid fell through mid-feed: credit what was paid for
            float want = Mathf.Min(need * Mathf.Clamp01(t / window) - feedPaid, Power.MaxDrawThisFrame(dt), Power.Energy);
            if (want > 1e-5f && Power.Use(want)) feedPaid += want;
            yield return null;
        }
        EndFeed();
    }

    /// <summary>One day to every lane on the bill the energy in hand (this feed's draw + what
    /// was banked) covers whole, in bill order; the remainder stays banked for the next feed.</summary>
    void EndFeed()
    {
        feeding = false;
        feedCo = null;
        float per = PerBundle, have = feedPaid + feedCarry;
        feedPaid = 0f;
        int credit = per <= 1e-4f ? feedLanes.Count : Mathf.Min(feedLanes.Count, Mathf.FloorToInt((have + 1e-3f) / per));
        feedCarry = have - credit * per;
        if (feedCarry < 1e-3f) feedCarry = 0f;
        for (int k = 0; k < credit; k++)
        {
            int i = feedLanes[k];
            if (i < 0 || i >= LaneCount || LaneDone(i)) continue;
            fed[i]++;
            Advance(i);
        }
        feedLanes.Clear();
    }

    void StopFeed()
    {
        if (feedCo != null) StopCoroutine(feedCo);
        feedCo = null;
        feeding = false;
        feedCarry += feedPaid;   // cut short (the building died mid-feed): what was drawn stays banked
        feedPaid = 0f;
        feedLanes.Clear();
    }

    /// <summary>The standing verdict on the NEXT feed, shown all day: nothing while there is no
    /// bill or the grid covers all of it; the yellow "insufficient" sign while it has energy but
    /// some bundles would be left waiting; the "no energy" sign while the supply is empty.</summary>
    void TickStatus(float dt)
    {
        statusT -= dt;
        if (statusT > 0f) return;
        statusT = 0.2f;
        int n = BundlesBuilding;
        if (n <= 0 || feeding || Affordable(n) >= n) { ReportEnergyDraw(0f); return; }   // no sign (the "no energy" sign only while the supply is empty)
        if (StatusEnergy <= 1e-3f) ReportEnergyDraw(n * PerBundle / Window);             // empty: "no energy"
        else ReportInsufficientEnergy();                                                 // has energy, some bundles will wait: yellow
    }

    void Update()
    {
        if (!builtYet) return;
        float dt = Time.deltaTime;
        TickHopper(dt);
        TickStatus(dt);
    }

    // ------------------------------------------------------------------ visuals

    static GameObject At(GameObject[] a, int i) => a != null && i >= 0 && i < a.Length ? a[i] : null;
    GameObject Raw(int i) => At(raws, i);
    GameObject Dense(int i) => At(denses, i);
    GameObject Bundle(int i) => At(bundles, i);

    void RefreshAllLanes()
    {
        if (chips == null) return;
        for (int i = 0; i < LaneCount; i++) RefreshLane(i);
    }

    /// <summary>Where the dense nugget sits for the lane's feed count: its authored centre spot
    /// after the first feed, then (only when a bundle takes more than two feeds) evenly on
    /// toward the end of the lane.</summary>
    Vector3 DensePos(int i)
    {
        int days = Mathf.Max(1, daysPerBundle);
        if (days <= 2) return denseHome[i];
        var b = Bundle(i);
        Vector3 end = b != null ? b.transform.localPosition : Vector3.zero;
        return Vector3.Lerp(denseHome[i], end, Mathf.Clamp01((fed[i] - 1) / (float)(days - 1)));
    }

    /// <summary>Snap the lane's visuals to its state (ends any slide): the raw heap at the top
    /// while unfed (one pip per chip held), the dense nugget mid-lane once fed, the finished
    /// bundle at the end once done.</summary>
    void RefreshLane(int i)
    {
        if (chips == null || i < 0 || i >= chips.Length) return;
        if (moveCo[i] != null) { StopCoroutine(moveCo[i]); moveCo[i] = null; }
        bool done = LaneDone(i), packed = !done && fed[i] > 0;
        var raw = Raw(i);
        if (raw != null)
        {
            bool on = !done && !packed && chips[i] > 0;
            raw.transform.localPosition = rawHome[i];
            raw.transform.localScale = rawScale[i];
            if (on)
            {
                var t = raw.transform;
                for (int k = 0; k < t.childCount; k++)
                {
                    var pip = t.GetChild(k).gameObject;
                    bool show = k < chips[i];
                    if (pip.activeSelf != show) pip.SetActive(show);
                }
            }
            if (raw.activeSelf != on) raw.SetActive(on);
        }
        var dense = Dense(i);
        if (dense != null)
        {
            dense.transform.localPosition = DensePos(i);
            dense.transform.localScale = denseScale[i];
            if (dense.activeSelf != packed) dense.SetActive(packed);
        }
        var bundle = Bundle(i);
        if (bundle != null)
        {
            bundle.transform.localScale = bundleScale[i];
            if (bundle.activeSelf != done) bundle.SetActive(done);
        }
    }

    /// <summary>A feed just landed on the lane: slide what it shows down to the next stage.</summary>
    void Advance(int i)
    {
        if (moveCo[i] != null) StopCoroutine(moveCo[i]);
        moveCo[i] = isActiveAndEnabled ? StartCoroutine(AdvanceCo(i)) : null;
        if (moveCo[i] == null) RefreshLane(i);
    }

    /// <summary>The stage slide: the shown stage (the raw heap on the first feed, the nugget
    /// after) glides down the lane to where the next one sits, packing tighter as it goes, then
    /// hands over to it with a small pop. Ends in <see cref="RefreshLane"/> — the snap a cut-short
    /// slide gets too.</summary>
    IEnumerator AdvanceCo(int i)
    {
        bool done = LaneDone(i);
        var dense = Dense(i);
        var from = fed[i] <= 1 ? Raw(i) : dense;
        var to = done ? Bundle(i) : dense;
        if (from != null && to != null && from.activeSelf)
        {
            Vector3 p0 = from.transform.localPosition, s0 = from.transform.localScale;
            Vector3 p1 = done ? to.transform.localPosition : DensePos(i);
            float pack = from == to ? 1f : from == dense ? 0.7f : 0.45f;   // the heap packs hardest
            float dur = Mathf.Max(0.05f, stageMoveSeconds);
            for (float t = 0f; t < dur; t += Time.deltaTime)
            {
                float e = Mathf.SmoothStep(0f, 1f, t / dur);
                from.transform.localPosition = Vector3.Lerp(p0, p1, e);
                from.transform.localScale = s0 * Mathf.Lerp(1f, pack, e);
                yield return null;
            }
            if (from != to)
            {
                from.SetActive(false);
                Vector3 s1 = done ? bundleScale[i] : denseScale[i];
                to.transform.localPosition = p1;
                to.transform.localScale = s1 * 0.6f;
                to.SetActive(true);
                const float Pop = 0.25f;
                for (float t = 0f; t < Pop; t += Time.deltaTime)
                {
                    float u = t / Pop - 1f;
                    to.transform.localScale = s1 * Mathf.LerpUnclamped(0.6f, 1f, 1f + 2.70158f * u * u * u + 1.70158f * u * u);   // easeOutBack
                    yield return null;
                }
            }
        }
        moveCo[i] = null;
        RefreshLane(i);
    }
}
