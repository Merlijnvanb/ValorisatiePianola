using System;
using System.Collections.Generic;

// The expression part of the encoder (plan phase 0): turns the loudness of a performance into Welte
// expression holes, the way Welte's staff punched a pianist's dynamics into the recording roll.
// Per half of the stack it runs the regulator the player uses (PneumaticModel.Regulate) and steers it,
// a little ahead, so each chord strikes at its own loudness:
// - slow crescendo on/off (lock-and-cancel punches) for gradual changes, switched back and forth to
//   hover around a level, as the real rolls do;
// - sforzando forte/piano (held open) when the change is too quick for a slow crescendo, and to reach
//   or hold anything above the crescendo's limit.
// Works in sound time (when a note is heard); the roll turns that into paper.
public static class WelteEncoder
{
    public struct Note
    {
        public double Time; // seconds, when it sounds
        public int Velocity;
    }

    public struct Punch
    {
        public WelteRoll.Function Function;
        public double Start; // seconds, when it acts on the regulator
        public double End;
    }

    const double Step = 0.01;          // seconds per regulator step
    const double Lookahead = 0.3;      // how far ahead the next chord is aimed for
    const double ChordWindow = 0.03;   // notes this close together are one chord
    const float Tolerance = 0.04f;     // regulator positions this close count as on target
    const double LockPunch = 0.05;     // how long a crescendo on/off punch is under the bar
    const double MinForzando = 0.03;   // shortest forzando hole

    // Expression punches for one half, from its notes (sorted by time).
    public static List<Punch> Encode(IReadOnlyList<Note> notes, double end)
    {
        var punches = new List<Punch>();
        float p = 0f;      // the player's regulator starts at rest, crescendo off, no MF hook
        bool mfHook = false;
        int crescendo = -1;
        float desired = 0f;
        double forteSince = double.NaN, pianoSince = double.NaN;
        double lastLock = double.NegativeInfinity;
        int next = 0;

        for (double t = 0; t <= end; t += Step)
        {
            while (next < notes.Count && notes[next].Time < t)
                next++;

            // Aim for the loudest note of the next chord, if it is close; otherwise hold the last aim.
            double timeLeft = Lookahead;
            if (next < notes.Count && notes[next].Time - t <= Lookahead)
            {
                double chord = notes[next].Time;
                int velocity = 0;
                for (int i = next; i < notes.Count && notes[i].Time - chord <= ChordWindow; i++)
                    velocity = Math.Max(velocity, notes[i].Velocity);
                desired = PneumaticModel.VelocityToPosition(velocity);
                timeLeft = Math.Max(Step, chord - t);
            }

            // A forzando opens when the regulator is off target and a slow crescendo would be too late,
            // or the target is above the crescendo's limit (only the forzando gets there). Once open it
            // stays open until the regulator is through to the other side of the target, so a level is
            // held with a few longer holes instead of many tiny ones.
            float diff = desired - p;
            bool high = desired > PneumaticModel.CrescendoLimit;
            bool forte = !double.IsNaN(forteSince)
                ? diff > -Tolerance || t - forteSince < MinForzando
                : diff > Tolerance && (high || diff / timeLeft > PneumaticModel.SlowRate);
            bool piano = !forte && (!double.IsNaN(pianoSince)
                ? diff < Tolerance || t - pianoSince < MinForzando
                : diff < -Tolerance && -diff / timeLeft > PneumaticModel.SlowRate);

            // The slow crescendo follows the direction to go; inside the tolerance it keeps going the
            // way it goes. Above its limit it must be off, or it would pull the regulator back down.
            int wantCrescendo = crescendo;
            if (diff > Tolerance)
                wantCrescendo = high ? -1 : 1;
            else if (diff < -Tolerance)
                wantCrescendo = -1;

            // A crescendo punch is under the bar for a while; the next one waits until it has passed,
            // or both would be open at once.
            var holes = new PneumaticModel.RegulatorHoles { Forte = forte, Piano = piano };
            if (wantCrescendo != crescendo && t - lastLock > LockPunch + Step)
            {
                lastLock = t;
                var function = wantCrescendo > 0 ? WelteRoll.Function.CrescendoOn : WelteRoll.Function.CrescendoOff;
                punches.Add(new Punch { Function = function, Start = t, End = t + LockPunch });
                holes.CrescendoOn = wantCrescendo > 0;
                holes.CrescendoOff = wantCrescendo < 0;
            }

            Track(WelteRoll.Function.SforzandoForte, forte, t, ref forteSince, punches);
            Track(WelteRoll.Function.SforzandoPiano, piano, t, ref pianoSince, punches);
            p = PneumaticModel.Regulate(p, ref mfHook, ref crescendo, holes, (float)Step);
        }

        Track(WelteRoll.Function.SforzandoForte, false, end, ref forteSince, punches);
        Track(WelteRoll.Function.SforzandoPiano, false, end, ref pianoSince, punches);
        return punches;
    }

    // Opens a held hole when it starts being needed and closes it when it stops.
    static void Track(WelteRoll.Function function, bool open, double t, ref double since, List<Punch> punches)
    {
        if (open && double.IsNaN(since))
            since = t;
        else if (!open && !double.IsNaN(since))
        {
            punches.Add(new Punch { Function = function, Start = since, End = Math.Max(t, since + MinForzando) });
            since = double.NaN;
        }
    }
}
