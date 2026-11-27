using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace NPCOutfits
{
    /// <summary>One worn item: an avatar object id plus optional colour overrides (property id -> "#RRGGBB").</summary>
    public class ItemSpec
    {
        public string Id { get; set; }
        public Dictionary<string, string> Colors { get; set; }
    }

    /// <summary>
    /// Outfit rules for one NPC.
    /// Items  : if set, replaces the NPC's whole outfit.
    /// Remove : item ids to take off (applied after Items).
    /// Add    : items to put on (replaces an item with the same id).
    /// </summary>
    public class NpcOutfit
    {
        /// <summary>Save files only: true = use the game's stock look for this NPC, ignoring the global file.</summary>
        public bool? Stock { get; set; }
        public List<ItemSpec> Items { get; set; }
        public List<string> Remove { get; set; }
        public List<ItemSpec> Add { get; set; }

        /// <summary>Overrides for the NPC's base (naked) body. Anything left out keeps the game's value.</summary>
        public BodySpec Body { get; set; }
    }

    /// <summary>
    /// The NPC's base look, before clothes and before drug effects.
    /// Gender and Weight are 0..1 body-shape blends; Height is a scale (about 1.0 is normal).
    /// Remove / Add work on "natural" avatar objects: hair, face, facial hair, etc. (see [Natural] in the dump).
    /// </summary>
    public class BodySpec
    {
        public float? Height { get; set; }
        public float? Gender { get; set; }
        public float? Weight { get; set; }
        public string SkinColor { get; set; }
        public string HairColor { get; set; }

        /// <summary>Extra shape sliders added by the mod. 0 = game shape, 1 = full, up to 3; negative shrinks.</summary>
        public float? Breasts { get; set; }
        /// <summary>Breast shape: 0 = narrower/pointed, 1 = wide round dome, up to 2 = even flatter-topped and fuller.</summary>
        public float? BreastWidth { get; set; }
        public float? Hips { get; set; }
        public float? Glutes { get; set; }
        /// <summary>All-over muscle mass: shoulders, pecs, arms, back, quads, calves. 0 = none, up to 1.5.</summary>
        public float? Muscles { get; set; }

        public List<string> Remove { get; set; }
        public List<ItemSpec> Add { get; set; }
        /// <summary>Written by the dump for reference: the natural objects the NPC has now.</summary>
        public List<ItemSpec> Objects { get; set; }
    }

    public class OutfitConfig
    {
        public bool Enabled { get; set; } = true;

        /// <summary>Save files only: the game save folder this file belongs to (for reference).</summary>
        public string SaveFolder { get; set; }

        /// <summary>Keyed by NPC ID (see the dump file). "*" applies to every NPC without its own entry.</summary>
        public Dictionary<string, NpcOutfit> NPCs { get; set; } = new();

        public static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        };

        public NpcOutfit Find(string npcId)
        {
            if (!Enabled || NPCs == null || string.IsNullOrEmpty(npcId)) return null;
            if (NPCs.TryGetValue(npcId, out var o)) return o;
            return NPCs.TryGetValue("*", out var all) ? all : null;
        }

        public static OutfitConfig Load(string path)
        {
            if (!File.Exists(path))
            {
                File.WriteAllText(path, ExampleJson);
            }
            var cfg = JsonSerializer.Deserialize<OutfitConfig>(File.ReadAllText(path), JsonOptions) ?? new OutfitConfig();
            // Rebuild the dictionary so NPC ids match case-insensitively.
            cfg.NPCs = new Dictionary<string, NpcOutfit>(cfg.NPCs ?? new(), StringComparer.OrdinalIgnoreCase);
            return cfg;
        }

        const string ExampleJson = @"{
  // NPC Outfits config. Press F8 in game to write NPCOutfits_dump.txt (all clothing ids + every NPC's current outfit).
  // Press F9 in game to reload this file and re-dress every NPC.
  ""Enabled"": true,
  ""NPCs"": {
    // ""example_npc_id"": {
    //   ""Remove"": [ ""some_hat_id"" ],
    //   ""Add"": [ { ""Id"": ""some_shirt_id"", ""Colors"": { ""some_color_property"": ""#FF0000"" } } ]
    // }
  }
}
";
    }
}
