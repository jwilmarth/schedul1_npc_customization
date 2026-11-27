using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using MelonLoader.Utils;

namespace NPCOutfits
{
    /// <summary>
    /// Two layers of NPC rules:
    ///  - Global: UserData\NPCOutfits.json (hand-edited, applies to every save)
    ///  - Save:   UserData\NPCOutfits\Saves\&lt;save&gt;.json (written by the in-game editor, one file per save)
    /// A save entry replaces the global entry for that NPC. A save entry with "Stock": true means
    /// "game default", ignoring the global file too.
    /// </summary>
    public static class ConfigStore
    {
        public static OutfitConfig Global = new();
        public static OutfitConfig Save;      // null when no save is loaded
        public static string SaveFolder;      // the game's folder for the loaded save
        public static string SaveFile;        // our file for it

        static float _saveAt = -1f;

        public static NpcOutfit Find(string npcId)
        {
            if (string.IsNullOrEmpty(npcId)) return null;
            if (Save != null && Save.NPCs.TryGetValue(npcId, out var s))
                return s.Stock == true ? null : s;
            return Global.Find(npcId);
        }

        /// <summary>Which layer currently decides this NPC's look (for the editor's status line).</summary>
        public static string Source(string npcId)
        {
            if (Save != null && Save.NPCs.TryGetValue(npcId, out var s)) return s.Stock == true ? "save (stock)" : "save";
            if (Global.Find(npcId) != null) return Global.NPCs.ContainsKey(npcId) ? "global file" : "global file (*)";
            return "stock";
        }

        static string SavesDir => Path.Combine(MelonEnvironment.UserDataDirectory, "NPCOutfits", "Saves");

        static string KeyFor(string folder)
        {
            // e.g. ...\Saves\76561198000000000\SaveGame_2  ->  76561198000000000_SaveGame_2
            var full = Path.GetFullPath(folder).TrimEnd('\\', '/');
            var name = Path.GetFileName(full);
            var parent = Path.GetFileName(Path.GetDirectoryName(full) ?? "");
            var key = string.IsNullOrEmpty(parent) ? name : parent + "_" + name;
            foreach (var c in Path.GetInvalidFileNameChars()) key = key.Replace(c, '_');
            return key;
        }

        /// <summary>Called every frame with the game's loaded save folder (or null). Returns true if the save changed.</summary>
        public static bool TrackSave(string folder)
        {
            if (string.IsNullOrEmpty(folder)) folder = null;
            if (string.Equals(folder, SaveFolder, StringComparison.OrdinalIgnoreCase)) return false;

            FlushNow(); // write pending edits for the previous save
            SaveFolder = folder;
            if (folder == null) { Save = null; SaveFile = null; return true; }

            SaveFile = Path.Combine(SavesDir, KeyFor(folder) + ".json");
            try
            {
                Save = File.Exists(SaveFile)
                    ? JsonSerializer.Deserialize<OutfitConfig>(File.ReadAllText(SaveFile), OutfitConfig.JsonOptions) ?? new OutfitConfig()
                    : new OutfitConfig();
            }
            catch (Exception e)
            {
                Mod.Log.Error($"Could not read {SaveFile}: {e.Message}. Starting this save with no editor changes (file left untouched).");
                Save = new OutfitConfig();
                SaveFile = null; // don't overwrite a file we couldn't read
            }
            Save.NPCs = new Dictionary<string, NpcOutfit>(Save.NPCs ?? new(), StringComparer.OrdinalIgnoreCase);
            Save.SaveFolder = folder;
            Mod.Log.Msg($"Save loaded: {folder} -> {(SaveFile ?? "(not saving)")} ({Save.NPCs.Count} NPC edit(s))");
            return true;
        }

        public static void Set(string npcId, NpcOutfit entry)
        {
            if (Save == null) return;
            Save.NPCs[npcId] = entry;
            MarkDirty();
        }

        public static void Remove(string npcId)
        {
            if (Save == null) return;
            if (Save.NPCs.Remove(npcId)) MarkDirty();
        }

        public static void MarkDirty() => _saveAt = UnityEngine.Time.unscaledTime + 1f;

        /// <summary>Call every frame: writes the save file a second after the last change.</summary>
        public static void Tick()
        {
            if (_saveAt >= 0 && UnityEngine.Time.unscaledTime >= _saveAt) FlushNow();
        }

        public static void FlushNow()
        {
            if (_saveAt < 0) return;
            _saveAt = -1f;
            if (Save == null || SaveFile == null) return;
            try
            {
                Directory.CreateDirectory(SavesDir);
                var tmp = SaveFile + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(Save, OutfitConfig.JsonOptions));
                File.Move(tmp, SaveFile, true);
            }
            catch (Exception e)
            {
                Mod.Log.Error($"Could not write {SaveFile}: {e.Message}");
            }
        }
    }
}
