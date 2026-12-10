using System.Collections.Generic;
using UnityEngine;

/// <summary>What a package holds — and so which ship compartment takes it. The order is the
/// ShipCompartment strip's (slice 0 white, 1 green, 2 blue, 3 red).</summary>
public enum PackageType { White = 0, Green = 1, Blue = 2, Red = 3 }

/// <summary>
/// A PACKAGE — what the Simple Packager presses 25 chips into, and what a merchant ship's
/// compartments take. It is an <see cref="OreChip"/> only so the Belt machinery carries it
/// unchanged (a belt line stores, steps and hands over chips); it is never loose ORE: a package
/// keeps its own registry (<see cref="loose"/>), so nothing that scans <see cref="OreChip.all"/>
/// — bag drones, the Hoover, Collectors, every consumer's ring, the clear-cycle fade — ever sees
/// one. A package only ever moves three ways: out of the packager's exit onto a belt, along
/// belts, and off a belt's tail into a landed ship's compartment of its own colour
/// (<see cref="IChipConsumer.AcceptsPackage"/>). One set down on bare ground (its belt tile was
/// demolished under it) waits there until a belt tile is put under it again.
///
/// The look is authored on the prefab (Tools/Shipping Kit): the crate sprite plus the glow
/// motes; <see cref="SetType"/> only swaps the motes' material to the colour's glow.
/// </summary>
public class Package : OreChip
{
    [Header("Package")]
    [Tooltip("What it holds — set by the packager that made it.")]
    public PackageType type = PackageType.White;
    [Tooltip("The renderers that carry the colour (the glow motes inside the crate).")]
    [SerializeField] private SpriteRenderer[] glow;
    [Tooltip("Glow material per type, in PackageType order: white, green, blue, red.")]
    [SerializeField] private Material[] typeMaterials;

    /// <summary>Every package lying on the ground — on nothing, in nothing.</summary>
    public static readonly List<Package> loose = new List<Package>();

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetPackages() => loose.Clear();   // no-domain-reload: statics survive play-stop

    protected override void Register() { if (!loose.Contains(this)) loose.Add(this); }
    protected override void Unregister() => loose.Remove(this);

    void Awake() => ApplyType();

    public void SetType(PackageType t)
    {
        type = t;
        ApplyType();
    }

    void ApplyType()
    {
        if (glow == null || typeMaterials == null) return;
        int i = (int)type;
        var mat = i >= 0 && i < typeMaterials.Length ? typeMaterials[i] : null;
        if (mat == null) return;
        for (int k = 0; k < glow.Length; k++) if (glow[k] != null) glow[k].sharedMaterial = mat;
    }
}
