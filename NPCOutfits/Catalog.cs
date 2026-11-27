using System;
using System.Collections.Generic;
using System.Linq;
using Il2CppScheduleOne.Avatar;
using Il2CppScheduleOne.Clothing;
using Il2CppScheduleOne.Core.Avatar;
using UnityEngine;

namespace NPCOutfits
{
    /// <summary>What can be worn, grouped the way the game groups it (clothing slots), plus hair/face options.</summary>
    public static class Catalog
    {
        public class Option { public string Id; public string Name; }

        public static readonly EClothingSlot[] Slots =
        {
            EClothingSlot.Head, EClothingSlot.Eyes, EClothingSlot.Neck, EClothingSlot.Top, EClothingSlot.Outerwear,
            EClothingSlot.Hands, EClothingSlot.Wrist, EClothingSlot.Waist, EClothingSlot.Bottom, EClothingSlot.Feet,
        };

        public static Dictionary<EClothingSlot, List<Option>> BySlot = new();
        public static Dictionary<string, EClothingSlot> SlotOf = new(StringComparer.OrdinalIgnoreCase);
        public static List<Option> OtherWorn = new();   // worn objects that aren't sold as clothing (NPC-only gear)
        public static List<Option> Hair = new();
        public static List<Option> Faces = new();
        public static HashSet<string> HairIds = new(StringComparer.OrdinalIgnoreCase);
        public static HashSet<string> FaceIds = new(StringComparer.OrdinalIgnoreCase);
        public static Dictionary<string, string> NameOf = new(StringComparer.OrdinalIgnoreCase);
        public static List<(string label, Color color)> ClothingColors = new();

        public static bool Built { get; private set; }

        public static void Build()
        {
            if (Built) return;
            try
            {
                foreach (var s in Slots) BySlot[s] = new List<Option>();

                foreach (var def in Resources.FindObjectsOfTypeAll<ClothingDefinition>())
                {
                    var ao = def?.ClothingAvatarObject;
                    if (ao == null || string.IsNullOrEmpty(ao.Id) || SlotOf.ContainsKey(ao.Id)) continue;
                    var name = string.IsNullOrEmpty(def.Name) ? ao.Name : def.Name;
                    SlotOf[ao.Id] = def.Slot;
                    NameOf[ao.Id] = name;
                    if (!BySlot.TryGetValue(def.Slot, out var list)) BySlot[def.Slot] = list = new List<Option>();
                    list.Add(new Option { Id = ao.Id, Name = name });
                }

                var all = AvatarObjectLibrary.GetAllAvatarObjects();
                if (all == null || all.Count == 0) { AvatarObjectLibrary.Initialize(); all = AvatarObjectLibrary.GetAllAvatarObjects(); }
                for (int i = 0; all != null && i < all.Count; i++)
                {
                    var o = all[i];
                    if (o == null || string.IsNullOrEmpty(o.Id)) continue;
                    if (!NameOf.ContainsKey(o.Id)) NameOf[o.Id] = string.IsNullOrEmpty(o.Name) ? o.Id : o.Name;
                    if (o.TryCast<HairAvatarObject>() != null) { Hair.Add(new Option { Id = o.Id, Name = NameOf[o.Id] }); HairIds.Add(o.Id); }
                    else if (o.TryCast<FaceAvatarObject>() != null) { Faces.Add(new Option { Id = o.Id, Name = NameOf[o.Id] }); FaceIds.Add(o.Id); }
                    else if (o.PrimaryType == AvatarObject.EType.Worn && !SlotOf.ContainsKey(o.Id))
                        OtherWorn.Add(new Option { Id = o.Id, Name = NameOf[o.Id] });
                }

                // Worn items that aren't sold in shops (NPC-only variants like "Tucked T-Shirt") have no slot in the
                // game's data. Guess it from the name so they replace properly and show up in the slot pickers.
                int guessed = 0;
                foreach (var o in OtherWorn.ToList())
                {
                    var slot = GuessSlot(o.Id + " " + o.Name);
                    if (slot == null) continue;
                    SlotOf[o.Id] = slot.Value;
                    BySlot[slot.Value].Add(new Option { Id = o.Id, Name = o.Name + " (NPC)" });
                    OtherWorn.Remove(o);
                    guessed++;
                }
                if (guessed > 0) Mod.Log.Msg($"Catalog: assigned slots to {guessed} NPC-only items by name; {OtherWorn.Count} left as 'other'");

                foreach (var list in BySlot.Values) list.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
                OtherWorn.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
                Hair.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
                Faces.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

                foreach (EClothingColor c in Enum.GetValues(typeof(EClothingColor)))
                {
                    try { ClothingColors.Add((ClothingColorExtensions.GetLabel(c), ClothingColorExtensions.GetActualColor(c))); }
                    catch { }
                }

                Built = true;
                Mod.Log.Msg($"Catalog: {SlotOf.Count} clothing items in {BySlot.Count(kv => kv.Value.Count > 0)} slots, " +
                            $"{OtherWorn.Count} other worn items, {Hair.Count} hairstyles, {Faces.Count} faces, {ClothingColors.Count} colours");
            }
            catch (Exception e)
            {
                Mod.Log.Error($"Could not build clothing catalog: {e}");
            }
        }

        // Order matters: more specific garment words first (e.g. "jacket" before "shirt" so a shirt-jacket is outerwear).
        static readonly (EClothingSlot slot, string[] words)[] SlotWords =
        {
            (EClothingSlot.Feet, new[] { "shoe", "boot", "sneaker", "flats", "sandal", "heel", "loafer", "slipper", "trainer" }),
            (EClothingSlot.Outerwear, new[] { "jacket", "coat", "hoodie", "blazer", "cardigan", "vest", "parka", "windbreaker", "poncho", "apron" }),
            (EClothingSlot.Top, new[] { "shirt", "tshirt", "t-shirt", "tee", "top", "blouse", "polo", "tank", "sweater", "jumper", "singlet", "bra", "jersey", "dress" }),
            (EClothingSlot.Bottom, new[] { "pants", "jeans", "shorts", "jorts", "skirt", "trousers", "slacks", "cargo", "leggings", "overalls", "joggers" }),
            (EClothingSlot.Head, new[] { "hat", "cap", "beanie", "helmet", "beret", "bandana", "hood", "visor", "crown", "fedora", "bucket", "saucepan" }),
            (EClothingSlot.Eyes, new[] { "glasses", "goggles", "shades", "sunnies", "eyepatch", "monocle" }),
            (EClothingSlot.Hands, new[] { "glove", "mitt" }),
            (EClothingSlot.Wrist, new[] { "watch", "bracelet", "wristband", "bangle", "cuff", "polex" }),
            (EClothingSlot.Waist, new[] { "belt" }),
            (EClothingSlot.Neck, new[] { "necklace", "chain", "scarf", "tie", "bowtie", "collar", "pendant", "lanyard" }),
        };

        static EClothingSlot? GuessSlot(string text)
        {
            text = text.ToLowerInvariant();
            if (text.Contains("underwear")) return null; // full underwear sets cover more than one slot
            foreach (var (slot, words) in SlotWords)
                foreach (var w in words)
                    if (text.Contains(w)) return slot;
            return null;
        }

        public static string Name(string id) => id != null && NameOf.TryGetValue(id, out var n) ? n : id;

        public static readonly (string label, Color color)[] SkinTones =
        {
            ("Porcelain", new Color32(0xF6, 0xD8, 0xC2, 255)), ("Fair", new Color32(0xFA, 0xCA, 0xA4, 255)),
            ("Light", new Color32(0xE8, 0xB8, 0x92, 255)), ("Beige", new Color32(0xD8, 0xB9, 0x9D, 255)),
            ("Tan", new Color32(0xC6, 0x8E, 0x6A, 255)), ("Olive", new Color32(0xB0, 0x86, 0x5E, 255)),
            ("Brown", new Color32(0x8D, 0x5A, 0x3C, 255)), ("Deep", new Color32(0x6A, 0x40, 0x2A, 255)),
            ("Ebony", new Color32(0x45, 0x2A, 0x1C, 255)),
        };

        public static readonly (string label, Color color)[] HairColors =
        {
            ("Black", new Color32(0x1A, 0x16, 0x14, 255)), ("Dark brown", new Color32(0x3B, 0x26, 0x1A, 255)),
            ("Brown", new Color32(0x6A, 0x45, 0x2C, 255)), ("Auburn", new Color32(0x8E, 0x3B, 0x1F, 255)),
            ("Ginger", new Color32(0xC0, 0x5A, 0x24, 255)), ("Blonde", new Color32(0xE0, 0xAC, 0x17, 255)),
            ("Platinum", new Color32(0xE8, 0xDF, 0xC8, 255)), ("Grey", new Color32(0x9A, 0x9A, 0x9A, 255)),
            ("White", new Color32(0xF2, 0xF2, 0xF2, 255)), ("Purple", new Color32(0x47, 0x25, 0x62, 255)),
            ("Blue", new Color32(0x2A, 0x4F, 0xA0, 255)), ("Pink", new Color32(0xE0, 0x6A, 0xA8, 255)),
            ("Green", new Color32(0x3A, 0x8A, 0x4A, 255)), ("Red", new Color32(0xB0, 0x20, 0x20, 255)),
        };
    }
}
