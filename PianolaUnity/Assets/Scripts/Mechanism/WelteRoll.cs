using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;

// A red Welte-Mignon (T-100) roll: 100 tracks of holes, positions in inches of paper.
// Track 0 is at the bass edge, track 99 at the treble edge. The outer 10 tracks on each side are
// expression and pedal punches, the middle 80 are the notes C1..G7 (MIDI 24..103).
// Track numbering follows SUPRA: track = MIDI key - 14, so a raw SUPRA roll maps one to one.
//
// Three kinds of input:
// - Raw SUPRA rolls (@MIDIFILE_TYPE: hole): every punched perforation is a MIDI note, expression and
//   pedal holes included. A note on the paper is a chain of perforations (velocity 96 starts a note,
//   48 continues it); the pneumatics bridge the gaps, so the chains are joined into holes here. The
//   loudness is not in the file: it comes from the expression model (PneumaticModel).
// - Expressive SUPRA rolls (@MIDIFILE_TYPE: exp): one MIDI note per note, with the loudness already
//   worked out by Stanford's midi2exp. No expression holes.
// - Any other MIDI, such as recordings: the encoder (plan phase 0). Paper runs at a constant speed,
//   notes are punched StrikeDelay before they should sound, notes out of range move by octaves, the
//   sustain/soft pedals become Welte lock-and-cancel punches, and the loudness becomes expression
//   holes (WelteEncoder), so the roll plays through the same expression model as a raw roll.
// In SUPRA rolls (@LENGTH_DPI) MIDI ticks are scan rows, so the paper position is exact and the tempo
// map holds the speed-up of the take-up spool.
//
// Holes are what the mechanism reads (one per note or punch); Perforations are what is cut in the
// paper, for drawing. Rolls that are not raw get their perforations from the stand-in encoder, as
// chains like Welte punched them.
public sealed class WelteRoll
{
    public const int TrackCount = 100;
    public const int FirstKey = 14;
    public const int LowestNote = 24;  // C1
    public const int HighestNote = 103; // G7
    public const float PaperWidth = 12.9f; // inches
    public const float TracksPerInch = 8f;
    // Tempo 100 is 10 feet of paper per minute (SUPRA).
    public const double DefaultPaperSpeed = 2.0; // inches per second

    // Length of a lock-and-cancel punch made by the stand-in encoder.
    const double PunchLength = 0.1; // inches
    // Paper left between two notes on the same track, so the pouch can close in between.
    const double MinBridge = 0.03; // inches
    const double MinHoleLength = 0.02; // inches
    // Welte's perforation chain, measured on raw SUPRA rolls: a longer first punch, then short punches
    // every 0.12 inch.
    const double FirstPunch = 0.18, ChainPunch = 0.09, ChainPitch = 0.12; // inches
    // Gap between perforations that the pneumatics still bridge, if the roll does not say.
    const double DefaultBridgeGap = 0.15; // inches
    // Raw SUPRA marks the first perforation of a note with this velocity or more.
    const int RawAttackVelocity = 64;

    public enum Function
    {
        Note,
        MfOff, MfOn, CrescendoOff, CrescendoOn, SforzandoPiano, SforzandoForte,
        SoftOff, SoftOn, SustainOff, SustainOn, PumpSlow, PumpFast, Rewind, Unused,
    }

    public struct Hole
    {
        public int Track;
        public double Start; // inches from the start of the roll
        public double End;
        public int Velocity; // notes: loudness in the MIDI file (the performance, for encoded rolls); 0 in raw rolls
    }

    public string Title { get; private set; }
    // True for a scanned SUPRA roll, false for a roll made from ordinary MIDI.
    public bool IsScanned { get; private set; }
    // True for a raw SUPRA roll: real perforations and expression holes, loudness from the expression model.
    public bool IsRaw { get; private set; }
    // True when the loudness comes from expression holes: raw SUPRA rolls, and ordinary MIDI after the
    // encoder punched them. False for expressive SUPRA rolls, which bring their loudness in the notes.
    public bool HasExpressionHoles { get; private set; }
    public double Length { get; private set; } // inches, up to the last hole
    public IReadOnlyList<Hole> Holes => holes;
    // SUPRA's @KEY: value text events (TITLE, COMPOSER, PERFORMER, LABEL, DRUID, ...), entities decoded.
    public IReadOnlyDictionary<string, string> Metadata => metadata;

    readonly List<Hole> holes = new List<Hole>();
    readonly Hole[][] byTrack = new Hole[TrackCount][];
    readonly Hole[][] perforationsByTrack = new Hole[TrackCount][];
    Dictionary<string, string> metadata = new Dictionary<string, string>();

    // Paper position as a piecewise-linear function of time (seconds at tempo "Normal"), extrapolated at both ends.
    double[] mapTime;
    double[] mapPaper;

    WelteRoll() { }

    // --- Track layout ---

    public static int TrackOfKey(int key) => key - FirstKey;
    public static int KeyOfTrack(int track) => track + FirstKey;
    public static bool IsNoteTrack(int track) => track >= LowestNote - FirstKey && track <= HighestNote - FirstKey;

    // Center of a track, in inches from the bass edge of the paper.
    public static float TrackCenter(int track) => (PaperWidth - TrackCount / TracksPerInch) / 2f + (track + 0.5f) / TracksPerInch;

    // Expression tracks count from the paper edge inwards (1..10), mirrored on the treble side.
    // Layout after Kirk Russell (MMD) and PlaySK's "Welte T100".
    static readonly Function[] bassSide =
    {
        Function.MfOff, Function.MfOn, Function.CrescendoOff, Function.CrescendoOn, Function.SforzandoPiano,
        Function.SforzandoForte, Function.SoftOff, Function.SoftOn, Function.PumpSlow, Function.PumpFast,
    };
    static readonly Function[] trebleSide =
    {
        Function.MfOff, Function.MfOn, Function.CrescendoOff, Function.CrescendoOn, Function.SforzandoPiano,
        Function.SforzandoForte, Function.SustainOff, Function.SustainOn, Function.Unused, Function.Rewind,
    };

    public static Function FunctionOf(int track)
    {
        if (IsNoteTrack(track))
            return Function.Note;
        return track < TrackCount / 2 ? bassSide[track] : trebleSide[TrackCount - 1 - track];
    }

    public static int TrackOf(Function function, bool treble)
    {
        var side = treble ? trebleSide : bassSide;
        int fromEdge = Array.IndexOf(side, function);
        if (fromEdge < 0)
            return -1;
        return treble ? TrackCount - 1 - fromEdge : fromEdge;
    }

    // --- Lookups ---

    public ReadOnlySpan<Hole> TrackHoles(int track) => byTrack[track];
    public ReadOnlySpan<Hole> TrackPerforations(int track) => perforationsByTrack[track];

    // Index into TrackHoles(track) of the first hole that ends after paper; holes on a track never overlap.
    public int FirstHoleEndingAfter(int track, double paper) => FirstEndingAfter(byTrack[track], paper);
    public int FirstPerforationEndingAfter(int track, double paper) => FirstEndingAfter(perforationsByTrack[track], paper);

    static int FirstEndingAfter(Hole[] list, double paper)
    {
        int lo = 0, hi = list.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (list[mid].End <= paper)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    // Whether a hole of this track is over the given paper position.
    public bool IsOpen(int track, double paper)
    {
        int i = FirstHoleEndingAfter(track, paper);
        return i < byTrack[track].Length && byTrack[track][i].Start <= paper;
    }

    public double PaperAt(double seconds) => Interpolate(mapTime, mapPaper, seconds);
    public double TimeAt(double paper) => Interpolate(mapPaper, mapTime, paper);

    static double Interpolate(double[] xs, double[] ys, double x)
    {
        int i = Array.BinarySearch(xs, x);
        if (i < 0)
            i = ~i;
        // Segment [i-1, i], clamped to the first/last segment to extrapolate.
        i = Math.Clamp(i, 1, xs.Length - 1);
        double t = (x - xs[i - 1]) / (xs[i] - xs[i - 1]);
        return ys[i - 1] + t * (ys[i] - ys[i - 1]);
    }

    // --- Building ---

    public static WelteRoll FromMidi(MidiFile file, string title, double strikeDelay, double paperSpeed = DefaultPaperSpeed)
    {
        var roll = new WelteRoll { metadata = ReadMetadata(file) };
        roll.Title = roll.metadata.TryGetValue("TITLE", out var scannedTitle) ? scannedTitle : title;
        var tempoMap = file.GetTempoMap();
        double dpi = roll.metadata.TryGetValue("LENGTH_DPI", out var dpiText) ? Number(dpiText) : 0;
        roll.IsScanned = dpi > 0;
        roll.IsRaw = roll.IsScanned && roll.metadata.TryGetValue("MIDIFILE_TYPE", out var type) && type == "hole";

        // How far apart perforations may be and still be read as one hole: SUPRA's bridge factor
        // times the track spacing, both in scan pixels.
        double bridgeGap = DefaultBridgeGap;
        if (roll.IsRaw && roll.metadata.TryGetValue("BRIDGE_FACTOR", out var factor) && roll.metadata.TryGetValue("HOLE_SEPARATION", out var separation))
            bridgeGap = Number(factor) * Number(separation) / dpi;

        double Seconds(long ticks) => TimeConverter.ConvertTo<MetricTimeSpan>(ticks, tempoMap).TotalMicroseconds / 1e6;

        // Where an event at this tick is punched on the paper.
        Func<long, double> paperOf;
        if (roll.IsScanned)
        {
            paperOf = ticks => ticks / dpi;

            // Tempo stays constant between tempo changes, so they are the breakpoints of the map.
            var ticks = new List<long> { 0 };
            ticks.AddRange(tempoMap.GetTempoChanges().Select(c => c.Time).Where(t => t > 0));
            long last = file.GetTimedEvents().Select(e => e.Time).DefaultIfEmpty(0).Max();
            ticks.Add(Math.Max(last, ticks[ticks.Count - 1] + 1));
            ticks = ticks.Distinct().OrderBy(t => t).ToList();

            roll.mapTime = ticks.Select(Seconds).ToArray();
            roll.mapPaper = ticks.Select(t => t / dpi).ToArray();
        }
        else
        {
            // The hole goes in early so the note still sounds on time after the stack's delay.
            paperOf = ticks => (Seconds(ticks) - strikeDelay) * paperSpeed;
            roll.mapTime = new[] { 0.0, 1.0 };
            roll.mapPaper = new[] { 0.0, paperSpeed };
        }

        var open = new double[TrackCount];
        var openVelocity = new int[TrackCount];
        Array.Fill(open, double.NaN);
        bool sustain = false, soft = false;

        void Close(int track, double at)
        {
            if (double.IsNaN(open[track]))
                return;
            roll.holes.Add(new Hole { Track = track, Start = open[track], End = Math.Max(at, open[track] + MinHoleLength), Velocity = openVelocity[track] });
            open[track] = double.NaN;
        }

        void Punch(Function function, bool treble, double at)
        {
            int track = TrackOf(function, treble);
            roll.holes.Add(new Hole { Track = track, Start = at, End = at + PunchLength });
        }

        foreach (var timedEvent in file.GetTimedEvents())
        {
            double at = paperOf(timedEvent.Time);

            switch (timedEvent.Event)
            {
                case NoteOnEvent noteOn when noteOn.Velocity > 0:
                {
                    int track = TrackForKey(noteOn.NoteNumber, roll.IsScanned);
                    Close(track, at); // re-strike without a note-off
                    open[track] = at;
                    openVelocity[track] = noteOn.Velocity;
                    break;
                }
                case NoteOnEvent noteOn:
                    Close(TrackForKey(noteOn.NoteNumber, roll.IsScanned), at);
                    break;
                case NoteOffEvent noteOff:
                    Close(TrackForKey(noteOff.NoteNumber, roll.IsScanned), at);
                    break;
                case ControlChangeEvent cc when cc.ControlNumber == 64 && (cc.ControlValue >= 64) != sustain:
                    sustain = !sustain;
                    Punch(sustain ? Function.SustainOn : Function.SustainOff, true, at);
                    break;
                case ControlChangeEvent cc when cc.ControlNumber == 67 && (cc.ControlValue >= 64) != soft:
                    soft = !soft;
                    Punch(soft ? Function.SoftOn : Function.SoftOff, false, at);
                    break;
            }
        }

        double end = roll.holes.Count > 0 ? roll.holes.Max(h => h.End) : 0;
        for (int track = 0; track < TrackCount; track++)
            Close(track, end);

        // Ordinary MIDI gets its loudness punched as expression holes, per half of the stack.
        if (!roll.IsScanned)
        {
            double SoundTime(double paper) => paper / paperSpeed + strikeDelay;
            double PaperOfSound(double seconds) => (seconds - strikeDelay) * paperSpeed;

            for (int half = 0; half < 2; half++)
            {
                var notes = roll.holes
                    .Where(h => IsNoteTrack(h.Track) && PneumaticModel.HalfOf(h.Track) == half)
                    .Select(h => new WelteEncoder.Note { Time = SoundTime(h.Start), Velocity = h.Velocity })
                    .OrderBy(n => n.Time)
                    .ToList();
                foreach (var punch in WelteEncoder.Encode(notes, SoundTime(end) + 1.0))
                {
                    int track = TrackOf(punch.Function, half == PneumaticModel.Treble);
                    roll.holes.Add(new Hole { Track = track, Start = PaperOfSound(punch.Start), End = PaperOfSound(punch.End) });
                }
            }
            roll.HasExpressionHoles = true;
        }
        else
            roll.HasExpressionHoles = roll.IsRaw;

        // Every roll ends with a rewind punch; the stand-in encoder adds one if the file has none.
        int rewind = TrackOf(Function.Rewind, true);
        if (!roll.holes.Any(h => h.Track == rewind))
            roll.holes.Add(new Hole { Track = rewind, Start = end + 1, End = end + 1 + PunchLength });

        roll.Finish(bridgeGap);
        return roll;
    }

    static int TrackForKey(int key, bool scanned)
    {
        // A raw SUPRA roll has its expression holes as keys 14..23 and 104..113.
        if (scanned && key >= FirstKey && key < FirstKey + TrackCount)
            return TrackOfKey(key);

        // Ordinary MIDI: move notes outside C1..G7 into range by octaves, like roll arrangers did.
        while (key < LowestNote)
            key += 12;
        while (key > HighestNote)
            key -= 12;
        return TrackOfKey(key);
    }

    // SUPRA stores its metadata as text events in the first track: "@KEY:\tvalue", with accented
    // letters as entities like "&#xE9;". Files without it give an empty dictionary.
    public static Dictionary<string, string> ReadMetadata(MidiFile file)
    {
        var result = new Dictionary<string, string>();
        var first = file.Chunks.OfType<TrackChunk>().FirstOrDefault();
        if (first == null)
            return result;

        foreach (var e in first.Events)
        {
            if (e is not BaseTextEvent text || text.Text == null)
                continue;
            var match = Regex.Match(text.Text, @"^@([A-Z0-9_]+):\s*(.*?)\s*$");
            if (!match.Success)
                continue;
            string value = Regex.Replace(match.Groups[2].Value, @"&#x([0-9A-Fa-f]+);?",
                m => char.ConvertFromUtf32(int.Parse(m.Groups[1].Value, NumberStyles.HexNumber)));
            result[match.Groups[1].Value] = value;
        }
        return result;
    }

    // Leading number of a metadata value such as "300.25ppi" or "37.7474px".
    static double Number(string value)
    {
        var match = Regex.Match(value, @"^-?[0-9.]+");
        return match.Success && double.TryParse(match.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) ? number : 0;
    }

    void Finish(double bridgeGap)
    {
        for (int track = 0; track < TrackCount; track++)
        {
            var list = holes.Where(h => h.Track == track).OrderBy(h => h.Start).ToList();
            if (IsRaw)
            {
                perforationsByTrack[track] = list.ToArray();
                byTrack[track] = Bridge(list, track, bridgeGap);
            }
            else
            {
                byTrack[track] = Separate(list);
                perforationsByTrack[track] = Perforate(byTrack[track], track);
            }
        }

        holes.Clear();
        holes.AddRange(byTrack.SelectMany(t => t).OrderBy(h => h.Start));
        Length = holes.Count > 0 ? holes.Max(h => h.End) : 0;
    }

    // Raw rolls: join a chain of perforations into the one hole the pneumatics read. A note's chain
    // is marked by the attack velocity; expression and pedal chains go by the bridge gap.
    static Hole[] Bridge(List<Hole> perforations, int track, double bridgeGap)
    {
        var result = new List<Hole>();
        foreach (var perforation in perforations)
        {
            int last = result.Count - 1;
            bool continues = last >= 0 && (IsNoteTrack(track)
                ? perforation.Velocity < RawAttackVelocity
                : perforation.Start - result[last].End < bridgeGap);

            if (continues)
            {
                var hole = result[last];
                hole.End = Math.Max(hole.End, perforation.End);
                result[last] = hole;
            }
            else
                result.Add(new Hole { Track = track, Start = perforation.Start, End = perforation.End });
        }
        return result.ToArray();
    }

    // Other rolls: notes that run into each other (e.g. two keys folded onto one track) get a bridge
    // of paper between them; if there is no room for one, they become one long hole.
    static Hole[] Separate(List<Hole> sorted)
    {
        var list = new List<Hole>();
        foreach (var hole in sorted)
        {
            int last = list.Count - 1;
            if (last >= 0 && list[last].End > hole.Start - MinBridge)
            {
                var previous = list[last];
                if (hole.Start - MinBridge >= previous.Start + MinHoleLength)
                    previous.End = hole.Start - MinBridge;
                else
                {
                    previous.End = Math.Max(previous.End, hole.End);
                    list[last] = previous;
                    continue;
                }
                list[last] = previous;
            }
            list.Add(hole);
        }
        return list.ToArray();
    }

    // Other rolls: punch each note as a Welte chain, a longer first perforation and then short ones,
    // the last one running to the end of the hole. Short holes and punches stay one perforation.
    static Hole[] Perforate(Hole[] holes, int track)
    {
        if (!IsNoteTrack(track))
            return holes;

        var result = new List<Hole>();
        foreach (var hole in holes)
        {
            if (hole.End - hole.Start <= FirstPunch + ChainPitch)
            {
                result.Add(hole);
                continue;
            }

            result.Add(new Hole { Track = track, Start = hole.Start, End = hole.Start + FirstPunch, Velocity = hole.Velocity });
            double start = hole.Start + FirstPunch + (ChainPitch - ChainPunch);
            while (start + ChainPitch < hole.End)
            {
                result.Add(new Hole { Track = track, Start = start, End = start + ChainPunch, Velocity = hole.Velocity });
                start += ChainPitch;
            }
            result.Add(new Hole { Track = track, Start = start, End = hole.End, Velocity = hole.Velocity });
        }
        return result.ToArray();
    }
}
