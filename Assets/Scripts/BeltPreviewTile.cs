using UnityEngine;

/// <summary>
/// One tile of the belt-placement preview (see <see cref="BeltDrag"/>): the belt body, an arrow
/// pointing the way chip will travel, and an exit arrow shown only on the last tile. Arrows pulse
/// along the line toward its end, so the flow direction reads at a glance. The look is authored on
/// the prefab (Prefabs/Buildings/Storage/Belt Preview) — build/refresh it with Tools/Belt Kit/3.
/// </summary>
public class BeltPreviewTile : MonoBehaviour
{
    public enum Kind { New, Reaim, Existing }

    [SerializeField] SpriteRenderer body;
    [SerializeField] SpriteRenderer arrow;
    [Tooltip("The bigger arrow in front of the line's last tile: where the chip comes out.")]
    [SerializeField] SpriteRenderer exitArrow;

    [Header("Look")]
    [SerializeField] Color newColour = Color.white;
    [Tooltip("An existing belt this drag will turn to face the new line.")]
    [SerializeField] Color reaimColour = new Color(1f, 0.85f, 0.3f, 1f);
    [Tooltip("Belts already placed, shown while a belt is in hand.")]
    [SerializeField] Color existingColour = new Color(1f, 1f, 1f, 0.75f);
    [Tooltip("Pulses per second running down the line.")]
    [SerializeField] float pulseSpeed = 1.6f;
    [Tooltip("Tiles between one pulse and the next.")]
    [SerializeField] float pulseSpacing = 4f;
    [Tooltip("How faint an arrow gets between pulses.")]
    [Range(0f, 1f)] [SerializeField] float pulseMin = 0.45f;

    int index;
    bool pulsing;
    Color colour;

    public void Show(Vector3 position, Vector2Int dir, Kind kind, int indexInLine, bool isExit)
    {
        transform.SetPositionAndRotation(position, BeltDrag.Rotation(dir));
        index = indexInLine;
        pulsing = kind != Kind.Existing;
        colour = kind == Kind.New ? newColour : kind == Kind.Reaim ? reaimColour : existingColour;
        body.enabled = kind == Kind.New;
        exitArrow.enabled = isExit;
        Paint();
        if (!gameObject.activeSelf) gameObject.SetActive(true);
    }

    public void Hide()
    {
        if (gameObject.activeSelf) gameObject.SetActive(false);
    }

    void Update()
    {
        if (pulsing) Paint();
    }

    void Paint()
    {
        Color c = colour;
        if (pulsing)
        {
            float phase = Mathf.Repeat(Time.unscaledTime * pulseSpeed - index / Mathf.Max(1f, pulseSpacing), 1f);
            c.a *= Mathf.Lerp(1f, pulseMin, phase);   // bright as the pulse arrives, fading behind it
        }
        arrow.color = c;
        exitArrow.color = colour;
    }
}
