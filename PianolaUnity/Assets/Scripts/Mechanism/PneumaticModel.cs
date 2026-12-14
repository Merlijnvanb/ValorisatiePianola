using System;

// The pneumatics of the pianola as a model without visuals, run on song time (so slowing the tempo
// slows all of it). Built after the implementation plan, phases 1-5, kept simple enough to watch:
//
// - Note units (phase 2): hole open -> pouch rises -> valve opens -> striker pneumatic collapses ->
//   the hammer hits the string StrikeDelay after the hole reached the tracker bar, the moment the
//   sequencer sounds the note. Hole closed -> air bleeds back, the pneumatic opens, the hammer falls.
//   These are worked out from the roll directly, so they are exact under seeking and slow motion.
// - Vacuum (phase 1): an electric pump fills the reservoir, a relief valve caps it, every strike
//   and the air motor take some, so a big chord gives a short dip that recovers.
// - Expression (phase 4): one crescendo regulator per half sets that half's stack vacuum. With
//   expression holes in the roll (raw SUPRA rolls) it follows the Welte rules (PlaySK, MIT), and
//   ComputeStrikeVelocities plays the roll through once to give the sequencer every note's loudness.
//   Without them it is a stand-in until the encoder punches expression: it moves, at the Welte speeds,
//   towards the loudness of the last note struck in its half.
// - Air motor and governor (phase 3): the motor turns with the paper; the governor's knife valve
//   closes further the more vacuum there is, so the motor gets the same pull.
// - Pedals (phase 5): sustain and soft follow the lock-and-cancel punches.
public sealed class PneumaticModel
{
    // --- Note units (seconds of song time) ---
    public float StrikeDelay = 0.05f;
    public float PouchTime = 0.012f;
    public float ReleaseTime = 0.06f;
    public float HammerCheck = 0.35f; // hammer position while the note is held, after the strike

    // --- Vacuum (inches of water) ---
    public float PumpRate = 60f;     // inches/s the pump adds at zero vacuum
    public float PumpMax = 45f;      // vacuum at which the pump can do no more
    public float Leak = 0.3f;        // per second, proportional to vacuum
    public float ReliefVacuum = 35f; // relief valve opens here (plan: start at 35)
    public float StrikeDrop = 0.8f;  // vacuum one strike takes from the reservoir
    public float MotorDraw = 1.5f;   // inches/s the air motor takes at normal tempo
    public float GovernorVacuum = 12f; // what the governor lets through to the motor
    public float PumpBoost = 1.3f;   // pump speed-up while the roll's bass tracks 9-10 ask for it

    // --- Visual rates ---
    public float PumpTurnsPerSecond = 4f;
    public float MotorTurnsPerInch = 2f;

    public const int Bass = 0, Treble = 1;
    // First treble key on the stack (SUPRA's split: F#4 | G4).
    public const int TrebleFromKey = 67;

    public float Vacuum { get; private set; }
    public float ReliefOpen => Clamp01((Vacuum - (ReliefVacuum - 1.5f)) / 1.5f);
    public float GovernorOpening => Clamp01(GovernorVacuum / Math.Max(Vacuum, 1f));
    // Crescendo regulator position per half: 0 = pianissimo, 0.47 = mezzoforte, 1 = maximum.
    public float Expression(int half) => expression[half];
    public float StackVacuum(int half) => Math.Min(Vacuum, ExpressionVacuum(expression[half]));
    public double PumpPhase { get; private set; } // turns
    public double MotorPhase { get; private set; } // turns
    public bool Sustain { get; private set; }
    public bool Soft { get; private set; }
    public bool PumpFast { get; private set; }
    // True when the roll has its own expression holes; false while the stand-in is used.
    public bool HasExpressionHoles { get; private set; }

    readonly float[] expression = { 0.47f, 0.47f };
    readonly float[] expressionTarget = { 0.47f, 0.47f };
    readonly bool[] mfHook = new bool[2];
    readonly int[] crescendo = new int[2];

    WelteRoll roll;
    double lastTime = double.NaN;
    double lastPaper;
    int nextStrike; // index into roll.Holes of the next hole whose strike has not happened yet

    public static int HalfOf(int track) =>
        WelteRoll.IsNoteTrack(track) ? (WelteRoll.KeyOfTrack(track) < TrebleFromKey ? Bass : Treble) : (track < WelteRoll.TrackCount / 2 ? Bass : Treble);

    // --- Stepping ---

    // Advance to this song time. A new roll, a jump back or a jump of more than a second starts over
    // from a settled state at that point.
    public void Step(WelteRoll newRoll, double time)
    {
        if (newRoll != roll || double.IsNaN(lastTime) || time < lastTime - 1e-6 || time - lastTime > 1.0)
        {
            Restart(newRoll, time);
            return;
        }

        double dt = time - lastTime;
        double paper = roll.PaperAt(time);
        MotorPhase += (paper - lastPaper) * MotorTurnsPerInch;
        PumpPhase += dt * PumpTurnsPerSecond;

        // Strikes that happened in (lastTime, time]: they take vacuum and steer the stand-in expression.
        // A chord's notes all strike with the vacuum from before the chord.
        var holes = roll.Holes;
        float vacuumBefore = Vacuum;
        while (nextStrike < holes.Count && StrikeTime(holes[nextStrike]) <= time)
        {
            int index = nextStrike++;
            var hole = holes[index];
            if (!WelteRoll.IsNoteTrack(hole.Track))
                continue;
            int half = HalfOf(hole.Track);
            if (recordedVelocities != null)
                recordedVelocities[index] = VacuumToVelocity(Math.Min(vacuumBefore, ExpressionVacuum(expression[half])));
            Vacuum -= StrikeDrop * StackVacuum(half) / ReliefVacuum;
            if (!HasExpressionHoles)
                expressionTarget[half] = VelocityToPosition(hole.Velocity);
        }

        // Fixed small steps keep the vacuum stable at any frame rate.
        int steps = Math.Max(1, (int)Math.Ceiling(dt / 0.005));
        float h = (float)(dt / steps);
        for (int i = 0; i < steps; i++)
        {
            double t = lastTime + dt * (i + 1) / steps;
            StepVacuum(h);
            StepExpression(h, roll.PaperAt(t - StrikeDelay));
        }

        UpdatePedals(roll.PaperAt(time - StrikeDelay));
        lastTime = time;
        lastPaper = paper;
    }

    void Restart(WelteRoll newRoll, double time)
    {
        roll = newRoll;
        lastTime = time;
        lastPaper = roll.PaperAt(time);
        Vacuum = ReliefVacuum;
        HasExpressionHoles = false;
        foreach (var hole in roll.Holes)
        {
            var function = WelteRoll.FunctionOf(hole.Track);
            if (function >= WelteRoll.Function.MfOff && function <= WelteRoll.Function.SforzandoForte)
            {
                HasExpressionHoles = true;
                break;
            }
        }

        // First hole whose strike is still to come.
        var holes = roll.Holes;
        int lo = 0, hi = holes.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (StrikeTime(holes[mid]) <= time)
                lo = mid + 1;
            else
                hi = mid;
        }
        nextStrike = lo;

        // With expression holes the regulators start at rest (pianissimo) and are played forward to
        // this point, so a jump into the middle of a roll finds them where the roll put them.
        for (int half = 0; half < 2; half++)
        {
            expression[half] = expressionTarget[half] = HasExpressionHoles ? 0f : 0.47f;
            mfHook[half] = false;
            crescendo[half] = -1;
        }
        if (HasExpressionHoles)
        {
            for (double t = ExpressionStep; t <= time; t += ExpressionStep)
                StepExpression(ExpressionStep, roll.PaperAt(t - StrikeDelay));
        }
        UpdatePedals(roll.PaperAt(time - StrikeDelay));
    }

    const float ExpressionStep = 0.005f;

    // Loudness of every note in a roll with expression holes, as the stack would strike it: the
    // roll is played through once, start to end. Indexed like roll.Holes; 0 for holes that are not notes.
    public static int[] ComputeStrikeVelocities(WelteRoll roll, float strikeDelay)
    {
        var model = new PneumaticModel { StrikeDelay = strikeDelay };
        model.recordedVelocities = new int[roll.Holes.Count];
        double end = roll.TimeAt(roll.Length) + strikeDelay + 0.1;
        for (double t = 0; t <= end; t += ExpressionStep)
            model.Step(roll, t);
        return model.recordedVelocities;
    }

    int[] recordedVelocities;

    double StrikeTime(WelteRoll.Hole hole) => roll.TimeAt(hole.Start) + StrikeDelay;

    void StepVacuum(float dt)
    {
        float pump = PumpRate * (PumpFast ? PumpBoost : 1f) * Math.Max(0f, 1f - Vacuum / PumpMax);
        Vacuum += (pump - Leak * Vacuum - MotorDraw) * dt;
        // The relief valve lets air in as soon as the vacuum goes over its setting.
        if (Vacuum > ReliefVacuum)
            Vacuum = ReliefVacuum + (Vacuum - ReliefVacuum) * (float)Math.Exp(-30f * dt);
        Vacuum = Math.Max(0f, Vacuum);
    }

    // Per half: the Welte rules driven by the roll's expression holes, or the stand-in without them.
    void StepExpression(float dt, double paper)
    {
        for (int half = 0; half < 2; half++)
        {
            if (!HasExpressionHoles)
            {
                float p = expression[half];
                float diff = expressionTarget[half] - p;
                float rate = Math.Abs(diff) > 0.25f ? (diff > 0 ? ForteRate : PianoRate) : SlowRate;
                p += Math.Sign(diff) * Math.Min(Math.Abs(diff), rate * dt);
                expression[half] = Clamp01(p);
                continue;
            }

            bool treble = half == Treble;
            bool Open(WelteRoll.Function f) => roll.IsOpen(WelteRoll.TrackOf(f, treble), paper);
            var holes = new RegulatorHoles
            {
                MfOn = Open(WelteRoll.Function.MfOn),
                MfOff = Open(WelteRoll.Function.MfOff),
                CrescendoOn = Open(WelteRoll.Function.CrescendoOn),
                CrescendoOff = Open(WelteRoll.Function.CrescendoOff),
                Forte = Open(WelteRoll.Function.SforzandoForte),
                Piano = Open(WelteRoll.Function.SforzandoPiano),
            };
            expression[half] = Regulate(expression[half], ref mfHook[half], ref crescendo[half], holes, dt);
        }
    }

    // --- Welte T-100 crescendo regulator (PlaySK WelteT100.py), shared with the encoder ---

    public const float SlowRate = 0.47f / 2.38f; // pianissimo to mezzoforte in 2.38 s
    public const float ForteRate = 1f / 0.7f;    // sforzando forte: 0 to maximum in 0.7 s
    public const float PianoRate = 1f / 0.15f;   // sforzando piano: maximum to 0 in 0.15 s
    public const float MezzoForte = 0.47f;
    public const float CrescendoLimit = 0.7f;    // where a slow crescendo stops without MF hook or forzando

    // Which of one half's expression holes are over the tracker bar.
    public struct RegulatorHoles
    {
        public bool MfOn, MfOff, CrescendoOn, CrescendoOff, Forte, Piano;
    }

    // One step of a half's regulator: MF hook and slow crescendo are lock-and-cancel (they stay set
    // after their hole passes), the two forzandos only work while their hole is open.
    public static float Regulate(float p, ref bool mfHook, ref int crescendo, RegulatorHoles holes, float dt)
    {
        if (holes.MfOn) mfHook = true;
        else if (holes.MfOff) mfHook = false;
        if (holes.CrescendoOn) crescendo = 1;
        else if (holes.CrescendoOff) crescendo = -1;

        float min = 0f, max = 1f;
        if (mfHook)
        {
            if (p < MezzoForte) max = MezzoForte - 0.01f;
            else min = MezzoForte + 0.01f;
        }

        p += crescendo * SlowRate * dt;
        if (crescendo > 0 && !mfHook && !holes.Forte)
            p = Math.Min(p, CrescendoLimit);
        if (holes.Forte) p += ForteRate * dt;
        else if (holes.Piano) p -= PianoRate * dt;
        return Math.Clamp(p, min, max);
    }

    void UpdatePedals(double paper)
    {
        Sustain = LockedOn(WelteRoll.TrackOf(WelteRoll.Function.SustainOn, true), WelteRoll.TrackOf(WelteRoll.Function.SustainOff, true), paper);
        Soft = LockedOn(WelteRoll.TrackOf(WelteRoll.Function.SoftOn, false), WelteRoll.TrackOf(WelteRoll.Function.SoftOff, false), paper);
        PumpFast = LockedOn(WelteRoll.TrackOf(WelteRoll.Function.PumpFast, false), WelteRoll.TrackOf(WelteRoll.Function.PumpSlow, false), paper);
    }

    // A lock-and-cancel pair: on if the last "on" punch passed the bar after the last "off" punch.
    bool LockedOn(int onTrack, int offTrack, double paper) => LastStart(onTrack, paper) > LastStart(offTrack, paper);

    double LastStart(int track, double paper)
    {
        var holes = roll.TrackHoles(track);
        int i = roll.FirstHoleEndingAfter(track, paper);
        if (i < holes.Length && holes[i].Start <= paper)
            return holes[i].Start;
        return i > 0 ? holes[i - 1].Start : double.NegativeInfinity;
    }

    // --- Note units ---

    public struct NoteState
    {
        public float Pouch;     // 0 = down, 1 = up
        public float Pneumatic; // 0 = open, 1 = collapsed
        public float Hammer;    // 0 = rest, 1 = at the string
    }

    // State of one note's chain at this song time, straight from the roll.
    public NoteState EvaluateNote(WelteRoll forRoll, int track, double time)
    {
        var holes = forRoll.TrackHoles(track);
        double paper = forRoll.PaperAt(time);
        int i = forRoll.FirstHoleEndingAfter(track, paper);

        if (i < holes.Length && holes[i].Start <= paper)
            return Held((float)(time - forRoll.TimeAt(holes[i].Start)));
        if (i == 0)
            return default;

        // Released: everything falls back from where it was when the hole closed.
        var hole = holes[i - 1];
        double close = forRoll.TimeAt(hole.End);
        var atClose = Held((float)(close - forRoll.TimeAt(hole.Start)));
        float since = (float)(time - close);
        return new NoteState
        {
            Pouch = atClose.Pouch * (1f - Smooth(since / PouchTime)),
            Pneumatic = atClose.Pneumatic * (1f - Smooth((since - PouchTime / 2f) / ReleaseTime)),
            Hammer = atClose.Hammer * (1f - Smooth(since / ReleaseTime)),
        };
    }

    NoteState Held(float since)
    {
        float collapse = StrikeDelay > PouchTime ? Smooth((since - PouchTime) / (StrikeDelay - PouchTime)) : (since >= StrikeDelay ? 1f : 0f);
        float hammer = since < StrikeDelay ? collapse : 1f + (HammerCheck - 1f) * Smooth((since - StrikeDelay) / 0.05f);
        return new NoteState { Pouch = Smooth(since / PouchTime), Pneumatic = collapse, Hammer = hammer };
    }

    // --- Tables ---

    // Regulator position to vacuum: the quadratic through 0 -> 5.7, 0.47 -> 20 and 1 -> 35 inches (plan, phase 4).
    const float QuadA = -2.1236f, QuadB = 31.4236f, QuadC = 5.7f;
    public static float ExpressionVacuum(float position) => (QuadA * position + QuadB) * position + QuadC;

    // Stack vacuum to MIDI velocity, PlaySK's table (4, 10, 20, 35 inches -> 33, 57, 76, 85).
    static readonly float[] tableVacuum = { 4f, 10f, 20f, 35f };
    static readonly float[] tableVelocity = { 33f, 57f, 76f, 85f };

    public static int VacuumToVelocity(float vacuum)
    {
        for (int i = 1; i < tableVacuum.Length; i++)
        {
            if (vacuum <= tableVacuum[i] || i == tableVacuum.Length - 1)
            {
                float t = Clamp01((vacuum - tableVacuum[i - 1]) / (tableVacuum[i] - tableVacuum[i - 1]));
                return (int)Math.Round(tableVelocity[i - 1] + t * (tableVelocity[i] - tableVelocity[i - 1]));
            }
        }
        return (int)tableVelocity[0];
    }

    // Stand-in only: from a MIDI velocity back to the regulator position that would play it.
    public static float VelocityToPosition(int velocity)
    {
        float vacuum = tableVacuum[0];
        for (int i = 1; i < tableVelocity.Length; i++)
        {
            if (velocity <= tableVelocity[i] || i == tableVelocity.Length - 1)
            {
                float t = Clamp01((velocity - tableVelocity[i - 1]) / (tableVelocity[i] - tableVelocity[i - 1]));
                vacuum = tableVacuum[i - 1] + t * (tableVacuum[i] - tableVacuum[i - 1]);
                break;
            }
        }
        // Solve the quadratic for the position.
        float c = QuadC - Math.Clamp(vacuum, QuadC, ExpressionVacuum(1f));
        float root = (-QuadB + (float)Math.Sqrt(QuadB * QuadB - 4f * QuadA * c)) / (2f * QuadA);
        return Clamp01(root);
    }

    static float Clamp01(float x) => x < 0f ? 0f : x > 1f ? 1f : x;
    static float Smooth(float x)
    {
        x = Clamp01(x);
        return x * x * (3f - 2f * x);
    }
}
