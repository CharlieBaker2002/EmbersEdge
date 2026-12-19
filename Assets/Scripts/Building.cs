using System.Collections.Generic;
using UnityEngine;
using System;
using System.Collections;
using TMPro;
using UnityEngine.Events;
using Random = UnityEngine.Random;

public class Building : MonoBehaviour, IOnDeath, IClickable //functionality for rebuilding, and clicking.
{
    public List<Behaviour> buildingBehaviours = new List<Behaviour>();
    public SpriteRenderer sr;
    public GameObject groundEdit;
    public List<BaseTile> tiles = new List<BaseTile>();
    public static List<Building> buildings = new List<Building>();
    /// <summary>Placement order — 1, 2, 3… as buildings start this game. The fleet feeds
    /// chip-eaters in this order (user rule 2026-09-13: "in the order they were built"), so
    /// the first-placed site completes before the next gets a chip.</summary>
    [System.NonSerialized] public int placedIndex;
    static int nextPlacedIndex;
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetPlacedIndex() => nextPlacedIndex = 0;   // no-domain-reload: statics survive play-stop
    [HideInInspector]
    public GameObject UIParent;
    public Action OnClose;
    public Action OnOpen;
    public bool canOpen = true;
    public bool hasExtraParent = false;
    public Sprite icon;
    [Header("Size.X for circle physic DIAMETER")]
    public Vector2 size = Vector2.one;
    [Tooltip("Pathfinding: a chewable WALL (HP-priced obstacle, never a target) instead of a normal building (impassable AND a first-class target).")]
    public bool isWall = false;
    [Tooltip("Placement: hold the place button and SWEEP to stamp many copies (walls).")]
    public bool multiDrag = false;
    [Tooltip("Offered by the build menu while in the DUNGEON (placed on excavated mine cells).")]
    public bool dungeonBuildable = false;
    [Tooltip("May the player spin this building with R AFTER placement (footprint permitting)? The placement ghost always rotates regardless.")]
    public bool rotatable = true;
    [Tooltip("No physic body at all: no collider, no hp — can't be hit, die or block pathing (telepads).")]
    public bool noBody = false;
    public LifeScript physic;
    // noBody click target: rigidbody-less trigger on the UI layer — cursor raycasts see it,
    // combat masks and enemy target scans (which skip triggers) never do
    private GameObject clickBody;
    // pathfinding footprint bookkeeping — what we registered, so unregistration is exact
    private bool footprintRegistered;
    private Vector2Int regAnchor, regSize;
    // authored (prefab-nested) physic collider dims, reapplied to runtime-instantiated physics
    private Vector2 authoredBoxSize, authoredBoxOffset;
    private float authoredCircleRadius;
    private bool hasAuthoredCollider;
    private bool regAsWall;
    private LifeScript regWallLs;
    private bool box = true;
    [Header("Times & Costs")]
    public int builtBlasts = 2;
    [Header("Construction (ore)")]
    [Tooltip("Chips this building must swallow before it comes alive (0 = instant). Any chip counts as one ore. Stamped per prefab by Tools/Ore Build Kit; dungeon placements are always instant.")]
    public int oreRequired = 3;
    [Tooltip("Suction reach around the ghost BEYOND its footprint half-extent — chips sprayed or dumped inside are pulled in and printed.")]
    public float oreIntakeRadius = 1.25f;
    [SerializeField] public List<EEIcon> icons = new();
    private bool subscribed = false;
    [HideInInspector]
    public int prevN;
    public int numIconsTrue = 0;
    private TextMeshPro numText;
    public float maxHealth = 10f;
    
    [Header("For init buildings set true")]
    public bool builtYet = false;

    // Start() populates spriterenderers/UIParent/etc. Completion can be requested within the SAME
    // call stack as Instantiate/Commit, before Unity has invoked Start() — CompleteBuild must not
    // touch Start-initialized state until that's happened.
    protected bool startCalled;

    Action upgradeAction;
    
    [HideInInspector]public Vector2Int anchorCell;
    [HideInInspector] public Vector2Int gridSize = Vector2Int.one;

    private Action<int> numTextAction;

    private SpriteRenderer[] spriterenderers;

    private BuildingPower _power;
    /// <summary>Aggregate view onto adjacent EnergyPads. Use Power.Use/Add/Energy from consumer scripts.</summary>
    public BuildingPower Power => _power ??= new BuildingPower(this);

    /// <summary>The power view WITHOUT materialising it — readers (battery distribution) must not
    /// turn every building into a subscriber just by asking who consumes from a pad.</summary>
    public BuildingPower PowerOrNull => _power;

    /// <summary>True while the grid this building draws from still has any energy. Aiming towers gate
    /// their tracking rotation on this so a fully-drained tower goes dormant (stops moving/looking).</summary>
    public bool HasEnergy => Power.Energy > 1e-3f;

    /// <summary>Peak energy this building ever wants at once: max(largest single burst cost,
    /// sustained energy/s), from current upgrade state. > 0 attaches a ThrottleBar (1 stripe =
    /// 1 energy) that appears whenever the grid can't cover this number.</summary>
    public virtual float PeakEnergyDemand => 0f;

    /// <summary>Grid nodes with a surge (instabuffer) pool show a SurgeBar. True on pylons and
    /// pads/hubs; CapacitorNode and BatteryStation opt back out.</summary>
    public virtual bool ShowsSurgeBar => false;

    /// <summary>Attach the hp bar (Start). Tiny 1-hp boxes (Tube) opt out.</summary>
    public virtual bool ShowsHealthBar => true;

    /// <summary>Show the overlay ICONS for this building — "no energy" while its supply is empty,
    /// "insufficient" while it can't get what it asks for — on top of the bars. Off project-wide
    /// (user call 2026-07-15); the chip-transport buildings opt in (user call 2026-09-14): Tube,
    /// Belt, Crush Generator, Collector.</summary>
    public virtual bool ShowsEnergyIcons => false;

    /// <summary>Does this building's grid footprint block cell (x, y) of its size-in-cells rect?
    /// True everywhere by default; the Throne frees its four corner cells (user call 2026-09-14:
    /// "2×2 obstructed except the very corner points"). Honoured by RegisterGridOccupancy and
    /// GridManager.StampExistingBuildings; placement (BM.Commit) stays rectangular.</summary>
    public virtual bool OccupiesFootprintCell(int x, int y, Vector2Int cells) => true;

    /// <summary>Reach (world units) the hover ring shows round this building — the Collector's
    /// pull, a pylon's cable radius, the Cell's loose-chip ring, the Expander's span. 0 = none;
    /// a turret returns 0 and the ring reads its Finder instead (see HoverRing).</summary>
    public virtual float HoverRingRadius => 0f;

    /// <summary>The energy the status bookkeeping judges "empty" by — this building's adjacent
    /// sources by default; a shape that pools sources across many tiles (a Tube cluster, a Belt
    /// line) overrides with the pool, so its host tile reports for the whole shape.</summary>
    protected virtual float StatusEnergy => Power.Energy;

    /// <summary>The sustained rate the status bookkeeping judges "throttled" by (see <see cref="StatusEnergy"/>).</summary>
    protected virtual float StatusDrawRate => Power.DrawRate;

    // Icon policy (user call 2026-07-15): NO overlay icons at all — the red/yellow bars carry
    // both the empty and the throttled state. Flip to false to bring the yellow "insufficient"
    // icon back; the status bookkeeping runs either way (and Unpowered maps to no icon
    // unconditionally in ApplyEnergyIcon).
    protected const bool throttleIconReplacedByBar = true;

    public enum EnergyStatus { Powered, Throttled, Unpowered }
    [Header("Energy status overlay (power-consuming buildings)")]
    [Tooltip("World-space placement of the energy-status icon above this building.")]
    [SerializeField] protected Vector3 energyIconOffset = new Vector3(0f, 0f, 0f);
    [SerializeField] protected float energyIconScale = 1f;
    // Insufficient-icon timing (private, not inspector-tuned): min on-screen time, flash-out duration, blink period.
    private float energyMinShowTime = 5f;
    private float throttleLingerTime = 2f;
    private float energyFlashPeriod = 1.5f;
    private SpriteRenderer energyStatusSR;
    private EnergyStatus energyStatus = EnergyStatus.Powered;
    private Coroutine energyLingerCo;
    private Coroutine energyWatchCo;
    private float throttleShownAt;

    private Action closeUIViaEscape;


    public virtual void Start()
    {
        UIParent = Instantiate(UIManager.i.empty, transform.position, Quaternion.identity, UIManager.i.buildingsUI);
        numText = Instantiate(UIManager.i.numText, transform.position, Quaternion.identity, transform);
        numTextAction = _ => numText.color = GS.ColFromEra() * 1.25f;
        GS.OnNewEra += numTextAction;
        numTextAction.Invoke(0);
        numText.gameObject.SetActive(false);
        buildings.Add(this);
        placedIndex = ++nextPlacedIndex;
        UIParent.SetActive(false);
        if (!buildingBehaviours.Contains(this)) buildingBehaviours.Add(this);
        closeUIViaEscape = () => OnClose?.Invoke();
        OnOpen += delegate
        {
            UIManager.CloseAllUIs();
            UpdateUI();
            UIParent.SetActive(true);
            EscapeRouter.i?.Push(closeUIViaEscape);
        };
        OnClose += delegate
        {
            UIParent.SetActive(false);
            EscapeRouter.i?.Remove(closeUIViaEscape);
        };

        spriterenderers = hasExtraParent ? transform.parent.GetComponentsInChildren<SpriteRenderer>(true) : GetComponentsInChildren<SpriteRenderer>(true);

        if (physic != null)
        {
            // Remember the AUTHORED collider dims: runtime builds replace this nested physic with
            // the generic Resources Physic (a standard 0.95×0.95 one-cell body), which would
            // silently override a prefab-tuned collider (e.g. the 0.5×0.5 Wall).
            var abc = physic.GetComponent<BoxCollider2D>();
            box = abc != null;
            if (box)
            {
                authoredBoxSize = abc.size;
                authoredBoxOffset = abc.offset;
                hasAuthoredCollider = true;
            }
            else
            {
                var acc = physic.GetComponent<CircleCollider2D>();
                if (acc != null)
                {
                    authoredCircleRadius = acc.radius;
                    authoredBoxOffset = acc.offset;
                    hasAuthoredCollider = true;
                }
            }
        }

        if (!builtYet)
        {
            if (physic != null)
            {
                Destroy(physic.gameObject);
            }

            BuildFirst();
        }
        else
        {
            if (physic != null)
            {
                physic.onDeaths.Add(this);
                physic.GetComponent<IClickableCarrier>().clickable = this;
            }
        }

        // Mark this building’s footprint on the grid if it already exists at game start.
        if (builtYet)
        {
            if (noBody) EnsureClickBody();   // granted/pre-placed bodiless buildings (telepads)
            RegisterGridOccupancy();
            RegisterPathFootprint();   // pre-placed buildings block/chew from the start
            DoBEnable();
        }

        if (ShowsHealthBar) BuildingHealthBar.Attach(this);
        if (PeakEnergyDemand > 0f) ThrottleBar.Attach(this);
        if (ShowsSurgeBar) SurgeBar.Attach(this);

        startCalled = true;
    }

    /// <summary>
    /// Tell the base pathfinding what this building blocks: a chewable wall footprint (keyed to the
    /// live physic's HP) or a solid impassable one. Called whenever the building becomes physically
    /// present (Start for pre-placed, SwitchMonos(true) after build/repair); idempotent.
    /// </summary>
    // The footprint's bottom-left cell, world-quantized STRAIGHT from the transform — deliberately
    // not via GridManager.GridToWorld(anchorCell): anchorCell is a grid-frame coordinate that goes
    // stale when the grid re-anchors its origin (map growth) or was computed against the pre-map
    // authored grid, and a footprint registered from a stale frame lands cells away from the
    // building — a phantom attack target the flow fields then route enemies to.
    Vector2Int CurrentWorldAnchor(out Vector2Int sizeCells)
    {
        float cs = GridManager.i != null ? GridManager.i.cellSize : 1f;
        sizeCells = new Vector2Int(
            Mathf.Max(1, Mathf.RoundToInt(size.x / cs)),
            Mathf.Max(1, Mathf.RoundToInt(size.y / cs)));
        // nearest-lattice bottom-left corner, so the quantized rect stays CENTRED on the building
        // (flooring the centre cell biased the whole footprint up to a full cell down-left:
        // blocked cells hung past the collider on one side, and anything drawn from the
        // registered rect sat visibly off-centre against the sprite)
        Vector2 bl = (Vector2)transform.position - 0.5f * cs * (Vector2)sizeCells;
        return new Vector2Int(Mathf.RoundToInt(bl.x / cs), Mathf.RoundToInt(bl.y / cs));
    }

    void RegisterPathFootprint()
    {
        UnregisterPathFootprint();
        if (GridManager.i == null || !PathZone.AtBase(transform.position)) return;
        if (physic == null) return;   // no collider/life (pylons, plumbing) — blocks nothing, targeted by nothing
        regAnchor = CurrentWorldAnchor(out Vector2Int sizeCells);
        regSize = sizeCells;
        regAsWall = isWall && physic != null;
        if (regAsWall)
        {
            regWallLs = physic;
            BaseBlockMap.RegisterWallRect(physic, regAnchor, regSize);
        }
        else
        {
            BaseBlockMap.RegisterSolid(regAnchor, regSize);
        }
        footprintRegistered = true;
    }

    void UnregisterPathFootprint()
    {
        if (!footprintRegistered) return;
        footprintRegistered = false;
        if (regAsWall) BaseBlockMap.UnregisterWall(regWallLs);
        else BaseBlockMap.UnregisterSolid(regAnchor, regSize);
        regWallLs = null;
    }

    /// <summary>
    /// The registered pathfinding footprint of a live NON-WALL building (world-quantized cells —
    /// immune to GridManager growth re-anchoring, unlike <see cref="anchorCell"/>). This is what
    /// BasePathManager seeds as an attack target; false = not currently physically present, or a
    /// wall (walls become targets via gate lookup, never seeds).
    /// </summary>
    public bool TryGetPathFootprint(out Vector2Int worldCellAnchor, out Vector2Int cells)
    {
        worldCellAnchor = regAnchor; cells = regSize;
        return footprintRegistered && !regAsWall;
    }

    /// <summary>
    /// Self-heal the pathfinding registration: if the building has MOVED since it registered (or
    /// its registration came out of a stale grid frame), re-register from the live transform.
    /// Called by BasePathManager on its seeding cadence, so a footprint can never disagree with
    /// the building for more than a rebuild tick. Ghosts (unregistered) are left alone.
    /// </summary>
    public void EnsurePathFootprintCurrent()
    {
        if (!footprintRegistered)
        {
            // Registration can be MISSED entirely, not just stale: on scene load Building.Start
            // races GridManager sizing itself (a coroutine) — RegisterPathFootprint early-returns
            // and nothing retried, so every pre-placed wall was invisible to pathfinding for the
            // whole session. Heal here on the seeding cadence. Ghosts (inactive physic) stay out.
            if (builtYet && physic != null && !physic.hasDied && physic.gameObject.activeInHierarchy)
                RegisterPathFootprint();
            return;
        }
        if (CurrentWorldAnchor(out _) != regAnchor) { RegisterPathFootprint(); return; }
        // A registration can also be HOLLOW: every cell shadowed by a stale session's leaked
        // entries (domain reload is off), so we believe we're registered while the registry
        // answers "open ground". Dead incumbents are stealable now — re-register to reclaim.
        if (regAsWall && (!BaseBlockMap.TryGetWallCells(regWallLs, out List<Vector2Int> wcells, out _) || wcells.Count == 0))
            RegisterPathFootprint();
    }

    public void UpdateUI()
    {
        int alt = 0;
        for (int i = 0; i < tiles.Count; i++)
        {
            BaseTile t = tiles[i];
            if(t== null)
            {
                tiles.RemoveAt(i);
                i--;
                continue;
            }
            int ind = tiles.IndexOf(t);
            if (ind > 19) continue;
            t.transform.position = BM.i.UIspots[ind - alt].position;
            if(t.scienceRequisit)
            {
                if (BlueprintManager.sciences.Contains(t.txt.text.ToLower()))
                {
                    t.scienceRequisit = false; //Just been researched...
                    t.init = GS.ColourFromCost(t.cost);
                    t.background.color = t.init;
                }
            }
            if (t.showParam != null)
            {
                if (!t.showParam.Invoke())
                {
                    t.gameObject.SetActive(false);
                    alt++;
                    continue;
                }
            }
            t.gameObject.SetActive(true);
        }
    }

    protected void SwitchMonos(bool mode, bool init = false)
    {
        foreach(Behaviour beh in buildingBehaviours)
        {
            if (beh != null)
            {
                beh.enabled = mode;
            }
        }
        if(mode == false && !init) DoBDisable();
        else if(!init) DoBEnable();
        foreach (SpriteRenderer s in spriterenderers)
        {
            if (s != null)
            {
                s.color = mode ? Color.white : GS.ColFromEra();
            }
        }
        if (mode && sr != null)
        {
            LeanTween.cancel(sr.gameObject);   // kill any lingering ghost/repair tint tween
            sr.color = Color.white;
        }
        if (mode && noBody)
        {
            // Bodiless building: no physic (no hp, no blocking, no enemy target) — but the player
            // still needs something to press, so give it the trigger-only click body.
            EnsureClickBody();
        }
        else if (mode)
        {
            // random spin is flavour for the circle body only — a box collider must stay axis-aligned
            physic = Instantiate(Resources.Load<GameObject>(box?"Physic":"PhysicCircle"), transform.position, box ? transform.rotation : Quaternion.Euler(0f,0f,Random.Range(0f,360f)), transform).GetComponent<LifeScript>();
            if (hasAuthoredCollider)
            {
                // restore the prefab-tuned collider dims over the generic one-cell body
                if (box)
                {
                    var bc = physic.GetComponent<BoxCollider2D>();
                    if (bc != null) { bc.size = authoredBoxSize; bc.offset = authoredBoxOffset; }
                }
                else
                {
                    var cc = physic.GetComponent<CircleCollider2D>();
                    if (cc != null) { cc.radius = authoredCircleRadius; cc.offset = authoredBoxOffset; }
                }
            }
            physic.maxHp = maxHealth;
            physic.hp = maxHealth;
            physic.onDeaths.Add(this);
            physic.GetComponent<IClickableCarrier>().clickable = this;
            physic.gameObject.SetActive(true);
            if (clickBody != null) { Destroy(clickBody); clickBody = null; }   // physic is the cursor target now
            RegisterPathFootprint();   // collider is live again — block (or chew-price) the cells
        }
        else
        {
            UIParent.gameObject.SetActive(false);
            UnregisterPathFootprint(); // ghost building blocks nothing — enemies walk the footprint
            // Unbuilt/ghost buildings have no physic, so without this they are invisible to every
            // cursor raycast — the Delete-to-cancel and R hotkeys (BM.BuildingUnderCursor) need a
            // collider to find. OnClick stays inert: SwitchMonos(false) just disabled this script.
            EnsureClickBody();
        }
    }

    /// <summary>
    /// Cursor target for buildings with no live physic (noBody buildings always; every building
    /// while unbuilt/ghost). A static (no rigidbody) TRIGGER collider on the UI layer:
    /// FocusRouter's world raycast masks UI in, so pressing the pad opens its slot UI,
    /// while every combat query stays blind to it — enemy target scans reject triggers and
    /// rigidbody-less colliders, no combat layer mask includes UI, and there is no LifeScript
    /// so nothing has hp to hit.
    /// </summary>
    void EnsureClickBody()
    {
        if (clickBody != null) return;
        clickBody = new GameObject("ClickBody") { layer = LayerMask.NameToLayer("UI") };
        clickBody.transform.SetParent(transform, false);
        var col = clickBody.AddComponent<BoxCollider2D>();
        col.isTrigger = true;
        col.size = size;
        clickBody.AddComponent<IClickableCarrier>().clickable = this;
    }

    public virtual void OnDestroy()
    {
        if(GS.qutting) return;
        // Deregister everywhere a live building is enumerated — a destroyed entry left in these
        // lists throws the moment anything touches its (also destroyed) UIParent.
        buildings.Remove(this);
        if (BM.i != null) BM.i.buildings.Remove(this);
        if (UIParent != null) Destroy(UIParent);   // lives under UIManager.buildingsUI, not us
        UnregisterPathFootprint();
        DoBDisable();
        // Dungeon-placed buildings (telepads) never registered with the base grid.
        if (GridManager.i != null && PathZone.AtBase(transform.position))
            GridManager.i.SetArea(anchorCell, gridSize, false);
        _power?.Detach();
    }

    public void AddSlot(int[] cost, string nam, Sprite spr, bool destroyOnUseP, Action act, bool science = false, Action instantAction = null, Func<bool> optionalParameter = null, Func<bool> showParameter = null, GameObject g = null)
    {
        if(g == null)
        {
            g = gameObject;
        }
        BaseTile tile = Instantiate(UIManager.i.baseTile, UIParent.transform).GetComponent<BaseTile>();
        tile.scienceRequisit = science;
        tile.Init(hasExtraParent? g.transform.parent.gameObject : g,cost, nam, spr, destroyOnUseP, act, instantAction, optionalParameter, showParameter);
        tiles.Add(tile);
    }

    //Same As AddSlot but makes it invoke upgrade() with n bursts necessary, and instantly invoke SwitchMonos(false) when clicked.
    public void AddUpgradeSlot(int[] cost, string nam, Sprite spr, bool destroyOnUseP, Action act, int n, bool science = false,
        Action instantAction = null, Func<bool> optionalParameter = null, Func<bool> showParameter = null,
        GameObject g = null)
    {
        if (g == null)
        {
            g = gameObject;
        }

        science = false;
        
        BaseTile tile = Instantiate(UIManager.i.baseTile, UIParent.transform).GetComponent<BaseTile>();
        tile.SetTextN(n);
        tile.scienceRequisit = science;
        if (instantAction == null)
        {
            instantAction = () =>
            {
                SwitchMonos(false);
            };
        }
        else
        {
            instantAction += () =>
            {
                SwitchMonos(false);
            };
        }
        tile.Init(hasExtraParent ? g.transform.parent.gameObject : g, cost, nam, spr, destroyOnUseP, () => {Upgrade(act,n);}, instantAction,
            optionalParameter, showParameter);
        tiles.Add(tile);
    }

    protected Func<bool> Science(string scienceName)
    {
        return () => BlueprintManager.sciences.Contains(scienceName);
    }

    public virtual void OnDeath()
    {
        if (UIParent.activeInHierarchy)
        {
            OnClose.Invoke();
        }
        SwitchMonos(false);
        deathDay = SpawnManager.day;   // the wreck waits for tomorrow — see RebuildAllowedNow
        // Destroyed look: grey + transparent. SwitchMonos just painted the secondary sprites
        // with the era ghost tint — that's the unbuilt-construction look, not wreckage.
        if (spriterenderers != null)
            foreach (SpriteRenderer s in spriterenderers)
                if (s != null && s != sr) s.color = DestroyedTint;
        if (UsesOreRebuild)
        {
            // ORE rebuild: the wreck becomes a construction ghost again and wants RebuildOreCost
            // chips (BM.rebuildOreFraction of the build cost) — hauled by drones or sprayed by the
            // player — printing back in exactly like a fresh build. Medics never tap it.
            // No tint tween here: the intake swaps the blueprint material in next frame.
            droneRepairGhost = false;
            repairHp = 0f;
            sr.color = DestroyedTint;
            oreRebuild = GhostIntake.BeginRebuild(this);
            return;
        }
        // Zero-cost / dungeon-side buildings: repairs are DRONE work — the ghost persists until
        // repair drones pump maxHealth worth of hp back in (RepairTick), which may span days.
        sr.LeanSRColor(DestroyedTint, 0.2f).setEaseOutCubic();
        droneRepairGhost = true;
        repairHp = 0f;
    }

    // ------------------------------------------------------------------ ore rebuild

    GhostIntake oreRebuild;

    // The day (SpawnManager.day — it rolls at wave clear) this building last died. A wreck stays
    // a wreck until the NEXT day (user rule 2026-09-13): no re-printing mid-wave — survive the
    // wave, then rebuild. Every restore path (ore intake, medic drones, a wall's juice) runs
    // RebuildAllowedNow; the Tube is the one exception (RebuildsSameDay).
    int deathDay = int.MinValue;

    /// <summary>May a wreck of this building be restored the same day it fell? Off for
    /// everything but the Tube (its shelf must stand again before the wave-clear fade
    /// eats the chips it dropped).</summary>
    public virtual bool RebuildsSameDay => false;

    /// <summary>The day has rolled (wave cleared) since this building last died.</summary>
    public bool DayAfterDeath => SpawnManager.day > deathDay;

    /// <summary>The day-gate every restore path runs: true from the day after the death on,
    /// or at once for <see cref="RebuildsSameDay"/> buildings.</summary>
    public bool RebuildAllowedNow => RebuildsSameDay || DayAfterDeath;

    /// <summary>Chips a destroyed instance of this building wants before it stands again:
    /// BM.rebuildOreFraction of <see cref="oreRequired"/>, rounded UP (a 1-chip wall still costs 1).</summary>
    public int RebuildOreCost => oreRequired > 0 ? Mathf.Max(1, Mathf.CeilToInt(oreRequired * BM.RebuildOreFraction)) : 0;

    /// <summary>Destroyed base-side buildings with a build cost rebuild from ORE (see OnDeath);
    /// free buildings (granted pads, the Vessel) and dungeon placements fall back to drone repair.</summary>
    public bool UsesOreRebuild => RebuildOreCost > 0 && PathZone.AtBase(transform.position);

    /// <summary>True while a GhostIntake is eating the rebuild ore of this destroyed building.</summary>
    public bool IsRebuildingFromOre => oreRebuild != null;

    /// <summary>Any destroyed-and-not-yet-restored state: the drone-repair ghost or the ore rebuild.</summary>
    public bool IsDestroyedGhost => droneRepairGhost || oreRebuild != null;

    /// <summary>The rebuild intake's last chip landed: stand the building back up at full hp
    /// (the same restore RepairTick performs at maxHealth).</summary>
    public void CompleteRebuild()
    {
        oreRebuild = null;
        droneRepairGhost = false;
        repairHp = 0f;
        SwitchMonos(true);
    }

    // ------------------------------------------------------------------ drone repair

    // Ghost rebuild progress (hp equivalent). Persistent across days on purpose: SwitchMonos(true)
    // resets the live physic to full, so progress is banked HERE and only cashed in at completion.
    bool droneRepairGhost;
    protected float repairHp;

    public bool IsGhostAwaitingRepair => droneRepairGhost;

    /// <summary>True while a repair drone has something to do here: a destroyed ghost still being
    /// rebuilt, or a live building below max hp. Excludes unbuilt constructions and anything with
    /// ember icons in flight (initial build / upgrade — those flows own the physic).</summary>
    public virtual bool NeedsDroneRepair
    {
        get
        {
            if (!builtYet || icons.Count > 0 || upgradeAction != null) return false;
            if (markedForDemolition) return false;   // condemned — wreckers work here, not medics
            if (oreRebuild != null) return false;    // rebuilding from ORE — masons' work, not medics'
            if (droneRepairGhost) return RebuildAllowedNow;   // a wreck waits for tomorrow
            // Live buildings heal toward the PHYSIC's maxHp, not the maxHealth field: pre-placed
            // buildings keep their authored physic (the Throne is 25 hp vs maxHealth 10), and
            // comparing against maxHealth made anything above that field invisible to drones.
            return physic != null && !physic.hasDied && physic.hp < physic.maxHp - 0.01f;
        }
    }

    /// <summary>Apply <paramref name="hp"/> of drone repair. Ghosts bank progress and reactivate
    /// at full maxHealth (SwitchMonos(true) then restores the physic at full); live buildings heal
    /// directly. Returns the hp actually applied so the drone can bill energy for real work only.
    /// Concurrent drones simply accumulate.</summary>
    public float RepairTick(float hp)
    {
        if (hp <= 0f) return 0f;
        if (droneRepairGhost)
        {
            if (!RebuildAllowedNow) return 0f;   // the wreck waits for tomorrow (a wall's juice stays banked)
            float used = Mathf.Min(hp, maxHealth - repairHp);
            repairHp += used;
            if (sr != null)
                sr.color = Color.Lerp(DestroyedTint, Color.white, repairHp / maxHealth);
            if (repairHp >= maxHealth - 0.001f)
            {
                droneRepairGhost = false;
                repairHp = 0f;
                SwitchMonos(true);
            }
            return used;
        }
        if (physic == null || physic.hasDied) return 0f;
        float applied = Mathf.Min(hp, physic.maxHp - physic.hp);
        if (applied <= 0f) return 0f;
        physic.Change(applied, -1, false);
        return applied;
    }

    // ------------------------------------------------------------------ drone demolition

    /// <summary>Soft claim so a squad of wreckers spreads over marked buildings (mirrors Ore.miner).</summary>
    [HideInInspector] public Drone demolisher;
    bool markedForDemolition;
    float demolishHp;   // deconstruction work banked so far (hp units, vs maxHealth)

    public bool MarkedForDemolition => markedForDemolition;

    static readonly Color DemolitionTint = new Color(1f, 0.45f, 0.4f, 0.8f);
    /// <summary>Destroyed-ghost look: grey and see-through (cables mirror it via CableFlowTint).</summary>
    static readonly Color DestroyedTint = new Color(0.5f, 0.5f, 0.5f, 0.5f);

    /// <summary>Toggle owned by DemolitionMarks (Delete over the building — input in BM.Update).
    /// Unmarking cancels the teardown: banked work is forgotten and the sprites repaint.</summary>
    public void SetDemolitionMark(bool on)
    {
        if (markedForDemolition == on) return;
        markedForDemolition = on;
        demolishHp = 0f;
        demolisher = null;
        if (spriterenderers != null)
        {
            foreach (SpriteRenderer s in spriterenderers)
            {
                if (s == null) continue;
                s.color = on ? DemolitionTint
                    : builtYet && !droneRepairGhost ? Color.white
                    : droneRepairGhost ? DestroyedTint
                    : GS.ColFromEra();
            }
        }
        // a destroyed ghost keeps its repair-progress fade (matches RepairTick's repaint)
        if (!on && droneRepairGhost && sr != null)
            sr.color = Color.Lerp(DestroyedTint, Color.white, repairHp / Mathf.Max(0.01f, maxHealth));
    }

    /// <summary>Apply <paramref name="hp"/> of drone deconstruction. Work banks against maxHealth;
    /// at completion the whole building object is destroyed (grid, path-footprint and power cleanup
    /// all ride OnDestroy). Returns the hp actually applied so the drone bills real work only.</summary>
    public float DemolishTick(float hp)
    {
        if (!markedForDemolition || hp <= 0f) return 0f;
        float used = Mathf.Min(hp, maxHealth - demolishHp);
        demolishHp += used;
        // read the teardown: the condemned tint fades toward gone as the work lands
        if (sr != null)
            sr.color = Color.Lerp(DemolitionTint, new Color(1f, 0.3f, 0.25f, 0.15f), demolishHp / Mathf.Max(0.01f, maxHealth));
        if (demolishHp >= maxHealth - 0.001f)
        {
            if (UIParent != null && UIParent.activeInHierarchy) OnClose?.Invoke();   // pop the escape handler
            Destroy(hasExtraParent && transform.parent != null ? transform.parent.gameObject : gameObject);
        }
        return used;
    }

    /// <summary>Delete over an unbuilt tower: cancel the construction outright. Embers are only
    /// debited from the network when a constructor fires (Construct's connect.ember--), so every
    /// blast not yet dispatched is saved simply by stopping future sends; shot/in-flight embers
    /// stay spent (RemoveIcon no-ops against the dead building when they land).</summary>
    public void CancelConstruction()
    {
        if (builtYet) return;
        EnergyManager.i.RemoveBuilding(this);   // drop out of every constructor's task queue now
        Refund();
        if (UIParent != null && UIParent.activeInHierarchy) OnClose?.Invoke();   // pop the escape handler
        Destroy(hasExtraParent && transform.parent != null ? transform.parent.gameObject : gameObject);
    }

    /// <summary>Base-side placements are built from ORE: the ghost swallows <see cref="oreRequired"/>
    /// chips (drone-hauled or player-sprayed) while its art prints in, then completes. Dungeon
    /// placements and zero-cost buildings stay instant.</summary>
    public bool UsesOreConstruction => oreRequired > 0 && !builtYet && PathZone.AtBase(transform.position);

    /// <summary>Does a ghost waiting for ore show its "n/N" count? Off for tiny tiles laid in runs,
    /// where the labels overlap into a smear.</summary>
    public virtual bool ShowsOreCount => true;

    /// <summary>The "n/N" readout over a ghost while ore is arriving (the same numText the
    /// ember-icon phase uses; a ghost never runs that phase).</summary>
    public void ShowOreProgress(int delivered, int required, bool show = true)
    {
        if (numText == null) return;
        numText.text = $"{delivered}/{required}";
        numText.gameObject.SetActive(show && required > 0);
    }

    void BuildFirst()
    {
        SwitchMonos(false,true);
        if (UsesOreConstruction)
        {
            GhostIntake.Begin(this);   // ore-built: the intake completes us when the last chip lands
            return;
        }
        if (builtBlasts > 0)
        {
            LoadWithEEs(builtBlasts);
        }
        else
        {
            // 0-blast building: completes via BM's CompleteBuild call. Keep the registration
            // LoadWithEEs would have done.
            EnergyManager.i.AddBuilding(this);
        }
    }

    /// <summary>Instant completion — building is free and takes no time (no ember phase).</summary>
    public virtual void CompleteBuild()
    {
        if (builtYet) return;
        if (!startCalled)
        {
            // Start() hasn't run yet (fresh instance) — retry next frame.
            this.QA(CompleteBuild, 0f);
            return;
        }
        builtYet = true;
        SwitchMonos(true);
    }

    protected virtual void Refund()
    {
        GS.OnNewEra -= numTextAction;
    }

    /// <summary>
    /// USED TO INITIATE THE BUILDING WITH EEICONS & HOLD OFF REPAIRS WITH A SINGULAR HIDDEN ONE.
    /// </summary>
    protected void LoadWithEEs(int n, bool hidden = false)
    {
        // Building never costs ember: finish the build (or apply the pending upgrade) straight
        // away. Deferred a tick because Upgrade() assigns upgradeAction only AFTER this returns,
        // and never registered with EnergyManager (there is nothing for constructors to deliver).
        if (!hidden)
        {
            this.QA(() =>
            {
                if (!builtYet)
                {
                    builtYet = true;
                    SwitchMonos(true);
                }
                else
                {
                    upgradeAction?.Invoke();
                    upgradeAction = null;
                    SwitchMonos(true);
                }
            }, 0f);
            return;
        }
        for(int i = 0; i < n; i++)
        {
            icons.Add(Instantiate(SpawnManager.instance.EEIcon,transform.position + 0.25f * size.x * (Vector3)PositionRegularly(i,n), Quaternion.identity, transform));
            if (hidden)
            {
                icons[^1].gameObject.SetActive(false);
            }
        }
        
        if (!subscribed)
        {
            subscribed = true;
            if (!hidden)
            {
                numText.text = icons.Count.ToString();
                numText.gameObject.SetActive(true);
                prevN = icons.Count;
            }
        }

        numIconsTrue = n;
        EnergyManager.i.AddBuilding(this);
    }
    
    public void RemoveIcon()
    {
        // In-flight ember lands after CancelConstruction destroyed us: swallow it so the
        // constructor's follow-up onComplete (constructing = false) still runs.
        if (this == null || icons.Count == 0) return;
        if (icons[0].gameObject.activeInHierarchy)
        {
            icons[0].StartCoroutine(icons[0].SetDone());
        }
        else
        {
            Destroy(icons[0].gameObject);
        }
        
        if (icons.Count == prevN) //This is to make only one coroutine, as this func is called multiple times
        {
            RefreshManager.i.StartCoroutine(CountDown());
        }
        
        icons.RemoveAt(0);
        if (icons.Count != 0) return;
        EmbersEdge.EEExplodeEvent -= RemoveIcon;
        subscribed = false;
        RefreshManager.i.QA(() =>
        {
            if (!builtYet)
            {
                builtYet = true;
                SwitchMonos(true);
            }
            else
            {
                if (upgradeAction != null)
                {
                    upgradeAction.Invoke();
                    upgradeAction = null;
                }
                else
                {
                    Debug.LogWarning("NO UPGRADE ACTION SET");
                }
                SwitchMonos(true);
            }
        }, 0.8f);
    }

    protected void RemoveIcons()
    {
        if (subscribed)
        {
            EmbersEdge.EEExplodeEvent -= RemoveIcon;
            subscribed = false;
            for (int i = 0; i < icons.Count; i++)
            {
                Destroy(icons[i].gameObject);
                icons.RemoveAt(i);
                i--;
            }
        }
    }

    // BEnable/BDisable must stay a strict pair: ghosts (BM placement previews) and demolish paths
    // can hit BDisable without a matching BEnable (OnDestroy fires for never-built instances,
    // and SwitchMonos(false) + OnDestroy would run it twice), corrupting orbCaps and friends.
    private bool bEnabled;

    protected void DoBEnable()
    {
        if (bEnabled) return;
        bEnabled = true;
        BEnable();
    }

    protected void DoBDisable()
    {
        if (!bEnabled) return;
        bEnabled = false;
        BDisable();
    }

    protected virtual void BEnable()
    {

    }

    protected virtual void BDisable()
    {

    }

    /// <summary>
    /// Standardised energy reporting for any power-consuming building, surfaced as the overlay icon.
    /// Call this every frame the building is trying to draw, passing the energy/sec it consumes at
    /// full capacity:
    ///   • Powered   — the grid meets <paramref name="desiredRate"/> (full capacity),
    ///   • Throttled — running, but the grid can't sustain that rate (reduced capacity),
    ///   • Unpowered — no energy left to draw.
    /// The test is RATE-based, not "is a whole charge stored", so a source that keeps up at its rate
    /// reads Powered right down to empty and then flips straight to Unpowered (no spurious flicker).
    /// Use <see cref="ClearEnergyStatus"/> when the building doesn't need energy (idle / full).
    /// </summary>
    protected void ReportEnergyDraw(float desiredRate)
    {
        if (StatusEnergy <= 1e-3f)
            SetEnergyStatus(EnergyStatus.Unpowered);
        else if (StatusDrawRate < desiredRate - 1e-3f)
            SetEnergyStatus(EnergyStatus.Throttled);
        else
            SetEnergyStatus(EnergyStatus.Powered);
    }

    /// <summary>The supply has energy but can't give what was asked for right now (a burst the
    /// grid can't surge) — "insufficient". Judge emptiness first with <see cref="ReportEnergyDraw"/>.</summary>
    protected void ReportInsufficientEnergy() => SetEnergyStatus(EnergyStatus.Throttled);

    /// <summary>Hide the energy overlay — the building isn't trying to draw (idle / full).</summary>
    protected void ClearEnergyStatus() => SetEnergyStatus(EnergyStatus.Powered);

    private void SetEnergyStatus(EnergyStatus status)
    {
        // "No energy" is sticky: once shown it stays until the grid actually has energy again, so it
        // survives the building going idle / firing / cooling down. Only a genuine return of power
        // (or powering down via ClearEnergyStatusImmediate) clears it.
        if (energyStatus == EnergyStatus.Unpowered)
        {
            if (status == EnergyStatus.Unpowered) return;     // already showing it
            if (StatusEnergy <= 1e-3f) return;                // still empty — keep "no energy" up
            // energy is back: fall through and apply the requested status
        }

        if (status == energyStatus) return;
        EnergyStatus prev = energyStatus;
        energyStatus = status;

        if (status == EnergyStatus.Unpowered)
        {
            StopEnergyLinger();
            ApplyEnergyIcon(EnergyStatus.Unpowered);
            // Watch the grid so it clears itself once power returns, even if the building stops asking.
            if (energyWatchCo == null) energyWatchCo = StartCoroutine(WatchForPower());
            return;
        }

        StopEnergyWatch();   // not unpowered any more

        if (status == EnergyStatus.Throttled)
        {
            // (Re)appearing: restart the minimum-show clock and show it solid.
            StopEnergyLinger();
            throttleShownAt = Time.time;
            ApplyEnergyIcon(EnergyStatus.Throttled);
            return;
        }

        // Leaving "insufficient" for "all good" mid-combat: hold it for a minimum on-screen time,
        // then flash it out, so it's readable. Skip when combat has ended (turrets off / end of day)
        // — and skip entirely when the bar replaced the icon (nothing to wind down; the coroutine
        // would flash the SR with whatever stale sprite it last held).
        if (!throttleIconReplacedByBar &&
            prev == EnergyStatus.Throttled && status == EnergyStatus.Powered && Finder.turretsOn)
        {
            if (energyLingerCo == null) energyLingerCo = StartCoroutine(WindDownInsufficient());
            return;   // the wind-down coroutine holds + flashes the icon, then hides it
        }

        StopEnergyLinger();
        ApplyEnergyIcon(status);
    }

    // Keep "insufficient" up for at least energyMinShowTime total, then flash it for
    // throttleLingerTime before hiding. Bails (hides) early if combat ends mid-wind-down.
    IEnumerator WindDownInsufficient()
    {
        float hideTime = Mathf.Max(throttleShownAt + energyMinShowTime, Time.time + throttleLingerTime);
        float flashStart = hideTime - throttleLingerTime;
        while (Time.time < hideTime)
        {
            if (!Finder.turretsOn) break;   // end of day — drop it now
            if (energyStatusSR != null)
            {
                bool flashing = Time.time >= flashStart;
                energyStatusSR.enabled = !flashing || Mathf.Repeat(Time.time, energyFlashPeriod) < energyFlashPeriod * 0.5f;
            }
            yield return null;
        }
        energyLingerCo = null;
        if (energyStatus == EnergyStatus.Powered) ApplyEnergyIcon(EnergyStatus.Powered);
    }

    void StopEnergyLinger()
    {
        if (energyLingerCo != null) { StopCoroutine(energyLingerCo); energyLingerCo = null; }
    }

    // Holds the sticky "no energy" icon until the grid can supply again, even if the building stops
    // reporting (idle / between waves). Clears it the moment power returns.
    IEnumerator WatchForPower()
    {
        while (StatusEnergy <= 1e-3f) yield return null;
        energyWatchCo = null;
        if (energyStatus == EnergyStatus.Unpowered)
        {
            energyStatus = EnergyStatus.Powered;
            ApplyEnergyIcon(EnergyStatus.Powered);   // the building's next report sets the real state
        }
    }

    void StopEnergyWatch()
    {
        if (energyWatchCo != null) { StopCoroutine(energyWatchCo); energyWatchCo = null; }
    }

    /// <summary>Hide the overlay at once, bypassing the throttle linger / sticky no-energy (building powering down / removed).</summary>
    protected void ClearEnergyStatusImmediate()
    {
        StopEnergyLinger();
        StopEnergyWatch();
        energyStatus = EnergyStatus.Powered;
        ApplyEnergyIcon(EnergyStatus.Powered);
    }

    // Lazily creates a world-space icon above the building. Icons live on the UIManager singleton so
    // every power-consuming building shares one assignment; no per-prefab setup.
    private void ApplyEnergyIcon(EnergyStatus status)
    {
        Sprite icon = null;
        if (UIManager.i != null)
        {
            icon = status switch
            {
                // No icon for no-energy by default — the red bar carries that state; the Unpowered
                // bookkeeping (sticky flag + WatchForPower) still runs underneath. Buildings that
                // opt in (ShowsEnergyIcons) get both signs.
                EnergyStatus.Unpowered => ShowsEnergyIcons ? UIManager.i.noEnergyIcon : null,
                EnergyStatus.Throttled => ShowsEnergyIcons || !throttleIconReplacedByBar ? UIManager.i.insufficientEnergyIcon : null,
                _ => null
            };
        }

        if (icon == null)
        {
            if (energyStatusSR != null) energyStatusSR.enabled = false;
            return;
        }

        if (energyStatusSR == null)
        {
            // Anchor to the non-rotating root: for hasExtraParent buildings the script lives on a
            // child that rotates to aim (e.g. the Mine Sprayer's turret), so use the parent instead.
            Transform anchor = (hasExtraParent && transform.parent != null) ? transform.parent : transform;
            var go = new GameObject("EnergyStatus");
            go.transform.SetParent(anchor, false);
            go.transform.localPosition = energyIconOffset;
            go.transform.localScale = Vector3.one * energyIconScale;
            energyStatusSR = go.AddComponent<SpriteRenderer>();
            // Draw above the building's own art.
            if (sr != null)
            {
                energyStatusSR.sortingLayerID = sr.sortingLayerID;
                energyStatusSR.sortingOrder = sr.sortingOrder + 50;
            }
            else
            {
                energyStatusSR.sortingOrder = 100;
            }
        }

        energyStatusSR.sprite = icon;
        energyStatusSR.enabled = true;
        energyStatusSR.color = new Color(1, 1f, 1f, 0.5f);
    }

    IEnumerator CountDown()
    {
        yield return new WaitForSeconds(0.2f);
        for(int i = prevN - 1; i >= icons.Count; i--)
        {
            for(float t = 0f; t < 1f; t += 3 * Time.deltaTime)
            {
                numText.color = new Color(numText.color.r,numText.color.g,numText.color.b,1f-t);
                yield return null;
            }
            numText.text = i.ToString();
            for(float t = 1f; t > 0f; t -=  3* Time.deltaTime)
            {
                numText.color = new Color(numText.color.r,numText.color.g,numText.color.b,1f-t);
                yield return null;
            }
            yield return new WaitForSeconds(0.1f);
        }
        prevN = icons.Count;
        if (prevN == 0)
        {
            numText.gameObject.SetActive(false);
        }
    }

    public virtual void OnClick()
    {
        if (enabled)
        {
            if (!UIParent.activeInHierarchy && canOpen)
            {
                OnOpen?.Invoke();
            }
            else
            {
                OnClose?.Invoke();
            }
        }
    }

    protected void Shut()
    {
        canOpen = false;
        OnClose.Invoke();
    }

    public static void CloseBuildingUIs()
    {
        foreach (Building b in buildings)
        {
            if (b == null || b.UIParent == null) continue;
            if (b.UIParent.activeInHierarchy)
            {
                b.UIParent.SetActive(false);
                b.OnClose?.Invoke();
            }
        }
    }

    public static bool CheckBuildingUIs()
    {
        foreach (Building b in buildings)
        {
            if (b == null || b.UIParent == null) continue;
            if (b.UIParent.activeInHierarchy)
            {
                return false;
            }
        }
        return true;
    }

    protected static Vector2 GetNearestEE(Transform pos)
    {
        Vector2 nearest = Vector2.zero;
        float dist = Mathf.Infinity;
        foreach (EmbersEdge ee in SpawnManager.instance.EEs)
        {
            float d = Vector2.SqrMagnitude(ee.transform.position-pos.position);
            if (!(d < dist)) continue;
            dist = d;
            nearest = ee.transform.position;
        }
        return nearest;
    }

    protected void Upgrade(Action upgradeAct, int n) //this is the action for the newtask when upgrading.
    {
        LoadWithEEs(n,false);
        if (physic != null)
        {
            Destroy(physic.gameObject);
        }
        upgradeAction = upgradeAct;
    }
    
    /// <summary>
    /// Marks the grid cells occupied by this building as filled in the GridManager.
    /// </summary>
    void RegisterGridOccupancy()
    {
        // The base build grid doesn't exist in the dungeon — dungeon placement (telepads) keeps
        // its own occupancy on the mine field instead.
        if (GridManager.i == null || !PathZone.AtBase(transform.position)) return;

        Vector2Int sizeCells = new Vector2Int(
            Mathf.Max(1, Mathf.RoundToInt(size.x / GridManager.i.cellSize)),
            Mathf.Max(1, Mathf.RoundToInt(size.y / GridManager.i.cellSize)));

        // Anchor at the bottom‑left grid cell so the footprint matches the placement logic.
        Vector2Int anchor = GridManager.i.WorldToGrid(transform.position)
                             - new Vector2Int(sizeCells.x / 2, sizeCells.y / 2);

        anchorCell = anchor;
        gridSize = sizeCells;
        GridManager.i.SetArea(anchor, sizeCells, true);
        // a footprint with holes (the Throne's free corners) gives those cells back
        for (int x = 0; x < sizeCells.x; x++)
            for (int y = 0; y < sizeCells.y; y++)
                if (!OccupiesFootprintCell(x, y, sizeCells))
                    GridManager.i.SetArea(anchor + new Vector2Int(x, y), Vector2Int.one, false);
    }

    /// <summary>
    /// Rotate a PLACED building 90° clockwise about its footprint centre — the post-placement
    /// counterpart of the ghost's R key (input lives in BM.Update). Square footprints just spin;
    /// non-square ones swap their occupied cells, and the swap must fit (clear + in constructor
    /// range) or nothing happens. Base grid only — dungeon cells are single-cell anyway.
    /// </summary>
    public bool TryRotate90()
    {
        if (!rotatable || GridManager.i == null || !PathZone.AtBase(transform.position)) return false;
        Transform root = hasExtraParent && transform.parent != null ? transform.parent : transform;
        Vector2Int newSize = new Vector2Int(gridSize.y, gridSize.x);
        if (newSize == gridSize)   // square footprint: same cells, pure spin
        {
            root.rotation = Quaternion.Euler(0f, 0f, root.eulerAngles.z - 90f);
            OnRotated(anchorCell, gridSize);
            return true;
        }
        // keep the footprint centred: the anchor absorbs the whole-cell part of the size swap
        Vector2Int newAnchor = anchorCell + new Vector2Int((gridSize.x - newSize.x) / 2, (gridSize.y - newSize.y) / 2);
        GridManager.i.SetArea(anchorCell, gridSize, false);
        if (!GridManager.i.AreaClear(newAnchor, newSize))
        {
            GridManager.i.SetArea(anchorCell, gridSize, true);   // no room — put our cells back
            return false;
        }
        GridManager.i.SetArea(newAnchor, newSize, true);
        // world shift = anchor shift + the sub-cell remainder of the swap (matches BM.Position's
        // vAdjust convention: buildingPos = GridToWorld(anchor) + (-0.125 + 0.5*size))
        Vector2 shift = (Vector2)(newAnchor - anchorCell) * GridManager.i.cellSize
                      + 0.5f * new Vector2(size.y - size.x, size.x - size.y);
        root.position += (Vector3)shift;
        root.rotation = Quaternion.Euler(0f, 0f, root.eulerAngles.z - 90f);
        if (UIParent != null) UIParent.transform.position += (Vector3)shift;
        Vector2Int oldAnchor = anchorCell, oldSize = gridSize;
        anchorCell = newAnchor;
        gridSize = newSize;
        size = new Vector2(size.y, size.x);   // size tracks the CURRENT world footprint
        if (footprintRegistered) RegisterPathFootprint();   // blocked cells changed shape
        _power?.Invalidate();   // our adjacent-cell ring moved with the footprint
        OnRotated(oldAnchor, oldSize);
        return true;
    }

    /// <summary>A successful TryRotate90 finished (transform, anchor and gridSize all updated).
    /// The pre-rotation footprint is passed so subclasses can move any cell-keyed registration —
    /// e.g. the energy pad/hub re-stamps its source claim so consumer connections follow the turn.</summary>
    protected virtual void OnRotated(Vector2Int oldAnchor, Vector2Int oldSize) { }

    Vector2 PositionRegularly(int n, int max)
    {
        if (max == 1)
        {
            return Vector2.zero;
        }
        float angle = n * Mathf.PI * 2f / max;
        float y = Mathf.Cos(angle);
        float x = Mathf.Sin(angle);
        return new Vector2(x, y);
    }
}
