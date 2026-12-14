using System.Collections.Generic;
using UnityEngine;

// Moves the visible mechanism from a PneumaticModel that runs on the MidiSequencer's song time, so
// everything slows down with the tempo lever: the keys and hammers, the striker pneumatics and their
// valves in the stack, the pump, reservoir and relief valve, the two expression regulators, the air
// motor and governor, and the pedals.
//
// Bellows are transforms with their pivot at the bottom; their local y scale is how far open they are.
// Arrays of notes start at the lowest key (A0, MIDI 21) for keys and hammers, and at the lowest
// roll note (C1, MIDI 24) for pneumatics and valves.
public class PianolaMechanism : MonoBehaviour
{
    public MidiSequencer Sequencer;

    [Header("Keys and action")]
    public Transform[] Keys = new Transform[0];
    public Transform[] Hammers = new Transform[0];
    public int LowestKey = 21;
    public float KeyDip = 0.009f;
    [Tooltip("Degrees a hammer swings around its local x axis to reach the string")]
    public float HammerSwing = 33f;

    [Header("Stack")]
    public Transform[] Pneumatics = new Transform[0];
    public Transform[] Valves = new Transform[0];
    [Tooltip("How far open a collapsed striker pneumatic still is")]
    public float PneumaticClosed = 0.35f;
    [Tooltip("How far a valve lifts, along its local -z (towards the viewer)")]
    public float ValveLift = 0.004f;

    [Header("Wind")]
    public Transform PumpWheel;      // turns around its local x axis
    public Transform[] Feeders = new Transform[0];      // pump bellows, worked in turn
    public Transform Reservoir;      // bellows
    public Transform ReliefFlap;     // tips around its local x axis when the relief valve opens
    public Transform[] Regulators = new Transform[0];   // expression bellows: bass, treble
    public Transform MotorWheel;     // turns around its local x axis
    public Transform[] MotorBellows = new Transform[0]; // air motor bellows, worked in turn by the crank
    public Transform GovernorKnife;  // slides along its local x axis as the knife valve closes

    [Header("Pedals")]
    public Transform SoftPedal;
    public Transform SustainPedal;
    public float PedalDip = 0.012f;

    public PneumaticModel Model { get; } = new PneumaticModel();

    readonly Dictionary<Transform, (Vector3 position, Quaternion rotation, Vector3 scale)> rest = new();
    float softDepth, sustainDepth;

    void Start()
    {
        foreach (var group in new[] { Keys, Hammers, Pneumatics, Valves, Feeders, Regulators, MotorBellows,
                     new[] { PumpWheel, Reservoir, ReliefFlap, MotorWheel, GovernorKnife, SoftPedal, SustainPedal } })
        {
            if (group == null)
                continue;
            foreach (var t in group)
            {
                if (t)
                    rest[t] = (t.localPosition, t.localRotation, t.localScale);
            }
        }
    }

    void LateUpdate()
    {
        var roll = Sequencer ? Sequencer.Roll : null;
        if (roll == null)
            return;

        double time = Sequencer.SongTime;
        bool playing = Sequencer.IsPlaying;
        Model.StrikeDelay = Sequencer.StrikeDelay;
        if (playing)
            Model.Step(roll, time);

        // --- Notes: one evaluation drives the key, the hammer, the pneumatic and the valve ---
        int lowestNote = WelteRoll.LowestNote;
        for (int key = LowestKey; key < LowestKey + Keys.Length; key++)
        {
            int track = WelteRoll.TrackOfKey(key);
            var note = playing && WelteRoll.IsNoteTrack(track) ? Model.EvaluateNote(roll, track, time) : default;

            Offset(Keys[key - LowestKey], Vector3.down * (note.Pneumatic * KeyDip));
            if (Hammers != null && key - LowestKey < Hammers.Length)
                Turn(Hammers[key - LowestKey], note.Hammer * HammerSwing);

            int stackIndex = key - lowestNote;
            if (Pneumatics != null && stackIndex >= 0 && stackIndex < Pneumatics.Length)
                Open(Pneumatics[stackIndex], 1f - note.Pneumatic * (1f - PneumaticClosed));
            if (Valves != null && stackIndex >= 0 && stackIndex < Valves.Length)
                Offset(Valves[stackIndex], Vector3.back * (Smooth01(note.Pouch * 2f - 1f) * ValveLift));
        }

        // --- Wind ---
        Turn(PumpWheel, (float)(Model.PumpPhase % 1.0) * 360f);
        for (int i = 0; i < Feeders.Length; i++)
            Open(Feeders[i], Stroke(Model.PumpPhase, i, Feeders.Length, 0.45f));

        // The reservoir's spring opens it; vacuum pulls it shut.
        Open(Reservoir, Mathf.Lerp(1f, 0.3f, Model.Vacuum / Model.ReliefVacuum));
        Turn(ReliefFlap, 35f * Model.ReliefOpen); // front edge lifts

        // A regulator collapses further to let more vacuum through to its half of the stack.
        for (int half = 0; half < Regulators.Length && half < 2; half++)
            Open(Regulators[half], Mathf.Lerp(1f, 0.3f, Model.Expression(half)));

        Turn(MotorWheel, (float)(Model.MotorPhase % 1.0) * 360f);
        for (int i = 0; i < MotorBellows.Length; i++)
            Open(MotorBellows[i], Stroke(Model.MotorPhase, i, MotorBellows.Length, 0.4f));
        Offset(GovernorKnife, Vector3.right * ((1f - Model.GovernorOpening) * 0.03f));

        // --- Pedals, eased on song time ---
        float step = Time.deltaTime * (playing ? Sequencer.Speed : 1f) / 0.08f;
        softDepth = Mathf.MoveTowards(softDepth, playing && Model.Soft ? 1f : 0f, step);
        sustainDepth = Mathf.MoveTowards(sustainDepth, playing && Model.Sustain ? 1f : 0f, step);
        Offset(SoftPedal, Vector3.down * (softDepth * PedalDip));
        Offset(SustainPedal, Vector3.down * (sustainDepth * PedalDip));
    }

    // How far open bellows i of n is when a crank at this phase works them in turn.
    static float Stroke(double phase, int i, int n, float closed) =>
        Mathf.Lerp(closed, 1f, 0.5f + 0.5f * Mathf.Sin((float)((phase + (double)i / n) * 2.0 * Mathf.PI)));

    static float Smooth01(float x) => Mathf.SmoothStep(0f, 1f, x);

    void Offset(Transform t, Vector3 offset)
    {
        if (t && rest.TryGetValue(t, out var r))
            t.localPosition = r.position + offset;
    }

    void Turn(Transform t, float degrees)
    {
        if (t && rest.TryGetValue(t, out var r))
            t.localRotation = r.rotation * Quaternion.AngleAxis(degrees, Vector3.right);
    }

    void Open(Transform t, float open)
    {
        if (t && rest.TryGetValue(t, out var r))
            t.localScale = new Vector3(r.scale.x, r.scale.y * open, r.scale.z);
    }
}
