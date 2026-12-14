using System;
using UnityEngine;
using UnityEngine.Rendering;

// The roll mechanism in the spool box, driven by the roll the MidiSequencer is playing: the paper
// unwinds from the supply spool at the top, runs down over the tracker bar and winds onto the take-up
// spool below. The wound paper on each spool grows and shrinks as the roll plays, and both spools turn
// at the speed the paper needs at their current radius.
// The holes are cut out of the paper (alpha clip), so where a hole passes the tracker bar you see the
// bar's hole behind it light up: that is the moment air flows and the note starts.
// It follows MidiSequencer.SongTime, so slowing the sequencer down slows all of it.
//
// Local frame: origin = middle of the tracker bar's front face, x = across the paper (bass on the left
// as seen from the front), y = up, z = into the pianola (away from the viewer).
// Everything is built at runtime from the settings below.
public class RollView : MonoBehaviour
{
    public MidiSequencer Sequencer;

    [Header("Layout (meters)")]
    [Tooltip("Width of the 12.9 inch paper; 0.328 is real size")]
    public float PaperWidth = 0.328f;
    [Tooltip("Height of the supply spool's axis above the tracker bar")]
    public float SupplyHeight = 0.08f;
    [Tooltip("Depth of the take-up spool's axis below the tracker bar")]
    public float TakeUpDepth = 0.08f;
    [Tooltip("How far both spool axes are behind the front of the tracker bar")]
    public float SpoolBack = 0.04f;

    [Header("Spools (meters)")]
    public float CoreRadius = 0.0127f;
    public float FlangeRadius = 0.036f;
    [Tooltip("Thickness of the paper; sets how fat the wound rolls get")]
    public float PaperThickness = 0.0001f;

    [Header("Look")]
    public Material PaperMaterial;
    public Material TrackerBarMaterial;
    public Material BrassMaterial;
    public Material SpoolMaterial;
    [Tooltip("Width of a punched hole, in inches")]
    public float HoleWidth = 0.07f;
    [Tooltip("Height of the tracker bar, in inches")]
    public float BarHeight = 0.4f;
    [Tooltip("Texture resolution, in pixels per inch of paper")]
    [Range(10, 100)]
    public int PixelsPerInch = 40;
    public Color GlowColor = new Color(1f, 0.72f, 0.4f);
    public float GlowIntensity = 3f;

    const int MaxTextureHeight = 2048;
    const float PaperGap = 0.0015f; // paper in front of the bar
    static readonly Color32 PaperColor = new Color32(255, 255, 255, 255);
    static readonly Color32 HoleColor = new Color32(0, 0, 0, 0);
    static readonly Color32 BarHoleColor = new Color32(40, 30, 20, 255);
    static readonly Color32 Dark = new Color32(0, 0, 0, 255);
    static readonly Color32 Glow = new Color32(255, 255, 255, 255);

    WelteRoll shownRoll;
    double drawnPaper = double.NaN;
    double spoolPaper = double.NaN;
    readonly bool[] open = new bool[WelteRoll.TrackCount];

    Texture2D paperTexture;
    Color32[] paperPixels;
    Texture2D glowTexture;
    Color32[] glowPixels;
    Mesh stripMesh;
    readonly Vector3[] stripVertices = new Vector3[8];
    readonly Vector2[] stripUVs = new Vector2[8];
    float textureBelow; // meters of paper path the texture covers below / above the bar's middle
    float textureAbove;

    Transform supplySpool, takeUpSpool, supplyWound, takeUpWound;
    float supplyAngle, takeUpAngle;
    float supplyRadius, takeUpRadius;

    // Paper position (inches) at the tracker bar right now.
    public double PaperPosition { get; private set; }
    // Whether a hole of this track is over the tracker bar right now. For the stack and hammers later.
    public bool IsOpen(int track) => open[track];

    float MetersPerInch => PaperWidth / WelteRoll.PaperWidth;
    float HalfBar => BarHeight * MetersPerInch / 2f;
    Vector2 SupplyCenter => new Vector2(SupplyHeight, SpoolBack); // (y, z)
    Vector2 TakeUpCenter => new Vector2(-TakeUpDepth, SpoolBack);

    void Start()
    {
        int width = Mathf.CeilToInt(WelteRoll.PaperWidth * PixelsPerInch);
        var paperBase = PaperMaterial ? PaperMaterial : ConfigurePaper(NewLit());
        var brass = BrassMaterial ? BrassMaterial : ConfigureBrass(NewLit());
        var wood = SpoolMaterial ? SpoolMaterial : NewLit();

        // --- Paper strip: the texture covers the longest path the paper can take (both spools empty) ---
        textureAbove = HalfBar + TangentLength(new Vector2(HalfBar, -PaperGap), SupplyCenter, CoreRadius);
        textureBelow = HalfBar + TangentLength(new Vector2(-HalfBar, -PaperGap), TakeUpCenter, CoreRadius);
        int paperHeight = Mathf.Clamp(Mathf.CeilToInt((textureAbove + textureBelow) / MetersPerInch * PixelsPerInch), 1, MaxTextureHeight);
        paperTexture = NewTexture("RollPaper", width, paperHeight);
        paperPixels = new Color32[width * paperHeight];

        var paperMaterial = new Material(paperBase) { mainTexture = paperTexture };
        stripMesh = new Mesh { name = "PaperStrip" };
        stripMesh.MarkDynamic();
        UpdateStrip(CoreRadius, CoreRadius);
        stripMesh.triangles = new[] { 0, 2, 3, 0, 3, 1, 2, 4, 5, 2, 5, 3, 4, 6, 7, 4, 7, 5 };
        stripMesh.RecalculateNormals();
        AddRenderer("Paper", transform, stripMesh, paperMaterial);

        // --- Tracker bar: brass body, a row of holes on its face and a glow map for the open ones ---
        float barW = PaperWidth + 0.03f, barH = HalfBar * 2f * 1.4f, barD = 0.012f;
        Part("TrackerBar", PrimitiveType.Cube, transform, new Vector3(0, 0, barD / 2f), Quaternion.identity, new Vector3(barW, barH, barD), brass);

        int barHeight = Mathf.Max(1, Mathf.CeilToInt(BarHeight * PixelsPerInch));
        var barTexture = NewTexture("TrackerBarHoles", width, barHeight);
        var barPixels = new Color32[width * barHeight];
        Array.Fill(barPixels, PaperColor);
        for (int track = 0; track < WelteRoll.TrackCount; track++)
            FillBarHole(barPixels, width, barHeight, track, BarHoleColor);
        barTexture.SetPixelData(barPixels, 0);
        barTexture.Apply(false);

        glowTexture = NewTexture("TrackerBarGlow", width, barHeight);
        glowPixels = new Color32[width * barHeight];
        RedrawGlow();

        var barMaterial = new Material(TrackerBarMaterial ? TrackerBarMaterial : ConfigureTrackerBar(NewLit())) { mainTexture = barTexture };
        barMaterial.SetTexture("_EmissionMap", glowTexture);
        barMaterial.SetColor("_EmissionColor", GlowColor * GlowIntensity);
        barMaterial.EnableKeyword("_EMISSION");
        AddRenderer("TrackerBarFace", transform, Quad(PaperWidth, HalfBar * 2f, -0.0003f), barMaterial);

        // --- Spools ---
        var woundMaterial = new Material(paperBase);
        supplySpool = Spool("SupplySpool", SupplyCenter, wood, brass, woundMaterial, out supplyWound);
        takeUpSpool = Spool("TakeUpSpool", TakeUpCenter, wood, brass, woundMaterial, out takeUpWound);
        supplyRadius = takeUpRadius = CoreRadius;
    }

    void OnDestroy()
    {
        Destroy(paperTexture);
        Destroy(glowTexture);
        Destroy(stripMesh);
    }

    void LateUpdate()
    {
        var roll = Sequencer ? Sequencer.Roll : null;
        if (roll == null)
            return;

        if (roll != shownRoll)
        {
            shownRoll = roll;
            drawnPaper = double.NaN;
            spoolPaper = double.NaN;
        }

        double paper = roll.PaperAt(Sequencer.SongTime);
        PaperPosition = paper;

        // Paper on each spool, in meters: everything not yet played is on the supply spool.
        double played = Math.Clamp(paper, 0, roll.Length);
        supplyRadius = WoundRadius((float)((roll.Length - played) * MetersPerInch));
        takeUpRadius = WoundRadius((float)(played * MetersPerInch));
        supplyWound.localScale = new Vector3(supplyRadius * 2f, PaperWidth / 2f, supplyRadius * 2f);
        takeUpWound.localScale = new Vector3(takeUpRadius * 2f, PaperWidth / 2f, takeUpRadius * 2f);
        UpdateStrip(supplyRadius, takeUpRadius);

        // Redraw only once the paper has moved at least half a pixel.
        if (double.IsNaN(drawnPaper) || Math.Abs(paper - drawnPaper) * PixelsPerInch >= 0.5)
        {
            DrawPaper(roll, paper);
            drawnPaper = paper;
        }

        bool changed = false;
        for (int track = 0; track < WelteRoll.TrackCount; track++)
        {
            bool isOpen = roll.IsOpen(track, paper);
            changed |= isOpen != open[track];
            open[track] = isOpen;
        }
        if (changed)
            RedrawGlow();

        TurnSpools(paper);
    }

    float WoundRadius(float paperMeters) => Mathf.Sqrt(CoreRadius * CoreRadius + Mathf.Max(0, paperMeters) * PaperThickness / Mathf.PI);

    // --- Paper path ---

    // The path seen from the side, in (y, z): off the front of the supply spool, flat over the bar's
    // face, and onto the front of the take-up spool. Texture v runs along the path, so a hole keeps
    // its size wherever it is.
    void UpdateStrip(float supplyR, float takeUpR)
    {
        var barTop = new Vector2(HalfBar, -PaperGap);
        var barBottom = new Vector2(-HalfBar, -PaperGap);
        var top = FrontTangent(barTop, SupplyCenter, supplyR);
        var bottom = FrontTangent(barBottom, TakeUpCenter, takeUpR);

        // From bottom to top, with the distance along the paper from the bar's middle (up = positive).
        var points = new[] { bottom, barBottom, barTop, top };
        var along = new[] { -HalfBar - Vector2.Distance(bottom, barBottom), -HalfBar, HalfBar, HalfBar + Vector2.Distance(barTop, top) };

        float half = PaperWidth / 2f;
        for (int i = 0; i < 4; i++)
        {
            float v = (along[i] + textureBelow) / (textureAbove + textureBelow);
            stripVertices[i * 2] = new Vector3(-half, points[i].x, points[i].y);
            stripVertices[i * 2 + 1] = new Vector3(half, points[i].x, points[i].y);
            stripUVs[i * 2] = new Vector2(0, v);
            stripUVs[i * 2 + 1] = new Vector2(1, v);
        }

        stripMesh.vertices = stripVertices;
        stripMesh.uv = stripUVs;
        stripMesh.RecalculateBounds();
    }

    // Where a line from point touches the circle on its front side (smallest z).
    static Vector2 FrontTangent(Vector2 point, Vector2 center, float radius)
    {
        var toCenter = center - point;
        float distance = toCenter.magnitude;
        if (distance <= radius)
            return center + new Vector2(0, -radius);

        float angle = Mathf.Asin(radius / distance) * Mathf.Rad2Deg;
        float length = Mathf.Sqrt(distance * distance - radius * radius);
        var a = point + (Vector2)(Quaternion.Euler(0, 0, angle) * toCenter.normalized) * length;
        var b = point + (Vector2)(Quaternion.Euler(0, 0, -angle) * toCenter.normalized) * length;
        return a.y < b.y ? a : b;
    }

    static float TangentLength(Vector2 point, Vector2 center, float radius) =>
        Mathf.Sqrt(Mathf.Max(0, (center - point).sqrMagnitude - radius * radius));

    // --- Textures ---

    void DrawPaper(WelteRoll roll, double paper)
    {
        int width = paperTexture.width, height = paperTexture.height;
        double ppi = PixelsPerInch;
        double windowStart = paper - textureBelow / MetersPerInch; // bottom row of the texture
        double windowEnd = windowStart + height / ppi;
        float radius = HoleWidth / 2f * PixelsPerInch;

        Array.Fill(paperPixels, PaperColor);

        for (int track = 0; track < WelteRoll.TrackCount; track++)
        {
            var holes = roll.TrackPerforations(track);
            float cx = WelteRoll.TrackCenter(track) * PixelsPerInch;

            for (int i = roll.FirstPerforationEndingAfter(track, windowStart); i < holes.Length && holes[i].Start < windowEnd; i++)
            {
                // A perforation is a slot with round ends (a capsule).
                float yLo = (float)((holes[i].Start - windowStart) * ppi);
                float yHi = (float)((holes[i].End - windowStart) * ppi);
                float segA = Mathf.Min(yLo + radius, (yLo + yHi) / 2f);
                float segB = Mathf.Max(yHi - radius, segA);

                int rowFrom = Mathf.Max(0, Mathf.FloorToInt(yLo));
                int rowTo = Mathf.Min(height - 1, Mathf.CeilToInt(yHi));
                int colFrom = Mathf.Max(0, Mathf.FloorToInt(cx - radius));
                int colTo = Mathf.Min(width - 1, Mathf.CeilToInt(cx + radius));

                for (int row = rowFrom; row <= rowTo; row++)
                {
                    float py = row + 0.5f;
                    float dy = Mathf.Clamp(py, segA, segB) - py;
                    for (int col = colFrom; col <= colTo; col++)
                    {
                        float dx = col + 0.5f - cx;
                        if (dx * dx + dy * dy <= radius * radius)
                            paperPixels[row * width + col] = HoleColor;
                    }
                }
            }
        }

        paperTexture.SetPixelData(paperPixels, 0);
        paperTexture.Apply(false);
    }

    void RedrawGlow()
    {
        int width = glowTexture.width, height = glowTexture.height;
        Array.Fill(glowPixels, Dark);
        for (int track = 0; track < WelteRoll.TrackCount; track++)
        {
            if (open[track])
                FillBarHole(glowPixels, width, height, track, Glow);
        }
        glowTexture.SetPixelData(glowPixels, 0);
        glowTexture.Apply(false);
    }

    // The tracker bar's hole for a track: a round hole in the middle of the bar.
    void FillBarHole(Color32[] pixels, int width, int height, int track, Color32 color)
    {
        float cx = WelteRoll.TrackCenter(track) * PixelsPerInch;
        float cy = height / 2f;
        float radius = HoleWidth / 2f * PixelsPerInch;
        for (int row = 0; row < height; row++)
        for (int col = Mathf.Max(0, Mathf.FloorToInt(cx - radius)); col <= Mathf.Min(width - 1, Mathf.CeilToInt(cx + radius)); col++)
        {
            float dx = col + 0.5f - cx, dy = row + 0.5f - cy;
            if (dx * dx + dy * dy <= radius * radius)
                pixels[row * width + col] = color;
        }
    }

    // --- Spools ---

    // A wooden core with flanges and brass spindle ends, plus the paper wound onto it. Its axis is local x.
    Transform Spool(string spoolName, Vector2 center, Material wood, Material brass, Material paper, out Transform wound)
    {
        var spool = new GameObject(spoolName).transform;
        spool.SetParent(transform, false);
        spool.localPosition = new Vector3(0, center.x, center.y);

        var alongX = Quaternion.Euler(0, 0, 90); // Unity's cylinder runs along y
        float flangeX = PaperWidth / 2f + 0.004f;
        Part("Core", PrimitiveType.Cylinder, spool, Vector3.zero, alongX, new Vector3(CoreRadius * 2f, flangeX, CoreRadius * 2f), wood);
        foreach (float side in new[] { -1f, 1f })
        {
            Part("Flange", PrimitiveType.Cylinder, spool, new Vector3(side * flangeX, 0, 0), alongX, new Vector3(FlangeRadius * 2f, 0.002f, FlangeRadius * 2f), wood);
            Part("Spindle", PrimitiveType.Cylinder, spool, new Vector3(side * (flangeX + 0.012f), 0, 0), alongX, new Vector3(0.008f, 0.01f, 0.008f), brass);
        }
        wound = Part("WoundPaper", PrimitiveType.Cylinder, spool, Vector3.zero, alongX, new Vector3(CoreRadius * 2f, PaperWidth / 2f, CoreRadius * 2f), paper);
        return spool;
    }

    // Both spools turn so their front moves down with the paper, each at the speed its radius needs.
    void TurnSpools(double paper)
    {
        if (!double.IsNaN(spoolPaper))
        {
            float meters = (float)(paper - spoolPaper) * MetersPerInch;
            supplyAngle -= meters / supplyRadius * Mathf.Rad2Deg;
            takeUpAngle -= meters / takeUpRadius * Mathf.Rad2Deg;
            supplySpool.localRotation = Quaternion.AngleAxis(supplyAngle % 360f, Vector3.right);
            takeUpSpool.localRotation = Quaternion.AngleAxis(takeUpAngle % 360f, Vector3.right);
        }
        spoolPaper = paper;
    }

    // --- Helpers ---

    static Transform Part(string partName, PrimitiveType type, Transform parent, Vector3 position, Quaternion rotation, Vector3 scale, Material material)
    {
        var go = GameObject.CreatePrimitive(type);
        go.name = partName;
        Destroy(go.GetComponent<Collider>());
        go.transform.SetParent(parent, false);
        go.transform.SetLocalPositionAndRotation(position, rotation);
        go.transform.localScale = scale;
        go.GetComponent<MeshRenderer>().sharedMaterial = material;
        return go.transform;
    }

    static void AddRenderer(string rendererName, Transform parent, Mesh mesh, Material material)
    {
        var go = new GameObject(rendererName);
        go.transform.SetParent(parent, false);
        go.AddComponent<MeshFilter>().sharedMesh = mesh;
        go.AddComponent<MeshRenderer>().sharedMaterial = material;
    }

    // A quad in the local XY plane at depth z, facing the viewer (-z).
    static Mesh Quad(float width, float height, float z)
    {
        float w = width / 2f, h = height / 2f;
        var mesh = new Mesh { name = "Quad" };
        mesh.vertices = new[] { new Vector3(-w, -h, z), new Vector3(-w, h, z), new Vector3(w, h, z), new Vector3(w, -h, z) };
        mesh.uv = new[] { new Vector2(0, 0), new Vector2(0, 1), new Vector2(1, 1), new Vector2(1, 0) };
        mesh.normals = new[] { Vector3.back, Vector3.back, Vector3.back, Vector3.back };
        mesh.triangles = new[] { 0, 1, 2, 0, 2, 3 };
        mesh.RecalculateBounds();
        return mesh;
    }

    static Texture2D NewTexture(string name, int width, int height) =>
        new Texture2D(width, height, TextureFormat.RGBA32, false)
        {
            name = name,
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear,
        };

    // --- Materials (also used by the editor builder to make the material assets) ---

    public static Material NewLit() => new Material(Shader.Find("Universal Render Pipeline/Lit"));

    // Red Welte paper, double sided, with the holes clipped out by the texture's alpha.
    public static Material ConfigurePaper(Material material)
    {
        material.name = "RolPapier";
        material.SetColor("_BaseColor", new Color(0.6f, 0.14f, 0.11f));
        material.SetFloat("_Smoothness", 0.15f);
        material.SetFloat("_AlphaClip", 1f);
        material.SetFloat("_Cutoff", 0.5f);
        material.EnableKeyword("_ALPHATEST_ON");
        material.SetFloat("_Cull", (float)CullMode.Off);
        material.renderQueue = (int)RenderQueue.AlphaTest;
        return material;
    }

    // Brass tracker bar face; the emission map is filled in at runtime.
    public static Material ConfigureTrackerBar(Material material)
    {
        ConfigureBrass(material);
        material.name = "Notenbalk";
        material.EnableKeyword("_EMISSION");
        material.globalIlluminationFlags = MaterialGlobalIlluminationFlags.RealtimeEmissive;
        return material;
    }

    public static Material ConfigureBrass(Material material)
    {
        material.name = "Messing";
        material.SetColor("_BaseColor", new Color(0.78f, 0.6f, 0.3f));
        material.SetFloat("_Metallic", 1f);
        material.SetFloat("_Smoothness", 0.65f);
        return material;
    }
}
