using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Melanchall.DryWetMidi.Core;
using UnityEngine;

// Every MIDI file in StreamingAssets/Midi/Rolls goes into the closet by itself, no RollData asset
// needed: title, composer and performer come from the SUPRA metadata in the file ("Liszt, Franz
// (1811-1886)" becomes "Franz Liszt"), or from the file name for other MIDI. Sorted by composer,
// then title.
public static class RollLibrary
{
    public const string Folder = "Midi/Rolls"; // relative to StreamingAssets

    static string FullFolder => Path.Combine(Application.streamingAssetsPath, Folder);

    public static List<RollData> LoadAll()
    {
        var found = new List<(RollData data, string sortKey)>();
        if (!Directory.Exists(FullFolder))
            return new List<RollData>();

        foreach (var path in Directory.GetFiles(FullFolder, "*.mid"))
        {
            try
            {
                var metadata = WelteRoll.ReadMetadata(MidiFile.Read(path));
                string Get(string key) => metadata.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

                var data = ScriptableObject.CreateInstance<RollData>();
                data.name = Path.GetFileNameWithoutExtension(path);
                data.MidiPath = $"{Folder}/{Path.GetFileName(path)}";
                data.PieceTitle = Get("TITLE")?.Replace(" : ", ": ") ?? data.name;
                data.ComposerName = PersonName(Get("COMPOSER")) ?? "Onbekend";
                data.PerformerName = PersonName(Get("PERFORMER")) ?? "Onbekend";
                found.Add((data, $"{Get("COMPOSER") ?? "~"}|{data.PieceTitle}"));
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Could not read roll '{path}': {e.Message}");
            }
        }

        return found.OrderBy(f => f.sortKey, StringComparer.OrdinalIgnoreCase).Select(f => f.data).ToList();
    }

    // Library catalogue form "Surname, Given names (dates)" to "Given names Surname".
    static string PersonName(string catalogue)
    {
        if (catalogue == null)
            return null;
        string name = Regex.Replace(catalogue, @"\s*\([^)]*\)\s*$", "").Trim();
        int comma = name.IndexOf(',');
        return comma < 0 ? name : $"{name.Substring(comma + 1).Trim()} {name.Substring(0, comma).Trim()}";
    }
}
