using UnityEngine;
using UnityEngine.UI;

// The tempo lever as a small mark at the bottom of the screen, only while the wheel works (at the
// pianola): a thin line from slow (left) to fast (right), a notch at the roll's own tempo, and a short
// bar under the line where the tempo is now. No text, icons or animation; it fades in and out.
// Builds everything itself: put it on a Canvas and go.
[RequireComponent(typeof(RectTransform))]
public class TempoIndicator : MonoBehaviour
{
    public TempoLever Lever;

    [Header("Layout (canvas pixels)")]
    public float BottomMargin = 48f;
    public float Width = 280f;

    [Header("Look")]
    public Color Color = new Color(1f, 0.9f, 0.75f);
    [Range(0, 1)] public float Alpha = 0.7f;
    public float FadeSpeed = 6f;

    CanvasGroup group;
    RectTransform marker;

    void Awake()
    {
        if (!Lever)
            Lever = FindFirstObjectByType<TempoLever>();

        var root = (RectTransform)transform;
        root.anchorMin = root.anchorMax = new Vector2(0.5f, 0f);
        root.pivot = new Vector2(0.5f, 0.5f);
        root.anchoredPosition = new Vector2(0, BottomMargin);
        root.sizeDelta = new Vector2(Width, 20f);
        group = gameObject.AddComponent<CanvasGroup>();
        group.alpha = 0f;
        group.blocksRaycasts = false;
        group.interactable = false;

        Bar("Line", new Vector2(0, 0), new Vector2(Width, 1.5f));
        Bar("Notch", new Vector2(X(1f), 0), new Vector2(1.5f, 14f));
        marker = Bar("Marker", Vector2.zero, new Vector2(4f, 9f));
    }

    void Update()
    {
        if (!Lever)
            return;

        float target = Lever.IsActive ? Alpha : 0f;
        group.alpha = Mathf.Lerp(group.alpha, target, 1f - Mathf.Exp(-FadeSpeed * Time.unscaledDeltaTime));
        marker.anchoredPosition = new Vector2(X(Lever.Speed), -6f);
    }

    float X(float speed) => (Lever.PositionOf(speed) - 0.5f) * Width;

    RectTransform Bar(string barName, Vector2 position, Vector2 size)
    {
        var go = new GameObject(barName, typeof(RectTransform), typeof(Image));
        go.transform.SetParent(transform, false);
        var image = go.GetComponent<Image>();
        image.raycastTarget = false; // never block clicks
        image.color = Color;
        var rect = image.rectTransform;
        rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0.5f, 0.5f);
        rect.anchoredPosition = position;
        rect.sizeDelta = size;
        return rect;
    }
}
