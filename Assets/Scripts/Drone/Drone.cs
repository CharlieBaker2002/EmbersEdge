using System.Collections;
using UnityEngine;

/// <summary>
/// Worker drone. Lives at a DroneDock (its resident home), carries one charge of energy per
/// day and spends it on its job: repairing buildings (no equipment), drilling ore (drill),
/// hauling loot (bag) or crewing a vehicle (pilot).
///
/// COLONY MODEL: drones are never clicked or ordered directly. The player expresses intent in
/// the world — forge kit at a workshop, mark ore for deconstruction (click-hold), fill telepad
/// request slots — and spare drones take the jobs themselves (TryDispatchWork is the job board).
///
/// Aggro rule: a drone only reads as an enemy target while it is HOLDING something —
/// dungeon-side that is opt-in via MinePathManager.RegisterAllyTarget, base-side it is
/// opt-out via BasePathManager.UntargetableAllies (the base seeds every allies-parent child).
/// Empty drones take evasive action instead: run to the player (dungeon) or (0,0) (base).
///
/// NOTE ON INHERITANCE: AllyAI's rally/group behaviour is deliberately neutralised — the
/// Update override skips AllyAI's NewTarget timer (home == null would NRE), OnClick does not
/// group-join, and OnDeath is re-implemented (AllyAI's dereferences home).
/// </summary>
public class Drone : AllyAI, IOnDeath
{
    public enum State
    {
        Docked, ReturningToDock, Evading,
        RepairSweep, TravelToPad, DeployedTravel, Drilling, Collecting, Fleeing, RallyFight,
        ShuttleHome, DumpLoot, TravelToStation, WaitingAtStation, BoardingVehicle, HealVehicle,
        Loitering, Chatting, MineBaseOre, Playing, FetchKit, PadPause, Demolishing, BatteryWork,
    }

    [Header("Drone")]
    [Tooltip("Movement force per physics tick (scaled by DroneManager haste and actRate).")]
    public float moveForce = 2f;
    [Tooltip("Whole-drone animation frames (body/prop), cycled while powered.")]
    public Sprite[] frames;
    public float frameRate = 10f;
    [Tooltip("Talking body animation (an emote's beat) = frames 0,1,2, a pause, 2,1,0, a pause (steps at frameRate). Seconds each pause holds. Otherwise the drone runs its plain frame cycle.")]
    public float talkAnimPause = 0.3f;

    [Tooltip("Repair speed in hp/second at haste 1 (energy billed per hp actually applied).")]
    public float repairRate = 5f;

    [HideInInspector] public State state = State.Docked;
    [HideInInspector] public DroneDock dock;
    [HideInInspector] public int dockSlot;
    [HideInInspector] public DroneEquipment equipment = DroneEquipment.None;
    [Tooltip("The BASE-side telepad this drone is deployed through — set by the dive-time slot fill, cleared on recall.")]
    [HideInInspector] public Telepad assignedPad;
    [HideInInspector] public PilotedVehicle pilotOf;
    Vector2 padPauseSpot;   // landing spot held during the post-return breather
    float padPauseT;
    FactoryPilotStation waitingStation;
    EquipmentWorkshop waitingWorkshop;
    // kit-swap errand: fly to the OLD kit's home workshop, hand it back, then continue to the
    // new kit's workshop — swaps never strand equipment on the ground
    EquipmentWorkshop pendingWorkshop;
    bool returningKit;

    [Header("Drilling")]
    [Tooltip("How far (in cells) a drill drone scans for its next wall.")]
    public int drillScanRadius = 8;

    Building repairTarget;
    Vector2 repairSpot;      // per-drone hover point fanned around repairTarget so a crew spreads out
    Building demolishTarget;
    float repairTickTimer;
    [HideInInspector] public DroneDrillBit drillBit;
    [HideInInspector] public SackWobble sack;

    // ---- cargo (bag drones) ----
    struct CargoEntry
    {
        public int kind;        // 0 chip, 2 payload item (battery / drone equipment)
        public int space;
        public int sizeClass;   // chips only
        public int element;     // chips (-1 plain, else ore 0..3)
        public bool refined;    // chips: came out of a Refiner split (the Refiner won't take it back)
        public GameObject payload;
    }
    readonly System.Collections.Generic.List<CargoEntry> cargo = new System.Collections.Generic.List<CargoEntry>();
    int cargoSpaceUsed;
    OreChip chipTarget;
    Battery batteryTarget;
    DroneEquipmentItem equipmentTarget;
    // unreachable-loot watchdog (Collect): net displacement sampled while chasing — pinned
    // against rock chasing something the A* can't route to means give the target up
    Component stuckWatch;
    Vector2 stuckWatchPos;
    float stuckWatchT;

    // ---- battery-station logistics (base-side bag drones, see TickBatteryWork) ----
    enum BatteryTask { None, PickupForStation, DeliverToStation, GatherChips, DeliverChips, PickupReturn, DeliverReturn, PickupForPad, DeliverToPad, BailToStation, PickupForUpgrade, DeliverUpgrade }
    BatteryTask batteryTask;
    Battery batteryHaul;          // claimed battery: loose/pad-slotted (charge run) or in a station (return run)
    Battery upgradeTarget;        // pad-upgrade run: the drained slotted battery being traded out
    BatteryStation stationTarget;
    EnergyPad padTarget;          // distribution destination (BatteryDistribution.FindPlacement)
    IChipConsumer chipConsumer;   // chip-run customer (station grinders today; walls/ammo/refiner tomorrow)
    OreChip consumerChipTarget;   // chip currently being fetched for it
    int chipsForConsumerSpace;    // earmarked chip space (credited to InboundChipSpace at the CLAIM)
    int pendingChipSpace;         // the claimed-but-unswallowed chip's share of that earmark
    Battery carriedBattery;       // physically riding under the drone (deactivated)
    // BAG BATCH: extra flat batteries stowed in the sack on a station run (bag drones haul
    // several per trip; the hand slot above stays the one the swap dance works with)
    readonly System.Collections.Generic.List<Battery> batteryBatch
        = new System.Collections.Generic.List<Battery>();
    float kitScanT;               // throttled "was I summoned for equipment?" check mid-battery-work

    /// <summary>Carried batteries leave Battery.all (deactivated) — expose them so the
    /// distribution planner can still count one toward its home pad mid-flight.</summary>
    public Battery Carried => carriedBattery;
    /// <summary>Bag-batched batteries riding to a station (deactivated, like <see cref="Carried"/>).</summary>
    public System.Collections.Generic.IReadOnlyList<Battery> BatchCarried => batteryBatch;

    // per-drone excavation heading: seeded outward through the pad on first deploy, then only
    // nudged a few degrees per broken tile — lines stay roughly straight instead of scribbly
    float headingDeg;
    bool headingSeeded;
    /// <summary>Deploy-order spoke dealer — spreads drill headings across the map.</summary>
    static int spokeCounter;
    /// <summary>Fleet-wide soft claims on drill target cells — two drills never chew the same wall.</summary>
    static readonly System.Collections.Generic.Dictionary<Vector3Int, Drone> drillClaims
        = new System.Collections.Generic.Dictionary<Vector3Int, Drone>();
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetSpokeCounter()   // no-domain-reload: statics survive play-stop
    {
        spokeCounter = 0;
        drillClaims.Clear();
    }

    void ReleaseDrillClaim()
    {
        if (hasDrillTarget && drillClaims.TryGetValue(drillTarget, out var owner) && owner == this)
            drillClaims.Remove(drillTarget);
    }
    bool hasDrillTarget;
    Vector3Int drillTarget;
    Vector2 drillApproach;
    // approach watchdog: FindDrillTarget only proves a face is EXPOSED, not REACHABLE — a wall
    // seen across an unconnected cavity would otherwise be shoved at forever
    float drillBestDist;
    float drillStallTimer;
    float noTargetTimer;
    readonly System.Collections.Generic.List<(Vector3Int cell, float until)> drillBlacklist
        = new System.Collections.Generic.List<(Vector3Int cell, float until)>();
    float rallyBuffTimer;
    bool rallyBuffed;

    /// <summary>actRate for visual pacing (drill spin etc.) — floor keeps animations alive under slows.</summary>
    public float ActRateVisible => Mathf.Max(0.2f, actRate);

    /// <summary>A full charge (user rule 2026-09-14: 10). Every tariff on DroneManager is in
    /// these units — one full charge is still one day's work.</summary>
    public const float MaxEnergy = 10f;
    /// <summary>0..MaxEnergy. Refilled only by the dock.</summary>
    [HideInInspector] public float energy = MaxEnergy;

    int cargoUnits;
    public int CargoUnits => cargoUnits;
    public bool HasCargo => cargoUnits > 0;

    float threatTimer;
    bool threatened;
    bool baseZoneHot;   // enemies within RallyLeash of the (0,0) base rally point (0.3s cadence)
    float repathTimer;
    Vector2 pathPoint;   // current A* waypoint — steered at LIVE each tick (never a frozen direction)
    bool pathValid;
    bool pathDirect;     // target in direct line of sight — home on the live point, skip the A*
    // PERF (2026-09-13 profiler): the chip-job scans are the dear part of the job board and every
    // idle drone polls the board every fixed tick — after a scan finds nothing, this drone skips
    // the chip legs for a beat (the battery legs are throttled fleet-wide already).
    float chipSearchT;
    void StampChipMiss() => chipSearchT = Time.time + 0.3f + Random.value * 0.2f;
    float frameTimer;
    int frameIndex;
    int sweepStep = -1;                             // position in the talking sweep (-1 = restart from frame 0)
    float emoteUntil = float.NegativeInfinity;      // an emote is BODY animation now: the sweep plays until this time
    /// <summary>Saying something (the window a speech bubble used to be up for).</summary>
    public bool Communicating => Time.time < emoteUntil;

    // ---- idle personality ----
    // Two dials rolled once per drone — how soon it gets bored at the dock, and how much it
    // seeks company. Stroll length and emote frequency lean on the same two numbers so each
    // drone reads as one consistent character rather than uniform noise.
    float restless, chatty;
    float idleTimer;
    float sleepMumbleT;
    Vector2 loiterPoint;
    float loiterPauseT;
    bool loiterSightseeing;
    [HideInInspector] public Drone chatPartner;
    bool chatInitiator;
    bool chatQuick;               // passing "hi" (5-10s) vs a proper seek-out natter
    Vector2 chatSpot;
    float chatBeat, chatEndT;
    int chatBeatCount;
    float greetReadyT;            // Time.time gate so the same pair doesn't re-hi forever
    float hiScanT;
    // cards: the host holds the table (players list, centre, turn clock); members only hold
    // a host ref + their seat angle, so any one drone dropping out never strands the rest
    Drone cardHost;
    System.Collections.Generic.List<Drone> cardPlayers;
    Vector2 cardCenter;
    float cardSeatAng;
    float cardEndT, cardBeatT;
    int cardTurn;
    DroneSpeechBubble bubble;

    // ---- self-assigned jobs (colony model) ----
    Ore oreTarget;                 // marked tile this drone is deconstructing
    float oreTickT;
    DroneEquipmentItem fetchItem;  // ground kit this drone claimed

    public bool Charged => energy > 1e-3f;

    protected override void Start()
    {
        base.Start();
        // Neutralise AllyAI's rally wander: follow-mode never dereferences home, stopSkr blocks
        // the teleporting SkrSkr catch-up, and the huge resetTimer stops NewTarget re-runs.
        mode = Mode.follow;
        stopSkr = true;
        resetTimer = float.MaxValue;
        BasePathManager.UntargetableAllies.Add(transform);   // empty-handed = invisible to enemies
        // Speed lives on DroneManager — the prefab-serialized moveForce/maxVelocity are stale.
        moveForce = DroneManager.DroneMoveForce;
        if (AS != null) AS.maxVelocity = DroneManager.DroneMaxVelocity;
        // personality seeds + staggered first stroll so a fresh dock doesn't move in lockstep
        restless = Random.value;
        chatty = Random.value;
        idleTimer = NextIdleDelay() * Random.Range(0.3f, 1f);
        sleepMumbleT = Random.Range(8f, 20f);
        drillBit = GetComponentInChildren<DroneDrillBit>(true);
        sack = GetComponentInChildren<SackWobble>(true);
        // Capacity lives on DroneManager (derived from the drill economy) — the prefab's
        // serialized maxSpace is stale, same deal as moveForce/maxVelocity above.
        if (sack != null) sack.maxSpace = DroneManager.BagCapacity;
        SetEquipment(equipment);   // sync child visuals with whatever was authored/serialized
        RunPersistent(Brain);
    }

    /// <summary>Swap the drone's kit. Physical kit being replaced (drill/bag) drops as a world
    /// item where the drone stands — recoverable, haulable — unless the caller already banked
    /// it (workshop return: <paramref name="dropReplaced"/> false). Child visuals follow.</summary>
    public virtual void SetEquipment(DroneEquipment kind, bool dropReplaced = true)
    {
        if (kind != equipment && (equipment == DroneEquipment.Drill || equipment == DroneEquipment.Bag))
        {
            if (equipment == DroneEquipment.Bag && HasCargo)
                DumpCargoAt(transform.position);   // cargo can't exist without the bag holding it
            if (dropReplaced)
                DroneEquipmentItem.Spawn(equipment, transform.position + GS.RandCircle(0.2f, 0.5f));
        }
        equipment = kind;
        // single-use kit: a fresh drill has its whole capacity ahead of it, a fresh bag is unused
        // (and gets a fresh daily haul quota — the old one belonged to the bag that broke)
        if (kind == DroneEquipment.Drill) drillWear = 0f;
        if (kind == DroneEquipment.Bag) { bagUsed = false; hauledSpaceToday = 0; }
        if (kind != DroneEquipment.Drill) ReleaseOre();   // mining needs the drill
        if (drillBit != null) drillBit.gameObject.SetActive(kind == DroneEquipment.Drill);
        if (sack != null) sack.gameObject.SetActive(kind == DroneEquipment.Bag);
    }

    // ------------------------------------------------------------------ single-use kit

    // Drills and bags are CONSUMABLES: a drill breaks once it has chewed DroneManager.drillCapacity
    // energy-worth of rock (block costs accrue across dives — it survives a recall with wear
    // left); a bag breaks the first time it is EMPTIED after having carried anything (the
    // dungeon hauler's dump at base, the base hauler's one big emptying — see TickBatteryWork,
    // which now fills the bag across customers before delivering). No free replacement: the
    // workshops forge new ones and the colony re-kits from stock.
    float drillWear;
    bool bagUsed;

    /// <summary>Accrue drill wear for work just done; true when the drill broke (state already set).</summary>
    bool WearDrill(float cost)
    {
        if (equipment != DroneEquipment.Drill) return false;
        drillWear += Mathf.Max(0f, cost);
        if (drillWear + 1e-4f < DroneManager.DrillCapacity) return false;
        BreakKit();
        return true;
    }

    /// <summary>An emptied bag that has done its one haul is spent; true when it broke (state set).</summary>
    bool MaybeBreakBag()
    {
        if (equipment != DroneEquipment.Bag || !bagUsed || HasCargo) return false;
        BreakKit();
        return true;
    }

    /// <summary>The kit comes apart: no ground drop, no restock, no refund — a puff, a grumble,
    /// and the drone carries on bare (dungeon: back to the pad hub; base: the job board).</summary>
    void BreakKit()
    {
        if (equipment != DroneEquipment.Drill && equipment != DroneEquipment.Bag) return;
        if (equipment == DroneEquipment.Drill)
        {
            StopDrillVisual();
            ReleaseDrillClaim();
            hasDrillTarget = false;
            ReleaseOre();
        }
        SetEquipment(DroneEquipment.None, dropReplaced: false);
        drillWear = 0f;
        bagUsed = false;
        Emote(DroneEmote.Grumble, 2f);
        SpawnStrikeRing.Ring(transform.position, 0.8f, 0.3f);
        if (transform.InDungeon()) state = State.DeployedTravel;
        else if (!TryDispatchWork()) GoLoiter();
    }

    /// <summary>A workshop hands over fresh kit; the drone takes the next job on the board.</summary>
    public void TakeEquipment(DroneEquipment kind)
    {
        waitingWorkshop = null;
        SetEquipment(kind);
        if (!TryDispatchWork()) GoLoiter();
    }

    /// <summary>Fly to a workshop and queue for kit — it's handed over on arrival.</summary>
    public void WaitAt(EquipmentWorkshop workshop)
    {
        waitingWorkshop = workshop;
        returningKit = false;   // this is always the COLLECT leg (TryClaim entry)
        state = State.WaitingAtStation;
    }

    /// <summary>Arrived at the OLD kit's home workshop: bank the kit (cargo spills here first —
    /// it can't exist without the bag), then continue the errand to the new kit's workshop.</summary>
    void FinishKitReturn()
    {
        var home = waitingWorkshop;
        returningKit = false;
        waitingWorkshop = null;
        if (home != null && home.produces == equipment &&
            (equipment == DroneEquipment.Drill || equipment == DroneEquipment.Bag))
        {
            home.Restock();
            SetEquipment(DroneEquipment.None, dropReplaced: false);
        }
        var next = pendingWorkshop;
        pendingWorkshop = null;
        if (next != null) next.TryClaim(this);
        else if (!TryDispatchWork()) GoLoiter();
    }

    /// <summary>Detach from whatever job/station held this drone. Any queued kit-swap errand is
    /// forgotten — the newest situation always wins.</summary>
    protected void LeaveCurrentRole(bool keepPad = false)
    {
        BreakChat();
        LeaveCards();
        ReleaseFetch();
        ReleaseCollectTarget();   // chip claims must not outlive the job
        if (waitingStation != null) { waitingStation.LeaveQueue(this); waitingStation = null; }
        if (waitingWorkshop != null) { waitingWorkshop.LeaveQueue(this); waitingWorkshop = null; }
        ReleaseBatteryWork();
        pendingWorkshop = null;
        returningKit = false;
        if (pilotOf != null) pilotOf.RemovePilot(this);
        if (!keepPad) assignedPad = null;
        if (!keepPad) ReleaseOre();
        if (equipment == DroneEquipment.Pilot) SetEquipment(DroneEquipment.None);
    }

    /// <summary>Player-ordered scrapping (dock roster UI): the kit is DESTROYED outright — no
    /// ground drop, no workshop restock, no refund. Bag cargo spills where the drone floats (it
    /// can't exist without the bag); a parked pilot pops out beside its hull first (boarding
    /// deactivated it, so the brain needs the OnThaw relaunch).</summary>
    public void DestroyEquipment()
    {
        if (equipment == DroneEquipment.None) return;
        if (pilotOf != null && !gameObject.activeInHierarchy)
        {
            transform.position = pilotOf.transform.position + GS.RandCircle(0.4f, 0.8f);
            gameObject.SetActive(true);
            OnThaw();
        }
        LeaveCurrentRole(keepPad: true);   // vehicle/station/battery ties cut; deployment binding survives
        ReleaseDrillClaim();
        hasDrillTarget = false;
        SetEquipment(DroneEquipment.None, dropReplaced: false);
        Emote(DroneEmote.Grumble, 2f);
        if (!Charged && !transform.InDungeon()) assignedPad = null;   // flat: dock, not the pad
        state = transform.InDungeon() ? State.DeployedTravel
            : assignedPad != null ? State.TravelToPad : State.ReturningToDock;
    }

    /// <summary>Queue at a station (factory with no free seat / workshop with no stock).</summary>
    public void WaitAt(FactoryPilotStation station)
    {
        waitingStation = station;
        state = State.WaitingAtStation;
    }

    protected override void Update()
    {
        // Deliberately NOT calling base.Update(): AllyAI's timer would call NewTarget (home is
        // null). Unit-level bookkeeping we still want is done directly.
        CarryOutShieldDisplay();
        PlaceStats();
        AnimateFrames();
    }

    /// <summary>The drone's work side (drill) hangs at local -Y, so facing something means
    /// pointing the underside at it; the bag on its back trails behind naturally. The turn is
    /// rate-capped (DroneManager.DroneTurnSpeed) so the body sweeps around instead of snapping.</summary>
    void FaceDir(Vector2 dir)
    {
        if (dir.sqrMagnitude < 1e-4f) return;
        Quaternion target = Quaternion.LookRotation(Vector3.forward, -dir);
        transform.rotation = Quaternion.RotateTowards(transform.rotation, target,
            DroneManager.DroneTurnSpeed * Time.deltaTime);
    }

    /// <summary>Body animation (user rule 2026-09-13, swapped on request). TALKING (an Emote's
    /// window — what the speech bubble used to mark): the sweep — frames 0,1,2, a pause, 2,1,0,
    /// a pause — stepping at frameRate, the pauses holding talkAnimPause seconds. OTHERWISE the
    /// plain frame cycle at the authored pace. Flat drones sit on frame 0.</summary>
    void AnimateFrames()
    {
        if (frames == null || frames.Length == 0 || sr == null) return;
        if (!Charged)
        {
            sr.sprite = frames[0];
            sweepStep = -1;
            return;
        }
        float dt = Time.deltaTime * Mathf.Max(0.2f, actRate);
        if (!Communicating)
        {
            frameTimer += dt * frameRate;
            if (frameTimer >= 1f)
            {
                frameTimer -= 1f;
                frameIndex = (frameIndex + 1) % frames.Length;
                sr.sprite = frames[frameIndex];
            }
            sweepStep = -1;   // the next beat's sweep starts from frame 0
            return;
        }
        // sweep positions: 0..top = frames 0..top | top+1 = pause | top+2..2top+2 = frames top..0 | 2top+3 = pause
        int top = Mathf.Min(2, frames.Length - 1);
        int n = 2 * top + 4;
        if (sweepStep < 0) { sweepStep = 0; frameIndex = 0; frameTimer = 0f; sr.sprite = frames[0]; }
        bool pausing = sweepStep == top + 1 || sweepStep == n - 1;
        frameTimer += pausing ? dt / Mathf.Max(0.01f, talkAnimPause) : dt * frameRate;
        if (frameTimer < 1f) return;
        frameTimer -= 1f;
        sweepStep = (sweepStep + 1) % n;
        int f = sweepStep <= top ? sweepStep
            : sweepStep == top + 1 ? top
            : sweepStep <= 2 * top + 2 ? 2 * top + 2 - sweepStep
            : 0;
        frameIndex = f;
        sr.sprite = frames[f];
    }

    // ------------------------------------------------------------------ cargo / aggro

    /// <summary>Single choke point for the aggro rule: holding anything makes the drone a valid
    /// enemy target in both dimensions; empty makes it invisible again.</summary>
    public void SetCargoUnits(int n)
    {
        if (n > 0 && cargoUnits == 0)
        {
            BasePathManager.UntargetableAllies.Remove(transform);
            if (transform.InDungeon()) MinePathManager.RegisterAllyTarget(transform, 2);
        }
        else if (n <= 0 && cargoUnits > 0)
        {
            BasePathManager.UntargetableAllies.Add(transform);
            MinePathManager.UnregisterAllyTarget(transform);
        }
        cargoUnits = Mathf.Max(0, n);
    }

    // ------------------------------------------------------------------ energy

    // One charge cycle per day: the stamp is set when a recharge actually LANDS (dock draws are
    // async), so subscription-order races around the day++ tick can't hand out a second cycle.
    [HideInInspector] public int lastChargeDay = -1;
    public bool ChargedToday => lastChargeDay == SpawnManager.day;
    float dockRedirectT;   // ReturningToDock's charged-drone redirect throttle

    public void Recharge()
    {
        energy = MaxEnergy;
        lastChargeDay = SpawnManager.day;
    }

    public bool TrySpend(float amount)
    {
        if (energy < amount) return false;
        energy -= amount;
        return true;
    }

    // ------------------------------------------------------------------ brain

    IEnumerator Brain()
    {
        var wait = new WaitForFixedUpdate();
        while (true)
        {
            if (ls != null && ls.hasDied) yield break;
            UpdateThreat();
            // Buff cooldown ticks in every state — a fight left early must still spend the
            // window before the next engagement can stim/shield again.
            if (rallyBuffed && (rallyBuffTimer -= Time.fixedDeltaTime) <= 0f) rallyBuffed = false;
            switch (state)
            {
                case State.Docked:
                    if (threatened && !HasCargo) { state = State.Evading; break; }
                    // a loaded bag never sleeps on its haul (flat included — dumping is free):
                    // deliver first, the dump run routes back here by itself
                    if (equipment == DroneEquipment.Bag && HasCargo && Peaceful() && !threatened) { state = State.DumpLoot; break; }
                    // holding a pad reservation (e.g. back from an evade): return to the pad
                    if (assignedPad != null && Charged) { state = State.TravelToPad; break; }
                    if (TryDispatchWork()) break;
                    if (Charged && Peaceful() && !threatened)
                    {
                        // off duty and safe: back out on patrol shortly — the dock is a charger,
                        // not a home; drones only sit here flat or sheltering from a wave
                        idleTimer -= Time.fixedDeltaTime;
                        if (idleTimer <= 0f) { StartIdleJaunt(); break; }
                    }
                    else if (!Charged && (sleepMumbleT -= Time.fixedDeltaTime) <= 0f)
                    {
                        // flat battery: dead to the world, save the odd mumble
                        sleepMumbleT = Random.Range(10f, 25f);
                        Emote(DroneEmote.Sleepy, 2f);
                    }
                    HoldAt(DockPoint(), 0.25f);
                    break;

                case State.RepairSweep:
                    TickRepairSweep();
                    break;

                case State.Demolishing:
                    TickDemolish();
                    break;

                case State.BatteryWork:
                    TickBatteryWork();
                    break;

                case State.TravelToPad:
                    // Wait at the pad for the player to dive (deployment rides the teleport).
                    if (threatened && !HasCargo) { state = State.Evading; break; }
                    // flat battery gives up the slot — the reservation tick refills it with a
                    // charged drone while this one recharges at the dock
                    if (!Charged) { assignedPad = null; state = State.ReturningToDock; break; }
                    if (assignedPad == null) { state = State.ReturningToDock; break; }
                    if (!MoveToward(assignedPad.transform.position, 0.5f)) break;
                    HoldAt(assignedPad.transform.position, 0.5f);
                    break;

                case State.DeployedTravel:
                    // Dungeon-side idle/travel hub; drill and bag work dispatch from here.
                    if (threatened) { state = State.Fleeing; break; }
                    // CanAffordDrill (not Charged): a drone whose dregs can't buy one regular
                    // wall must NOT bounce Drilling<->here every tick — that reads as frozen.
                    if (equipment == DroneEquipment.Drill && CanAffordDrill) { state = State.Drilling; break; }
                    // EffectiveSpaceLeft (not Charged): dregs that can't buy one space unit must
                    // not bounce Collecting<->here every tick either.
                    if (equipment == DroneEquipment.Bag && EffectiveSpaceLeft > 0) { state = State.Collecting; break; }
                    // Off-duty (flat battery included): PATH back to the pad — HoldAt's straight
                    // shove would pin the drone against the first wall between here and there.
                    MoveToward(PadRally(), 0.6f);
                    break;

                case State.Collecting:
                    TickCollecting();
                    break;

                case State.ShuttleHome:
                    TickShuttleHome();
                    break;

                case State.DumpLoot:
                    TickDumpLoot();
                    break;

                case State.Drilling:
                    TickDrilling();
                    break;

                case State.Fleeing:
                    // Bags EVACUATE, they don't escort: dungeon-side a threatened bag holds
                    // the pad's standoff ring and kites — never chases the player around.
                    if (equipment == DroneEquipment.Bag && transform.InDungeon())
                    {
                        TickBagFlee();
                        break;
                    }
                    bool atRally = MoveToward(RallySpot(), 0.55f);
                    if (atRally && equipment == DroneEquipment.Drill && threatened)
                    {
                        // touched the rally point under threat: turn and fight — the stim/shield
                        // only pops on actual engagement (TickRallyFight), not here. Works in
                        // both dimensions: base-side the rally point is the refuge at (0,0).
                        state = State.RallyFight;
                        break;
                    }
                    if (!threatened)
                    {
                        // flat base-side drones dock, tethered or not — the reservation tick
                        // replaces them at the pad with a charged drone
                        if (!Charged && !transform.InDungeon()) assignedPad = null;
                        state = transform.InDungeon() ? State.DeployedTravel
                            : assignedPad != null ? State.TravelToPad : State.ReturningToDock;
                    }
                    break;

                case State.RallyFight:
                    TickRallyFight();
                    break;

                case State.WaitingAtStation:
                    if (threatened && !HasCargo) { state = State.Evading; break; }
                    // out of energy: give up the queue spot and recharge — every flat drone
                    // ends up at its dock, a kit errand never holds one hostage
                    if (!Charged)
                    {
                        if (waitingStation != null) { waitingStation.LeaveQueue(this); waitingStation = null; }
                        if (waitingWorkshop != null) { waitingWorkshop.LeaveQueue(this); waitingWorkshop = null; }
                        returningKit = false;
                        pendingWorkshop = null;
                        state = State.ReturningToDock;
                        break;
                    }
                    if (waitingStation != null) HoldAt(waitingStation.WaitPoint, 0.8f);
                    else if (waitingWorkshop != null)
                    {
                        // Kit is handled in person: path to the workshop, then either hand the
                        // old kit back (swap's return leg) or keep asking for stock (covers
                        // queuing while the forge works).
                        if (MoveToward(waitingWorkshop.WaitPoint, 0.8f))
                        {
                            if (returningKit) FinishKitReturn();
                            else waitingWorkshop.TryHandOver(this);
                        }
                    }
                    else if (returningKit && pendingWorkshop != null)
                    {
                        // return-leg workshop died mid-flight — skip straight to collecting
                        // (the old kit falls at the drone's feet on handover, the old fallback)
                        returningKit = false;
                        var next = pendingWorkshop;
                        pendingWorkshop = null;
                        next.TryClaim(this);
                    }
                    else
                    {
                        returningKit = false;   // whole errand died — forget it cleanly
                        pendingWorkshop = null;
                        state = State.ReturningToDock;
                    }
                    break;

                case State.BoardingVehicle:
                    if (pilotOf == null)
                    {
                        SetEquipment(DroneEquipment.None);
                        state = State.ReturningToDock;
                        break;
                    }
                    // flat pilot can't crew: dock PROPERLY (state and all) so the trickle
                    // charge can top it up — WaveStarting summons it back to the hull
                    if (!Charged) { state = State.ReturningToDock; break; }
                    if (MoveToward(pilotOf.transform.position, 0.45f)) pilotOf.Board(this);
                    break;

                case State.HealVehicle:
                    TickHealVehicle();
                    break;

                case State.Evading:
                    // Survival overrides the energy gate — an uncharged drone still flees.
                    bool atRefuge = MoveToward(RefugePoint());
                    if (atRefuge && equipment == DroneEquipment.Drill && threatened)
                    {
                        // drill drones don't cower at the refuge: same turn-and-fight as the
                        // dungeon rally, with (0,0) as the rally point base-side
                        state = State.RallyFight;
                        break;
                    }
                    if (!threatened)
                    {
                        if (!Charged && !transform.InDungeon()) assignedPad = null;   // flat: dock, not the pad
                        state = assignedPad != null ? State.TravelToPad : State.ReturningToDock;
                    }
                    break;

                case State.ReturningToDock:
                    if (threatened && !HasCargo) { state = State.Evading; break; }
                    // The dock is for a FLAT battery or sheltering from a wave (user rule
                    // 2026-09-14): a charged base-side drone on a quiet day never flies home
                    // between jobs — it takes the next job or patrols on. Throttled so a job
                    // that bails straight back here can't ping-pong states every tick.
                    if (Charged && Peaceful() && !transform.InDungeon() && Time.time >= dockRedirectT)
                    {
                        dockRedirectT = Time.time + 1f;
                        if (equipment == DroneEquipment.Bag && HasCargo) { state = State.DumpLoot; break; }
                        if (!TryDispatchWork()) GoLoiter();
                        break;
                    }
                    if (MoveToward(DockPoint(), 0.35f)) state = State.Docked;
                    break;

                case State.Loitering:
                    TickLoiter();
                    break;

                case State.Chatting:
                    TickChat();
                    break;

                case State.Playing:
                    TickPlaying();
                    break;

                case State.MineBaseOre:
                    TickMineBaseOre();
                    break;

                case State.FetchKit:
                    TickFetchKit();
                    break;

                case State.PadPause:
                    // Post-return breather on the landing pad; a threat cuts it short.
                    if (threatened && !HasCargo) { state = State.Evading; break; }
                    if ((padPauseT -= Time.fixedDeltaTime) <= 0f)
                    {
                        state = HasCargo ? State.DumpLoot : State.ReturningToDock;
                        break;
                    }
                    HoldAt(padPauseSpot, 0.35f);
                    break;

                default:
                    // States wired up by later systems fall back to going home safely.
                    state = State.ReturningToDock;
                    break;
            }
            yield return wait;
        }
    }

    Vector2 DockPoint() => dock != null ? dock.SlotPosition(dockSlot) : (Vector2)transform.position;

    Vector2 RefugePoint()
    {
        if (transform.InDungeon()) return GS.CS().position;
        // Bag drones EVACUATE a hot rally zone rather than joining it: hold a radial
        // standoff just outside the arena while the drill drones fight at (0,0).
        if (equipment == DroneEquipment.Bag && baseZoneHot)
        {
            Vector2 pos = transform.position;
            Vector2 dir = pos.sqrMagnitude > 0.04f ? pos.normalized : (Vector2)(-transform.up);
            return dir * (DroneManager.BagRallyStandoff + 0.75f);
        }
        return Vector2.zero;
    }

    /// <summary>Nearest safe spot for a working drone: its rally pad (the dungeon-side link) or
    /// the player, whichever is closer. Base-side falls back to the evasion refuge.</summary>
    protected Vector2 RallySpot()
    {
        if (!transform.InDungeon()) return RefugePoint();
        Vector2 player = GS.CS().position;
        Telepad pad = assignedPad != null ? (assignedPad.IsDungeonSide ? assignedPad : assignedPad.Linked) : null;
        if (pad == null || !pad.IsOperational) return player;
        Vector2 padPos = pad.RallyPoint;
        Vector2 pos = transform.position;
        return (padPos - pos).sqrMagnitude <= (player - pos).sqrMagnitude ? padPos : player;
    }

    /// <summary>Where an off-duty deployed drone waits: its dungeon-side pad (the telepad IS the
    /// rally point), falling back to RallySpot when the link is down.</summary>
    Vector2 PadRally()
    {
        Telepad pad = assignedPad != null ? (assignedPad.IsDungeonSide ? assignedPad : assignedPad.Linked) : null;
        return pad != null && pad.IsOperational ? pad.RallyPoint : RallySpot();
    }

    /// <summary>Threatened bag drone in the dungeon: run to the PAD rally point — never the
    /// player; bags evacuate while drills fight — then kite inside the standoff ring: back away
    /// from the nearest enemy, sliding around the ring edge rather than ever leaving it.</summary>
    void TickBagFlee()
    {
        if (!threatened)
        {
            state = State.DeployedTravel;
            return;
        }
        Vector2 rally = PadRally();
        Vector2 pos = transform.position;
        float ring = DroneManager.BagRallyStandoff;
        Vector2 fromRally = pos - rally;
        if (fromRally.sqrMagnitude > ring * ring)
        {
            MoveToward(rally, ring * 0.5f);   // outside the ring: get to the rally point first
            return;
        }
        if (!MinePathManager.TryNearestEnemy(pos, out Transform foe, out _) || foe == null)
        {
            HoldAt(rally, ring * 0.5f);
            return;
        }
        Vector2 away = pos - (Vector2)foe.position;
        away = away.sqrMagnitude > 1e-4f ? away.normalized
            : fromRally.sqrMagnitude > 1e-4f ? fromRally.normalized : (Vector2)(-transform.up);
        Vector2 want = pos + away * 1.5f;
        if ((want - rally).sqrMagnitude > ring * ring)
        {
            // pinned against the ring edge: slide around it, whichever way opens distance
            Vector2 radial = fromRally.sqrMagnitude > 1e-4f ? fromRally.normalized : away;
            Vector2 tangent = new Vector2(-radial.y, radial.x);
            if (Vector2.Dot(tangent, away) < 0f) tangent = -tangent;
            want = rally + (radial + tangent).normalized * (ring * 0.9f);
        }
        // The kite point is geometric — it can land inside dungeon rock, and MoveToward's A*
        // can't path INTO a wall (its fallback then shoves the drone straight at it). LOS alone
        // can't reject it either: the solid-tail rule reads "ray ends in the wall's own mass" as
        // visible, so in-wall points must be culled with IsWallAt too. Swing the escape heading
        // in widening steps to either side until the (ring-clamped) point is actually flyable;
        // a fully cornered drone paths to the rally point instead.
        if (MinePath.IsWallAt(want) || !MinePath.LineOfSightWide(pos, want, 0.2f))
        {
            Vector2 wantDir = away;
            want = rally;
            for (int i = 1; i <= 6; i++)
            {
                float ang = ((i + 1) / 2) * 40f * (i % 2 == 1 ? 1f : -1f);   // +40,-40,+80,-80,+120,-120
                Vector2 cand = pos + wantDir.Rotated(ang) * 1.5f;
                cand = rally + Vector2.ClampMagnitude(cand - rally, ring * 0.9f);
                if (MinePath.IsWallAt(cand) || !MinePath.LineOfSightWide(pos, cand, 0.2f)) continue;
                want = cand;
                break;
            }
        }
        MoveToward(want, 0.25f);
    }

    /// <summary>Enough energy left to buy at least one regular-tier wall.</summary>
    bool CanAffordDrill => energy >= DroneManager.DrillCost(CellType.Regular);

    // ------------------------------------------------------------------ deployment

    /// <summary>Standing telepad reservation: drop whatever else, fly to the base pad and wait
    /// there for the dive (deployment itself rides the player's teleport). Set by DroneManager's
    /// reservation tick so requested drones are already gathered at their pad.</summary>
    public void AssignToPad(Telepad basePad)
    {
        LeaveCurrentRole();
        assignedPad = basePad;
        state = State.TravelToPad;
    }

    /// <summary>Requests shrank (or cleared): a base-side drone holding a reservation stands
    /// down. Deployed drones keep their pad binding — recall clears it.</summary>
    public void ReleasePadReservation()
    {
        if (transform.InDungeon()) return;
        assignedPad = null;
        if (state == State.TravelToPad) state = State.ReturningToDock;
    }

    /// <summary>Teleport through the link into the dungeon (rides the player's dive).</summary>
    public void Deploy(Telepad dungeonPad)
    {
        if (dungeonPad == null) return;
        BreakChat();   // yanked mid-gossip/mid-game — release the others cleanly
        LeaveCards();
        if (!headingSeeded)
        {
            // Excavation heading: each drone takes its own spoke so the squad spreads over the
            // map instead of clumping on the pad's outward line. Pads away from the centre fan
            // around their outward direction (0°, ±70°, ±140°); central pads use golden-angle
            // spokes for even all-round coverage.
            headingSeeded = true;
            Vector2 outward = dungeonPad.transform.position;
            int k = spokeCounter++;
            if (outward.sqrMagnitude > 1f)
            {
                float fan = ((k + 1) / 2) * 70f * (k % 2 == 0 ? 1f : -1f);
                headingDeg = Mathf.Atan2(outward.y, outward.x) * Mathf.Rad2Deg + fan + Random.Range(-15f, 15f);
            }
            else
            {
                headingDeg = k * 137.508f + Random.Range(-15f, 15f);
            }
        }
        transform.position = dungeonPad.transform.position + GS.RandCircle(0.2f, 0.6f);
        if (AS != null && AS.rb != null) AS.rb.linearVelocity = Vector2.zero;
        // All drones obey the ore like any dungeon body (collision is code-based — kinematic
        // bodies ignore physics colliders, so only registered rbs get depenetrated). Drill
        // grinding still works: contact is distance-gated (≤0.85 of the face centre), and a
        // depenetrated body rests at ~0.75 — pressed against the face, never inside it.
        if (MineField.i != null && AS != null && AS.rb != null)
            MineField.i.Register(AS.rb);
        inDungeon = true;
        repairTarget = null;
        ReleaseDemolition();
        threatened = false;
        if (HasCargo) MinePathManager.RegisterAllyTarget(transform, 2);   // dimension changed — re-register
        state = State.DeployedTravel;
    }

    /// <summary>Forced ride home when the player leaves the dungeon (or a full bag shuttles back).
    /// Lands at the base-side pad, falling back to the dock, then (0,0).</summary>
    public void RecallHome()
    {
        Vector2 landing;
        Telepad basePad = assignedPad != null && !assignedPad.IsDungeonSide ? assignedPad : assignedPad?.Linked;
        if (basePad != null) landing = basePad.transform.position;
        else if (dock != null) landing = dock.SlotPosition(dockSlot);
        else landing = Vector2.zero;
        BreakChat();
        LeaveCards();
        assignedPad = null;   // deployment binding ends at recall — the next dive re-fills slots
        transform.position = (Vector3)landing + GS.RandCircle(0.2f, 0.5f);
        if (AS != null && AS.rb != null) AS.rb.linearVelocity = Vector2.zero;
        if (MineField.i != null && AS != null && AS.rb != null) MineField.i.Unregister(AS.rb);
        inDungeon = false;
        repairTarget = null;
        ReleaseDemolition();
        ReleaseCollectTarget();   // dungeon claims don't follow home
        ReleaseDrillClaim();
        hasDrillTarget = false;
        threatened = false;
        MinePathManager.UnregisterAllyTarget(transform);   // dungeon aggro seat doesn't follow home
        // Fresh off the pad: hold on the landing spot a beat before the next errand, so
        // returns read as an arrival rather than an instant scatter.
        padPauseSpot = transform.position;
        padPauseT = 3f;
        state = State.PadPause;
    }

    /// <summary>Repairs are round's-end work only: after a wave clears or on a quiet day.</summary>
    static bool Peaceful()
    {
        var sm = SpawnManager.instance;
        if (sm == null) return true;
        return !SpawnManager.eeactive && (sm.waveCompleted || sm.dayState == SpawnManager.DayState.Day);
    }

    // ------------------------------------------------------------------ repair duty

    Building FindRepairTarget()
    {
        Building best = null;
        float bestSqr = float.MaxValue;
        Vector2 pos = transform.position;
        var list = Building.buildings;
        for (int k = 0; k < list.Count; k++)
        {
            Building b = list[k];
            if (b == null || !b.gameObject.activeInHierarchy || !b.NeedsDroneRepair) continue;
            if (PathZone.AtBase(pos) != PathZone.AtBase(b.transform.position)) continue;   // same dimension only
            float d = ((Vector2)b.transform.position - pos).sqrMagnitude;
            if (d < bestSqr) { bestSqr = d; best = b; }
        }
        return best;
    }

    /// <summary>Where THIS drone hovers while patching `b`: drones already on the same target
    /// count as taken seats, and each seat sits one golden-angle step further around the ring
    /// from this drone's own approach bearing — a crew fans out instead of stacking on one
    /// trajectory, for any crew size, with no shared bookkeeping to clean up.</summary>
    Vector2 RepairSpot(Building b)
    {
        int seat = 0;
        for (int k = 0; k < allies.Count; k++)
            if (allies[k] is Drone d && d != this && d.state == State.RepairSweep && d.repairTarget == b) seat++;
        Vector2 c = b.transform.position;
        Vector2 to = (Vector2)transform.position - c;
        float ang = (to.sqrMagnitude > 1e-4f ? Mathf.Atan2(to.y, to.x) : 0f) + seat * 2.39996f;
        return c + new Vector2(Mathf.Cos(ang), Mathf.Sin(ang)) * 0.7f;
    }

    /// <summary>Between waves a pilot patches its own hull (same tariff as building repair),
    /// then goes home to recharge. Re-boards the moment a wave threatens.</summary>
    void TickHealVehicle()
    {
        if (pilotOf == null)
        {
            SetEquipment(DroneEquipment.None);
            state = State.ReturningToDock;
            return;
        }
        if (SpawnManager.eeactive || (SpawnManager.instance != null && SpawnManager.instance.dayState == SpawnManager.DayState.PreAttack))
        {
            state = State.BoardingVehicle;
            return;
        }
        var vls = pilotOf.Ls;
        bool fullyHealed = vls == null || vls.hasDied || vls.hp >= vls.maxHp - 0.01f;
        if (fullyHealed || !Charged) { state = State.ReturningToDock; return; }
        if (!MoveToward(pilotOf.transform.position, 0.7f)) return;

        repairTickTimer -= Time.fixedDeltaTime;
        if (repairTickTimer > 0f) return;
        float tick = 0.25f;
        repairTickTimer = tick;
        float costPerHp = DroneManager.RepairCostPerHp;
        float hpBudget = repairRate * DroneManager.Haste * ActRateVisible * tick;
        if (costPerHp > 0f) hpBudget = Mathf.Min(hpBudget, energy / costPerHp);
        float applied = Mathf.Min(hpBudget, vls.maxHp - vls.hp);
        if (applied <= 0f) return;
        vls.Change(applied, -1, false);
        energy = Mathf.Max(0f, energy - applied * costPerHp);
    }

    void TickRepairSweep()
    {
        if (threatened && !HasCargo) { state = State.Evading; repairTarget = null; return; }
        if (!Peaceful() || !Charged) { state = State.ReturningToDock; repairTarget = null; return; }
        if (repairTarget == null || !repairTarget.NeedsDroneRepair)
        {
            repairTarget = FindRepairTarget();
            if (repairTarget == null) { GoLoiter(); return; }   // all patched — back on patrol
            repairSpot = RepairSpot(repairTarget);
        }
        if (!MoveToward(repairSpot, 0.35f)) return;

        // Channel in coarse ticks so heal FX/numbers don't spam every physics frame.
        repairTickTimer -= Time.fixedDeltaTime;
        if (repairTickTimer > 0f) return;
        float tick = 0.25f;
        repairTickTimer = tick;
        float costPerHp = DroneManager.RepairCostPerHp;
        float hpBudget = repairRate * DroneManager.Haste * Mathf.Max(0.2f, actRate) * tick;
        if (costPerHp > 0f) hpBudget = Mathf.Min(hpBudget, energy / costPerHp);
        if (hpBudget <= 0f) { state = State.ReturningToDock; return; }
        float applied = repairTarget.RepairTick(hpBudget);
        energy = Mathf.Max(0f, energy - applied * costPerHp);
    }

    // ------------------------------------------------------------------ demolition duty

    /// <summary>Deconstruct player-condemned buildings (DemolitionMarks): fly to the nearest
    /// claim and grind it down at the repair tariff. Unmarking mid-teardown (Delete pressed
    /// again) releases the job on the next tick — the building keeps standing, no harm done.</summary>
    void TickDemolish()
    {
        if (threatened && !HasCargo) { ReleaseDemolition(); state = State.Evading; return; }
        if (!Peaceful() || !Charged) { ReleaseDemolition(); state = State.ReturningToDock; return; }
        if (demolishTarget == null || !DemolitionMarks.IsMarked(demolishTarget))
        {
            ReleaseDemolition();
            demolishTarget = DemolitionMarks.ClaimFor(this, transform.position);
            if (demolishTarget == null) { GoLoiter(); return; }   // all reprieved or rubble — back on patrol
        }
        if (!MoveToward(demolishTarget.transform.position, 0.7f)) return;

        // Channel in coarse ticks, same cadence and tariff as repair — a teardown is repair run backwards.
        repairTickTimer -= Time.fixedDeltaTime;
        if (repairTickTimer > 0f) return;
        float tick = 0.25f;
        repairTickTimer = tick;
        float costPerHp = DroneManager.RepairCostPerHp;
        float hpBudget = repairRate * DroneManager.Haste * Mathf.Max(0.2f, actRate) * tick;
        if (costPerHp > 0f) hpBudget = Mathf.Min(hpBudget, energy / costPerHp);
        if (hpBudget <= 0f) { ReleaseDemolition(); state = State.ReturningToDock; return; }
        float applied = demolishTarget.DemolishTick(hpBudget);
        energy = Mathf.Max(0f, energy - applied * costPerHp);
    }

    void ReleaseDemolition()
    {
        if (demolishTarget != null && demolishTarget.demolisher == this) demolishTarget.demolisher = null;
        demolishTarget = null;
    }

    void UpdateThreat()
    {
        threatTimer -= Time.fixedDeltaTime;
        if (threatTimer > 0f) return;
        threatTimer = 0.3f;
        bool was = threatened;
        float radius = threatened ? DroneManager.ThreatClearRadius : DroneManager.ThreatRadius;
        var foes = GS.FindEnemies(tag, transform.position, radius, false, false);
        if (!transform.InDungeon())
        {
            // (0,0) is the base RALLY POINT — is anything pressing it right now?
            baseZoneHot = DroneManager.BaseZoneHot(tag); //shared fleet-wide probe, 0.3s TTL
            threatened = foes.Count > 0;
            if (!threatened && baseZoneHot)
            {
                // A drill drone treats a hot rally zone as its own threat, so it rallies in
                // and fights (Evading carries it to the refuge, then turn-and-fight) instead
                // of only reacting to enemies near itself — flat battery included: the drill
                // fights for free, charge is only mining/repair budget. A bag drone does the
                // OPPOSITE: caught inside the arena, it runs out to the standoff ring (see
                // RefugePoint) and leaves the fighting to the drills.
                if (equipment == DroneEquipment.Drill)
                    threatened = true;
                else if (equipment == DroneEquipment.Bag &&
                         ((Vector2)transform.position).sqrMagnitude
                             < DroneManager.BagRallyStandoff * DroneManager.BagRallyStandoff)
                    threatened = true;
            }
        }
        else
        {
            // Dungeon: rock blocks threat. FindEnemies is a bare radius query — an enemy 4u away
            // THROUGH A WALL would lock the drone into flee/rally-fight forever (it can never be
            // reached, so 'threatened' never clears and no wall ever gets drilled again).
            threatened = false;
            for (int k = 0; k < foes.Count; k++)
            {
                if (foes[k] == null) continue;
                if (ThreatVisible(transform.position, foes[k].position)) { threatened = true; break; }
            }
            if (!threatened && equipment == DroneEquipment.Drill)
            {
                // Dungeon counterpart of baseZoneHot: the rally point under attack calls EVERY
                // drill in (flat ones too — fighting is free), not the ones wandered past. The
                // rock-free-LOS gate is from the RALLY POINT, so an enemy stuck behind ore
                // can't lock the whole fleet into a rally it can never resolve.
                Vector2 rally = RallySpot();
                var zone = GS.FindEnemies(tag, rally, DroneManager.RallyLeash, false, false);
                for (int k = 0; k < zone.Count; k++)
                {
                    if (zone[k] == null) continue;
                    if (ThreatVisible(rally, zone[k].position)) { threatened = true; break; }
                }
            }
        }
        if (threatened && !was) Emote(DroneEmote.Startled, 1f);
    }

    /// <summary>Straight rock-free line between two dungeon points? Sub-cell sampling against the
    /// mine grid — cheap, and honest enough for threat checks (enemies can't hit through walls).</summary>
    static bool ThreatVisible(Vector2 from, Vector2 to)
    {
        var mf = MineField.i;
        if (mf == null) return true;
        Vector2 d = to - from;
        float len = d.magnitude;
        if (len < 1e-3f) return true;
        int steps = Mathf.CeilToInt(len / (mf.cellSize * 0.45f));   // < half a cell per step
        Vector2 stepV = d / steps;
        Vector2 p = from;
        for (int k = 1; k < steps; k++)
        {
            p += stepV;
            if (mf.IsSolid(mf.WorldToCell(p))) return false;
        }
        return true;
    }

    // ------------------------------------------------------------------ drilling

    Vector2 HeadingDir() => new Vector2(Mathf.Cos(headingDeg * Mathf.Deg2Rad), Mathf.Sin(headingDeg * Mathf.Deg2Rad));

    static readonly Vector3Int[] FaceOffsets =
    {
        new Vector3Int(1, 0, 0), new Vector3Int(-1, 0, 0), new Vector3Int(0, 1, 0), new Vector3Int(0, -1, 0),
    };

    void TickDrilling()
    {
        if (threatened)
        {
            // Combat interrupts drilling but must not poison it: the fight drags the drone away
            // from its face, so the approach watchdog's best-distance is stale on return — left
            // alone it times out and blacklists a perfectly good wall after every skirmish.
            drillBestDist = float.MaxValue;
            drillStallTimer = 0f;
            StopDrillVisual(); state = State.Fleeing; return;
        }
        var mf = MineField.i;
        if (mf == null || !transform.InDungeon()) { StopDrillVisual(); state = State.DeployedTravel; return; }
        if (!CanAffordDrill)
        {
            StopDrillVisual();
            state = State.DeployedTravel;   // flat — heads back to the pad until recall/recharge
            return;
        }

        if (!hasDrillTarget || !mf.DroneMineable(drillTarget))
        {
            StopDrillVisual();
            if (!FindDrillTarget(mf))
            {
                // nothing minable in scan range — push outward along the heading and rescan;
                // if this heading has been dry for a while it's a dead end (open cavern /
                // unreachable rock): swing to a fresh spoke instead of nosing the same wall
                noTargetTimer += Time.fixedDeltaTime;
                if (noTargetTimer > 4f)
                {
                    noTargetTimer = 0f;
                    headingDeg += Random.Range(90f, 270f);
                }
                MoveToward((Vector2)transform.position + HeadingDir() * 3f, 0.4f);
                return;
            }
            noTargetTimer = 0f;
            drillBestDist = float.MaxValue;
            drillStallTimer = 0f;
        }

        Vector2 face = mf.CellCenterWorld(drillTarget);
        float dist = Vector2.Distance(transform.position, face);
        if (dist > 0.85f)
        {
            StopDrillVisual();
            // watchdog: exposed ≠ reachable — no closing progress for a while means the face
            // sits across a gap/unconnected cavity; ban it briefly and pick something else
            if (dist < drillBestDist - 0.05f)
            {
                drillBestDist = dist;
                drillStallTimer = 0f;
            }
            else if ((drillStallTimer += Time.fixedDeltaTime) > 3f)
            {
                drillBlacklist.Add((drillTarget, Time.time + 20f));
                ReleaseDrillClaim();
                hasDrillTarget = false;
                return;
            }
            // route to the exposed neighbour cell, then press straight into the wall face
            // (plain force — the A* would refuse to route into a solid cell)
            if (MoveToward(drillApproach, 0.45f))
            {
                Vector2 dir = (face - (Vector2)transform.position).normalized;
                AS.TryAddForce(moveForce * DroneManager.Haste * dir, true);
                FaceDir(dir);
            }
            return;
        }

        // in contact — grind (durability is contact-time in ms; haste makes drones bite fast)
        FaceDir(face - (Vector2)transform.position);
        if (drillBit != null) drillBit.SetActiveDrilling(true);
        int ms = Mathf.RoundToInt(Time.fixedDeltaTime * 1000f * DroneManager.Haste * ActRateVisible);
        if (mf.DroneChip(drillTarget, ms, out bool broke, out CellType tier) && broke)
        {
            TrySpend(DroneManager.DrillCost(tier));
            ReleaseDrillClaim();
            hasDrillTarget = false;
            headingDeg += Random.Range(-8f, 8f);   // organic drift, still roughly one direction
            if (WearDrill(DroneManager.DrillCost(tier))) return;   // the drill just gave out
        }
    }

    /// <summary>Scan for the next wall to eat: exposed (standable face), pocket-safe, affordable.
    /// The heading is a SIDE of the map (bearing from the entry), not a push direction: staying in
    /// the wedge stops back-and-forth, the depth penalty grows the dig in even rings instead of
    /// one deep bore, and hardness only nudges (soft preferred, not law). Ore is the prize.</summary>
    bool FindDrillTarget(MineField mf)
    {
        ReleaseDrillClaim();   // rescanning — the old cell is up for grabs again
        Vector3Int myCell = mf.WorldToCell(transform.position);
        Vector2 hd = HeadingDir();
        Vector2 origin = mf.CellCenterWorld(new Vector3Int(0, 0, 0));   // entry cavity centre
        float bestScore = float.MaxValue;
        bool found = false;
        for (int k = drillBlacklist.Count - 1; k >= 0; k--)   // bans age out
            if (Time.time >= drillBlacklist[k].until) drillBlacklist.RemoveAt(k);
        int R = Mathf.Max(2, drillScanRadius);
        for (int dx = -R; dx <= R; dx++)
        {
            for (int dy = -R; dy <= R; dy++)
            {
                var c = new Vector3Int(myCell.x + dx, myCell.y + dy, 0);
                if (!mf.DroneMineable(c)) continue;
                // hive rule: a wall another live drill is already working stays theirs
                if (drillClaims.TryGetValue(c, out var owner) && owner != null && owner != this) continue;
                bool banned = false;
                for (int k = 0; k < drillBlacklist.Count; k++)
                    if (drillBlacklist[k].cell == c) { banned = true; break; }
                if (banned) continue;
                bool exposed = false;
                Vector3Int approach = default;
                foreach (var f in FaceOffsets)
                {
                    var nc = c + f;
                    if (mf.IsExcavated(nc)) { approach = nc; exposed = true; break; }
                }
                if (!exposed) continue;
                CellType tier = mf.CellTypeAt(c);
                if (DroneManager.DrillCost(tier) > energy) continue;
                int ore = mf.OreAt(c);
                Vector2 cellW = (Vector2)mf.CellCenterWorld(c);
                float d = (cellW - (Vector2)transform.position).magnitude;
                Vector2 fromOrigin = cellW - origin;
                float depth = fromOrigin.magnitude;
                float sectorPen = depth > 1.5f ? (1f - Vector2.Dot(fromOrigin / depth, hd)) * 2f : 0f;
                float depthPen = 0.4f * depth;
                float tierPen = tier == CellType.VeryHard ? 3f : tier == CellType.Hard ? 1.5f : 0f;
                float oreBonus = ore >= 0 ? (tier == CellType.Regular ? 7f : tier == CellType.Hard ? 4f : 2f) : 0f;
                float score = d + sectorPen + depthPen + tierPen - oreBonus;
                if (score < bestScore)
                {
                    bestScore = score;
                    drillTarget = c;
                    drillApproach = mf.CellCenterWorld(approach);
                    found = true;
                }
            }
        }
        hasDrillTarget = found;
        if (found) drillClaims[drillTarget] = this;
        return found;
    }

    void StopDrillVisual()
    {
        if (drillBit != null) drillBit.SetActiveDrilling(false);
    }

    // ------------------------------------------------------------------ collecting (bag drones)

    // Physical room: the sack, or — for a REGULAR drone with no kit — its claws, which hold chips
    // by COUNT, not by space (DroneManager.bareChipsPerTrip, normally ONE chip of any size), and
    // only ever carry to a construction site.
    // NB: every drone carries the SackWobble component (inactive off-bag), so "bare" must be read
    // off the EQUIPMENT, never off `sack == null` — that test handed no-kit drones a whole bag's room.
    bool Bare => equipment == DroneEquipment.None;
    int SackMaxSpace => Bare ? OreChip.SpaceFor(2) * DroneManager.BareChipsPerTrip
        : sack != null ? sack.maxSpace : DroneManager.BagCapacity;
    // claws: room for the largest chip class while a claw is free, none once the count is met
    int SpaceLeft => Bare
        ? (cargo.Count < DroneManager.BareChipsPerTrip ? OreChip.SpaceFor(2) : 0)
        : SackMaxSpace - cargoSpaceUsed;
    // The bag tariff (bag drones): one full charge buys EXACTLY one full bag — every space unit
    // swallowed costs MaxEnergy/maxSpace energy, so capacity is whichever runs out first,
    // physical room or remaining charge. A bare drone instead pays a flat
    // DroneManager.BareChipPickupCost per chip it picks up (user rule 2026-09-14: 0.5).
    int TariffSpace => sack != null ? sack.maxSpace : DroneManager.BagCapacity;
    float CollectCostPerSpace => MaxEnergy / TariffSpace;
    int EffectiveSpaceLeft => Bare
        ? (energy + 1e-4f >= DroneManager.BareChipPickupCost ? SpaceLeft : 0)
        : Mathf.Min(SpaceLeft, Mathf.FloorToInt(energy / MaxEnergy * TariffSpace + 1e-3f));

    // ---- the daily haul quota ----
    // Every bag gets ONE bag's worth of loot pickup per day, wherever it's swallowed: a dungeon
    // hauler spends it on the dive, a base bag spends it running chip to the
    // grinders. After that the drone calls it a day — one bag never does ALL the base work, and
    // a returned dungeon hauler doesn't start vacuuming old chip off the floor. Dungeon pickups
    // only COUNT toward the quota (the dive loop stays energy-gated, so a second dive still
    // collects) — base pickups also CHECK it.
    int hauledDay = -1;
    int hauledSpaceToday;
    public bool HasDailyHaulQuota => hauledDay != SpawnManager.day || hauledSpaceToday < TariffSpace;

    void TickCollecting()
    {
        if (threatened) { ReleaseCollectTarget(); state = State.Fleeing; return; }
        bool dungeonRun = transform.InDungeon();
        if (EffectiveSpaceLeft <= 0)
        {
            ReleaseCollectTarget();
            state = dungeonRun ? State.ShuttleHome : State.DumpLoot;   // base runs dump directly
            return;
        }

        if (!HasValidCollectTarget() && !FindCollectTarget())
        {
            if (!dungeonRun)
            {
                // base sweep over: bank whatever was grabbed, else back on patrol
                if (HasCargo) state = State.DumpLoot;
                else GoLoiter();
                return;
            }
            // nothing to grab right now: park at the pad full-ish, or loiter at the rally point
            // (pathfinding move — a straight HoldAt shove wedges the drone against walls)
            if (cargoSpaceUsed > 0 && EffectiveSpaceLeft <= 2) { state = State.ShuttleHome; return; }
            MoveToward(RallySpot(), 0.8f);
            return;
        }

        Vector2 tpos = chipTarget != null ? (Vector2)chipTarget.transform.position
            : equipmentTarget != null ? (Vector2)equipmentTarget.transform.position
            : (Vector2)batteryTarget.transform.position;
        // chips are collected by TOUCH: close to actual contact, present the front, swallow.
        float reach = chipTarget != null ? 0.32f : 0.45f;
        if (MoveToward(tpos, reach))
        {
            FaceDir(tpos - (Vector2)transform.position);
            PickupTarget();
            stuckWatch = null;
            return;
        }
        // Unreachable-loot watchdog: loot the A* can't route to leaves MoveToward's straight-line
        // fallback pressing the drone against rock forever (the wedged-on-a-corner look). Chasing
        // while going nowhere → cool the chip off fleet-wide and pick something else.
        Component tgt = chipTarget != null ? (Component)chipTarget
            : equipmentTarget != null ? (Component)equipmentTarget : batteryTarget;
        if (tgt != stuckWatch)
        {
            stuckWatch = tgt;
            stuckWatchT = 0f;
            stuckWatchPos = transform.position;
        }
        else if ((stuckWatchT += Time.fixedDeltaTime) >= 0.8f)
        {
            if (((Vector2)transform.position - stuckWatchPos).sqrMagnitude < 0.06f * 0.06f)
            {
                if (chipTarget != null) chipTarget.unreachableUntil = Time.time + 8f;
                ReleaseCollectTarget();
                stuckWatch = null;
                return;
            }
            stuckWatchT = 0f;
            stuckWatchPos = transform.position;
        }
    }

    bool HasValidCollectTarget()
    {
        if (chipTarget != null && chipTarget.claimedBy == this && chipTarget.SpaceCost <= EffectiveSpaceLeft) return true;
        chipTarget = null;
        if (equipmentTarget != null && equipmentTarget.transform.InDungeon()
            && (equipmentTarget.claimedBy == null || equipmentTarget.claimedBy == this)) return true;
        if (equipmentTarget != null && equipmentTarget.claimedBy == this) equipmentTarget.claimedBy = null;
        equipmentTarget = null;
        if (batteryTarget != null && batteryTarget.transform.InDungeon() && !batteryTarget.following
            && batteryTarget.pad == null && batteryTarget != Battery.held
            && (batteryTarget.claimedBy == null || batteryTarget.claimedBy == this)) return true;
        if (batteryTarget != null && batteryTarget.claimedBy == this) batteryTarget.claimedBy = null;
        batteryTarget = null;
        return false;
    }

    void ReleaseCollectTarget()
    {
        if (chipTarget != null && chipTarget.claimedBy == this) chipTarget.claimedBy = null;
        chipTarget = null;
        if (batteryTarget != null && batteryTarget.claimedBy == this) batteryTarget.claimedBy = null;
        batteryTarget = null;
        if (equipmentTarget != null && equipmentTarget.claimedBy == this) equipmentTarget.claimedBy = null;
        equipmentTarget = null;
    }

    bool FindCollectTarget()
    {
        Vector2 pos = transform.position;
        int spaceLeft = EffectiveSpaceLeft;

        // Base-side: nothing to sweep any more (the orb economy is gone; chips at base are
        // dump-pile products and hauling them would just loop them).
        if (!transform.InDungeon())
        {
            return false;
        }

        // 0) PULSE BATTERIES — the prize haul: a crate freed from the rock outranks everything
        int pulseSpace = sack != null ? sack.batterySpace : 4;
        if (pulseSpace <= spaceLeft)
        {
            float pulseBestSqr = float.MaxValue;
            Battery bestPulse = null;
            for (int k = 0; k < Battery.all.Count; k++)
            {
                var bat = Battery.all[k];
                if (bat == null || !bat.IsPulse || !bat.transform.InDungeon()) continue;
                if (bat.pad != null || bat == Battery.held || bat.following) continue;
                if (bat.claimedBy != null && bat.claimedBy != this) continue;
                float d = ((Vector2)bat.transform.position - pos).sqrMagnitude;
                if (d < pulseBestSqr) { pulseBestSqr = d; bestPulse = bat; }
            }
            if (bestPulse != null)
            {
                bestPulse.claimedBy = this;
                batteryTarget = bestPulse;
                return true;
            }
        }

        // 1) chips — the bag drone's bread and butter. Chips somebody at base can EAT come
        // first, larger classes before smaller (more value per bag space and per daily quota);
        // inedible debris still rides home last, stockpile for the coming intake upgrades.
        float bestSqr = float.MaxValue;
        int bestRank = -1;
        OreChip bestChip = null;
        for (int k = 0; k < OreChip.all.Count; k++)
        {
            var chip = OreChip.all[k];
            if (chip == null || !chip.transform.InDungeon()) continue;
            if (chip.Age < OreChip.SettleSeconds) continue;   // let debris visibly land first
            if (Time.time < chip.unreachableUntil) continue;  // a drone recently failed to reach it
            if (chip.claimedBy != null && chip.claimedBy != this) continue;
            if (chip.SpaceCost > spaceLeft) continue;
            int rank = ChipConsumers.AnyoneAccepts(chip.sizeClass, chip.element) ? 1 + chip.sizeClass : 0;
            if (rank < bestRank) continue;
            float d = ((Vector2)chip.transform.position - pos).sqrMagnitude;
            if (rank == bestRank && d >= bestSqr) continue;
            bestRank = rank; bestSqr = d; bestChip = chip;
        }

        if (bestChip != null)
        {
            bestChip.claimedBy = this;
            chipTarget = bestChip;
            return true;
        }

        // 3) dropped drone kit (dead drill drones leave their drills behind)
        int equipmentSpace = sack != null ? sack.equipmentSpace : 3;
        if (equipmentSpace <= spaceLeft)
        {
            bestSqr = float.MaxValue;
            DroneEquipmentItem bestItem = null;
            for (int k = 0; k < DroneEquipmentItem.all.Count; k++)
            {
                var it = DroneEquipmentItem.all[k];
                if (it == null || !it.transform.InDungeon()) continue;
                if (it.claimedBy != null && it.claimedBy != this) continue;
                float d = ((Vector2)it.transform.position - pos).sqrMagnitude;
                if (d < bestSqr) { bestSqr = d; bestItem = it; }
            }
            if (bestItem != null) { bestItem.claimedBy = this; equipmentTarget = bestItem; return true; }
        }

        // 4) rarer finds: loose batteries (registry walk, no scene scan)
        int batterySpace = sack != null ? sack.batterySpace : 4;
        if (batterySpace <= spaceLeft)
        {
            bestSqr = float.MaxValue;
            Battery bestBat = null;
            for (int k = 0; k < Battery.all.Count; k++)
            {
                var bat = Battery.all[k];
                if (bat == null || !bat.transform.InDungeon()) continue;
                if (bat.pad != null || bat == Battery.held || bat.following) continue;   // slotted/held/ring aren't loot
                if (bat.claimedBy != null && bat.claimedBy != this) continue;
                float d = ((Vector2)bat.transform.position - pos).sqrMagnitude;
                if (d < bestSqr) { bestSqr = d; bestBat = bat; }
            }
            if (bestBat != null) { bestBat.claimedBy = this; batteryTarget = bestBat; return true; }
        }
        return false;
    }

    void PickupTarget()
    {
        if (chipTarget != null)
        {
            AddCargo(new CargoEntry { kind = 0, space = chipTarget.SpaceCost, sizeClass = chipTarget.sizeClass, element = chipTarget.element, refined = chipTarget.refined });
            chipTarget.AbsorbInto(transform);   // visible swallow: ease-out shrink into the front
            chipTarget = null;
            // moving chip is work: a flat fee for claws, the small handling fee on top of a bag's space tariff
            energy = Mathf.Max(0f, energy - (Bare ? DroneManager.BareChipPickupCost : DroneManager.ChipMoveCost));
        }
        else if (equipmentTarget != null)
        {
            var go = equipmentTarget.gameObject;
            if (equipmentTarget.claimedBy == this) equipmentTarget.claimedBy = null;
            AddCargo(new CargoEntry { kind = 2, space = sack != null ? sack.equipmentSpace : 3, payload = go });
            go.transform.SetParent(transform);
            go.SetActive(false);
            equipmentTarget = null;
        }
        else if (batteryTarget != null)
        {
            var go = batteryTarget.gameObject;
            if (batteryTarget.claimedBy == this) batteryTarget.claimedBy = null;
            AddCargo(new CargoEntry { kind = 2, space = sack != null ? sack.batterySpace : 4, payload = go });
            go.transform.SetParent(transform);
            go.SetActive(false);
            batteryTarget = null;
        }
    }

    void AddCargo(CargoEntry e)
    {
        cargo.Add(e);
        cargoSpaceUsed += e.space;
        if (equipment == DroneEquipment.Bag) bagUsed = true;   // this bag has done its one haul
        // chips spend the daily haul quota; carried items don't — and neither does SHELVING
        // (the idle tidy-up must never eat the quota a real customer's haul needs later)
        if (e.kind != 2 && !(chipConsumer is Tube))
        {
            if (hauledDay != SpawnManager.day) { hauledDay = SpawnManager.day; hauledSpaceToday = 0; }
            hauledSpaceToday += e.space;
        }
        // the bag's tariff: space swallowed is charge spent, so one full charge = one full bag
        // (a bare drone's chip already paid its flat pickup fee in PickupTarget)
        if (!(Bare && e.kind == 0)) energy = Mathf.Max(0f, energy - e.space * CollectCostPerSpace);
        SetCargoUnits(cargoSpaceUsed);
        if (sack != null) sack.SetFill(cargoSpaceUsed / (float)SackMaxSpace);
    }

    void TickShuttleHome()
    {
        // Run over (bag full or charge spent): park at the dungeon pad and WAIT — drones never
        // ride the link on their own. The only ways home are the player's teleport (DroneManager's
        // recall sweep) — pads coming online for the first time mid-dive only deploy, never recall.
        if (!transform.InDungeon()) { state = HasCargo ? State.DumpLoot : State.ReturningToDock; return; }
        Telepad pad = assignedPad != null ? (assignedPad.IsDungeonSide ? assignedPad : assignedPad.Linked) : null;
        Vector2 park = pad != null && pad.IsOperational ? (Vector2)pad.RallyPoint : RallySpot();
        MoveToward(park, 0.5f);
    }

    void TickDumpLoot()
    {
        if (!HasCargo)
        {
            if (MaybeBreakBag()) return;   // single-use: the emptied bag comes apart
            state = State.ReturningToDock;
            return;
        }

        // Chips land where they're WANTED first: any chip-eater still short — and able to TAKE
        // something aboard — gets fed before anything hits the scrap pile. Works flat too —
        // dumping costs no charge.
        if (CargoChipSpace() > 0)
        {
            var c = ConsumerWantingChips();
            if (c != null)
            {
                if (!MoveToward(DropPointFor(c), DepositStopDistance(c))) return;
                int wantSpace = Mathf.CeilToInt(c is Tube ? c.ChipDemandSpace : ChipConsumers.NetDemandSpace(c));
                DumpChipsFor(c, wantSpace);
                return;   // next tick: another hungry customer, or the scrap pile with the rest
            }
        }

        if (!MoveToward(DroneManager.ScrapPoint, 0.6f)) return;
        DumpCargoAt(DroneManager.ScrapPoint);
        if (MaybeBreakBag()) return;   // single-use: the emptied bag comes apart
        // No solo hop back down — the next deployment rides the player's dive (or a freshly
        // built pad's TryDeployNow). More work if there is any, else patrol; a spent charge
        // routes home by itself (the loiter tick sends flat drones to the charger).
        if (!TryDispatchWork()) GoLoiter();
    }

    /// <summary>Spill everything: chips re-scatter as scrap, carried items (batteries/equipment)
    /// drop as real objects. Also the death-drop path.</summary>
    void DumpCargoAt(Vector2 p)
    {
        foreach (var e in cargo)
        {
            if (e.kind == 0)
            {
                var dumped = DroneManager.SpawnScrap((Vector3)p + GS.RandCircle(0.1f, 0.9f), e.sizeClass, e.element);
                if (dumped != null) dumped.refined = e.refined;
            }
            else if (e.payload != null)
            {
                e.payload.transform.SetParent(GS.FindParent(GS.Parent.loot));
                e.payload.transform.position = (Vector3)p + GS.RandCircle(0.2f, 0.8f);
                e.payload.transform.rotation = Quaternion.identity;   // batteries/kit land upright
                e.payload.SetActive(true);
            }
        }
        cargo.Clear();
        cargoSpaceUsed = 0;
        SetCargoUnits(0);
        if (sack != null) sack.SetFill(0f);
    }

    // ------------------------------------------------------------------ rally fight

    void ApplyRallyBuff()
    {
        if (rallyBuffed) return;
        rallyBuffed = true;
        rallyBuffTimer = 10f;   // matches the shield's full life: 6s hold + 4s ramp-down
        // Self-expiring: instant at full strength, holds 6s, then ramps to zero over 4s — no
        // manual removal, so a recall/state hijack mid-fight can't strand a permanent shield.
        ShieldUtility.DecayingShield(this, 5f, 6f, 4f);
        // 7s, not the shield's nominal 10: the shield READS as spent early in its ramp-down,
        // so a full-length stim visibly outlived it — this ends the pair together to the eye.
        GS.Stat(this, "stim", 7f, 1.35f);
    }

    void TickRallyFight()
    {
        // Both dimensions: dungeon rallies at the pad/player, base rallies at the (0,0) refuge.
        bool dungeon = transform.InDungeon();
        Vector2 rallyCenter = RallySpot();
        float leash = DroneManager.RallyLeash;
        if (!threatened)
        {
            EndRallyFight(!dungeon ? State.ReturningToDock
                : equipment == DroneEquipment.Drill ? State.Drilling : State.DeployedTravel);
            return;
        }

        if (((Vector2)transform.position - rallyCenter).sqrMagnitude > leash * leash)
        {
            StopDrillVisual();
            MoveToward(rallyCenter, 1f);   // never adventure beyond the leash
            return;
        }

        Transform e = null;
        if (dungeon)
        {
            if (MinePathManager.TryNearestEnemy(transform.position, out Transform t, out _)) e = t;
        }
        else
        {
            // Base-side the refuge sits on a building footprint — a BLOCKED cell in the base
            // flow grid, where the path query reads UNREACHED and names nobody (drones hovered
            // at (0,0) without ever engaging). The arena is open ground: a plain radius scan
            // around the rally point targets fine.
            var arena = GS.FindEnemies(tag, rallyCenter, leash, false, false);
            float best = float.MaxValue;
            for (int k = 0; k < arena.Count; k++)
            {
                if (arena[k] == null) continue;
                float d2 = ((Vector2)arena[k].position - (Vector2)transform.position).sqrMagnitude;
                if (d2 < best) { best = d2; e = arena[k]; }
            }
        }
        if (e != null && ((Vector2)e.position - rallyCenter).sqrMagnitude <= leash * leash)
        {
            FaceDir((Vector2)e.position - (Vector2)transform.position);
            MoveToward(e.position, 0.45f);
            // stim + shield only once the drone actually closes on its target, not en route
            if (!rallyBuffed && ((Vector2)e.position - (Vector2)transform.position).sqrMagnitude < 1.2f * 1.2f)
                ApplyRallyBuff();
            if (drillBit != null)
            {
                drillBit.SetActiveDrilling(true);
                drillBit.CombatTick();
            }
        }
        else
        {
            StopDrillVisual();
            MoveToward(rallyCenter, 0.6f);
        }
    }

    void EndRallyFight(State next)
    {
        // The shield decays on its own schedule; rallyBuffed rides out its timer so hopping
        // out and back into a fight can't stack fresh shields.
        StopDrillVisual();
        state = next;
    }

    // ------------------------------------------------------------------ idle life

    /// <summary>Animation seam: every expressive beat routes through here. Today it pops the
    /// minimal speech bubble; real body animation can later hang off the same calls.</summary>
    /// <summary>An expressive beat. Since 2026-09-13 an emote IS body animation: the drone plays
    /// the 0,1,2 / 2,1,0 sweep for as long as the bubble used to show (pop-in + hold + pop-out),
    /// then falls back to its plain frame cycle. The ASCII bubble itself only appears when
    /// DroneManager.speechBubbles is on.</summary>
    public void Emote(DroneEmote e, float hold = 1.4f)
    {
        emoteUntil = Mathf.Max(emoteUntil, Time.time + hold + 0.24f);
        if (!DroneManager.SpeechBubbles) return;
        if (bubble == null) bubble = DroneSpeechBubble.Attach(transform, sr);
        bubble.Show(e, hold);
    }

    float NextIdleDelay()
        => DroneManager.IdleCooldown * Mathf.Lerp(1.6f, 0.5f, restless) * Random.Range(0.7f, 1.4f);

    /// <summary>THE COLONY JOB BOARD, in priority order — shared by the dock and every idle
    /// state, so a drone anywhere notices work without being ordered. Telepad requests are NOT
    /// here: those are filled at dive time by DroneManager, never chased by individuals. Sets
    /// state and returns true when a job took.</summary>
    bool TryDispatchWork()
    {
        if (!Charged) return false;
        // drill: deconstruct marked ore — unless the whole drill fleet is reserved by telepad
        // requests (they save their charge for the dive; see DroneManager.BaseMiningAllowed)
        if (equipment == DroneEquipment.Drill && !transform.InDungeon()
            && DroneManager.BaseMiningAllowedCached() && OreMarks.Any)
        {
            state = State.MineBaseOre;
            return true;
        }
        // healing is the no-kit housekeepers' trade — bags haul, they don't patch
        if (equipment == DroneEquipment.None && Peaceful()
            && DroneManager.RepairWorkAvailable(PathZone.AtBase(transform.position)))
        {
            state = State.RepairSweep;
            return true;
        }
        // demolition: deconstruct player-condemned buildings (Delete key — marks are base-side only)
        if (equipment == DroneEquipment.None && Peaceful() && !transform.InDungeon() && DemolitionMarks.Any)
        {
            state = State.Demolishing;
            return true;
        }
        // grabbing equipment outranks ANY battery action — kit first, then crewing
        if (equipment == DroneEquipment.None && TryTakeKitJob()) return true;
        if (equipment == DroneEquipment.None && TryTakePilotSeat()) return true;
        // battery logistics after the wave: REGULAR drones and bags both run the station swaps
        // (bags are usually reserved for telepad dives, so the housekeeping fleet must qualify).
        if ((equipment == DroneEquipment.None || equipment == DroneEquipment.Bag)
            && Peaceful() && !transform.InDungeon() && TryTakeBatteryWork())
            return true;
        return false;
    }

    // ------------------------------------------------------------------ battery-station logistics

    /// <summary>The overnight battery run, in priority order: haul a discharged battery onto a
    /// station, feed the chip-eaters, take a finished battery back to its home spot, trade a
    /// fuller free spare onto a drained working pad, distribute spares. Fires from the job
    /// board each new day (batteries drained yesterday aren't ChargedToday, so they qualify
    /// the moment the day turns). Only the station legs need a station — chips, the upgrade
    /// swap and distribution serve the colony from day one, before any station is built.
    /// The first seconds after a wave clears belong to repairs and loot: every BATTERY leg
    /// waits out DroneManager.BatteryWorkAllowed; the chip run is loot work and never waits.</summary>
    bool TryTakeBatteryWork()
    {
        bool batteriesAllowed = DroneManager.BatteryWorkAllowed;
        if (batteriesAllowed && BatteryStation.all.Count > 0)
        {
            Battery b = BatteryStation.FindBatteryForCharge(this, out BatteryStation st);
            if (b != null)
            {
                b.claimedBy = this;
                st.inboundBatteries++;
                batteryHaul = b;
                stationTarget = st;
                batteryTask = BatteryTask.PickupForStation;
                state = State.BatteryWork;
                return true;
            }
        }

        // Chip runs: BAGS serve every chip-eater (grinders, refiner, walls, construction) and
        // spend the daily haul quota like any other pickup; REGULAR drones have no bag, but
        // they carry ONE chip at a time (any size; DroneManager.bareChipsPerTrip) to CONSTRUCTION SITES only —
        // ghost buildings are everyone's job, quota-free. EVERY chip-eating building posts
        // through ChipConsumers, and the search prefers the largest chip class the customer takes.
        // Tubes are NOT on this board — shelving is the last leg of all, below.
        IChipConsumer eater = null;
        OreChip chip = null;
        bool scanChips = Time.time >= chipSearchT;   // PERF: a beat between scans after a miss
        if (scanChips)
        {
            if (equipment == DroneEquipment.Bag && HasDailyHaulQuota)
                chip = ChipConsumers.FindChipJob(this, EffectiveSpaceLeft, out eater);
            else if (equipment == DroneEquipment.None)
                chip = ChipConsumers.FindChipJob(this, EffectiveSpaceLeft, out eater, constructionOnly: true);
            if (chip != null) { TakeChipJob(chip, eater); return true; }
        }

        if (!batteriesAllowed) { if (scanChips) StampChipMiss(); return false; }

        if (BatteryStation.all.Count > 0)
        {
            Battery b = BatteryStation.FindBatteryToReturn(this, out BatteryStation st);
            if (b != null)
            {
                b.claimedBy = this;
                batteryHaul = b;
                stationTarget = st;
                batteryTask = BatteryTask.PickupReturn;
                state = State.BatteryWork;
                return true;
            }
        }

        // wave-end pad upgrade: a fuller free-floating spare (the scene's game-start batteries,
        // player drops — stock the station economy doesn't own) trades onto a drained working
        // pad. BOTH batteries are claimed so no other drone grabs either half of the trade.
        Battery outgoing = BatteryDistribution.FindUpgradeSwap(this, out Battery spare);
        if (outgoing != null)
        {
            spare.claimedBy = this;
            outgoing.claimedBy = this;
            batteryHaul = spare;
            upgradeTarget = outgoing;
            batteryTask = BatteryTask.PickupForUpgrade;
            state = State.BatteryWork;
            return true;
        }

        // distribution: stock powered pads/hubs from spares — pins first, then evenly by consumers
        Battery place = BatteryDistribution.FindPlacement(this, out EnergyPad padDest);
        if (place != null)
        {
            place.claimedBy = this;
            padDest.inboundBatteries++;
            batteryHaul = place;
            padTarget = padDest;
            batteryTask = BatteryTask.PickupForPad;
            state = State.BatteryWork;
            return true;
        }

        // SHELVING — the least important job on the board (user rule 2026-09-13), but a JOB:
        // it outranks patrol, chat and cards. Any drone with nothing else to do tidies loose
        // chip onto the Tube shelves — a bag by the bagful, a bare drone one chip per
        // trip — nearest-the-base-centre shape first. QUOTA-FREE (the daily haul quota exists
        // to ration real customer work, and shelving pickups don't spend it — AddCargo). Chip
        // never moves shelf to shelf: FindChipFor's shelf pass is closed to stores (a chip
        // fetched off a shelf for a customer that no longer wants it goes back on a shelf via
        // the dump run — never to the scrap pile).
        if (scanChips && (equipment == DroneEquipment.Bag || equipment == DroneEquipment.None))
        {
            chip = ChipConsumers.FindChipJob(this, EffectiveSpaceLeft, out eater, shelving: true);
            if (chip != null) { TakeChipJob(chip, eater); return true; }
            StampChipMiss();
        }
        return false;
    }

    /// <summary>Claim a chip job off the board. Inbound is reserved at the CLAIM (not the
    /// swallow), so parallel drones never all plan against the same demand; a spoiled claim
    /// hands its reservation back.</summary>
    void TakeChipJob(OreChip chip, IChipConsumer eater)
    {
        chip.claimedBy = this;
        consumerChipTarget = chip;
        chipConsumer = eater;
        pendingChipSpace = chip.SpaceCost;
        chipsForConsumerSpace += chip.SpaceCost;
        eater.InboundChipSpace += chip.SpaceCost;
        batteryTask = BatteryTask.GatherChips;
        state = State.BatteryWork;
    }

    void TickBatteryWork()
    {
        if (threatened && !HasCargo && carriedBattery == null)
        {
            ReleaseBatteryWork();
            state = State.Evading;
            return;
        }
        if (!Charged || transform.InDungeon()
            || (equipment != DroneEquipment.Bag && equipment != DroneEquipment.None))
        {
            ReleaseBatteryWork();
            state = State.ReturningToDock;
            return;
        }

        // Equipment outranks ANY battery action: a kit summons mid-job ditches the battery at
        // the nearest station and leaves the rest to the fleet.
        if (equipment == DroneEquipment.None && batteryTask != BatteryTask.BailToStation
            && (kitScanT -= Time.fixedDeltaTime) <= 0f)
        {
            kitScanT = 1f;
            if (KitWorkAvailable())
            {
                if (carriedBattery == null)
                {
                    ReleaseBatteryWork();
                    if (!TryDispatchWork()) GoLoiter();
                    return;
                }
                BailBatteryWorkToStation();
                return;
            }
        }

        switch (batteryTask)
        {
            case BatteryTask.PickupForStation:
            {
                var b = batteryHaul;
                if (b == null || b.claimedBy != this || b.following || b == Battery.held
                    || b.pad is BatteryStation || b.pad is CapacitorNode
                    || stationTarget == null || !stationTarget.builtYet)
                {
                    // mid-batch a spoiled pickup doesn't end the RUN: drop that one claim and
                    // fly what's already aboard to the station
                    if (carriedBattery != null && stationTarget != null && stationTarget.builtYet)
                    {
                        if (b != null && b.claimedBy == this) b.claimedBy = null;
                        stationTarget.inboundBatteries = Mathf.Max(0, stationTarget.inboundBatteries - 1);
                        batteryHaul = carriedBattery;
                        batteryTask = BatteryTask.DeliverToStation;
                        return;
                    }
                    ReleaseBatteryWork();
                    if (!TryDispatchWork()) GoLoiter();
                    return;
                }
                Vector2 bpos = b.transform.position;
                if (!MoveToward(bpos, 0.4f)) return;
                FaceDir(bpos - (Vector2)transform.position);
                b.RememberHome();                       // capture the rack BEFORE unslotting
                if (b.pad != null) b.pad.UnslotBattery(b);
                if (carriedBattery == null) CarryBattery(b);
                else StowBatteryInBag(b);
                // BAG BATCH: with sack room, more flat batteries about and a rack that can still
                // absorb them, keep collecting before flying the station leg — one round trip
                // charges the lot. Regular drones stay single-carry (nothing to stow them in).
                if (equipment == DroneEquipment.Bag
                    && (sack != null ? sack.batterySpace : 4) <= EffectiveSpaceLeft)
                {
                    Battery next = stationTarget.FindBatteryForBatch(this);
                    if (next != null)
                    {
                        next.claimedBy = this;
                        stationTarget.inboundBatteries++;
                        batteryHaul = next;
                        return;   // stay on this leg — next stop, the next battery
                    }
                }
                batteryHaul = carriedBattery;
                batteryTask = BatteryTask.DeliverToStation;
                return;
            }

            case BatteryTask.DeliverToStation:
            {
                var st = stationTarget;
                if (st == null || !st.builtYet)
                {
                    ReleaseBatteryWork();               // sets the carried battery down where we are
                    if (!TryDispatchWork()) GoLoiter();
                    return;
                }
                if (!MoveToward(st.transform.position, 0.55f)) return;
                // bag batch lands first: each stowed battery takes a rack slot (its recorded
                // home rides along for the return leg); overflow lies beside the station as stock
                for (int k = batteryBatch.Count - 1; k >= 0; k--)
                {
                    var extra = batteryBatch[k];
                    batteryBatch.RemoveAt(k);
                    RemoveCargoPayload(extra != null ? extra.gameObject : null);
                    st.inboundBatteries = Mathf.Max(0, st.inboundBatteries - 1);
                    if (extra == null) continue;
                    extra.transform.SetParent(GS.FindParent(GS.Parent.loot), true);
                    extra.transform.position = st.transform.position + GS.RandCircle(0.2f, 0.5f);
                    extra.transform.rotation = Quaternion.identity;
                    extra.gameObject.SetActive(true);
                    extra.claimedBy = null;
                    st.TrySlotBattery(extra, playerAction: false);   // rack full → lies beside
                }
                var flat = carriedBattery;
                SetDownBattery();
                st.inboundBatteries = Mathf.Max(0, st.inboundBatteries - 1);
                stationTarget = null;
                batteryHaul = null;
                if (flat == null)
                {
                    batteryTask = BatteryTask.None;
                    if (!TryDispatchWork()) GoLoiter();
                    return;
                }

                // THE SWAP: a meaningfully-fuller station battery comes out first (freeing its
                // slot for the flat one) and rides home to the flat one's rack spot. The flat one
                // stays behind as station stock — once the grinder charges it, it's the next swap-out.
                Battery swap = st.PickSwapOut(this, flat);
                if (swap != null) st.UnslotBattery(swap);
                if (!st.TrySlotBattery(flat, playerAction: false))
                {
                    // no slot and nothing to swap (rack changed mid-flight) — take it back home
                    if (swap != null) st.TrySlotBattery(swap, playerAction: false);   // undo the pull, keep the rack whole
                    batteryHaul = flat;
                    CarryBattery(flat);
                    batteryTask = BatteryTask.DeliverReturn;
                    return;
                }
                flat.claimedBy = null;
                if (swap != null)
                {
                    swap.TransferHomeFrom(flat);        // the charged one inherits the rack spot
                    flat.ForgetHome();                  // the flat one is station stock now
                    swap.claimedBy = this;
                    batteryHaul = swap;
                    CarryBattery(swap);
                    batteryTask = BatteryTask.DeliverReturn;
                    return;
                }
                batteryTask = BatteryTask.None;
                if (!TryDispatchWork()) GoLoiter();
                return;
            }

            case BatteryTask.GatherChips:
            {
                var c = chipConsumer;
                if (!ChipConsumers.Active(c))
                {
                    ReleaseBatteryWork();               // chips stay aboard; DumpLoot banks them later
                    state = HasCargo ? State.DumpLoot : State.Loitering;
                    if (state == State.Loitering) GoLoiter();
                    return;
                }
                var chip = consumerChipTarget;
                if (chip == null || chip.Absorbing || chip.claimedBy != this || chip.SpaceCost > EffectiveSpaceLeft)
                {
                    if (chip != null && chip.claimedBy == this) chip.claimedBy = null;
                    consumerChipTarget = null;
                    if (pendingChipSpace > 0)
                    {
                        // the spoiled claim's inbound reservation dies with it
                        chipsForConsumerSpace = Mathf.Max(0, chipsForConsumerSpace - pendingChipSpace);
                        c.InboundChipSpace = Mathf.Max(0, c.InboundChipSpace - pendingChipSpace);
                        pendingChipSpace = 0;
                    }
                    // keep gathering while the customer still wants more than the fleet has
                    // inbound — and this drone still has quota to spend on it
                    bool wantMore = EffectiveSpaceLeft > 0 && (equipment == DroneEquipment.None || HasDailyHaulQuota || c is Tube)
                        && ChipConsumers.NetDemandSpace(c) > 0f;   // bare drones: construction is quota-free; shelving always is
                    if (wantMore)
                    {
                        var next = ChipConsumers.FindChipFor(c, this, EffectiveSpaceLeft);
                        if (next != null)
                        {
                            next.claimedBy = this;
                            consumerChipTarget = next;
                            pendingChipSpace = next.SpaceCost;
                            chipsForConsumerSpace += next.SpaceCost;
                            c.InboundChipSpace += next.SpaceCost;
                            return;
                        }
                    }
                    // ONE EMPTYING PER BAG: this customer is served (or out of chip) — keep filling
                    // the bag for whoever else is hungry before flying the delivery run. The chips
                    // aboard reach every customer through the dump run's fair-share routing.
                    if (equipment == DroneEquipment.Bag && EffectiveSpaceLeft > 0 && (HasDailyHaulQuota || c is Tube))
                    {
                        // a shelving run tops up for other shelves only; a customer run never adds shelf chip
                        var more = ChipConsumers.FindChipJob(this, EffectiveSpaceLeft, out IChipConsumer other, shelving: c is Tube);
                        if (more != null && other != null && other != c)
                        {
                            c.InboundChipSpace = Mathf.Max(0, c.InboundChipSpace - chipsForConsumerSpace);
                            chipsForConsumerSpace = 0;
                            chipConsumer = other;
                            more.claimedBy = this;
                            consumerChipTarget = more;
                            pendingChipSpace = more.SpaceCost;
                            chipsForConsumerSpace += more.SpaceCost;
                            other.InboundChipSpace += more.SpaceCost;
                            return;
                        }
                    }
                    if (chipsForConsumerSpace > 0 || CargoChipSpace() > 0) { batteryTask = BatteryTask.DeliverChips; return; }
                    ReleaseBatteryWork();
                    if (!TryDispatchWork()) GoLoiter();
                    return;
                }
                Vector2 cpos = chip.transform.position;
                if (!MoveToward(cpos, 0.32f)) return;
                FaceDir(cpos - (Vector2)transform.position);
                // swallowed on the normal bag tariff; its inbound share was reserved at the CLAIM
                // (the fair-share ledger still ticks at the HANDOVER, in DumpChipsFor)
                AddCargo(new CargoEntry { kind = 0, space = chip.SpaceCost, sizeClass = chip.sizeClass, element = chip.element, refined = chip.refined });
                pendingChipSpace = 0;   // pending → carried; the earmark totals don't change
                chip.AbsorbInto(transform);
                consumerChipTarget = null;
                return;
            }

            case BatteryTask.DeliverChips:
            {
                var c = chipConsumer;
                if (!ChipConsumers.Active(c))
                {
                    ReleaseBatteryWork();
                    state = HasCargo ? State.DumpLoot : State.Loitering;
                    if (state == State.Loitering) GoLoiter();
                    return;
                }
                if (!MoveToward(DropPointFor(c), DepositStopDistance(c))) return;
                // hand over only what's still wanted: the customer's net unserved demand plus
                // this drone's own earmark (already counted inbound) — dive leftovers, and
                // demand met by others mid-flight, stay aboard for the dump run's fair-share
                // routing instead of burying the drop point
                int wantSpace = Mathf.CeilToInt(ChipConsumers.NetDemandSpace(c)) + chipsForConsumerSpace;
                DumpChipsFor(c, wantSpace);
                batteryTask = BatteryTask.None;
                chipConsumer = null;
                if (CargoChipSpace() > 0) { state = State.DumpLoot; return; }   // withheld chips ride on
                if (MaybeBreakBag()) return;   // single-use: the emptied bag comes apart
                if (!TryDispatchWork()) GoLoiter();
                return;
            }

            case BatteryTask.PickupReturn:
            {
                var b = batteryHaul;
                if (b == null || b.claimedBy != this || stationTarget == null || b.pad != stationTarget)
                {
                    ReleaseBatteryWork();
                    if (!TryDispatchWork()) GoLoiter();
                    return;
                }
                Vector2 bpos = b.transform.position;
                if (!MoveToward(bpos, 0.45f)) return;
                FaceDir(bpos - (Vector2)transform.position);
                stationTarget.UnslotBattery(b);         // stamps its once-a-day if it drank this visit
                CarryBattery(b);
                stationTarget = null;
                batteryTask = BatteryTask.DeliverReturn;
                return;
            }

            case BatteryTask.DeliverReturn:
            {
                var b = carriedBattery;
                if (b == null)
                {
                    ReleaseBatteryWork();
                    if (!TryDispatchWork()) GoLoiter();
                    return;
                }
                bool padHome = b.hasHome && b.homePad != null && b.homePad.builtYet;
                Vector2 home = padHome ? (Vector2)b.homePad.transform.position
                    : b.hasHome ? b.homePos : DroneManager.ScrapPoint;
                if (!MoveToward(home, 0.5f)) return;
                SetDownBattery();
                b.claimedBy = null;
                batteryHaul = null;
                if (padHome && !b.homePad.TrySlotBattery(b, playerAction: false))
                {
                    // its rack filled meanwhile — bank it at a station, never pile it at the pad
                    b.ForgetHome();
                    b.claimedBy = this;
                    batteryHaul = b;
                    CarryBattery(b);
                    BailBatteryWorkToStation();
                    return;
                }
                if (!padHome) b.transform.position = home;   // loose home — back on its old spot
                b.ForgetHome();
                batteryTask = BatteryTask.None;
                if (!TryDispatchWork()) GoLoiter();
                return;
            }

            case BatteryTask.BailToStation:
            {
                var st = stationTarget;
                var b = carriedBattery;
                if (b == null)
                {
                    ReleaseBatteryWork();
                    if (!TryDispatchWork()) GoLoiter();
                    return;
                }
                if (st == null || !st.builtYet)
                {
                    ReleaseBatteryWork();               // station died — battery lands here, still recoverable
                    if (!TryDispatchWork()) GoLoiter();
                    return;
                }
                if (!MoveToward(st.transform.position, 0.55f)) return;
                SetDownBattery();
                st.inboundBatteries = Mathf.Max(0, st.inboundBatteries - 1);
                stationTarget = null;
                batteryHaul = null;
                b.claimedBy = null;
                st.TrySlotBattery(b, playerAction: false);   // rack full → it lies beside the station
                batteryTask = BatteryTask.None;
                if (!TryDispatchWork()) GoLoiter();
                return;
            }

            case BatteryTask.PickupForPad:
            {
                var b = batteryHaul;
                if (b == null || b.claimedBy != this || b.following || b == Battery.held
                    || padTarget == null || !padTarget.builtYet)
                {
                    ReleaseBatteryWork();
                    if (!TryDispatchWork()) GoLoiter();
                    return;
                }
                Vector2 bpos = b.transform.position;
                if (!MoveToward(bpos, 0.4f)) return;
                FaceDir(bpos - (Vector2)transform.position);
                if (b.pad != null) b.pad.UnslotBattery(b);   // station stock stamps if it drank here
                CarryBattery(b);
                batteryTask = BatteryTask.DeliverToPad;
                return;
            }

            case BatteryTask.DeliverToPad:
            {
                var pt = padTarget;
                if (pt == null || !pt.builtYet)
                {
                    ReleaseBatteryWork();               // sets the carried battery down where we are
                    if (!TryDispatchWork()) GoLoiter();
                    return;
                }
                if (!MoveToward(pt.transform.position, 0.5f)) return;
                var b = carriedBattery;
                SetDownBattery();
                pt.inboundBatteries = Mathf.Max(0, pt.inboundBatteries - 1);
                padTarget = null;
                batteryHaul = null;
                if (b != null)
                {
                    b.claimedBy = null;
                    b.ForgetHome();                     // this rack is its home now
                    if (!pt.TrySlotBattery(b, playerAction: false))
                    {
                        // rack filled mid-flight — bank it at a station, never pile it at the pad
                        b.claimedBy = this;
                        batteryHaul = b;
                        CarryBattery(b);
                        BailBatteryWorkToStation();
                        return;
                    }
                }
                batteryTask = BatteryTask.None;
                if (!TryDispatchWork()) GoLoiter();
                return;
            }

            case BatteryTask.PickupForUpgrade:
            {
                var spare = batteryHaul;
                var outB = upgradeTarget;
                if (spare == null || spare.claimedBy != this || spare.pad != null
                    || spare.following || spare == Battery.held
                    || outB == null || outB.claimedBy != this || outB.pad == null
                    || outB.pad is BatteryStation || outB.pad is CapacitorNode || !outB.pad.builtYet)
                {
                    ReleaseBatteryWork();
                    if (!TryDispatchWork()) GoLoiter();
                    return;
                }
                Vector2 bpos = spare.transform.position;
                if (!MoveToward(bpos, 0.4f)) return;
                FaceDir(bpos - (Vector2)transform.position);
                CarryBattery(spare);
                batteryTask = BatteryTask.DeliverUpgrade;
                return;
            }

            case BatteryTask.DeliverUpgrade:
            {
                var spare = carriedBattery;
                var outB = upgradeTarget;
                var pad = outB != null ? outB.pad : null;
                // margin re-check at the tighter delivery floor: a generator may have been
                // refilling the slotted battery mid-flight — never land a downgrade (the floor
                // scales like the planning gate, so a dreg trade onto a dead pad still lands)
                if (spare == null || outB == null || outB.claimedBy != this
                    || pad == null || pad is BatteryStation || pad is CapacitorNode || !pad.builtYet
                    || spare.energy < outB.energy + BatteryStation.MarginOver(outB))
                {
                    if (outB != null && outB.claimedBy == this) outB.claimedBy = null;
                    upgradeTarget = null;
                    ReleaseBatteryWork();               // sets the carried spare down where we are
                    if (!TryDispatchWork()) GoLoiter();
                    return;
                }
                if (!MoveToward(pad.transform.position, 0.5f)) return;
                // THE TRADE: fuller spare into the slot the drained cell vacates
                SetDownBattery();
                spare.claimedBy = null;
                batteryHaul = null;
                upgradeTarget = null;
                pad.UnslotBattery(outB);
                if (!pad.TrySlotBattery(spare, playerAction: false))
                {
                    // rack changed mid-flight — undo the pull, the spare lies loose right here
                    pad.TrySlotBattery(outB, playerAction: false);
                    outB.claimedBy = null;
                    batteryTask = BatteryTask.None;
                    if (!TryDispatchWork()) GoLoiter();
                    return;
                }
                // the drained one: bank it at a station when one stands (stock for the next
                // charge run), else set it down beside the pad as the colony's next spare
                CarryBattery(outB);
                if (BatteryStation.all.Count > 0)
                {
                    batteryHaul = outB;
                    BailBatteryWorkToStation();
                    return;
                }
                SetDownBattery();
                outB.claimedBy = null;
                batteryTask = BatteryTask.None;
                if (!TryDispatchWork()) GoLoiter();
                return;
            }

            default:
                ReleaseBatteryWork();
                if (!TryDispatchWork()) GoLoiter();
                return;
        }
    }

    void CarryBattery(Battery b)
    {
        carriedBattery = b;
        b.transform.SetParent(transform);
        b.transform.localPosition = new Vector3(0f, -0.26f, 0f);   // rides at the work face
        b.gameObject.SetActive(false);
    }

    void SetDownBattery()
    {
        var b = carriedBattery;
        carriedBattery = null;
        if (b == null) return;
        b.transform.SetParent(GS.FindParent(GS.Parent.loot), true);
        b.transform.position = transform.position;
        b.transform.rotation = Quaternion.identity;   // never lands with the drone's spin
        b.gameObject.SetActive(true);
    }

    /// <summary>Batch pickup (bag drones): an extra flat battery rides IN THE BAG on the normal
    /// cargo tariff (space + charge), so batch size is bounded by sack capacity like any haul.</summary>
    void StowBatteryInBag(Battery b)
    {
        batteryBatch.Add(b);
        AddCargo(new CargoEntry { kind = 2, space = sack != null ? sack.batterySpace : 4, payload = b.gameObject });
        b.transform.SetParent(transform);
        b.gameObject.SetActive(false);
    }

    /// <summary>Remove a stowed payload's cargo entry (bag space refunds; spent charge doesn't).</summary>
    void RemoveCargoPayload(GameObject go)
    {
        for (int k = 0; k < cargo.Count; k++)
        {
            if (cargo[k].kind != 2 || cargo[k].payload != go) continue;
            cargoSpaceUsed = Mathf.Max(0, cargoSpaceUsed - cargo[k].space);
            cargo.RemoveAt(k);
            SetCargoUnits(cargoSpaceUsed);
            if (sack != null) sack.SetFill(cargoSpaceUsed / (float)SackMaxSpace);
            return;
        }
    }

    /// <summary>Unwind the bag batch outside a delivery: stowed batteries come back out beside
    /// the drone with claims released — the batch mirror of SetDownBattery. Home memory survives,
    /// so later runs still know where each belongs.</summary>
    void ReleaseBatteryBatch()
    {
        for (int k = batteryBatch.Count - 1; k >= 0; k--)
        {
            var b = batteryBatch[k];
            batteryBatch.RemoveAt(k);
            RemoveCargoPayload(b != null ? b.gameObject : null);
            if (b == null) continue;
            b.transform.SetParent(GS.FindParent(GS.Parent.loot), true);
            b.transform.position = transform.position + GS.RandCircle(0.15f, 0.4f);
            b.transform.rotation = Quaternion.identity;
            b.gameObject.SetActive(true);
            if (b.claimedBy == this) b.claimedBy = null;
        }
    }

    /// <summary>Total chip space riding in the bag.</summary>
    int CargoChipSpace()
    {
        int s = 0;
        for (int k = 0; k < cargo.Count; k++) if (cargo[k].kind == 0) s += cargo[k].space;
        return s;
    }

    /// <summary>The chip-eater this bag should visit next: still short of chips (counting what's
    /// already flying its way), able to be GIVEN at least one chip aboard (ChipConsumers.MayGive
    /// — so ore rides past the grinder while a refiner waits), ranked by the fleet's fair-share
    /// order (least served lately, nearest within a near-tie).</summary>
    IChipConsumer ConsumerWantingChips()
    {
        IChipConsumer best = null;
        for (int k = 0; k < ChipConsumers.all.Count; k++)
        {
            var c = ChipConsumers.all[k];
            if (!ChipConsumers.Active(c)) continue;
            if (!c.OnDroneBoard) continue;                      // belt-fed only (the Bundler): never a dump stop
            if (ChipConsumers.IsNonHostStoreBox(c)) continue;   // one bid per shelf (PERF)
            // a shelf counts by PHYSICAL room (its ring-netted gross want), not net of other
            // drones' reservations: chip in hand beats a claim in flight — the scrap pile is
            // never the answer while a shelf has a slot
            if ((c is Tube ? c.ChipDemandSpace : ChipConsumers.NetDemandSpace(c)) <= 0f) continue;
            if (!CargoHasChipFor(c)) continue;
            if (best == null || ChipConsumers.ServeFirst(c, best, transform.position)) best = c;
        }
        return best;
    }

    /// <summary>Where this drone hands over to a customer. A Tube shape takes chip at ANY
    /// of its boxes, so the drone goes to the one nearest itself (user rule 2026-09-13) rather
    /// than the host box; every other customer is met at its drop point.</summary>
    Vector2 DropPointFor(IChipConsumer c)
    {
        if (c is Tube s && s.cluster != null && s.cluster.members.Count > 0)
        {
            Vector2 me = transform.position, best = s.transform.position;
            float bestSqr = float.MaxValue;
            var boxes = s.cluster.members;
            for (int k = 0; k < boxes.Count; k++)
            {
                if (boxes[k] == null) continue;
                Vector2 p = boxes[k].transform.position;
                float d = (p - me).sqrMagnitude;
                if (d < bestSqr) { bestSqr = d; best = p; }
            }
            return best;
        }
        return c.ChipDropPoint;
    }

    /// <summary>How close a delivery flies before it lets go: well inside the customer's ring
    /// (a store box or a wall: right up to it; the wide refiner/ghost rings: within 0.7), so
    /// the deposit visibly leaves the drone and lands beside the building.</summary>
    static float DepositStopDistance(IChipConsumer c) => Mathf.Clamp(c.ChipIntakeRadius * 0.4f, 0.35f, 0.7f);

    /// <summary>Any bagged chip this customer may be given? (Same gate the dump runs — a load
    /// that's all spoken-for by keener customers never triggers the flight.)</summary>
    bool CargoHasChipFor(IChipConsumer c)
    {
        for (int k = 0; k < cargo.Count; k++)
            if (cargo[k].kind == 0 && ChipConsumers.MayGive(c, cargo[k].sizeClass, cargo[k].element, cargo[k].refined)) return true;
        return false;
    }

    /// <summary>Spill up to <paramref name="maxSpace"/> of the bagged chips the customer may be
    /// GIVEN beside its intake — a station's suction pulls each one in with the ease-in shrink.
    /// The customer's favourite chip goes first (appeal, then size), so a tight demand window is
    /// spent on ore before rock. Non-chip cargo (payloads) stays aboard, as do chips it
    /// can't eat, chips a keener hungry customer has dibs on, and any chip beyond what it wants.
    /// The handover is also where the fleet's fair-share ledger ticks.</summary>
    void DumpChipsFor(IChipConsumer c, int maxSpace = int.MaxValue)
    {
        float given = 0f;
        while (maxSpace > 0)
        {
            int pick = -1, pickAppeal = int.MinValue, pickSize = -1;
            for (int k = cargo.Count - 1; k >= 0; k--)
            {
                if (cargo[k].kind != 0) continue;
                if (!ChipConsumers.MayGive(c, cargo[k].sizeClass, cargo[k].element, cargo[k].refined)) continue;
                int a = c.ChipAppeal(cargo[k].sizeClass, cargo[k].element);
                if (a < pickAppeal || (a == pickAppeal && cargo[k].sizeClass <= pickSize)) continue;
                pick = k; pickAppeal = a; pickSize = cargo[k].sizeClass;
            }
            if (pick < 0) break;
            maxSpace -= cargo[pick].space;
            given += cargo[pick].space;
            // DEPOSIT (2026-09-13, "more accurate"): the chip leaves the DRONE — spawned just
            // ahead of it with a gentle nudge toward the customer's centre — so it settles well
            // inside the ring (the old drop-point puff + full tumble kick skidded a small chip a
            // unit or more, often clean out of a 0.45–0.75 ring). A shelf delivery is PLACED on
            // the box (inside the ring's "put here on purpose" radius, so the shelf takes it
            // whoever else is hungry), with barely any kick.
            Vector2 target = DropPointFor(c);
            Vector2 at; float kick;
            if (c is Tube) { at = target + GS.RandCircleV2(0.02f, 0.1f); kick = 0.08f; }
            else
            {
                Vector2 me = transform.position;
                Vector2 to = target - me;
                at = me + (to.sqrMagnitude > 1e-4f ? to.normalized * 0.12f : Vector2.zero) + GS.RandCircleV2(0f, 0.08f);
                kick = 0.3f;
            }
            Vector2 burst = at - (target - at);   // Tumble's dir = at − burst → toward the customer's centre
            var dropped = DroneManager.SpawnScrap((Vector3)at, cargo[pick].sizeClass, cargo[pick].element, burst, kick);
            if (dropped != null) dropped.refined = cargo[pick].refined;
            cargoSpaceUsed -= cargo[pick].space;
            cargo.RemoveAt(pick);
        }
        if (given > 0f) ChipConsumers.CreditServed(c, given);
        c.InboundChipSpace = Mathf.Max(0, c.InboundChipSpace - chipsForConsumerSpace);
        chipsForConsumerSpace = 0;
        cargoSpaceUsed = Mathf.Max(0, cargoSpaceUsed);
        SetCargoUnits(cargoSpaceUsed);
        if (sack != null) sack.SetFill(cargoSpaceUsed / (float)SackMaxSpace);
    }

    /// <summary>Any equipment work on the board? Mirrors TryTakeKitJob's criteria — the check a
    /// battery-hauling drone runs to notice it's been summoned for a kit.</summary>
    bool KitWorkAvailable()
    {
        for (int k = 0; k < DroneEquipmentItem.all.Count; k++)
        {
            var it = DroneEquipmentItem.all[k];
            if (it == null || it.transform.InDungeon()) continue;
            if (it.claimedBy != null && it.claimedBy != this) continue;
            return true;
        }
        var list = Building.buildings;
        for (int k = 0; k < list.Count; k++)
            if (list[k] is EquipmentWorkshop w && w.HasUnclaimedStock && PathZone.AtBase(w.transform.position))
                return true;
        return false;
    }

    /// <summary>Summoned to better work mid-haul: unwind every claim EXCEPT the battery in hand,
    /// then ditch it at the nearest station (BailToStation leg) for the rest of the fleet.</summary>
    void BailBatteryWorkToStation()
    {
        if (consumerChipTarget != null && consumerChipTarget.claimedBy == this) consumerChipTarget.claimedBy = null;
        consumerChipTarget = null;
        // an interrupted upgrade run releases its slotted-battery claim (the spare in hand,
        // if any, is what rides to the station)
        if (upgradeTarget != null && upgradeTarget != carriedBattery && upgradeTarget.claimedBy == this)
            upgradeTarget.claimedBy = null;
        upgradeTarget = null;
        if (chipConsumer != null && chipsForConsumerSpace > 0)
            chipConsumer.InboundChipSpace = Mathf.Max(0, chipConsumer.InboundChipSpace - chipsForConsumerSpace);
        chipConsumer = null;
        chipsForConsumerSpace = 0;
        pendingChipSpace = 0;
        if (stationTarget != null
            && (batteryTask == BatteryTask.PickupForStation || batteryTask == BatteryTask.DeliverToStation))
            stationTarget.inboundBatteries = Mathf.Max(0, stationTarget.inboundBatteries - 1);
        if (padTarget != null && (batteryTask == BatteryTask.PickupForPad || batteryTask == BatteryTask.DeliverToPad))
            padTarget.inboundBatteries = Mathf.Max(0, padTarget.inboundBatteries - 1);
        padTarget = null;
        if (batteryHaul != null && batteryHaul != carriedBattery && batteryHaul.claimedBy == this)
            batteryHaul.claimedBy = null;
        batteryHaul = carriedBattery;

        BatteryStation nearest = null;
        float bd = float.MaxValue;
        foreach (var st in BatteryStation.all)
        {
            if (st == null || !st.builtYet || !st.enabled) continue;
            float d = ((Vector2)st.transform.position - (Vector2)transform.position).sqrMagnitude;
            if (d < bd) { bd = d; nearest = st; }
        }
        stationTarget = nearest;
        if (nearest != null)
        {
            nearest.inboundBatteries++;
            batteryTask = BatteryTask.BailToStation;
            return;
        }
        // no station standing — set it down and go
        var b = carriedBattery;
        SetDownBattery();
        if (b != null && b.claimedBy == this) b.claimedBy = null;
        batteryHaul = null;
        batteryTask = BatteryTask.None;
        if (!TryDispatchWork()) GoLoiter();
    }

    /// <summary>Abandon whatever leg of the battery run is active: claims released, inbound
    /// counters unwound, any carried battery set down where the drone stands (home memory
    /// survives, so a later run still returns it to its rack).</summary>
    void ReleaseBatteryWork()
    {
        if (batteryTask == BatteryTask.None && carriedBattery == null && chipsForConsumerSpace == 0
            && batteryBatch.Count == 0) return;
        if (consumerChipTarget != null && consumerChipTarget.claimedBy == this) consumerChipTarget.claimedBy = null;
        consumerChipTarget = null;
        if (upgradeTarget != null && upgradeTarget.claimedBy == this) upgradeTarget.claimedBy = null;
        upgradeTarget = null;
        if (chipConsumer != null && chipsForConsumerSpace > 0)
            chipConsumer.InboundChipSpace = Mathf.Max(0, chipConsumer.InboundChipSpace - chipsForConsumerSpace);
        chipConsumer = null;
        chipsForConsumerSpace = 0;
        pendingChipSpace = 0;
        if (stationTarget != null
            && (batteryTask == BatteryTask.PickupForStation || batteryTask == BatteryTask.DeliverToStation
                || batteryTask == BatteryTask.BailToStation))
        {
            // one inbound reservation per outstanding claim: the battery in hand, every one
            // stowed in the bag, and a mid-batch pending pickup (batteryHaul beyond the hand)
            int outstanding = (carriedBattery != null ? 1 : 0) + batteryBatch.Count
                + (batteryHaul != null && batteryHaul != carriedBattery ? 1 : 0);
            stationTarget.inboundBatteries = Mathf.Max(0,
                stationTarget.inboundBatteries - Mathf.Max(1, outstanding));
        }
        ReleaseBatteryBatch();   // stowed batteries come back out beside the drone
        if (padTarget != null && (batteryTask == BatteryTask.PickupForPad || batteryTask == BatteryTask.DeliverToPad))
            padTarget.inboundBatteries = Mathf.Max(0, padTarget.inboundBatteries - 1);
        padTarget = null;
        if (batteryHaul != null && batteryHaul.claimedBy == this) batteryHaul.claimedBy = null;
        batteryHaul = null;
        stationTarget = null;
        SetDownBattery();   // never strand a battery inside a dead drone
        batteryTask = BatteryTask.None;
    }

    /// <summary>Colony kit pickup: claim the nearest unclaimed ground kit, else fly to a
    /// workshop with unclaimed stock. One claimant per item / unit of stock.</summary>
    bool TryTakeKitJob()
    {
        Vector2 pos = transform.position;
        DroneEquipmentItem item = null;
        float bestSqr = float.MaxValue;
        for (int k = 0; k < DroneEquipmentItem.all.Count; k++)
        {
            var it = DroneEquipmentItem.all[k];
            if (it == null || it.transform.InDungeon()) continue;
            if (it.claimedBy != null && it.claimedBy != this) continue;
            float d2 = ((Vector2)it.transform.position - pos).sqrMagnitude;
            if (d2 < bestSqr) { bestSqr = d2; item = it; }
        }
        if (item != null)
        {
            item.claimedBy = this;
            fetchItem = item;
            state = State.FetchKit;
            return true;
        }
        EquipmentWorkshop ws = null;
        bestSqr = float.MaxValue;
        var list = Building.buildings;
        for (int k = 0; k < list.Count; k++)
        {
            if (list[k] is not EquipmentWorkshop w || !w.HasUnclaimedStock) continue;
            if (!PathZone.AtBase(w.transform.position)) continue;
            float d2 = ((Vector2)w.transform.position - pos).sqrMagnitude;
            if (d2 < bestSqr) { bestSqr = d2; ws = w; }
        }
        if (ws == null) return false;
        ws.TryClaim(this);
        return true;
    }

    /// <summary>Colony crewing: a base-side hull short of pilots takes any spare drone.</summary>
    bool TryTakePilotSeat()
    {
        for (int k = 0; k < PilotedVehicle.all.Count; k++)
        {
            var v = PilotedVehicle.all[k];
            if (v == null || v.transform.InDungeon() || !v.NeedsPilots) continue;
            v.AssignPilot(this);
            state = State.BoardingVehicle;
            return true;
        }
        return false;
    }

    void TickFetchKit()
    {
        if (threatened) { ReleaseFetch(); state = State.Evading; return; }
        var it = fetchItem;
        if (it == null || it.transform.InDungeon() || (it.claimedBy != null && it.claimedBy != this))
        {
            fetchItem = null;
            GoLoiter();
            return;
        }
        if (!Charged) { ReleaseFetch(); state = State.ReturningToDock; return; }
        if (!MoveToward(it.transform.position, 0.35f)) return;
        var kind = it.kind;
        fetchItem = null;
        Destroy(it.gameObject);
        SetEquipment(kind);
        Emote(DroneEmote.Happy, 1f);   // new kit day
        if (!TryDispatchWork()) GoLoiter();
    }

    void ReleaseFetch()
    {
        if (fetchItem != null && fetchItem.claimedBy == this) fetchItem.claimedBy = null;
        fetchItem = null;
    }

    /// <summary>Boredom struck at the dock: schmoozers look for company first, everyone else
    /// heads out on patrol. Nobody comes back until a wave, a job, or a flat battery.</summary>
    void StartIdleJaunt()
    {
        idleTimer = NextIdleDelay();
        if (Random.value < chatty * 0.6f && TryStartChat()) return;
        GoLoiter();
        if (Random.value < 0.35f) Emote(DroneEmote.Sing);
    }

    /// <summary>Resume the patrol from wherever we are — the off-duty ground state.</summary>
    void GoLoiter()
    {
        PickLoiterPoint();
        loiterPauseT = 0f;
        state = State.Loitering;
    }

    /// <summary>Somewhere to drift: half the time sightseeing at a base building, otherwise
    /// open air around home turf (the dock anchors the patrol so nobody wanders off the map).</summary>
    void PickLoiterPoint()
    {
        loiterSightseeing = false;
        if (Random.value < 0.5f)
        {
            Building b = RandomBaseSight();
            if (b != null)
            {
                loiterSightseeing = true;
                loiterPoint = (Vector2)b.transform.position + GS.RandCircleV2(0.7f, 1.3f);
                return;
            }
        }
        Vector2 anchor = dock != null ? (Vector2)dock.transform.position : Vector2.zero;
        loiterPoint = anchor + GS.RandCircleV2(1.5f, Mathf.Max(2f, DroneManager.IdleWanderRadius));
    }

    /// <summary>Reservoir-pick a built base-side building within patrol range.</summary>
    Building RandomBaseSight()
    {
        Building pick = null;
        int seen = 0;
        Vector2 pos = transform.position;
        var list = Building.buildings;
        for (int k = 0; k < list.Count; k++)
        {
            Building b = list[k];
            if (b == null || !b.gameObject.activeInHierarchy) continue;
            if (!PathZone.AtBase(b.transform.position)) continue;
            if (((Vector2)b.transform.position - pos).sqrMagnitude > 15f * 15f) continue;
            seen++;
            if (Random.Range(0, seen) == 0) pick = b;
        }
        return pick;
    }

    /// <summary>Free for social calls: off-duty base-side, charged, calm, not already paired
    /// up or seated at a card table.</summary>
    bool IdleFree(Drone d)
        => d != null && d != this && !d.transform.InDungeon()
        && (d.state == State.Docked || d.state == State.Loitering)
        && d.Charged && !d.threatened && d.chatPartner == null && d.cardHost == null;

    void TickLoiter()
    {
        if (threatened) { state = State.Evading; return; }
        // wave shelter is the one trip home that outranks a loaded bag
        if (!Peaceful()) { state = State.ReturningToDock; return; }
        // never patrol (or head for the charger) on a loaded bag — leftovers a delivery
        // withheld (ore spoken-for by a keener customer, a half-wanted haul) ride the dump
        // run to whoever may take them, the rest to the scrap pile. Dumping costs no charge,
        // so a flat drone still delivers before it goes to sleep on the dock.
        if (equipment == DroneEquipment.Bag && HasCargo) { state = State.DumpLoot; return; }
        // flat battery and nothing aboard: to the charger
        if (!Charged) { state = State.ReturningToDock; return; }
        if (TryDispatchWork()) return;

        // passing hi: another idler close by → both stop for a quick o/ (5–10s)
        if (Time.time >= greetReadyT && (hiScanT -= Time.fixedDeltaTime) <= 0f)
        {
            hiScanT = 0.7f;
            Drone other = NearbyIdler(2.6f);
            if (other != null) { StartHi(other); return; }
        }

        if (!MoveToward(loiterPoint, 0.45f, DroneManager.IdleSpeedScale)) return;

        // arrived: wonder a moment (restless drones linger less), maybe say something
        if (loiterPauseT <= 0f)
        {
            loiterPauseT = Random.Range(0.8f, 4f) * Mathf.Lerp(1.3f, 0.6f, restless);
            if (Random.value < 0.3f + chatty * 0.3f)
                Emote(loiterSightseeing ? DroneEmote.Query
                    : Random.value < 0.5f ? DroneEmote.Sing : DroneEmote.Chat);
            return;
        }
        loiterPauseT -= Time.fixedDeltaTime;
        if (loiterPauseT > 0f) return;

        // endless patrol: pick the next thing — a card table, a natter, or another stop
        float roll = Random.value;
        if (roll < 0.1f && TryStartCards()) return;
        if (roll < 0.1f + chatty * 0.25f && TryStartChat()) return;
        PickLoiterPoint();
    }

    Drone NearbyIdler(float range)
    {
        for (int k = 0; k < allies.Count; k++)
        {
            if (allies[k] is not Drone d || !IdleFree(d)) continue;
            if (Time.time < d.greetReadyT) continue;
            if (((Vector2)d.transform.position - (Vector2)transform.position).sqrMagnitude <= range * range)
                return d;
        }
        return null;
    }

    /// <summary>Crossed paths with another idler: both stop for a quick wave and a couple of
    /// friendly beats (5–10s), then carry on. Cooldown-gated so a pair can't ping-pong hellos.</summary>
    void StartHi(Drone other)
    {
        LinkChat(other, quick: true, Random.Range(5f, 10f));
        greetReadyT = Time.time + Random.Range(25f, 45f);
        other.greetReadyT = Time.time + Random.Range(25f, 45f);
        Emote(DroneEmote.Greet, 1f);
        other.Emote(DroneEmote.Greet, 1f);
    }

    /// <summary>Find an off-duty base-side drone for a proper natter. Both parties fly to the
    /// midpoint so neither reads as summoned. Returns false when nobody's free.</summary>
    bool TryStartChat()
    {
        Drone mate = null;
        int seen = 0;
        Vector2 pos = transform.position;
        for (int k = 0; k < allies.Count; k++)
        {
            if (allies[k] is not Drone d || !IdleFree(d)) continue;
            if (((Vector2)d.transform.position - pos).sqrMagnitude > 12f * 12f) continue;
            seen++;
            if (Random.Range(0, seen) == 0) mate = d;
        }
        if (mate == null) return false;
        LinkChat(mate, quick: false, Random.Range(8f, 16f));
        Emote(DroneEmote.Greet, 1f);
        return true;
    }

    void LinkChat(Drone mate, bool quick, float duration)
    {
        Vector2 meet = ((Vector2)transform.position + (Vector2)mate.transform.position) * 0.5f
            + GS.RandCircleV2(0.1f, 0.5f);
        chatPartner = mate; mate.chatPartner = this;
        chatInitiator = true; mate.chatInitiator = false;
        chatQuick = quick; mate.chatQuick = quick;
        chatSpot = meet; mate.chatSpot = meet;
        chatEndT = Time.time + duration;
        chatBeat = quick ? 1.6f : 0.6f;
        chatBeatCount = 0;
        state = State.Chatting; mate.state = State.Chatting;
    }

    /// <summary>Sever the chat link both ways. The abandoned side resumes its patrol (and
    /// sometimes grumbles about it, unless the parting was <paramref name="amicable"/>).
    /// Safe to call in any state — no-op when not chatting.</summary>
    void BreakChat(bool amicable = false)
    {
        var mate = chatPartner;
        chatPartner = null;
        if (mate != null && mate.chatPartner == this)
        {
            mate.chatPartner = null;
            if (mate.state == State.Chatting)
            {
                mate.GoLoiter();
                if (!amicable && Random.value < 0.5f) mate.Emote(DroneEmote.Grumble, 1f);
            }
        }
    }

    void TickChat()
    {
        if (threatened) { BreakChat(); state = State.Evading; return; }
        if (!Peaceful() || !Charged) { BreakChat(); state = State.ReturningToDock; return; }
        if (TryDispatchWork()) { BreakChat(); return; }   // duty calls mid-natter
        var mate = chatPartner;
        if (mate == null || mate.chatPartner != this || mate.state != State.Chatting)
        {
            // stood up mid-sentence
            chatPartner = null;
            GoLoiter();
            return;
        }

        Vector2 toMate = (Vector2)mate.transform.position - (Vector2)transform.position;
        if (toMate.sqrMagnitude > 1.1f * 1.1f && !MoveToward(chatSpot, 0.4f, DroneManager.IdleSpeedScale))
            return;

        // in position: settle, face each other, trade lines strictly one at a time (the
        // initiator runs the alternating beat for both)
        AS.Decelerate(0.2f, 0.5f);
        FaceDir(toMate);
        if (!chatInitiator) return;
        if (Time.time >= chatEndT)
        {
            Emote(DroneEmote.Happy, 1.2f);
            mate.Emote(DroneEmote.Happy, 1.2f);
            BreakChat(amicable: true);   // sends the mate back on patrol
            GoLoiter();
            return;
        }
        chatBeat -= Time.fixedDeltaTime;
        if (chatBeat > 0f) return;
        chatBeat = chatQuick ? Random.Range(2f, 3f) : Random.Range(1.3f, 2.1f);
        Drone speaker = (chatBeatCount++ & 1) == 0 ? this : mate;
        float r = Random.value;
        if (chatQuick)
            speaker.Emote(r < 0.5f ? DroneEmote.Greet : r < 0.85f ? DroneEmote.Happy : DroneEmote.Chat, 1.1f);
        else
            speaker.Emote(r < 0.45f ? DroneEmote.Chat : r < 0.7f ? DroneEmote.Query
                : r < 0.9f ? DroneEmote.Sing : DroneEmote.Happy, 1.1f);
    }

    // ------------------------------------------------------------------ cards

    /// <summary>Deal in 3–5 nearby idlers (4–6 seats with the host) around a table point. The
    /// host runs the game like a chat initiator: turn rotation, reactions, the final pot.</summary>
    bool TryStartCards()
    {
        var found = new System.Collections.Generic.List<Drone>();
        Vector2 pos = transform.position;
        for (int k = 0; k < allies.Count; k++)
        {
            if (allies[k] is not Drone d || !IdleFree(d)) continue;
            if (((Vector2)d.transform.position - pos).sqrMagnitude > 13f * 13f) continue;
            found.Add(d);
        }
        if (found.Count < 3) return false;
        for (int k = found.Count - 1; k > 0; k--)   // shuffle so the table mix varies
        {
            int j = Random.Range(0, k + 1);
            (found[k], found[j]) = (found[j], found[k]);
        }
        var players = new System.Collections.Generic.List<Drone> { this };
        for (int k = 0; k < Mathf.Min(5, found.Count); k++) players.Add(found[k]);

        Vector2 c = Vector2.zero;
        foreach (var p in players) c += (Vector2)p.transform.position;
        c = c / players.Count + GS.RandCircleV2(0.1f, 0.6f);

        cardPlayers = players;
        cardCenter = c;
        cardEndT = Time.time + Random.Range(18f, 30f);
        cardBeatT = 2f;
        cardTurn = 0;
        for (int k = 0; k < players.Count; k++)
        {
            var p = players[k];
            p.cardHost = this;
            p.cardSeatAng = k * (360f / players.Count) + Random.Range(-8f, 8f);
            p.state = State.Playing;
        }
        Emote(DroneEmote.Greet, 1f);
        return true;
    }

    void TickPlaying()
    {
        if (threatened) { LeaveCards(); state = State.Evading; return; }
        if (!Peaceful() || !Charged) { LeaveCards(); state = State.ReturningToDock; return; }
        if (TryDispatchWork()) { LeaveCards(); return; }   // folds and clocks in
        var host = cardHost;
        if (host == null) { GoLoiter(); return; }
        if (host != this && (host.cardHost != host || host.state != State.Playing))
        {
            cardHost = null;
            GoLoiter();
            return;
        }

        Vector2 seat = host.cardCenter + new Vector2(
            Mathf.Cos(cardSeatAng * Mathf.Deg2Rad), Mathf.Sin(cardSeatAng * Mathf.Deg2Rad)) * 0.85f;
        if (!MoveToward(seat, 0.3f, DroneManager.IdleSpeedScale)) return;
        AS.Decelerate(0.2f, 0.5f);
        FaceDir(host.cardCenter - (Vector2)transform.position);
        if (host != this) return;

        // host runs the table: prune anyone who left, one card played at a time round the circle
        for (int k = cardPlayers.Count - 1; k >= 0; k--)
        {
            var p = cardPlayers[k];
            if (p == null || p.cardHost != this || p.state != State.Playing) cardPlayers.RemoveAt(k);
        }
        if (cardPlayers.Count < 2) { DisbandCards(finished: false); return; }
        if (Time.time >= cardEndT) { DisbandCards(finished: true); return; }
        cardBeatT -= Time.fixedDeltaTime;
        if (cardBeatT > 0f) return;
        cardBeatT = Random.Range(1.2f, 1.9f);
        cardTurn = (cardTurn + 1) % cardPlayers.Count;
        cardPlayers[cardTurn].Emote(DroneEmote.Card, 1.1f);
        if (Random.value < 0.25f)
        {
            // table talk: someone else reacts to the play
            int other = (cardTurn + Random.Range(1, cardPlayers.Count)) % cardPlayers.Count;
            cardPlayers[other].Emote(Random.value < 0.5f ? DroneEmote.Happy : DroneEmote.Grumble, 0.9f);
        }
    }

    /// <summary>Host ends the game: someone takes the pot, someone takes it badly, everyone
    /// drifts back onto patrol.</summary>
    void DisbandCards(bool finished)
    {
        var players = cardPlayers;
        cardPlayers = null;
        cardHost = null;
        if (players == null) { GoLoiter(); return; }
        int winner = finished ? Random.Range(0, players.Count) : -1;
        for (int k = 0; k < players.Count; k++)
        {
            var p = players[k];
            if (p == null) continue;
            p.cardHost = null;
            if (finished)
                p.Emote(k == winner ? DroneEmote.Happy
                    : Random.value < 0.35f ? DroneEmote.Grumble : DroneEmote.Chat, 1.3f);
            if (p != this && p.state == State.Playing) p.GoLoiter();
        }
        GoLoiter();
    }

    /// <summary>Drop out of a card game from either side of the table. A departing host folds
    /// the whole game; a departing member just leaves a seat for the host to prune.</summary>
    void LeaveCards()
    {
        if (cardPlayers != null)
        {
            var players = cardPlayers;
            cardPlayers = null;
            foreach (var p in players)
            {
                if (p == null || p == this || p.cardHost != this) continue;
                p.cardHost = null;
                if (p.state == State.Playing) p.GoLoiter();
            }
        }
        cardHost = null;
    }

    // ------------------------------------------------------------------ base ore mining

    /// <summary>Deconstruct player-marked ore tiles (OreMarks): each tile is eaten whole in
    /// ~3s of contact (DroneManager.BaseOreEatSeconds) for HALF its value — the yield lands
    /// as medium ORE CHIPS at the tile, which feed the refiner like any haul. Self-assigned;
    /// re-checks the fleet reservation every tick so filling a telepad slot mid-grind makes
    /// the miners down tools and save their charge.</summary>
    void TickMineBaseOre()
    {
        if (threatened) { StopDrillVisual(); ReleaseOre(); state = State.Evading; return; }
        if (equipment != DroneEquipment.Drill || transform.InDungeon())
        {
            StopDrillVisual();
            ReleaseOre();
            GoLoiter();
            return;
        }
        if (!Charged)
        {
            StopDrillVisual();
            ReleaseOre();
            Emote(DroneEmote.Sleepy, 1.6f);
            state = State.ReturningToDock;
            return;
        }
        if (!DroneManager.BaseMiningAllowedCached())
        {
            StopDrillVisual();
            ReleaseOre();
            GoLoiter();   // reserved for the dive — save the charge
            return;
        }
        if (oreTarget == null || oreTarget.Depleted || !OreMarks.IsMarked(oreTarget))
        {
            StopDrillVisual();
            ReleaseOre();
            oreTarget = OreMarks.ClaimFor(this, transform.position);
            if (oreTarget == null)
            {
                Emote(DroneEmote.Happy, 1.4f);   // board clear — off duty on the spot
                GoLoiter();
                return;
            }
        }

        Vector2 p = oreTarget.transform.position;
        if (!MoveToward(p, 0.8f)) { StopDrillVisual(); return; }
        FaceDir(p - (Vector2)transform.position);
        if (drillBit != null) drillBit.SetActiveDrilling(true);

        // grind in coarse ticks so FX/chip spawns don't spam every physics frame
        oreTickT -= Time.fixedDeltaTime;
        if (oreTickT > 0f) return;
        const float tick = 0.25f;
        oreTickT = tick;
        int give = oreTarget.ChipDrone(tick, DroneManager.BaseOreEatSeconds);
        if (give > 0)
        {
            energy = Mathf.Max(0f, energy - give * DroneManager.BaseOreCostPerUnit);
            DroneManager.SpawnOreUnits(p, oreTarget.tier, give);   // sized by the tile's intensity blend
            if (WearDrill(give * DroneManager.BaseOreCostPerUnit)) return;   // the drill just gave out
        }
    }

    void ReleaseOre()
    {
        if (oreTarget != null && oreTarget.miner == this) oreTarget.miner = null;
        oreTarget = null;
    }

    // ------------------------------------------------------------------ movement

    /// <summary>Physics-steered move with the ally A* (never chews walls, both dimensions).
    /// Returns true once within <paramref name="arrive"/> of the point. <paramref name="speedScale"/>
    /// under 1 gives the lazy off-duty drift (work moves stay at 1). Steering is recomputed from
    /// the LIVE position every tick — only the path/sight QUERY is throttled; replaying a frozen
    /// direction between queries read as weaving and orbiting around loot.</summary>
    protected bool MoveToward(Vector2 point, float arrive = 0.35f, float speedScale = 1f)
    {
        Vector2 offset = point - (Vector2)transform.position;
        if (offset.sqrMagnitude <= arrive * arrive)
        {
            AS.Decelerate(0.2f, 0.5f);
            return true;
        }
        repathTimer -= Time.fixedDeltaTime;
        if (repathTimer <= 0f)
        {
            repathTimer = 0.25f;   // path/LOS query cadence, same budget as ClawBot
            // Straight shot first: a directly visible point (the common case chasing chips) is
            // homed on exactly — no cell-centre waypoints. The A* only runs while rock actually
            // separates drone and target; bodyRadius > 0 → LOS-simplified path, so diagonal
            // routes fly straight instead of the staircase zigzag.
            pathDirect = MinePath.LineOfSightWide(transform.position, point, 0.2f);
            if (!pathDirect)
                pathValid = MinePath.StepToward(transform.position, point, out _, out pathPoint, 4096, 0.25f);
        }
        Vector2 dir;
        if (pathDirect || !pathValid) dir = offset.normalized;
        else
        {
            Vector2 leg = pathPoint - (Vector2)transform.position;
            if (leg.sqrMagnitude <= 0.15f * 0.15f) repathTimer = 0f;   // waypoint reached — requery next tick
            dir = leg.sqrMagnitude > 1e-4f ? leg.normalized : offset.normalized;
        }
        AS.TryAddForce(moveForce * speedScale * DroneManager.Haste * Mathf.Max(0.2f, actRate) * dir, true);
        FaceDir(dir);
        return false;
    }

    /// <summary>Gentle station-keeping around a point (docked hover).</summary>
    void HoldAt(Vector2 point, float slack)
    {
        Vector2 offset = point - (Vector2)transform.position;
        if (offset.sqrMagnitude > slack * slack)
            AS.TryAddForce(moveForce * 0.5f * offset.normalized, true);
    }

    // ------------------------------------------------------------------ interaction / death

    public override void OnClick()
    {
        // COLONY MODEL: units are not player-controlled — clicking a drone does nothing. The
        // override must stay (AllyAI's OnClick group-joins and dereferences a null home).
    }

    /// <summary>Re-implementation of IOnDeath — AllyAI.OnDeath is non-virtual and calls
    /// home.ReduceLive() on a null home. LifeScript dispatches through the interface map,
    /// which re-binds to this because the class re-lists IOnDeath.</summary>
    public new void OnDeath()
    {
        allies.Remove(this);
        ClearPathRegistrations();
        ReleaseCollectTarget();
        ReleaseDrillClaim();
        ReleaseBatteryWork();                            // carried battery lands where the drone fell
        if (HasCargo) DumpCargoAt(transform.position);   // loot spills where the drone fell
        if (equipment == DroneEquipment.Drill || equipment == DroneEquipment.Bag)
            EquipmentWorkshop.QueueReplacement(equipment); // kit dies with its owner — the workshop forges a free one next day
        LeaveCurrentRole();
        if (dock != null) dock.NotifyResidentDied(this);
    }

    public override void OnDestroy()
    {
        ClearPathRegistrations();
        base.OnDestroy();
    }

    void ClearPathRegistrations()
    {
        BasePathManager.UntargetableAllies.Remove(transform);
        MinePathManager.UnregisterAllyTarget(transform);
    }
}
