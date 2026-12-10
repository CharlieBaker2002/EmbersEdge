using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// The Landing Dock — the pad a <see cref="MerchantShip"/> sets down on, and the building that
/// stands in for the ship on the belt network (the ship itself is a visitor, not a building).
///
/// Ships: ONE a day, for the whole base (<see cref="TryDispatch"/>). It is called down the
/// moment the day turns — the wave beaten, the base peaceful again — onto the earliest-built
/// dock standing free; if no dock was standing then, the day's ship comes as soon as one is. It
/// leaves when the next wave is summoned (SpawnManager.OnWaveStart), and at once — after a quick
/// flicker of its power-up — if the dock takes a hit outside a wave (an expansion event) or is
/// lost. A ship that has left is not replaced that day.
///
/// Loading: the dock has four PORTS, one at the middle of each side (the authored
/// <see cref="ports"/>: N, E, S, W — each facing the ship compartment of the same index). A Belt
/// whose exit cell is one of the two cells at a port hands packages straight to that compartment
/// while a ship is docked and the compartment has a free seat of the package's colour
/// (<see cref="AcceptsPackage"/> / <see cref="TakeDelivered"/>); otherwise they stack up on the
/// belt. A belt ending anywhere else on the dock is not the dock's end. The dock never takes ore
/// and is never on the drone board. R spins the dock — and so which side each compartment faces.
/// </summary>
public class LandingDock : Building, IChipConsumer
{
    [Header("Landing Dock")]
    [Tooltip("The ship that visits.")]
    [SerializeField] private MerchantShip shipPrefab;
    [Tooltip("Where the ship sets down. Falls back to the dock's centre.")]
    [SerializeField] private Transform pad;
    [Tooltip("The belt ports, one per side in ship-compartment order (N, E, S, W). Each sits on the dock's edge with its up pointing INTO the dock.")]
    [SerializeField] private Transform[] ports;
    [Tooltip("A belt must let go within this distance of a port's inner cell (0.2 = the two cells at the middle of the side).")]
    public float portRadius = 0.2f;

    [HideInInspector] public int inboundChipSpace;

    public static readonly List<LandingDock> all = new List<LandingDock>();
    /// <summary>The day (SpawnManager.day) whose ship has already been called down.</summary>
    static int shipDay = int.MinValue;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics()   // no-domain-reload: statics survive play-stop
    {
        all.Clear();
        shipDay = int.MinValue;
    }

    MerchantShip ship;
    LifeScript watched;      // the physic whose damage we listen to (re-made on every build/repair)
    System.Action waveStart;
    float pollT, sweepT;

    /// <summary>The ship on (or coming down to, or leaving) this dock, if any.</summary>
    public MerchantShip Ship => ship;
    Transform Pad => pad != null ? pad : transform;
    bool Standing => builtYet && enabled && !MarkedForDemolition;

    public override void Start()
    {
        base.Start();
        waveStart = OnWaveStart;
        if (SpawnManager.instance != null) SpawnManager.instance.OnWaveStart += waveStart;
    }

    public override void OnDestroy()
    {
        if (SpawnManager.instance != null && waveStart != null) SpawnManager.instance.OnWaveStart -= waveStart;
        if (!GS.qutting) SendShipAway(quick: true);   // the pad is gone from under it
        base.OnDestroy();
    }

    protected override void BEnable()
    {
        if (!all.Contains(this)) all.Add(this);
        ChipConsumers.Register(this);
        pollT = 0.5f;   // a freshly built dock asks for the day's ship after a beat
    }

    protected override void BDisable()
    {
        all.Remove(this);
        ChipConsumers.Unregister(this);
        SendShipAway(quick: true);   // destroyed under the ship
    }

    protected override void OnRotated(Vector2Int oldAnchor, Vector2Int oldSize)
    {
        if (ship != null) ship.transform.rotation = transform.rotation;   // compartments stay at their ports
    }

    // ------------------------------------------------------------------ ships

    void Update()
    {
        if (!builtYet) return;
        float dt = Time.deltaTime;
        WatchPhysic();
        pollT -= dt;
        if (pollT <= 0f)
        {
            pollT = 0.5f;
            TryDispatch();
        }
        TickSweep(dt);
    }

    /// <summary>Call down today's ship if it hasn't come yet: only while the base is peaceful
    /// (never into a wave), onto the earliest-built dock standing free.</summary>
    public static void TryDispatch()
    {
        var sm = SpawnManager.instance;
        if (sm == null || shipDay == SpawnManager.day || sm.dayState != SpawnManager.DayState.Day) return;
        LandingDock best = null;
        for (int k = 0; k < all.Count; k++)
        {
            var d = all[k];
            if (d == null || !d.Standing || d.ship != null || d.shipPrefab == null) continue;
            if (best == null || d.placedIndex < best.placedIndex) best = d;
        }
        if (best == null) return;
        shipDay = SpawnManager.day;
        best.CallShip();
    }

    /// <summary>Bring a ship down onto this dock now.</summary>
    [ContextMenu("Call a ship down now")]
    public void CallShip()
    {
        if (!Application.isPlaying || ship != null || shipPrefab == null || !Standing) return;
        ship = Instantiate(shipPrefab, Pad.position, transform.rotation, GS.FindParent(GS.Parent.misc));
        ship.Land(this);
    }

    [ContextMenu("Send the ship away now")]
    void SendShipAwayNow() => SendShipAway(quick: false);

    void SendShipAway(bool quick)
    {
        if (ship != null) ship.TakeOff(quick);
    }

    /// <summary>The ship has climbed out of sight — the pad is free again.</summary>
    public void ShipGone(MerchantShip s)
    {
        if (ship == s) ship = null;
    }

    /// <summary>The round is starting: the ship always leaves.</summary>
    void OnWaveStart() => SendShipAway(quick: false);

    /// <summary>The dock's body is re-made on every build and repair — keep the damage listener
    /// on whichever one is live. A hit with a ship on the pad (it is only ever there outside a
    /// wave) sends it up at once.</summary>
    void WatchPhysic()
    {
        if (physic == watched) return;
        watched = physic;
        if (watched != null) watched.onDamageDelegate += OnHit;
    }

    void OnHit(float change)
    {
        if (change < 0f) SendShipAway(quick: true);
    }

    // ------------------------------------------------------------------ ports

    /// <summary>The cell centre just inside a port — where a belt feeding it lets go.</summary>
    Vector2 PortPoint(int i) => (Vector2)ports[i].position + (Vector2)ports[i].up * (BaseCell.Cs * 0.5f);

    /// <summary>A package a belt has just set down rides in one of the tile's cluster spots, up
    /// to this far off the exit cell's centre.</summary>
    const float SetDownSlack = 0.08f;

    /// <summary>Which port a point is at (-1 = none). <paramref name="slack"/> widens the reach
    /// for a set-down package (off-centre in its cell), never for a belt's exit point.</summary>
    int PortAt(Vector2 p, float slack = 0f)
    {
        if (ports == null) return -1;
        float r = Mathf.Max(0f, portRadius) + slack;
        int best = -1;
        float bd = r * r;
        for (int i = 0; i < ports.Length; i++)
        {
            if (ports[i] == null) continue;
            float d = (PortPoint(i) - p).sqrMagnitude;
            if (d <= bd) { bd = d; best = i; }
        }
        return best;
    }

    bool ShipDocked => ship != null && ship.Docked;

    // ------------------------------------------------------------------ IChipConsumer (packages only)

    public bool ChipIntakeActive => Standing;
    public Vector2 ChipDropPoint => Pad.position;
    /// <summary>No ring: nothing loose is ever the dock's.</summary>
    public float ChipIntakeRadius => 0f;
    public int ChipAppeal(int sizeClass, int element) => 0;
    /// <summary>Free seats on the docked ship, quoted 2 per package like every chip-counter.</summary>
    public float ChipDemandSpace => Standing && ShipDocked ? ship.FreeSeats * 2f : 0f;
    public int InboundChipSpace { get => inboundChipSpace; set => inboundChipSpace = value; }
    /// <summary>Never ore.</summary>
    public bool AcceptsChip(int sizeClass, int element) => false;
    public bool OnDroneBoard => false;
    /// <summary>Only at a port: a belt ending elsewhere on the dock is not the dock's end.</summary>
    public bool AcceptsHandoverAt(Vector2 p) => PortAt(p) >= 0;

    /// <summary>What a belt at this port may let go right now: the free seats of the compartment
    /// behind it.</summary>
    public float HandoverSpaceAt(Vector2 p)
    {
        int i = PortAt(p);
        return i >= 0 && Standing && ShipDocked ? ship.FreeIn(i) * 2f : 0f;
    }

    public bool AcceptsPackage(Package package, Vector2 p)
    {
        int i = PortAt(p);
        return package != null && i >= 0 && Standing && ShipDocked && ship.Accepts(i, package.type);
    }

    /// <summary>A belt letting go at a port: the package goes into the compartment behind it.</summary>
    public bool TakeDelivered(OreChip chip)
    {
        if (!(chip is Package package) || chip.Absorbing || chip.Fading || chip.Stored || !Standing || !ShipDocked) return false;
        int i = PortAt(chip.transform.position, SetDownSlack);
        return i >= 0 && ship.Load(i, package);
    }

    /// <summary>A package left lying at a port (its belt was pulled up as it crossed) is taken
    /// aboard like a delivered one — nothing else ever picks a package up off the ground.</summary>
    void TickSweep(float dt)
    {
        sweepT -= dt;
        if (sweepT > 0f) return;
        sweepT = 0.5f;
        if (!ShipDocked || Package.loose.Count == 0) return;
        for (int k = Package.loose.Count - 1; k >= 0; k--)
        {
            var p = Package.loose[k];
            if (p != null && ChipConsumers.FootprintContains(this, p.transform.position)) TakeDelivered(p);
        }
    }
}
