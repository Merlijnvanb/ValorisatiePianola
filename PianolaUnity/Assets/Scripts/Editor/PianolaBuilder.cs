using System.Collections.Generic;
using System.Linq;
using Unity.Mathematics;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

// Pianola > Build Pianola Prototype: builds a greybox upright player piano (Welte-Mignon style, spool box
// above the keys) on the MidiSequencer's object: the roll mechanism (RollView), the rest of the mechanism
// moving live with the roll (PianolaMechanism: keys, hammers, stack, pump, reservoir, expression,
// air motor, governor, pedals) and a tempo lever on the scroll wheel (TempoLever).
// Each station gets a camera point, chained left/right in the order the air flows, entered from the
// pianola view; the case uses the cutaway material so the ObstructionController can look inside.
// Running it again replaces everything it built before (one undo step). The old blockout box is hidden.
public static class PianolaBuilder
{
    const string CameraPointPrefab = "Assets/Prefabs/CameraPoint.prefab";
    const string CaseMaterialPath = "Assets/Materials/PianolaShell.mat";
    const string MaterialFolder = "Assets/Materials/Internals";
    const string ModelName = "PianolaModel";
    const string InternalsName = "Internals";

    // Upright player piano, meters. Frame: origin on the floor below the middle of the body's front,
    // x = across (viewer's right), y = up, z = back. The keyboard sticks out in front of z = 0.
    const float Width = 1.52f;
    const float Height = 1.32f;
    const float Depth = 0.64f;
    const float Cheek = 0.05f;
    const float KeyboardDepth = 0.3f;
    const float KeybedTop = 0.67f;
    const float KeyTop = 0.72f;
    const float BoxBottom = 0.82f;     // spool box opening
    const float BoxTop = 1.12f;
    const float BoxHalfWidth = 0.27f;
    const float BoxDepth = 0.16f;
    const float LidBottom = 1.27f;
    const float PanelThickness = 0.02f;

    // Pianola view, in the same frame.
    const float EyeHeight = 1.45f;
    const float ViewDistance = 1.9f; // in front of the body, so 1.6 m from the keyboard
    static readonly Vector3 ViewTarget = new Vector3(0, 0.8f, 0);

    // Action: hammers swing back from their pivots to the strings.
    const float HammerPivotY = 0.9f;
    const float HammerZ = 0.4f;
    const float HammerPitch = 0.0139f; // 88 hammers over the keyboard's width
    const float StringsFront = 0.47f;

    const float WhiteKeyWidth = 0.0235f;
    const int LowestKey = 21; // A0
    const int KeyCount = 88;

    struct Station
    {
        public string Name;
        public Vector3 Focus;
        public float Cutaway; // radius of the hole in the case; 0 = none
        public float Distance; // camera distance in front of the keyboard
    }

    // In the order the air flows: pump -> air motor -> roll and tracker bar -> stack.
    static readonly Station[] stations =
    {
        new Station { Name = "Pomp & reservoir", Focus = new Vector3(-0.05f, 0.25f, 0.3f), Cutaway = 0.45f, Distance = 0.7f },
        new Station { Name = "Luchtmotor & governor", Focus = new Vector3(0.5f, 0.94f, 0.12f), Cutaway = 0.2f, Distance = 0.45f },
        new Station { Name = "Rol & notenbalk", Focus = new Vector3(0, 0.965f, 0.05f), Cutaway = 0f, Distance = 0.3f },
        new Station { Name = "Stack (pneumatiek)", Focus = new Vector3(0, 1.03f, 0.28f), Cutaway = 0.3f, Distance = 0.55f },
    };
    const int EntryStation = 2;

    static readonly Dictionary<string, (Color color, float smoothness, float metallic)> looks = new()
    {
        { "Hout", (new Color(0.30f, 0.18f, 0.09f), 0.35f, 0f) },
        { "Leer", (new Color(0.32f, 0.22f, 0.15f), 0.2f, 0f) },
        { "Messing", (new Color(0.78f, 0.6f, 0.3f), 0.65f, 1f) },
        { "Ivoor", (new Color(0.92f, 0.88f, 0.78f), 0.55f, 0f) },
        { "Ebben", (new Color(0.04f, 0.035f, 0.03f), 0.6f, 0f) },
        { "Vilt", (new Color(0.75f, 0.7f, 0.6f), 0.05f, 0f) },
        { "Staal", (new Color(0.55f, 0.55f, 0.58f), 0.7f, 1f) },
    };

    static Dictionary<string, Material> materials;
    static Material caseMaterial;

    [MenuItem("Pianola/Build Pianola Prototype")]
    static void Build()
    {
        var rollsManager = Object.FindFirstObjectByType<RollsManager>();
        var cameraController = Object.FindFirstObjectByType<CameraController>();
        var sequencer = Object.FindFirstObjectByType<MidiSequencer>();
        if (!rollsManager || !cameraController || !sequencer || !rollsManager.PianolaPoint)
        {
            EditorUtility.DisplayDialog("Build pianola", "Needs a RollsManager (with a PianolaPoint), CameraController and MidiSequencer (on the pianola) in the open scene.", "OK");
            return;
        }

        Undo.SetCurrentGroupName("Build Pianola Prototype");
        int undoGroup = Undo.GetCurrentGroup();

        var pianola = sequencer.transform;
        var pianolaPoint = rollsManager.PianolaPoint;
        RemovePrevious(pianola, pianolaPoint);
        LoadMaterials();

        // --- Frame: front faces the pianola view; keep the front where the old blockout's front was ---
        var toCam = pianola.InverseTransformDirection(pianolaPoint.transform.position - pianola.position);
        var frontLocal = Mathf.Abs(toCam.x) > Mathf.Abs(toCam.z) ? new Vector3(Mathf.Sign(toCam.x), 0, 0) : new Vector3(0, 0, Mathf.Sign(toCam.z));
        float frontDistance = Depth / 2f;
        var blockout = FindBlockout(pianola);
        if (blockout)
        {
            frontDistance = Vector3.Dot(blockout.localPosition, frontLocal) + Mathf.Abs(Vector3.Dot(blockout.localScale, frontLocal)) / 2f;
            Undo.RecordObject(blockout.gameObject, "Hide blockout");
            blockout.gameObject.SetActive(false);
        }

        var model = new GameObject(ModelName).transform;
        Undo.RegisterCreatedObjectUndo(model.gameObject, "Create pianola model");
        model.SetParent(pianola, false);
        model.localPosition = frontLocal * frontDistance;
        model.localRotation = Quaternion.LookRotation(-frontLocal, Vector3.up);

        var mechanism = model.gameObject.AddComponent<PianolaMechanism>();
        mechanism.Sequencer = sequencer;
        mechanism.LowestKey = LowestKey;

        BuildCase(model, mechanism);
        mechanism.Keys = BuildKeyboard(model);
        mechanism.Hammers = BuildHammers(model);
        var lever = BuildSpoolBox(model);

        var tempo = model.gameObject.AddComponent<TempoLever>();
        tempo.Sequencer = sequencer;
        tempo.CameraController = cameraController;
        tempo.Lever = lever;
        tempo.SlowAngle = 40f; // stays clear of the spool box wall and the take-up spool's flange
        tempo.FastAngle = -30f;

        // --- Internals with a camera point per station ---
        var internals = new GameObject(InternalsName).transform;
        Undo.RegisterCreatedObjectUndo(internals.gameObject, "Create internals");
        internals.SetParent(model, false);
        BuildInternals(internals, sequencer, mechanism);

        // Pianola view: a visitor standing in front of the instrument at eye height, looking at the keys
        // and the spool box. The station views below follow its angle.
        Undo.RecordObject(pianolaPoint.transform, "Frame pianola view");
        Undo.RecordObject(pianolaPoint.Target, "Frame pianola view");
        pianolaPoint.transform.position = model.TransformPoint(new Vector3(0, EyeHeight, -ViewDistance));
        pianolaPoint.Target.position = model.TransformPoint(ViewTarget);
        PrefabUtility.RecordPrefabInstancePropertyModifications(pianolaPoint.transform);
        PrefabUtility.RecordPrefabInstancePropertyModifications(pianolaPoint.Target);

        var viewDir = (pianolaPoint.transform.position - pianolaPoint.Target.position).normalized; // towards the camera
        var pointPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(CameraPointPrefab);
        var points = new List<CameraPoint>();
        foreach (var station in stations)
        {
            var focus = model.TransformPoint(station.Focus);
            // Out along the view direction until in front of the keyboard, then Distance further.
            float towardsFront = Mathf.Max(0.05f, Vector3.Dot(viewDir, -model.forward));
            float toFront = (station.Focus.z + KeyboardDepth + 0.05f) / towardsFront;

            var pointGo = (GameObject)PrefabUtility.InstantiatePrefab(pointPrefab);
            pointGo.name = $"Point {station.Name}";
            pointGo.transform.SetParent(internals, true);
            pointGo.transform.position = focus + viewDir * (toFront + station.Distance);
            var point = pointGo.GetComponent<CameraPoint>();
            point.Target.position = focus;
            PrefabUtility.RecordPrefabInstancePropertyModifications(pointGo.transform);
            PrefabUtility.RecordPrefabInstancePropertyModifications(point.Target);
            points.Add(point);
        }

        // Up goes into the pianola (down only if up is taken), left/right walks along the air's path,
        // and the opposite of up goes back out to the pianola view.
        var used = pianolaPoint.Neighbors?.Select(n => n.Transition).ToList() ?? new List<int2>();
        var enter = used.Contains(new int2(0, 1)) && !used.Contains(new int2(0, -1)) ? new int2(0, -1) : new int2(0, 1);
        for (int i = 0; i < points.Count; i++)
        {
            var neighbors = new List<CameraPoint.Neighbor> { new CameraPoint.Neighbor { Point = pianolaPoint, Transition = -enter } };
            if (i > 0)
                neighbors.Add(new CameraPoint.Neighbor { Point = points[i - 1], Transition = new int2(-1, 0) });
            if (i < points.Count - 1)
                neighbors.Add(new CameraPoint.Neighbor { Point = points[i + 1], Transition = new int2(1, 0) });
            points[i].Neighbors = neighbors.ToArray();
            PrefabUtility.RecordPrefabInstancePropertyModifications(points[i]);
        }

        Undo.RecordObject(pianolaPoint, "Link stations");
        var pianolaNeighbors = (pianolaPoint.Neighbors ?? new CameraPoint.Neighbor[0]).Where(n => n.Point && !n.Transition.Equals(enter)).ToList();
        pianolaNeighbors.Add(new CameraPoint.Neighbor { Point = points[EntryStation], Transition = enter });
        pianolaPoint.Neighbors = pianolaNeighbors.ToArray();
        PrefabUtility.RecordPrefabInstancePropertyModifications(pianolaPoint);

        // --- Cutaway into the case at the stations that need it ---
        var controller = model.gameObject.AddComponent<ObstructionController>();
        controller.CameraController = cameraController;
        controller.Points = stations
            .Select((s, i) => new ObstructionController.CutawayPoint { Point = points[i], Radius = s.Cutaway })
            .Where(c => c.Radius > 0)
            .ToArray();

        // --- Tempo: the wheel works at the pianola view and its stations; the indicator shows it ---
        tempo.ActivePoints = points.Prepend(pianolaPoint).ToArray();
        // On the canvas of the other navigation hints, else any screen-space canvas.
        var hints = Object.FindFirstObjectByType<RollsIndicators>();
        var canvas = hints ? hints.GetComponentInParent<Canvas>()
            : Object.FindObjectsByType<Canvas>(FindObjectsSortMode.None).FirstOrDefault(c => c.renderMode != RenderMode.WorldSpace);
        if (canvas)
        {
            var indicatorGo = new GameObject("TempoIndicator", typeof(RectTransform));
            Undo.RegisterCreatedObjectUndo(indicatorGo, "Create tempo indicator");
            indicatorGo.transform.SetParent(canvas.transform, false);
            indicatorGo.AddComponent<TempoIndicator>().Lever = tempo;
        }
        else
            Debug.LogWarning("No Canvas in the scene, so no tempo indicator was added.");

        AssetDatabase.SaveAssets();
        Undo.CollapseUndoOperations(undoGroup);
        EditorSceneManager.MarkSceneDirty(model.gameObject.scene);
        Selection.activeGameObject = model.gameObject;
        Debug.Log($"Pianola built: {KeyCount} keys, {points.Count} stations, entered from '{pianolaPoint.name}' with transition {enter}.");
    }

    // --- Cleanup ---

    static void RemovePrevious(Transform pianola, CameraPoint pianolaPoint)
    {
        // Ours from an earlier build, and the internals/roll view/obstruction controller of the older setup scripts.
        foreach (var name in new[] { ModelName, InternalsName })
        {
            var old = pianola.Find(name);
            if (old)
                Undo.DestroyObjectImmediate(old.gameObject);
        }
        foreach (var controller in Object.FindObjectsByType<ObstructionController>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            Undo.DestroyObjectImmediate(controller.gameObject);
        foreach (var view in Object.FindObjectsByType<RollView>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            Undo.DestroyObjectImmediate(view.gameObject);
        foreach (var indicator in Object.FindObjectsByType<TempoIndicator>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            Undo.DestroyObjectImmediate(indicator.gameObject);

        // Drop links to camera points that were just destroyed.
        if (pianolaPoint.Neighbors != null && pianolaPoint.Neighbors.Any(n => !n.Point))
        {
            Undo.RecordObject(pianolaPoint, "Unlink old stations");
            pianolaPoint.Neighbors = pianolaPoint.Neighbors.Where(n => n.Point).ToArray();
        }
    }

    // The original box: a direct child with a mesh that is not one of ours.
    static Transform FindBlockout(Transform pianola)
    {
        foreach (Transform child in pianola)
        {
            if (child.name != ModelName && child.name != InternalsName && child.GetComponent<MeshRenderer>())
                return child;
        }
        return null;
    }

    // --- Case ---

    static void BuildCase(Transform model, PianolaMechanism mechanism)
    {
        var parent = Group("Kast", model);
        float inner = Width - 2 * Cheek;
        float sideX = Width / 2f - Cheek / 2f;

        foreach (float side in new[] { -1f, 1f })
        {
            string s = side < 0 ? "L" : "R";
            CaseBox($"Zijwand {s}", parent, new Vector3(side * sideX, LidBottom / 2f, Depth / 2f), new Vector3(Cheek, LidBottom, Depth));
            CaseBox($"Arm {s}", parent, new Vector3(side * sideX, 0.72f, -KeyboardDepth / 2f), new Vector3(Cheek, 0.16f, KeyboardDepth));
            CaseBox($"Poot {s}", parent, new Vector3(side * sideX, 0.36f, -KeyboardDepth + 0.04f), new Vector3(0.045f, 0.56f, 0.045f));
            CaseBox($"Teenblok {s}", parent, new Vector3(side * sideX, 0.04f, -KeyboardDepth / 2f + 0.03f), new Vector3(0.06f, 0.08f, KeyboardDepth));
        }

        CaseBox("Plint", parent, new Vector3(0, 0.04f, Depth / 2f), new Vector3(inner, 0.08f, Depth));
        CaseBox("Onderpaneel", parent, new Vector3(0, (0.08f + KeybedTop - 0.05f) / 2f, PanelThickness / 2f), new Vector3(inner, KeybedTop - 0.05f - 0.08f, PanelThickness));
        CaseBox("Klavierbank", parent, new Vector3(0, KeybedTop - 0.025f, (-KeyboardDepth + 0.04f) / 2f), new Vector3(inner, 0.05f, KeyboardDepth + 0.04f));
        CaseBox("Voorlijst", parent, new Vector3(0, KeybedTop + 0.015f, -KeyboardDepth + 0.01f), new Vector3(inner, 0.03f, 0.02f));
        CaseBox("Naambord", parent, new Vector3(0, (KeyTop + BoxBottom) / 2f, -0.035f), new Vector3(inner, BoxBottom - KeyTop, 0.07f));

        // Upper front panel around the spool box opening, and its two sliding doors pushed aside.
        float sideWidth = inner / 2f - BoxHalfWidth;
        float panelMid = (BoxBottom + LidBottom) / 2f, panelHeight = LidBottom - BoxBottom;
        foreach (float side in new[] { -1f, 1f })
        {
            string s = side < 0 ? "L" : "R";
            CaseBox($"Bovenpaneel {s}", parent, new Vector3(side * (BoxHalfWidth + sideWidth / 2f), panelMid, PanelThickness / 2f), new Vector3(sideWidth, panelHeight, PanelThickness));
            CaseBox($"Schuifdeur {s}", parent, new Vector3(side * (BoxHalfWidth + 0.15f), (BoxBottom + BoxTop) / 2f, -0.008f), new Vector3(0.27f, BoxTop - BoxBottom, 0.012f));
        }
        CaseBox("Bovenpaneel boven", parent, new Vector3(0, (BoxTop + LidBottom) / 2f, PanelThickness / 2f), new Vector3(BoxHalfWidth * 2f, LidBottom - BoxTop, PanelThickness));

        CaseBox("Deksel", parent, new Vector3(0, LidBottom + 0.025f, Depth / 2f - 0.015f), new Vector3(Width + 0.02f, 0.05f, Depth + 0.03f));
        CaseBox("Achterwand", parent, new Vector3(0, LidBottom / 2f, Depth - 0.01f), new Vector3(inner, LidBottom, 0.02f));

        // Piano inside: iron frame, strings and soundboard, seen through the cutaways.
        Box("Snaren", parent, new Vector3(0, 0.67f, StringsFront + 0.002f), new Vector3(inner - 0.08f, 1.05f, 0.004f), "Staal");
        Box("Gietijzeren raam", parent, new Vector3(0, 0.67f, 0.5f), new Vector3(inner - 0.06f, 1.1f, 0.03f), "Messing");
        Box("Klankbodem", parent, new Vector3(0, 0.67f, 0.56f), new Vector3(inner - 0.02f, 1.15f, 0.02f), "Hout");

        // Pedals: soft on the left, sustain on the right.
        mechanism.SoftPedal = Box("Pedaal soft", parent, new Vector3(-0.08f, 0.05f, -0.06f), new Vector3(0.03f, 0.015f, 0.12f), "Messing");
        Box("Pedaal midden", parent, new Vector3(0, 0.05f, -0.06f), new Vector3(0.03f, 0.015f, 0.12f), "Messing");
        mechanism.SustainPedal = Box("Pedaal sustain", parent, new Vector3(0.08f, 0.05f, -0.06f), new Vector3(0.03f, 0.015f, 0.12f), "Messing");
    }

    // 88 hammers in front of the strings, one per key, each on a pivot at its butt that swings it
    // back (local x) towards the strings.
    static Transform[] BuildHammers(Transform model)
    {
        var parent = Group("Hamers", model);
        Box("Hamerlijst", parent, new Vector3(0, HammerPivotY - 0.01f, HammerZ - 0.02f), new Vector3(KeyCount * HammerPitch + 0.02f, 0.012f, 0.012f), "Vilt");

        var hammers = new Transform[KeyCount];
        for (int i = 0; i < KeyCount; i++)
        {
            var pivot = Group($"Hamer {LowestKey + i}", parent);
            pivot.localPosition = new Vector3((i + 0.5f - KeyCount / 2f) * HammerPitch, HammerPivotY, HammerZ);
            Box("Steel", pivot, new Vector3(0, 0.05f, 0), new Vector3(0.004f, 0.1f, 0.004f), "Hout");
            Box("Kop", pivot, new Vector3(0, 0.1f, 0), new Vector3(HammerPitch - 0.003f, 0.035f, 0.025f), "Vilt");
            hammers[i] = pivot;
        }
        return hammers;
    }

    // 88 keys from A0, each its own transform so PianolaMechanism can move it.
    static Transform[] BuildKeyboard(Transform model)
    {
        var parent = Group("Klavier", model);
        int whites = Enumerable.Range(LowestKey, KeyCount).Count(k => !IsBlack(k));
        float left = -whites * WhiteKeyWidth / 2f;

        // End blocks fill the space between the keys and the arms.
        float blockWidth = (Width - 2 * Cheek) / 2f - whites * WhiteKeyWidth / 2f;
        foreach (float side in new[] { -1f, 1f })
            CaseBox("Klavierblok", parent, new Vector3(side * (whites * WhiteKeyWidth / 2f + blockWidth / 2f), KeybedTop + 0.03f, -KeyboardDepth / 2f), new Vector3(blockWidth, 0.06f, KeyboardDepth - 0.04f));

        var keys = new Transform[KeyCount];
        int white = 0;
        for (int i = 0; i < KeyCount; i++)
        {
            int note = LowestKey + i;
            if (IsBlack(note))
            {
                // On the line between this white key and the previous one.
                float x = left + white * WhiteKeyWidth;
                keys[i] = Box($"Toets {note}", parent, new Vector3(x, KeyTop + 0.002f, -0.14f), new Vector3(0.012f, 0.03f, 0.1f), "Ebben");
            }
            else
            {
                float x = left + (white + 0.5f) * WhiteKeyWidth;
                keys[i] = Box($"Toets {note}", parent, new Vector3(x, KeyTop - 0.025f, -0.175f), new Vector3(WhiteKeyWidth - 0.0015f, 0.05f, 0.21f), "Ivoor");
                white++;
            }
        }
        return keys;
    }

    static bool IsBlack(int note) => new[] { 1, 3, 6, 8, 10 }.Contains(note % 12);

    // The open spool box above the keys, with the tempo lever beside the roll. Returns the lever's pivot.
    static Transform BuildSpoolBox(Transform model)
    {
        var parent = Group("Spoelkast", model);
        float mid = (BoxBottom + BoxTop) / 2f, height = BoxTop - BoxBottom;
        Box("Achterkant", parent, new Vector3(0, mid, BoxDepth + 0.01f), new Vector3(BoxHalfWidth * 2f, height, 0.02f), "Hout");
        Box("Bodem", parent, new Vector3(0, BoxBottom + 0.005f, BoxDepth / 2f), new Vector3(BoxHalfWidth * 2f, 0.01f, BoxDepth), "Hout");
        Box("Plafond", parent, new Vector3(0, BoxTop - 0.005f, BoxDepth / 2f), new Vector3(BoxHalfWidth * 2f, 0.01f, BoxDepth), "Hout");
        foreach (float side in new[] { -1f, 1f })
            Box("Zijkant", parent, new Vector3(side * (BoxHalfWidth - 0.005f), mid, BoxDepth / 2f), new Vector3(0.01f, height, BoxDepth), "Hout");

        // Tempo lever: a brass arm on a pivot, in front of a small wooden quadrant.
        var pivot = Group("Tempohendel", parent);
        pivot.localPosition = new Vector3(-0.205f, BoxBottom + 0.035f, 0.016f);
        Box("Kwadrant", parent, pivot.localPosition + new Vector3(0, 0.03f, 0.008f), new Vector3(0.08f, 0.06f, 0.004f), "Hout");
        Cylinder("As", pivot, Vector3.zero, Quaternion.Euler(90, 0, 0), new Vector3(0.012f, 0.006f, 0.012f), "Messing");
        Box("Arm", pivot, new Vector3(0, 0.035f, -0.004f), new Vector3(0.006f, 0.07f, 0.004f), "Messing");
        Cylinder("Knop", pivot, new Vector3(0, 0.072f, -0.008f), Quaternion.Euler(90, 0, 0), new Vector3(0.014f, 0.006f, 0.014f), "Ebben");
        return pivot;
    }

    // --- Internals ---

    static void BuildInternals(Transform internals, MidiSequencer sequencer, PianolaMechanism mechanism)
    {
        // Rol & notenbalk: the working roll mechanism.
        var rollGroup = Group(stations[2].Name, internals);
        var rollView = new GameObject("RollView").AddComponent<RollView>();
        rollView.transform.SetParent(rollGroup, false);
        rollView.transform.localPosition = new Vector3(0, 0.965f, 0.03f);
        rollView.Sequencer = sequencer;
        rollView.PaperMaterial = LoadOrCreate($"{MaterialFolder}/RolPapier.mat", RollView.ConfigurePaper);
        rollView.TrackerBarMaterial = LoadOrCreate($"{MaterialFolder}/Notenbalk.mat", RollView.ConfigureTrackerBar);
        rollView.BrassMaterial = materials["Messing"];
        rollView.SpoolMaterial = materials["Hout"];

        // Stack: the windchest across the piano, a valve per note on its front, and a striker pneumatic
        // per note on top, in two rows (even notes in front, odd notes behind).
        var stack = Group(stations[3].Name, internals);
        const int stackNotes = WelteRoll.HighestNote - WelteRoll.LowestNote + 1;
        const float chestTop = 0.995f, chestFront = 0.2f;
        Box("Windlade", stack, new Vector3(0, chestTop - 0.025f, 0.28f), new Vector3(1.3f, 0.05f, 0.16f), "Hout");
        mechanism.Pneumatics = new Transform[stackNotes];
        mechanism.Valves = new Transform[stackNotes];
        for (int i = 0; i < stackNotes; i++)
        {
            float x = Mathf.Lerp(-0.62f, 0.62f, i / (stackNotes - 1f));
            float z = i % 2 == 0 ? 0.245f : 0.315f;
            mechanism.Pneumatics[i] = Bellows($"Slagbalgje {WelteRoll.LowestNote + i}", stack, new Vector3(x, chestTop, z), new Vector3(0.026f, 0.05f, 0.06f));
            mechanism.Valves[i] = Cylinder($"Ventiel {WelteRoll.LowestNote + i}", stack, new Vector3(x, chestTop - 0.025f, chestFront - 0.002f), Quaternion.Euler(90, 0, 0), new Vector3(0.011f, 0.002f, 0.011f), "Messing");
        }

        // Air motor beside the spool box: four bellows worked in turn by a crankshaft with a flywheel,
        // and above it the governor with its knife valve.
        var motor = Group(stations[1].Name, internals);
        Box("Motorbank", motor, new Vector3(0.5f, 0.835f, 0.12f), new Vector3(0.18f, 0.01f, 0.12f), "Hout");
        mechanism.MotorBellows = new Transform[4];
        for (int i = 0; i < 4; i++)
            mechanism.MotorBellows[i] = Bellows($"Motorbalg {i + 1}", motor, new Vector3(0.44f + i * 0.04f, 0.84f, 0.1f), new Vector3(0.032f, 0.05f, 0.07f));
        mechanism.MotorWheel = Wheel("Krukas", motor, new Vector3(0.5f, 0.905f, 0.155f), 0.16f, 0.012f, new Vector3(0.085f, 0, 0), 0.07f);
        Box("Governor", motor, new Vector3(0.5f, 1f, 0.12f), new Vector3(0.09f, 0.06f, 0.08f), "Hout");
        mechanism.GovernorKnife = Box("Messchuif", motor, new Vector3(0.5f, 1.035f, 0.12f), new Vector3(0.06f, 0.004f, 0.05f), "Messing");
        Cylinder("Tempoklep", motor, new Vector3(0.57f, 1f, 0.12f), Quaternion.identity, new Vector3(0.03f, 0.02f, 0.03f), "Messing");

        // Behind the lower panel: electric motor and flywheel driving two feeder bellows (the pump),
        // the reservoir with its relief valve, and the two expression regulators (bass, treble).
        var pump = Group(stations[0].Name, internals);
        const float floor = 0.08f;
        Cylinder("Elektromotor", pump, new Vector3(-0.55f, 0.17f, 0.3f), Quaternion.Euler(0, 0, 90), new Vector3(0.11f, 0.07f, 0.11f), "Ebben");
        mechanism.PumpWheel = Wheel("Vliegwiel", pump, new Vector3(-0.45f, 0.17f, 0.3f), 0.03f, 0.02f, new Vector3(0.012f, 0, 0), 0.16f);
        mechanism.Feeders = new[]
        {
            Bellows("Voedingsbalg 1", pump, new Vector3(-0.28f, floor, 0.22f), new Vector3(0.16f, 0.12f, 0.13f)),
            Bellows("Voedingsbalg 2", pump, new Vector3(-0.28f, floor, 0.38f), new Vector3(0.16f, 0.12f, 0.13f)),
        };
        mechanism.Reservoir = Bellows("Reservoir", pump, new Vector3(0.05f, floor, 0.3f), new Vector3(0.28f, 0.22f, 0.3f));
        Box("Overloopklep", pump, new Vector3(0.25f, 0.3f, 0.22f), new Vector3(0.06f, 0.06f, 0.06f), "Hout");
        var flap = Group("Klep", pump);
        flap.localPosition = new Vector3(0.25f, 0.333f, 0.25f); // hinge at the back edge
        Box("Klepblad", flap, new Vector3(0, 0, -0.03f), new Vector3(0.07f, 0.006f, 0.07f), "Messing");
        mechanism.ReliefFlap = flap;
        mechanism.Regulators = new[]
        {
            Bellows("Expressie bas", pump, new Vector3(0.42f, floor, 0.22f), new Vector3(0.13f, 0.14f, 0.12f)),
            Bellows("Expressie discant", pump, new Vector3(0.42f, floor, 0.38f), new Vector3(0.13f, 0.14f, 0.12f)),
        };

        var light = new GameObject("InternalsLight").AddComponent<Light>();
        light.transform.SetParent(internals, false);
        light.transform.localPosition = new Vector3(0, 1.0f, 0.1f);
        light.type = LightType.Point;
        light.range = 0.9f;
        light.intensity = 0.6f;
        light.color = new Color(1f, 0.8f, 0.55f);
    }

    // --- Helpers ---

    static void LoadMaterials()
    {
        if (!AssetDatabase.IsValidFolder(MaterialFolder))
            AssetDatabase.CreateFolder("Assets/Materials", "Internals");

        materials = new Dictionary<string, Material>();
        var lit = Shader.Find("Universal Render Pipeline/Lit");
        foreach (var look in looks)
        {
            materials[look.Key] = LoadOrCreate($"{MaterialFolder}/{look.Key}.mat", m =>
            {
                m.SetColor("_BaseColor", look.Value.color);
                m.SetFloat("_Smoothness", look.Value.smoothness);
                m.SetFloat("_Metallic", look.Value.metallic);
                return m;
            });
        }

        caseMaterial = AssetDatabase.LoadAssetAtPath<Material>(CaseMaterialPath);
        if (!caseMaterial)
        {
            caseMaterial = new Material(Shader.Find("Pianola/Cutaway Lit"));
            caseMaterial.SetColor("_BaseColor", new Color(0.39f, 0.33f, 0.28f));
            AssetDatabase.CreateAsset(caseMaterial, CaseMaterialPath);
        }
    }

    static Material LoadOrCreate(string path, System.Func<Material, Material> configure)
    {
        var material = AssetDatabase.LoadAssetAtPath<Material>(path);
        if (material)
            return material;
        material = configure(RollView.NewLit());
        AssetDatabase.CreateAsset(material, path);
        return material;
    }

    static Transform Group(string name, Transform parent)
    {
        var go = new GameObject(name);
        go.transform.SetParent(parent, false);
        return go.transform;
    }

    // Bellows: a pivot at the middle of the bottom (PianolaMechanism scales its y to open and close it)
    // with a leather body and a wooden top board.
    static Transform Bellows(string name, Transform parent, Vector3 bottom, Vector3 size)
    {
        var pivot = Group(name, parent);
        pivot.localPosition = bottom;
        Box("Leer", pivot, new Vector3(0, size.y / 2f, 0), size, "Leer");
        Box("Plank", pivot, new Vector3(0, size.y, 0), new Vector3(size.x + 0.004f, 0.006f, size.z + 0.004f), "Hout");
        return pivot;
    }

    // A shaft along x with a disc at discOffset, on a pivot that PianolaMechanism turns around x.
    // A spoke on the disc shows the turning.
    static Transform Wheel(string name, Transform parent, Vector3 center, float shaftLength, float shaftDiameter, Vector3 discOffset, float discDiameter)
    {
        var pivot = Group(name, parent);
        pivot.localPosition = center;
        var alongX = Quaternion.Euler(0, 0, 90);
        Cylinder("As", pivot, Vector3.zero, alongX, new Vector3(shaftDiameter, shaftLength / 2f, shaftDiameter), "Messing");
        Cylinder("Schijf", pivot, discOffset, alongX, new Vector3(discDiameter, 0.004f, discDiameter), "Messing");
        Box("Spaak", pivot, discOffset + new Vector3(0.005f, 0, 0), new Vector3(0.004f, discDiameter * 0.9f, discDiameter * 0.12f), "Ebben");
        return pivot;
    }

    // Case panels use the cutaway material, so the obstruction controller can open them.
    static Transform CaseBox(string name, Transform parent, Vector3 position, Vector3 size) =>
        Primitive(name, PrimitiveType.Cube, parent, position, Quaternion.identity, size, caseMaterial);

    static Transform Box(string name, Transform parent, Vector3 position, Vector3 size, string material) =>
        Primitive(name, PrimitiveType.Cube, parent, position, Quaternion.identity, size, materials[material]);

    // Unity's cylinder: axis along local y, 2 units long, 1 wide.
    static Transform Cylinder(string name, Transform parent, Vector3 position, Quaternion rotation, Vector3 scale, string material) =>
        Primitive(name, PrimitiveType.Cylinder, parent, position, rotation, scale, materials[material]);

    static Transform Primitive(string name, PrimitiveType type, Transform parent, Vector3 position, Quaternion rotation, Vector3 scale, Material material)
    {
        var go = GameObject.CreatePrimitive(type);
        go.name = name;
        Object.DestroyImmediate(go.GetComponent<Collider>());
        go.transform.SetParent(parent, false);
        go.transform.SetLocalPositionAndRotation(position, rotation);
        go.transform.localScale = scale;
        go.GetComponent<MeshRenderer>().sharedMaterial = material;
        return go.transform;
    }
}
