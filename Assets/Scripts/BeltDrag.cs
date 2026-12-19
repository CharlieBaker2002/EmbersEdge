using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Belt placement: press, drag, release. While the button is held the whole run from the press to
/// the cursor is previewed (straight, or one corner), every tile already aimed along the run;
/// releasing places it. A plain click places one tile. <see cref="BM"/> feeds it input and
/// commits the tiles; this class owns the route, the rules and the preview.
///
/// Rules: cells covered by a building at the START are skipped, so a run can be pulled straight
/// out of one; the run stops at the first blocked cell and its last tile points into it, so a run
/// dragged onto a building feeds it. Starting on an existing belt turns that belt to feed the run,
/// ending on one joins it, and crossing one only works along its own direction.
/// </summary>
public class BeltDrag
{
    struct Step
    {
        public Vector2Int cell, dir;
        public Belt belt;      // set = an existing belt to re-aim; null = a new tile
    }

    readonly BeltPreviewTile prefab;
    readonly Func<IReadOnlyList<Building>> placed;
    readonly Action<Vector2Int, Quaternion> placeTile;

    readonly List<BeltPreviewTile> pool = new List<BeltPreviewTile>();
    readonly Dictionary<Vector2Int, Belt> belts = new Dictionary<Vector2Int, Belt>();
    readonly List<Vector2Int> path = new List<Vector2Int>();
    readonly List<Step> steps = new List<Step>(), altSteps = new List<Step>();
    readonly List<Vector2Int> blocked = new List<Vector2Int>(), altBlocked = new List<Vector2Int>();
    readonly List<Vector2Int> good = new List<Vector2Int>();

    Vector3 startWorld;        // world, not a cell: the grid's origin moves when the map grows
    Vector2Int cursor = new Vector2Int(int.MinValue, int.MinValue);
    Vector2Int facing = Vector2Int.up;
    bool horizontalFirst = true;
    bool cornerForced;         // R picked the corner: don't swap it automatically
    float refreshAt;

    const float RefreshSeconds = 0.25f;   // the world changes under a still cursor (builds finish, belts die)

    public bool Dragging { get; private set; }

    public BeltDrag(BeltPreviewTile prefab, Func<IReadOnlyList<Building>> placed, Action<Vector2Int, Quaternion> placeTile)
    {
        this.prefab = prefab;
        this.placed = placed;
        this.placeTile = placeTile;
    }

    /// <summary>A belt carries toward its up.</summary>
    public static Quaternion Rotation(Vector2Int dir) =>
        Quaternion.Euler(0f, 0f, dir == Vector2Int.right ? -90f : dir == Vector2Int.down ? 180f : dir == Vector2Int.left ? 90f : 0f);

    // ------------------------------------------------------------------ input

    public void MoveTo(Vector2Int cell)
    {
        if (cell == cursor && Time.unscaledTime < refreshAt) return;
        cursor = cell;
        if (Dragging)
        {
            // the corner follows the hand: whichever way the drag set off is the first leg
            Vector2Int d = cursor - GridManager.i.WorldToGrid(startWorld);
            if (d.x == 0 || d.y == 0)
            {
                cornerForced = false;
                if (d != Vector2Int.zero) horizontalFirst = d.x != 0;
            }
        }
        Refresh();
    }

    public void Press(Vector2Int cell)
    {
        Dragging = true;
        cornerForced = false;
        startWorld = GridManager.i.GridToWorld(cell);
        cursor = cell;
        Refresh();
    }

    /// <summary>R: turn the single tile, or swap which way a run takes its corner.</summary>
    public void Turn()
    {
        Vector2Int d = Dragging ? cursor - GridManager.i.WorldToGrid(startWorld) : Vector2Int.zero;
        if (d.x != 0 && d.y != 0)
        {
            horizontalFirst = !horizontalFirst;
            cornerForced = true;
        }
        else if (d == Vector2Int.zero) facing = new Vector2Int(facing.y, -facing.x);   // 90° clockwise
        Refresh();
    }

    public void Cancel()
    {
        Dragging = false;
        Refresh();
    }

    /// <summary>Let go: place the previewed run. The next run starts out facing the way this one ended.</summary>
    public void Release()
    {
        if (!Dragging) return;
        Refresh();
        for (int k = 0; k < steps.Count; k++)
        {
            var s = steps[k];
            if (s.belt == null) placeTile(s.cell, Rotation(s.dir));
            else for (int turn = 0; turn < 4 && s.belt.Dir != s.dir; turn++) s.belt.TryRotate90();
        }
        if (steps.Count > 0)
        {
            facing = steps[steps.Count - 1].dir;
            GridManager.i.RefreshEnergyCells();   // once for the run, not once per tile
        }
        Dragging = false;
        Refresh();
    }

    public void Dispose()
    {
        for (int k = 0; k < pool.Count; k++)
            if (pool[k] != null) UnityEngine.Object.Destroy(pool[k].gameObject);
        pool.Clear();
        if (GridManager.i != null) GridManager.i.ClearCellPreview();
    }

    // ------------------------------------------------------------------ route

    void Refresh()
    {
        refreshAt = Time.unscaledTime + RefreshSeconds;
        belts.Clear();
        var all = placed();
        for (int k = 0; k < all.Count; k++)
            if (all[k] is Belt b && b != null && PathZone.AtBase(b.transform.position)) belts[b.anchorCell] = b;

        Vector2Int start = Dragging ? GridManager.i.WorldToGrid(startWorld) : cursor;
        bool reached = Plan(start, cursor, horizontalFirst, steps, blocked);
        bool corner = start.x != cursor.x && start.y != cursor.y;
        if (!reached && corner && !cornerForced && Plan(start, cursor, !horizontalFirst, altSteps, altBlocked))
        {
            steps.Clear(); steps.AddRange(altSteps);
            blocked.Clear(); blocked.AddRange(altBlocked);
        }
        Draw();
    }

    /// <summary>Lay the run out. False when something in the way cut it short of the cursor.</summary>
    bool Plan(Vector2Int from, Vector2Int to, bool horizontal, List<Step> into, List<Vector2Int> bad)
    {
        into.Clear();
        bad.Clear();
        path.Clear();
        path.Add(from);
        var c = from;
        for (int leg = 0; leg < 2; leg++)
        {
            bool h = (leg == 0) == horizontal;
            int n = h ? to.x - c.x : to.y - c.y;
            var unit = h ? new Vector2Int(Math.Sign(n), 0) : new Vector2Int(0, Math.Sign(n));
            for (int k = Math.Abs(n); k > 0; k--) { c += unit; path.Add(c); }
        }

        int last = path.Count - 1;
        bool leaving = last > 0;   // still inside the building the drag started on
        for (int k = 0; k <= last; k++)
        {
            Vector2Int cell = path[k];
            Vector2Int dir = k < last ? path[k + 1] - cell : last > 0 ? cell - path[k - 1] : facing;
            if (belts.TryGetValue(cell, out var belt))
            {
                leaving = false;
                if (last == 0) { bad.Add(cell); return false; }                  // a click on a belt places nothing
                if (k == 0)
                {
                    if (belt.Dir != dir) into.Add(new Step { cell = cell, dir = dir, belt = belt });
                    continue;
                }
                if (k == last) return true;                                       // joins it
                if (belt.Dir == dir) continue;                                    // runs along it
            }
            else if (GridManager.i.AreaClear(cell, Vector2Int.one))
            {
                leaving = false;
                into.Add(new Step { cell = cell, dir = dir });
                continue;
            }
            else if (leaving) continue;

            // Blocked. Nothing free beyond = the drag ends ON this building, which is the point of it.
            bool beyond = last == 0;
            for (int j = k + 1; j <= last && !beyond; j++)
                beyond = belts.ContainsKey(path[j]) || GridManager.i.AreaClear(path[j], Vector2Int.one);
            if (beyond) for (int j = k; j <= last; j++) bad.Add(path[j]);
            return !beyond;
        }
        return true;
    }

    // ------------------------------------------------------------------ preview

    void Draw()
    {
        good.Clear();
        int used = 0;
        for (int k = 0; k < steps.Count; k++)
        {
            var s = steps[k];
            good.Add(s.cell);
            Tile(used++).Show(GridManager.i.GridToWorld(s.cell), s.dir,
                s.belt != null ? BeltPreviewTile.Kind.Reaim : BeltPreviewTile.Kind.New, k, k == steps.Count - 1);
        }
        foreach (var kv in belts)
        {
            if (good.Contains(kv.Key)) continue;   // the belt being re-aimed already has its arrow
            Tile(used++).Show(GridManager.i.GridToWorld(kv.Key), kv.Value.Dir, BeltPreviewTile.Kind.Existing, 0, false);
        }
        for (; used < pool.Count; used++) pool[used].Hide();
        GridManager.i.PreviewCells(good, blocked);
    }

    BeltPreviewTile Tile(int k)
    {
        if (k == pool.Count) pool.Add(UnityEngine.Object.Instantiate(prefab));
        return pool[k];
    }
}
