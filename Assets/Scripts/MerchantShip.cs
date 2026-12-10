using System.Collections;
using System.Collections.Generic;
using UnityEngine;

/// <summary>What a ship compartment takes — the ShipCompartment strip's slice order: the four
/// package colours, then the blocked hatch.</summary>
public enum CompartmentType { White = 0, Green = 1, Blue = 2, Red = 3, Blocked = 4 }

/// <summary>
/// The merchant ship — NOT a building: a visitor that comes down onto a <see cref="LandingDock"/>
/// once the wave is beaten, takes packages into its compartments through the day, and lifts off
/// with them when the next wave is summoned (or at once, if its dock comes under attack).
///
/// The visit, start to finish (one coroutine at a time; a take-off order cuts in anywhere):
///   DESCENT — it arrives fully charged (the power sprite on its brightest frame) high above the
///     pad: big (near the camera), off along <see cref="approach"/>, turned by <see cref="skyYaw"/>,
///     its shadow thrown off to one side. It comes down decelerating — shrinking onto the pad,
///     squaring up, the shadow sliding in under it — on a braking burn: flame under the rim
///     (<see cref="thrust"/>), and as it nears the ground the exhaust washing out across the pad
///     (<see cref="wash"/>). Touchdown kicks a ring (<see cref="burst"/>) and a small shockwave.
///   POWER DOWN — the power sprite runs from its fullest frame to its emptiest.
///   DOORS — the hull strip opens the four channels, and the ship is <see cref="Docked"/>:
///     compartments take packages (<see cref="Load"/>).
///   LEAVING — doors shut, the power sprite charges back up empty → full (quickly, on an
///     emergency), the engines light, and it climbs away the way it came. Its cargo goes with it.
///
/// Compartments (N, E, S, W — one per dock port): each takes packages of its own colour only,
/// as many as <see cref="capacity"/> gives that colour (white 2, green 4); a Blocked one takes
/// none. A package slides down the channel into the next free seat of its compartment and stays
/// visible there. The compartment wears the colour's DIM glow material, and the BRIGHT one once
/// it is full.
///
/// Era colour: the hull and power sprites wear era Glow materials (authored on the prefab), so
/// they — and the flame, which uses the same materials — turn with the era by themselves.
/// Everything visible is authored on the prefab by Tools/Shipping Kit; this script only poses it.
/// </summary>
public class MerchantShip : MonoBehaviour
{
    [System.Serializable]
    public class Compartment
    {
        [Tooltip("What it takes. Blocked = nothing.")]
        public CompartmentType type = CompartmentType.White;
        [Tooltip("The compartment's sprite renderer (the hatch art).")]
        public SpriteRenderer sr;
        [Tooltip("Where its packages sit, in fill order.")]
        public Transform[] slots;
        [System.NonSerialized] public readonly List<Package> cargo = new List<Package>();
        [System.NonSerialized] public int seated;
    }

    public enum Phase { Descending, PoweringDown, Opening, Docked, Closing, PoweringUp, Ascending, Gone }

    [Header("Parts")]
    [Tooltip("Everything that flies: the hull sprite with the power sprite and compartments under it.")]
    [SerializeField] private Transform hull;
    [SerializeField] private SpriteRenderer hullSR;
    [SerializeField] private SpriteRenderer powerSR;
    [Tooltip("The ship's shadow — stays on the ground while the hull is in the air.")]
    [SerializeField] private SpriteRenderer shadow;
    [Tooltip("The hull strip (ShipBase): frame 0 = channels shut … last = open.")]
    [SerializeField] private Sprite[] hullFrames;
    [Tooltip("The power strip (ShipPower): frame 0 = empty … last = fully charged.")]
    [SerializeField] private Sprite[] powerFrames;

    [Header("Compartments (N, E, S, W)")]
    [SerializeField] private Compartment[] compartments = new Compartment[0];
    [Tooltip("The hatch sprite per CompartmentType: white, green, blue, red, blocked.")]
    [SerializeField] private Sprite[] compartmentSprites;
    [Tooltip("Glow material while a compartment still has room, per colour: white, green, blue, red.")]
    [SerializeField] private Material[] dimMaterials;
    [Tooltip("Glow material once a compartment is FULL, per colour: white, green, blue, red.")]
    [SerializeField] private Material[] brightMaterials;
    [Tooltip("Packages a compartment of each colour holds: white, green, blue, red.")]
    public int[] capacity = { 2, 4, 4, 4 };
    [Tooltip("Seconds a package takes to slide from the dock's edge into its seat.")]
    public float seatSeconds = 0.45f;

    [Header("Flight")]
    public float descendSeconds = 2.8f;
    public float ascendSeconds = 1.9f;
    [Tooltip("How big the hull reads at the top of the approach (nearer the camera).")]
    public float skyScale = 2.6f;
    [Tooltip("Where it comes in from, relative to the pad.")]
    public Vector2 approach = new Vector2(3.2f, 2.2f);
    [Tooltip("Sideways bow of the approach path (0 = a straight line in).")]
    public float approachCurve = 0.9f;
    [Tooltip("Degrees it is turned at the top of the approach; it squares up as it lands.")]
    public float skyYaw = 55f;
    [Tooltip("Top fraction of the flight it fades in / out over.")]
    [Range(0.02f, 1f)] public float fadeBand = 0.22f;
    [Tooltip("Where the shadow falls from the hull at full height (it slides in under the ship as it lands).")]
    public Vector2 shadowThrow = new Vector2(-1.5f, -1.1f);
    [Range(0f, 1f)] public float shadowAlpha = 0.5f;
    [Range(0f, 1f)] public float shadowSkyAlpha = 0.08f;
    [Tooltip("Sorting layer the hull flies on (above everything on the ground).")]
    public string airSortingLayer = "Power Ups";

    [Header("On the pad")]
    public float powerDownSeconds = 1f;
    public float doorSeconds = 0.5f;
    public float powerUpSeconds = 0.9f;
    [Tooltip("The power-up before an EMERGENCY take-off (its dock is under attack).")]
    public float quickPowerUpSeconds = 0.3f;

    [Header("Engine FX (authored particle systems; their emission rates are the full-burn rates)")]
    [Tooltip("Flame under the rim — rides the hull.")]
    [SerializeField] private ParticleSystem thrust;
    [Tooltip("Exhaust washing out across the pad — stays on the ground; only near it.")]
    [SerializeField] private ParticleSystem wash;
    [Tooltip("The ring kicked out at touchdown and lift-off.")]
    [SerializeField] private ParticleSystem burst;
    [Tooltip("Shockwave radius at touchdown and lift-off (0 = none).")]
    public float shockRadius = 1.8f;

    /// <summary>Packages carried off so far this game, per colour (white, green, blue, red).</summary>
    public static readonly int[] shipped = new int[4];

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() => System.Array.Clear(shipped, 0, shipped.Length);   // no-domain-reload: statics survive play-stop

    public Phase phase { get; private set; } = Phase.Descending;
    /// <summary>On the pad with its channels open — compartments take packages.</summary>
    public bool Docked => phase == Phase.Docked;
    /// <summary>Shutting, charging or climbing away — nothing more gets aboard.</summary>
    public bool Leaving => phase >= Phase.Closing;

    LandingDock dock;
    Coroutine seq;
    float height = 1f;   // 0 on the pad … 1 at the top of the approach
    float doorF, powerF;
    float thrustRate, washRate;
    bool airborne;
    int airLayerId;
    readonly Dictionary<Renderer, (int layer, int order)> grounded = new Dictionary<Renderer, (int, int)>();

    int DoorTop => hullFrames != null && hullFrames.Length > 0 ? hullFrames.Length - 1 : 0;
    int PowerTop => powerFrames != null && powerFrames.Length > 0 ? powerFrames.Length - 1 : 0;

    void Awake()
    {
        airLayerId = SortingLayer.NameToID(airSortingLayer);
        if (thrust != null) { thrustRate = thrust.emission.rateOverTimeMultiplier; }
        if (wash != null) { washRate = wash.emission.rateOverTimeMultiplier; }
        SetEngines(0f);
        for (int i = 0; i < compartments.Length; i++) DressCompartment(compartments[i]);
        // it arrives charged and shut, at the top of its approach
        powerF = PowerTop;
        doorF = 0f;
        ShowFrames();
        Pose(1f);
    }

    void OnDestroy()
    {
        if (seq != null) StopCoroutine(seq);
    }

    // ------------------------------------------------------------------ the visit

    /// <summary>Come down onto this dock (called once, right after the ship is created).</summary>
    public void Land(LandingDock at)
    {
        dock = at;
        if (seq != null) StopCoroutine(seq);
        seq = StartCoroutine(LandCo());
    }

    /// <summary>Leave: shut, charge up, climb away (wherever the visit had got to — a ship still
    /// coming down turns round in the air). <paramref name="quick"/> = the emergency version:
    /// doors snap shut and the power-up is a flicker.</summary>
    public void TakeOff(bool quick)
    {
        if (Leaving) return;
        if (seq != null) StopCoroutine(seq);
        seq = StartCoroutine(LeaveCo(quick));
    }

    IEnumerator LandCo()
    {
        phase = Phase.Descending;
        SetAirborne(true);
        float dur = Mathf.Max(0.1f, descendSeconds);
        for (float t = 0f; t < dur; t += Time.deltaTime)
        {
            float u = t / dur;
            Pose(Mathf.Pow(1f - u, 2.4f));                           // fast in, a long soft settle
            // the braking burn builds as it comes down and peaks just above the pad
            SetEngines(Mathf.SmoothStep(0.25f, 1f, u));
            yield return null;
        }
        Touchdown();

        phase = Phase.PoweringDown;
        float p0 = powerF;
        for (float t = 0f, d = Mathf.Max(0.05f, powerDownSeconds); t < d; t += Time.deltaTime)
        {
            float u = t / d;
            powerF = Mathf.Lerp(p0, 0f, u);
            SetEngines(Mathf.Lerp(0.5f, 0f, Mathf.Clamp01(u * 2.5f)));   // the engines spool down first
            ShowFrames();
            yield return null;
        }
        powerF = 0f;
        SetEngines(0f);
        ShowFrames();

        phase = Phase.Opening;
        yield return DoorsTo(DoorTop, doorSeconds);

        phase = Phase.Docked;
        seq = null;
    }

    IEnumerator LeaveCo(bool quick)
    {
        if (height <= 0.001f)
        {
            phase = Phase.Closing;
            yield return DoorsTo(0f, (quick ? 0.25f : 1f) * doorSeconds * (DoorTop > 0 ? doorF / DoorTop : 0f));

            phase = Phase.PoweringUp;
            float p0 = powerF, top = PowerTop;
            float d = Mathf.Max(0.05f, (quick ? quickPowerUpSeconds : powerUpSeconds) * (top > 0f ? 1f - p0 / top : 1f));
            for (float t = 0f; t < d; t += Time.deltaTime)
            {
                float u = t / d;
                powerF = Mathf.Lerp(p0, top, u);
                SetEngines(Mathf.Lerp(0f, 0.7f, u * u));   // the engines light as the charge tops out
                ShowFrames();
                yield return null;
            }
            powerF = top;
            ShowFrames();
            Kick();
        }
        else
        {
            // still in the air: no pad business — just make sure it leaves shut and charged
            doorF = 0f;
            powerF = PowerTop;
            ShowFrames();
        }

        phase = Phase.Ascending;
        SetAirborne(true);
        float h0 = height;
        float dur = Mathf.Max(0.1f, ascendSeconds * (1f - h0));
        for (float t = 0f; t < dur; t += Time.deltaTime)
        {
            float u = t / dur;
            float h = Mathf.Lerp(h0, 1f, u * u);                    // off the pad slowly, then away
            Pose(h);
            SetEngines(Mathf.Lerp(1f, 0.35f, u));
            yield return null;
        }
        Pose(1f);
        SetEngines(0f);
        phase = Phase.Gone;
        for (int i = 0; i < compartments.Length; i++)
        {
            var c = compartments[i];
            if (c == null || c.type == CompartmentType.Blocked) continue;
            int k = (int)c.type;
            if (k >= 0 && k < shipped.Length) shipped[k] += c.cargo.Count;
        }
        if (dock != null) dock.ShipGone(this);
        yield return new WaitForSeconds(1.2f);   // let the last of the exhaust burn out
        Destroy(gameObject);
    }

    void Touchdown()
    {
        Pose(0f);
        SetAirborne(false);
        SetEngines(0.5f);
        Kick();
    }

    /// <summary>The ring of exhaust (and the ripple) as the engines hit, or leave, the pad.</summary>
    void Kick()
    {
        if (burst != null)
        {
            burst.Stop(true, ParticleSystemStopBehavior.StopEmitting);   // restart: a second kick inside the first's second still fires
            burst.Play(true);
        }
        if (shockRadius > 0f) Shockwave.Spawn(transform.position, shockRadius, 0.018f, 0.45f);
    }

    IEnumerator DoorsTo(float target, float seconds)
    {
        float from = doorF;
        if (seconds > 0.01f)
        {
            for (float t = 0f; t < seconds; t += Time.deltaTime)
            {
                doorF = Mathf.Lerp(from, target, t / seconds);
                ShowFrames();
                yield return null;
            }
        }
        doorF = target;
        ShowFrames();
    }

    void ShowFrames()
    {
        if (hullSR != null && hullFrames != null && hullFrames.Length > 0)
            hullSR.sprite = hullFrames[Mathf.Clamp(Mathf.RoundToInt(doorF), 0, hullFrames.Length - 1)];
        if (powerSR != null && powerFrames != null && powerFrames.Length > 0)
            powerSR.sprite = powerFrames[Mathf.Clamp(Mathf.RoundToInt(powerF), 0, powerFrames.Length - 1)];
    }

    // ------------------------------------------------------------------ the pose

    /// <summary>Place the hull and its shadow for a height (0 = on the pad, 1 = the top of the
    /// approach). Top-down "height" is three cues at once: the hull grows (nearer the camera),
    /// it sits off along the approach path, and its shadow separates from it.</summary>
    void Pose(float h)
    {
        height = Mathf.Clamp01(h);
        float alpha = Mathf.Clamp01((1f - height) / Mathf.Max(0.02f, fadeBand));
        Vector2 perp = new Vector2(-approach.y, approach.x).normalized;
        Vector2 at = approach * height + perp * (Mathf.Sin(height * Mathf.PI) * approachCurve);
        if (hull != null)
        {
            hull.localPosition = new Vector3(at.x, at.y, hull.localPosition.z);
            hull.localScale = Vector3.one * Mathf.Lerp(1f, Mathf.Max(1f, skyScale), height);
            hull.localRotation = Quaternion.Euler(0f, 0f, skyYaw * height);
            SetHullAlpha(alpha);
        }
        if (shadow != null)
        {
            Vector2 sp = at + shadowThrow * height;
            var st = shadow.transform;
            st.localPosition = new Vector3(sp.x, sp.y, st.localPosition.z);
            st.localRotation = Quaternion.Euler(0f, 0f, skyYaw * height);
            st.localScale = Vector3.one * Mathf.Lerp(1f, 1.2f, height);   // a high shadow is wider and softer
            shadow.color = new Color(0f, 0f, 0f, Mathf.Lerp(shadowAlpha, shadowSkyAlpha, height) * alpha);
        }
    }

    readonly List<SpriteRenderer> hullRenderers = new List<SpriteRenderer>();

    void SetHullAlpha(float a)
    {
        hull.GetComponentsInChildren(true, hullRenderers);
        for (int i = 0; i < hullRenderers.Count; i++)
        {
            var r = hullRenderers[i];
            Color c = r.color;
            if (Mathf.Abs(c.a - a) < 1e-3f) continue;
            c.a = a;
            r.color = c;
        }
    }

    /// <summary>In the air the hull (with its cargo and flame) draws on the air layer, above
    /// everything on the ground; on the pad every renderer goes back to its authored sorting.
    /// One layer in the air, so the authored layers fold into the order to keep what was on top
    /// on top (packages sort on a higher layer than the hull they sit in).</summary>
    void SetAirborne(bool up)
    {
        if (hull == null || airborne == up) return;
        airborne = up;
        if (up)
        {
            grounded.Clear();
            foreach (var r in hull.GetComponentsInChildren<Renderer>(true))
            {
                grounded[r] = (r.sortingLayerID, r.sortingOrder);
                r.sortingOrder += SortingLayer.GetLayerValueFromID(r.sortingLayerID) * 50;
                r.sortingLayerID = airLayerId;
            }
        }
        else
        {
            foreach (var kv in grounded)
            {
                if (kv.Key == null) continue;
                kv.Key.sortingLayerID = kv.Value.layer;
                kv.Key.sortingOrder = kv.Value.order;
            }
            grounded.Clear();
        }
    }

    /// <summary>Engine power 0..1: flame under the rim, and — only near the ground — the wash.</summary>
    void SetEngines(float power)
    {
        if (thrust != null)
        {
            var em = thrust.emission;
            em.rateOverTimeMultiplier = thrustRate * power;
        }
        if (wash != null)
        {
            float near = 1f - Mathf.Clamp01(height / 0.35f);
            var em = wash.emission;
            em.rateOverTimeMultiplier = washRate * power * near * near;
        }
    }

    // ------------------------------------------------------------------ compartments

    int Cap(Compartment c)
    {
        int k = (int)c.type;
        return c.type != CompartmentType.Blocked && capacity != null && k < capacity.Length ? Mathf.Max(0, capacity[k]) : 0;
    }

    Compartment At(int bay) => bay >= 0 && bay < compartments.Length ? compartments[bay] : null;

    /// <summary>Seats still free in a compartment right now (0 unless docked).</summary>
    public int FreeIn(int bay)
    {
        var c = At(bay);
        return Docked && c != null ? Mathf.Max(0, Cap(c) - c.cargo.Count) : 0;
    }

    /// <summary>Seats still free across the whole ship right now.</summary>
    public int FreeSeats
    {
        get
        {
            int n = 0;
            for (int i = 0; i < compartments.Length; i++) n += FreeIn(i);
            return n;
        }
    }

    /// <summary>Would this compartment take a package of that colour right now?</summary>
    public bool Accepts(int bay, PackageType type)
    {
        var c = At(bay);
        return c != null && (int)c.type == (int)type && FreeIn(bay) > 0;
    }

    /// <summary>Take a package into a compartment: it is the ship's from here, slides down the
    /// channel into the next free seat and stays there, visible.</summary>
    public bool Load(int bay, Package package)
    {
        if (package == null || !Accepts(bay, package.type)) return false;
        var c = compartments[bay];
        int k = c.cargo.Count;
        c.cargo.Add(package);
        package.Store(this);
        Transform seat = c.slots != null && k < c.slots.Length && c.slots[k] != null ? c.slots[k]
                       : c.sr != null ? c.sr.transform : hull;
        package.transform.SetParent(seat, true);
        StartCoroutine(SeatCo(c, package));
        return true;
    }

    IEnumerator SeatCo(Compartment c, Package package)
    {
        var t = package.transform;
        Vector3 from = t.localPosition;
        Quaternion rot = t.localRotation;
        float dur = Mathf.Max(0.05f, seatSeconds);
        for (float s = 0f; s < dur && package != null; s += Time.deltaTime)
        {
            float e = Mathf.SmoothStep(0f, 1f, s / dur);
            t.localPosition = Vector3.Lerp(from, Vector3.zero, e);
            t.localRotation = Quaternion.Slerp(rot, Quaternion.identity, e);
            yield return null;
        }
        if (package != null)
        {
            t.localPosition = Vector3.zero;
            t.localRotation = Quaternion.identity;
        }
        c.seated++;
        Glow(c);
    }

    /// <summary>The compartment's hatch sprite for its type, and its starting (dim) glow.</summary>
    void DressCompartment(Compartment c)
    {
        if (c == null || c.sr == null) return;
        int k = (int)c.type;
        if (compartmentSprites != null && k < compartmentSprites.Length && compartmentSprites[k] != null)
            c.sr.sprite = compartmentSprites[k];
        Glow(c);
    }

    /// <summary>Dim glow while there is room, bright once every seat is taken. A blocked hatch
    /// keeps the material it was authored with.</summary>
    void Glow(Compartment c)
    {
        if (c == null || c.sr == null || c.type == CompartmentType.Blocked) return;
        int k = (int)c.type;
        int cap = Cap(c);
        var set = cap > 0 && c.seated >= cap ? brightMaterials : dimMaterials;
        if (set != null && k < set.Length && set[k] != null) c.sr.sharedMaterial = set[k];
    }
}
