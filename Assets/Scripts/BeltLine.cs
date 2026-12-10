using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// One run of linked Belt tiles — THE unit chips ride in. Built and torn down by Belt.Rebuild
/// (every tile enable/disable/spin), ticked by its host tile (the tail).
///
/// The line is a lockstep machine. Every chip sits on a tile (up to chipsPerTile to a tile, in a
/// tight cluster) or is sliding onto the next. A step begins when the pooled sources touching
/// any tile have paid energyPerStep for EVERY chip that will move (rate-paced: the bucket fills
/// against the grid's per-frame caps, the step fires when it holds the bill) — stationary chips
/// cost nothing. Then every mover slides one tile forward over stepSeconds, the chevrons of the
/// tiles doing the moving scroll together (<see cref="Belt.running"/> — a jammed stack and the
/// empty belt behind it stand still), and the tail's chips cross onto the exit cell.
///
/// The end (user rules 2026-09-14): the line never waits on the end as a whole — chips keep
/// moving up — but the TAIL only lets go of as much chip as the building at the exit cell is
/// accepting right now (a consumer's live demand, a Collector's free pile slots), fed straight in
/// (<see cref="IChipConsumer.TakeDelivered"/>). Nothing there, or a full / crushing / unpowered
/// building = the chips stay aboard: they stack up on the tail and back up the line, and a
/// stacked line stops (and stops paying). A line that faces into itself
/// (a ring, or a run whose tail turns back into its own middle) has no exit at all: the tile
/// that closes the loop is its tail, and chips pile up there. Chips whose next tile is full (a
/// merge from a side branch, the pile at the end) wait their turn; the rest still move.
///
/// Getting on: a chip whose centre lands ON a tile (direct contact — the Hoover's spray, a
/// nudge) is taken aboard while the tile has room, mid-step included; a Collector beside a
/// tile pointing away from it loads the tile itself. Nothing else — no ring, no drones.
/// </summary>
public class BeltLine
{
    public class Entry
    {
        public OreChip chip;
        /// <summary>The tile the chip sits on — or, mid-step, the one it is sliding onto.</summary>
        public Belt tile;
        public Vector2 from;
        public bool moving, exiting;
        /// <summary>0..1 easing onto the tile after getting on (or a re-link); 1 = seated.</summary>
        public float landT = 1f;
        /// <summary>Which spot of the tile's cluster it rides in.</summary>
        public int slot;
    }

    public readonly List<Belt> members = new List<Belt>();
    /// <summary>Tail first, then upstream (BFS over feeders) — a ring keeps member order.</summary>
    public readonly List<Belt> order = new List<Belt>();
    public readonly List<Belt> heads = new List<Belt>();
    /// <summary>The tile pointing at ground / a building — or, for a line that faces into itself,
    /// the tile that closes the loop (<see cref="closed"/>).</summary>
    public Belt tail;
    /// <summary>The line faces into itself: the tail's front is one of our own tiles, so nothing
    /// ever gets off — chips pile up on the tail instead of circling forever.</summary>
    public bool closed;
    /// <summary>Chips that will move on the coming (or current) step — the next bill, in chips.</summary>
    public int PendingMovers { get; private set; }
    /// <summary>The tile that ticks and gauges for the line.</summary>
    public Belt host;
    public readonly List<Entry> chips = new List<Entry>();
    public Vector2 boundsMin, boundsMax;
    public SourcePool power;

    // the building at the end: an IChipConsumer, a Collector, or null
    object end;
    float endT = float.NegativeInfinity;
    float stepT = -1f, bucket, frameT, contactT;
    int frameShown;
    readonly List<Entry> movers = new List<Entry>();
    readonly Dictionary<Belt, int> incoming = new Dictionary<Belt, int>();
    static readonly Queue<Belt> bfs = new Queue<Belt>();
    static readonly HashSet<Belt> seen = new HashSet<Belt>();
    const float LandSeconds = 0.15f;

    public bool Stepping => stepT >= 0f;
    /// <summary>Where the tail lets go: the centre of the cell beyond it.</summary>
    public Vector2 ExitPoint => tail != null ? tail.Centre + (Vector2)tail.Dir * BaseCell.Cs : Vector2.zero;
    public int Capacity => members.Count * (host != null ? Mathf.Max(0, host.chipsPerTile) : 0);
    public int Free => Mathf.Max(0, Capacity - chips.Count);

    /// <summary>What the line feeds: the chip consumer or Collector at its exit cell (never
    /// gated on appetite — a full one still counts, it just stops the line until it has room).</summary>
    public object End
    {
        get { RefreshEnd(); return end; }
    }

    // ------------------------------------------------------------------ build / teardown

    /// <summary>Members are in and linked — derive the tail, heads, order, host and bounds.</summary>
    public void Finish()
    {
        tail = null;
        closed = false;
        heads.Clear();
        order.Clear();
        for (int k = 0; k < members.Count; k++)
        {
            var m = members[k];
            if (m.next == null) tail = m;
            if (m.prev.Count == 0) heads.Add(m);
        }
        if (tail == null && members.Count > 0)
        {
            // faces into itself: follow the chevrons from a head (any tile, for a bare ring) —
            // the last new tile before the walk comes back round closes the loop and is the end
            seen.Clear();
            var cur = heads.Count > 0 ? heads[0] : members[0];
            while (cur != null && seen.Add(cur))
            {
                tail = cur;
                cur = cur.next;
            }
            closed = true;
        }
        bfs.Clear();
        seen.Clear();
        if (tail != null)
        {
            bfs.Enqueue(tail);
            seen.Add(tail);
            while (bfs.Count > 0)
            {
                var cur = bfs.Dequeue();
                order.Add(cur);
                for (int p = 0; p < cur.prev.Count; p++)
                    if (seen.Add(cur.prev[p])) bfs.Enqueue(cur.prev[p]);
            }
        }
        for (int k = 0; k < members.Count; k++) if (seen.Add(members[k])) order.Add(members[k]);
        host = tail != null ? tail : members.Count > 0 ? members[0] : null;
        float cs = BaseCell.Cs;
        boundsMin = new Vector2(float.MaxValue, float.MaxValue);
        boundsMax = new Vector2(float.MinValue, float.MinValue);
        for (int k = 0; k < members.Count; k++)
        {
            var c = members[k].cell;
            boundsMin = Vector2.Min(boundsMin, (Vector2)c * cs);
            boundsMax = Vector2.Max(boundsMax, (Vector2)(c + Vector2Int.one) * cs);
        }
        if (members.Count == 0) boundsMin = boundsMax = Vector2.zero;
        power = new SourcePool(members);
        for (int k = 0; k < members.Count; k++)
        {
            members[k].line = this;
            members[k].ShowFrame(frameShown);
        }
    }

    /// <summary>Line being replaced (a tile came or went): unbind. Chips are migrated by
    /// Belt.Rebuild before this is called.</summary>
    public void Dispose()
    {
        if (host != null) host.ClearDrawImmediate();   // the new line's host reports from here on
        for (int k = 0; k < members.Count; k++)
        {
            var m = members[k];
            if (m == null) continue;
            if (m.line == this) m.line = null;
            m.occupants.Clear();
        }
    }

    /// <summary>A chip back on the tile it rode, in this (new) line: seated, eased into place.
    /// The chip's holder is re-pointed at THIS line — Prune drops any entry whose chip belongs
    /// to another holder, so an adopted chip still stamped with the dissolved line would be
    /// orphaned on the spot: stored, off every registry, never moving again (the 2026-09-14
    /// "chip stuck on the belt while others pass it" bug).</summary>
    public void Adopt(Entry e)
    {
        e.moving = false;
        e.exiting = false;
        e.from = e.chip.transform.position;
        e.landT = 0f;
        e.slot = FreeSlot(e.tile);
        e.chip.stored = this;
        e.tile.occupants.Add(e);
        chips.Add(e);
    }

    /// <summary>A riding chip whose tile is gone: back to the world where it is, no scatter.</summary>
    public static void SetDown(Entry e)
    {
        if (e.chip == null || e.chip.Absorbing || e.chip.Fading) return;
        e.chip.Unstore();
        Still(e.chip);
    }

    static void Still(OreChip chip)
    {
        if (chip.rb == null) return;
        chip.rb.linearVelocity = Vector2.zero;
        chip.rb.angularVelocity = 0f;
    }

    static int FreeSlot(Belt tile)
    {
        for (int s = 0; s < 64; s++)
        {
            bool used = false;
            for (int k = 0; k < tile.occupants.Count; k++) if (tile.occupants[k].slot == s) { used = true; break; }
            if (!used) return s;
        }
        return tile.occupants.Count;
    }

    /// <summary>A loose chip gets on a tile (contact, or a Collector beside it) while the tile
    /// has room — mid-step too: the tile's count already includes the chips sliding onto it, the
    /// newcomer just seats itself (landT) and joins the NEXT step. (Loading only between steps
    /// starved a busy line: a back-to-back stepping belt has one idle tick per step.)</summary>
    public bool TryLoad(OreChip chip, Belt tile)
    {
        if (chip == null || tile == null || tile.line != this || host == null) return false;
        if (tile.occupants.Count >= Mathf.Max(0, host.chipsPerTile)) return false;
        if (chip.Absorbing || chip.Fading || chip.Stored || chip.claimedBy != null || chip.PulledByPlayer) return false;
        chip.Store(this);
        var e = new Entry { chip = chip, tile = tile, from = chip.transform.position, landT = 0f, slot = FreeSlot(tile) };
        tile.occupants.Add(e);
        chips.Add(e);
        return true;
    }

    /// <summary>The player's Hoover (or a Solo Generator beside the belt) takes a chip off the
    /// belt where it lies (user call 2026-09-14): off its tile, loose, at rest — for the Hoover
    /// stamped as the player's so contact loading doesn't take it straight back while the syphon
    /// pulls; a Solo swallows it at once. Null if the entry is gone.</summary>
    public OreChip ReleaseTo(Entry e, bool byPlayer = true)
    {
        if (e == null || !chips.Remove(e)) return null;
        if (e.tile != null) e.tile.occupants.Remove(e);
        var chip = e.chip;
        if (chip == null || chip.Absorbing || chip.Fading) return null;
        chip.Unstore();
        Still(chip);
        if (byPlayer) chip.playerPullStamp = Time.time;
        return chip;
    }

    // ------------------------------------------------------------------ tick

    public void Tick(float dt)
    {
        if (host == null) return;
        RefreshEnd();
        Prune();
        if (Stepping) TickStep(dt);
        TickContact(dt);                    // every tick — a step ending this tick flows straight into the next
        if (!Stepping) TryBeginStep(dt);
        TickLanding(dt);
    }

    /// <summary>Drop entries whose chip was taken away underneath us (a swallow, a fade). A live
    /// chip still stamped as some belt's (a stale line, never this one after Adopt) is put back
    /// on the ground rather than stranded: a stored chip is off every registry — no drone, no
    /// Hoover, no fade can reach it — so nothing else could ever free it.</summary>
    void Prune()
    {
        for (int k = chips.Count - 1; k >= 0; k--)
        {
            var e = chips[k];
            if (e.chip != null && !e.chip.Absorbing && !e.chip.Fading && e.chip.stored == this) continue;
            if (e.tile != null) e.tile.occupants.Remove(e);
            chips.RemoveAt(k);
            if (e.chip != null && !e.chip.Absorbing && !e.chip.Fading && e.chip.stored is BeltLine) SetDown(e);
        }
    }

    // ------------------------------------------------------------------ getting on (contact)

    /// <summary>A loose chip whose centre is on one of our tiles gets on — direct contact, no
    /// ring (user rule 2026-09-14): the Hoover's spray landing on the belt, a chip shoved onto
    /// it. Never a chip a drone has claimed or the player is still pulling. Runs on its own
    /// cadence whether or not a step is playing.</summary>
    void TickContact(float dt)
    {
        contactT -= dt;
        if (contactT > 0f) return;
        contactT = 0.1f;
        if (Free <= 0) return;
        for (int k = OreChip.all.Count - 1; k >= 0; k--) ContactLoad(OreChip.all[k]);
        // a package set down on bare ground (its tile was demolished under it) gets back on the
        // same way: a tile under it. Packages keep their own registry — see Package.
        for (int k = Package.loose.Count - 1; k >= 0; k--) ContactLoad(Package.loose[k]);
    }

    void ContactLoad(OreChip chip)
    {
        if (chip == null || chip.Absorbing || chip.Fading || chip.Stored) return;
        if (chip.claimedBy != null || chip.PulledByPlayer || chip.PulledByCollector) return;   // in someone's hands — crossing, not landing
        if (chip.transform.InDungeon()) return;
        var tile = Belt.At(BaseCell.Of(chip.transform.position));
        if (tile == null || tile.line != this) return;
        TryLoad(chip, tile);
    }

    void TickLanding(float dt)
    {
        for (int k = 0; k < chips.Count; k++)
        {
            var e = chips[k];
            if (e.landT >= 1f || e.moving || e.chip == null || e.tile == null) continue;
            e.landT = Mathf.Min(1f, e.landT + dt / LandSeconds);
            Place(e.chip, Vector2.Lerp(e.from, e.tile.Centre + Belt.SlotOffset(e.slot), Mathf.SmoothStep(0f, 1f, e.landT)));
        }
    }

    static void Place(OreChip chip, Vector2 p)
    {
        var t = chip.transform;
        t.position = new Vector3(p.x, p.y, t.position.z);
    }

    // ------------------------------------------------------------------ stepping

    /// <summary>How much chip may leave the tail this step, in bag-space units: the want of the
    /// building at the exit cell RIGHT NOW (a consumer's live gross demand, a Collector's free
    /// pile slots). Zero — bare ground, a line facing into itself, a full / crushing / unpowered
    /// building — and the tail holds its chips: they stack up at the end while the rest of the
    /// line keeps moving up behind them (user rule 2026-09-14).</summary>
    float ExitBudget()
    {
        if (tail == null || closed || end == null) return 0f;
        if (end is CrushGenerator g && !g.MayTakeFrom(CrushGenerator.Feed.IntoBelt)) return 0f;   // a Solo's Collector goes first
        if (end is IChipConsumer c) return ChipConsumers.Active(c) ? Mathf.Max(0f, c.HandoverSpaceAt(ExitPoint)) : 0f;
        if (end is Collector col)
            return col != null && col.builtYet && !col.MarkedForDemolition ? Mathf.Max(0, col.capacity - col.Reserved) * 2f : 0f;
        return 0f;
    }

    /// <summary>What one exiting chip spends of the budget: its bag space, never less than a
    /// medium's 2 — chip-counting buildings (a crusher, a Tube, a construction ghost) quote
    /// demand as 2 per chip whatever its size, so a small chip must not count as half of one.</summary>
    static float ExitCost(OreChip chip) => Mathf.Max(2, chip.SpaceCost);

    /// <summary>This line ends INTO that building (it's what the exit cell feeds).</summary>
    public bool FeedsInto(object building) => tail != null && !closed && building != null && End == building;

    /// <summary>A chip is on (or sliding onto) the tail of a line ending into that building, and
    /// the line can pay to move it — chip the building will get through the exit shortly. An
    /// unpowered line never counts, so it can't hold a Solo's lower-ranked feeds hostage.</summary>
    public bool ReadyToFeed(object building)
    {
        if (!FeedsInto(building) || host == null) return false;
        bool any = false;
        for (int k = 0; k < tail.occupants.Count; k++) if (!tail.occupants[k].exiting) { any = true; break; }
        if (!any) return false;
        float cost = Mathf.Max(0f, host.energyPerStep);
        return cost <= 0f || bucket + (power != null ? power.Energy() : 0f) + 1e-5f >= cost;
    }

    bool EndTakes(OreChip chip)
    {
        // a package is not chip: only a building that takes packages AT THIS EXIT gets one (a
        // landed ship's compartment of its colour, through the dock) — never a Collector's pile
        if (chip is Package p) return end is IChipConsumer pc && pc.AcceptsPackage(p, ExitPoint);
        if (!(end is IChipConsumer c)) return true;
        return c.AcceptsChip(chip.sizeClass, chip.element) && !(chip.refined && c.RefusesRefined);
    }

    /// <summary>Which chips move this step: tail first, so a group may take the tile its
    /// downstream neighbours are leaving; a merge (two feeders, one tile) lets through what fits.</summary>
    void PlanMovers()
    {
        movers.Clear();
        incoming.Clear();
        int cap = Mathf.Max(0, host.chipsPerTile);
        float budget = ExitBudget();
        for (int i = 0; i < order.Count; i++)
        {
            var tile = order[i];
            var occ = tile.occupants;
            if (occ.Count == 0) continue;
            if (tile == tail)
            {
                // the tail lets go only what the building at the end takes right now (a Solo
                // one chip short of its crush gets ONE) — the rest hold their stack
                for (int k = 0; k < occ.Count && budget > 0f; k++)
                {
                    var e = occ[k];
                    if (e.landT < 1f || e.chip == null || !EndTakes(e.chip)) continue;
                    movers.Add(e);
                    budget -= ExitCost(e.chip);
                }
                continue;
            }
            var nx = tile.next;
            if (nx == null) continue;
            int leaving = 0;
            for (int k = 0; k < nx.occupants.Count; k++) if (movers.Contains(nx.occupants[k])) leaving++;
            incoming.TryGetValue(nx, out int inc);
            int room = cap - (nx.occupants.Count - leaving) - inc;
            for (int k = 0; k < occ.Count && room > 0; k++)
            {
                if (occ[k].landT < 1f) continue;
                movers.Add(occ[k]);
                room--;
                inc++;
            }
            incoming[nx] = inc;
        }
    }

    void TryBeginStep(float dt)
    {
        // idle: the host just reports the supply — the "no energy" sign whenever nothing
        // touching the line has energy, no sign otherwise
        if (chips.Count == 0) { PendingMovers = 0; host.ReportDraw(0f); return; }
        PlanMovers();
        PendingMovers = movers.Count;
        if (movers.Count == 0) { bucket = 0f; host.ReportDraw(0f); return; }   // all stacked up: stands still, pays nothing
        float cost = movers.Count * Mathf.Max(0f, host.energyPerStep);
        if (bucket + 1e-5f < cost)
        {
            bucket += power.Draw(cost - bucket);
            host.ReportDraw(cost / Mathf.Max(0.05f, host.stepSeconds));
            if (bucket + 1e-5f < cost) return;   // the grid pays as fast as it can; the line waits
        }
        bucket = Mathf.Max(0f, bucket - cost);
        host.ClearDraw();
        // commit: lift every mover off its tile first, then seat each on the next — the tiles a
        // mover leaves or lands on are the ones that run this step
        for (int i = 0; i < members.Count; i++) members[i].running = false;
        for (int k = 0; k < movers.Count; k++)
        {
            var e = movers[k];
            e.tile.occupants.Remove(e);
            e.tile.running = true;
            e.from = e.chip != null ? (Vector2)e.chip.transform.position : e.tile.Centre + Belt.SlotOffset(e.slot);
            e.moving = true;
        }
        for (int k = 0; k < movers.Count; k++)
        {
            var e = movers[k];
            if (e.tile == tail) e.exiting = true;
            else
            {
                e.tile = e.tile.next;
                e.slot = FreeSlot(e.tile);
                e.tile.occupants.Add(e);
                e.tile.running = true;
            }
        }
        SpreadRunning();
        stepT = 0f;
    }

    /// <summary>Which tiles scroll this step, beyond the ones a mover leaves or lands on (user
    /// call 2026-09-18: a belt full in one section and flowing in another moves only where it
    /// moves chip): the empty stretch joined to a running tile runs with it, so a flowing
    /// section reads as one belt rather than a patchwork under its chips. A JAMMED tile — seated
    /// chips with nowhere to go: the stack at a blocked end, a side branch starved at its merge —
    /// stands still and cuts the spread, so the empty belt behind a jam is frozen too. A stack
    /// that trickles (the end takes one chip a step) runs: something leaves each of its tiles.</summary>
    void SpreadRunning()
    {
        bfs.Clear();
        for (int i = 0; i < members.Count; i++) if (members[i].running) bfs.Enqueue(members[i]);
        while (bfs.Count > 0)
        {
            var cur = bfs.Dequeue();
            if (cur.next != null && JoinsRun(cur.next)) bfs.Enqueue(cur.next);
            for (int p = 0; p < cur.prev.Count; p++) if (JoinsRun(cur.prev[p])) bfs.Enqueue(cur.prev[p]);
        }
    }

    /// <summary>An idle neighbour joins the run unless it's jammed (a seated chip that isn't
    /// moving — an arriving one already marked its tile). A chip still easing on (landT) is not
    /// a jam: it just wasn't ready for this step.</summary>
    bool JoinsRun(Belt b)
    {
        if (b == null || b.running || b.line != this) return false;
        for (int k = 0; k < b.occupants.Count; k++)
        {
            var e = b.occupants[k];
            if (e.landT >= 1f && !e.moving) return false;
        }
        b.running = true;
        return true;
    }

    void TickStep(float dt)
    {
        stepT += dt / Mathf.Max(0.05f, host.stepSeconds);
        frameT += dt * Mathf.Max(0f, host.fps);
        float k = Mathf.Clamp01(stepT);   // linear: a belt runs at one speed
        for (int i = 0; i < chips.Count; i++)
        {
            var e = chips[i];
            if (!e.moving || e.chip == null) continue;
            Vector2 to = (e.exiting ? ExitPoint : e.tile.Centre) + Belt.SlotOffset(e.slot);
            Place(e.chip, Vector2.Lerp(e.from, to, k));
        }
        int f = Mathf.FloorToInt(frameT);
        if (f != frameShown)
        {
            frameShown = f;
            for (int i = 0; i < members.Count; i++) if (members[i].running) members[i].ShowFrame(f);   // a jammed section keeps its frame
        }
        if (stepT >= 1f) FinishStep();
    }

    void FinishStep()
    {
        stepT = -1f;
        bool exited = false;
        for (int k = chips.Count - 1; k >= 0; k--)
        {
            var e = chips[k];
            if (!e.moving) continue;
            e.moving = false;
            if (e.exiting)
            {
                chips.RemoveAt(k);
                if (!exited) { RefreshEnd(force: true); exited = true; }
                Deliver(e);
            }
            else if (e.chip != null) Place(e.chip, e.tile.Centre + Belt.SlotOffset(e.slot));
        }
    }

    /// <summary>A tail chip has crossed onto the exit cell: fed straight into the building
    /// there (<see cref="IChipConsumer.TakeDelivered"/>; a consumer without a hand-in eases it
    /// in from where it lies, a Collector pulls it). If the building stopped accepting while the
    /// chip crossed (it filled, started crushing, lost power, was demolished) the chip goes back
    /// onto the tail rather than onto the ground. Never a scatter.</summary>
    void Deliver(Entry e)
    {
        var chip = e.chip;
        if (chip == null || chip.Absorbing || chip.Fading) return;
        bool open = end is IChipConsumer t ? ChipConsumers.Active(t) && EndTakes(chip)
                  : end is Collector col && col != null && col.builtYet && !col.MarkedForDemolition && !(chip is Package);
        if (open)
        {
            chip.Unstore();
            Place(chip, ExitPoint + Belt.SlotOffset(e.slot));
            Still(chip);
            bool taken = !(end is IChipConsumer c) || c.TakeDelivered(chip);
            // loose ORE left on a doorstep is eaten by the building's own suction; a package has
            // no such second chance (nothing picks one up off the ground) — back onto the tail
            if (taken || !(chip is Package)) return;
            chip.Store(this);
        }
        if (tail != null && tail.occupants.Count < Mathf.Max(0, host.chipsPerTile))
        {
            e.exiting = false;
            e.tile = tail;
            e.from = chip.transform.position;
            e.landT = 0f;
            e.slot = FreeSlot(tail);
            tail.occupants.Add(e);
            chips.Add(e);
            return;
        }
        chip.Unstore();   // no room to go back (the tail refilled behind it): set down, no scatter
        Place(chip, ExitPoint + Belt.SlotOffset(e.slot));
        Still(chip);
    }

    // ------------------------------------------------------------------ the end building

    /// <summary>Whatever the exit cell lands in: a chip consumer or Collector whose footprint
    /// holds the exit point first, then a Collector the cell touches, then the nearest consumer
    /// whose ring covers it. A consumer that takes handovers only at one spot (the Bundler's
    /// hopper — <see cref="IChipConsumer.AcceptsHandoverAt"/>) is the end only when the exit
    /// cell IS that spot; ending elsewhere on it counts as nothing there (the chips stack up).</summary>
    void RefreshEnd(bool force = false)
    {
        if (!force && Time.time - endT < 0.25f) return;
        endT = Time.time;
        end = null;
        if (tail == null || closed) return;
        Vector2 x = ExitPoint;
        var all = ChipConsumers.all;
        for (int k = 0; k < all.Count; k++)
        {
            var c = all[k];
            if (!(c is Component comp) || comp == null) continue;
            var b = ChipConsumers.BuildingOf(c);
            if (b != null && ChipConsumers.FootprintContains(b, x) && c.AcceptsHandoverAt(x)) { end = c; return; }
        }
        var cols = Collector.All;
        for (int k = 0; k < cols.Count; k++)
        {
            var col = cols[k];
            if (col == null || !col.builtYet) continue;
            if (ChipConsumers.FootprintContains(col, x) || ChipConsumers.FootprintAdjacent(col, x)) { end = col; return; }
        }
        float bd = float.MaxValue;
        for (int k = 0; k < all.Count; k++)
        {
            var c = all[k];
            if (!(c is Component comp) || comp == null) continue;
            float r = c.ChipIntakeRadius;
            float d = (c.ChipDropPoint - x).sqrMagnitude;
            if (d > r * r || d >= bd) continue;
            if (!c.AcceptsHandoverAt(x)) continue;
            end = c;
            bd = d;
        }
    }
}
