using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Il2CppScheduleOne.Avatar;
using Il2CppScheduleOne.Core.Avatar;
using Il2CppScheduleOne.Core.Avatar.Properties;
using Il2CppScheduleOne.NPCs;
using MelonLoader;
using UnityEngine;
using Il2CppList = Il2CppSystem.Collections.Generic.List<Il2CppScheduleOne.Core.Avatar.SerializedAvatarObject>;

namespace NPCOutfits
{
    /// <summary>
    /// Every NPC (and the player) is dressed through AvatarAppearance.ApplyOutfit.
    /// We intercept it, look up the owning NPC's ID in the config, and apply a modified outfit instead.
    /// </summary>
    public static class OutfitPatches
    {
        // Set while we call ApplyOutfit ourselves, so our own call passes through untouched.
        static bool _applying;

        // The outfit the game originally asked for, per AvatarAppearance, so F9 can re-dress from the original.
        static readonly Dictionary<IntPtr, List<ItemSpec>> _baseOutfits = new();

        [HarmonyPatch(typeof(AvatarAppearance), nameof(AvatarAppearance.ApplyOutfit), new[] { typeof(Outfit) })]
        static class ApplyOutfit_Outfit
        {
            static bool Prefix(AvatarAppearance __instance, Outfit __0)
            {
                if (_applying || __0 == null) return true;
                return Intercept(__instance, FromArray(__0.AvatarObjects));
            }

            // New clothing meshes were just spawned: give them the body shapes too.
            static void Postfix(AvatarAppearance __instance) => AfterDressing(__instance);
        }

        [HarmonyPatch(typeof(AvatarAppearance), nameof(AvatarAppearance.ApplyOutfit), new[] { typeof(Il2CppList) })]
        static class ApplyOutfit_List
        {
            static bool Prefix(AvatarAppearance __instance, Il2CppList __0)
            {
                if (_applying || __0 == null) return true;
                return Intercept(__instance, FromList(__0));
            }

            static void Postfix(AvatarAppearance __instance) => AfterDressing(__instance);
        }

        // ---------------- base body (naked appearance) ----------------

        static bool _applyingNaked;
        static readonly Dictionary<IntPtr, NakedAppearance> _baseNaked = new();

        // The game sets an NPC's base look (body shape, skin, hair, face) through this. Drug effects change
        // the look on top of it and, when they wear off, fall back to what was applied here, so overriding
        // this call changes the NPC's "default" body.
        [HarmonyPatch(typeof(AvatarAppearance), nameof(AvatarAppearance.ApplyNakedAppearance), new[] { typeof(NakedAppearance) })]
        static class ApplyNakedAppearance_Patch
        {
            static bool Prefix(AvatarAppearance __instance, NakedAppearance __0)
            {
                if (_applyingNaked || __0 == null) return true;
                try
                {
                    var npc = __instance.GetComponentInParent<NPC>();
                    if (npc == null) return true;

                    _baseNaked[__instance.Pointer] = __0.Clone();

                    var body = ConfigStore.Find(SafeId(npc))?.Body;
                    if (body == null) return true;

                    Mod.Trace($"body override for {SafeId(npc)}");
                    ApplyNakedDirect(__instance, BuildNaked(__0, body));
                    return false;
                }
                catch (Exception e)
                {
                    Mod.Log.Error($"Body override failed, using the game's body: {e}");
                    return true;
                }
            }

            static void Postfix(AvatarAppearance __instance) => AfterDressing(__instance);
        }

        static void ApplyNakedDirect(AvatarAppearance appearance, NakedAppearance naked)
        {
            _applyingNaked = true;
            try { appearance.ApplyNakedAppearance(naked); }
            finally { _applyingNaked = false; }
        }

        public static NakedAppearance BuildNaked(NakedAppearance source, BodySpec body)
        {
            var n = source.Clone();
            if (body.Height.HasValue) n.Height = body.Height.Value;
            if (body.Gender.HasValue) n.Gender = Mathf.Clamp01(body.Gender.Value);
            if (body.Weight.HasValue) n.Weight = Mathf.Clamp01(body.Weight.Value);
            if (!string.IsNullOrEmpty(body.SkinColor)) n.SkinColor = ParseHex(body.SkinColor);
            if (!string.IsNullOrEmpty(body.HairColor)) n.HairColor = ParseHex(body.HairColor);

            if (body.Remove != null || body.Add != null)
            {
                var objs = BuildOutfit(FromArray(n.AvatarObjects), new NpcOutfit { Remove = body.Remove, Add = body.Add });
                n.AvatarObjects = ToIl2CppArray(objs);
            }
            return n;
        }

        public static BodySpec CurrentBody(AvatarAppearance appearance)
        {
            var n = appearance.AppliedNakedAppearance;
            if (n == null) return null;
            return new BodySpec
            {
                Height = n.Height,
                Gender = n.Gender,
                Weight = n.Weight,
                SkinColor = ToHex(n.SkinColor),
                HairColor = ToHex(n.HairColor),
                Objects = FromArray(n.AvatarObjects),
            };
        }

        // NPC bodies can exist before they're given an identity (NPCData). Once the game assigns one,
        // re-dress the NPC in case it was dressed before we could tell who it was.
        [HarmonyPatch(typeof(NPC), nameof(NPC.InitializeNPC))]
        static class NPC_InitializeNPC
        {
            static void Postfix(NPC __instance)
            {
                try
                {
                    if (ConfigStore.Find(SafeId(__instance)) != null) Redress(__instance);
                }
                catch (Exception e)
                {
                    Mod.Log.Warning($"Could not dress NPC after init: {e.Message}");
                }
            }
        }

        /// <summary>The NPC's ID, or null if the game hasn't assigned it an identity yet.</summary>
        public static string SafeId(NPC npc)
        {
            try { return npc != null && npc.HasNPCData ? npc.ID : null; }
            catch { return null; }
        }

        /// <returns>true to let the game's original call run, false if we applied our own outfit.</returns>
        static bool Intercept(AvatarAppearance appearance, List<ItemSpec> requested)
        {
            try
            {
                var npc = appearance.GetComponentInParent<NPC>();
                if (npc == null) return true; // the player, mugshots, etc.

                _baseOutfits[appearance.Pointer] = requested;

                var id = SafeId(npc);
                var rule = ConfigStore.Find(id);
                if (rule == null) return true;

                Mod.Trace($"outfit override for {id}");
                ApplyDirect(appearance, BuildOutfit(requested, rule));
                if (Mod.VerboseLogging) Mod.Log.Msg($"Re-dressed {id}");
                return false;
            }
            catch (Exception e)
            {
                Mod.Log.Error($"Outfit override failed, using the game's outfit: {e}");
                return true;
            }
        }

        static void ApplyDirect(AvatarAppearance appearance, List<ItemSpec> items)
        {
            _applying = true;
            try { appearance.ApplyOutfit(ToIl2CppList(items)); }
            finally { _applying = false; }
        }

        public static List<ItemSpec> BuildOutfit(List<ItemSpec> baseItems, NpcOutfit rule)
        {
            var result = (rule.Items ?? baseItems).Select(Clone).ToList();
            if (rule.Remove != null)
                result.RemoveAll(i => rule.Remove.Contains(i.Id, StringComparer.OrdinalIgnoreCase));
            if (rule.Add != null)
            {
                foreach (var add in rule.Add)
                {
                    result.RemoveAll(i => string.Equals(i.Id, add.Id, StringComparison.OrdinalIgnoreCase));
                    result.Add(Clone(add));
                }
            }
            return result;
        }

        /// <summary>Re-dress every NPC in the scene from their original outfit using the current config (F9).</summary>
        public static int ReapplyAll()
        {
            Mod.Trace("re-dressing all NPCs");
            int count = 0;
            foreach (var npc in UnityEngine.Object.FindObjectsOfType<NPC>())
            {
                try
                {
                    if (SafeId(npc) != null && Redress(npc)) count++;
                }
                catch (Exception e)
                {
                    Mod.Log.Warning($"Could not re-dress {SafeId(npc)}: {e.Message}");
                }
            }
            return count;
        }

        /// <summary>Dress one NPC from its original outfit plus its config rule (if any).</summary>
        public static bool Redress(NPC npc)
        {
            if (npc?.Avatar?.Appearance == null) return false;
            RedressBody(npc);
            RedressOutfit(npc);
            return true;
        }

        /// <summary>The game's original body for this NPC (captured the first time it's dressed).</summary>
        public static NakedAppearance BaseNaked(AvatarAppearance appearance)
        {
            if (!_baseNaked.TryGetValue(appearance.Pointer, out var baseNaked))
            {
                baseNaked = appearance.AppliedNakedAppearance?.Clone();
                if (baseNaked != null) _baseNaked[appearance.Pointer] = baseNaked;
            }
            return baseNaked;
        }

        /// <summary>The outfit the game originally gave this NPC.</summary>
        public static List<ItemSpec> BaseOutfit(AvatarAppearance appearance)
        {
            if (!_baseOutfits.TryGetValue(appearance.Pointer, out var baseItems))
            {
                baseItems = CurrentOutfit(appearance);
                _baseOutfits[appearance.Pointer] = baseItems;
            }
            return baseItems;
        }

        /// <summary>Re-apply the body (shape, skin, hair, face) from the original plus the current rule.</summary>
        public static void RedressBody(NPC npc)
        {
            var appearance = npc.Avatar?.Appearance;
            if (appearance == null) return;
            var rule = ConfigStore.Find(SafeId(npc));
            var baseNaked = BaseNaked(appearance);
            if (baseNaked != null)
                ApplyNakedDirect(appearance, rule?.Body == null ? baseNaked.Clone() : BuildNaked(baseNaked, rule.Body));
            AfterDressing(appearance);
        }

        /// <summary>Re-apply clothing from the original outfit plus the current rule.</summary>
        public static void RedressOutfit(NPC npc)
        {
            var appearance = npc.Avatar?.Appearance;
            if (appearance == null) return;
            var rule = ConfigStore.Find(SafeId(npc));
            var baseItems = BaseOutfit(appearance);
            ApplyDirect(appearance, rule == null ? baseItems : BuildOutfit(baseItems, rule));
            AfterDressing(appearance);
        }

        /// <summary>
        /// After any change to body or clothes: apply body shapes, and re-check which hats hide hair. The game only
        /// does that check at certain points, so a hairstyle changed after a hat went on poked through the hat.
        /// </summary>
        public static void AfterDressing(AvatarAppearance appearance)
        {
            BodyMorphs.Apply(appearance);
            try { appearance.RefreshHairBlocked(); } catch (Exception e) { Mod.Log.Warning($"Hair/hat refresh failed: {e.Message}"); }
        }

        /// <summary>A body description from a naked appearance (used for the editor's stock values).</summary>
        public static BodySpec BodyOf(NakedAppearance n) => n == null ? null : new BodySpec
        {
            Height = n.Height, Gender = n.Gender, Weight = n.Weight,
            SkinColor = ToHex(n.SkinColor), HairColor = ToHex(n.HairColor),
        };

        public static List<ItemSpec> CurrentOutfit(AvatarAppearance appearance)
        {
            var list = new List<ItemSpec>();
            var worn = appearance._wornObjects;
            if (worn == null) return list;
            for (int i = 0; i < worn.Count; i++)
            {
                var obj = worn[i];
                if (obj != null) list.Add(FromSerialized(obj.Serialize()));
            }
            return list;
        }

        // ---------- conversions between the game's types and our config types ----------

        static ItemSpec Clone(ItemSpec s) => new()
        {
            Id = s.Id,
            Colors = s.Colors == null ? null : new Dictionary<string, string>(s.Colors),
        };

        public static List<ItemSpec> FromArray(Il2CppReferenceArray<SerializedAvatarObject> arr)
        {
            var list = new List<ItemSpec>();
            if (arr == null) return list;
            foreach (var o in arr) if (o != null && !o.IsNull()) list.Add(FromSerialized(o));
            return list;
        }

        static List<ItemSpec> FromList(Il2CppList src)
        {
            var list = new List<ItemSpec>();
            for (int i = 0; i < src.Count; i++)
            {
                var o = src[i];
                if (o != null && !o.IsNull()) list.Add(FromSerialized(o));
            }
            return list;
        }

        public static ItemSpec FromSerialized(SerializedAvatarObject o)
        {
            var spec = new ItemSpec { Id = o.Id };
            if (o.Colors != null && o.Colors.Length > 0)
            {
                spec.Colors = new Dictionary<string, string>();
                foreach (var c in o.Colors)
                    if (c != null) spec.Colors[c.PropertyId] = ToHex(c.Value);
            }
            return spec;
        }

        static SerializedAvatarObject ToSerialized(ItemSpec item)
        {
            var colors = (item.Colors ?? new Dictionary<string, string>())
                .Select(kv => new SerializedColorProperty(kv.Key, ParseHex(kv.Value)))
                .ToArray();
            return new SerializedAvatarObject(item.Id, new Il2CppReferenceArray<SerializedColorProperty>(colors));
        }

        public static Il2CppList ToIl2CppList(List<ItemSpec> items)
        {
            var list = new Il2CppList();
            foreach (var item in items)
                if (!string.IsNullOrEmpty(item.Id)) list.Add(ToSerialized(item));
            return list;
        }

        static Il2CppReferenceArray<SerializedAvatarObject> ToIl2CppArray(List<ItemSpec> items) =>
            new(items.Where(i => !string.IsNullOrEmpty(i.Id)).Select(ToSerialized).ToArray());

        public static string ToHex(Color c)
        {
            int r = Mathf.Clamp(Mathf.RoundToInt(c.r * 255), 0, 255);
            int g = Mathf.Clamp(Mathf.RoundToInt(c.g * 255), 0, 255);
            int b = Mathf.Clamp(Mathf.RoundToInt(c.b * 255), 0, 255);
            int a = Mathf.Clamp(Mathf.RoundToInt(c.a * 255), 0, 255);
            return a == 255 ? $"#{r:X2}{g:X2}{b:X2}" : $"#{r:X2}{g:X2}{b:X2}{a:X2}";
        }

        public static Color ParseHex(string hex)
        {
            hex = (hex ?? "").Trim().TrimStart('#');
            byte P(int i) => byte.Parse(hex.Substring(i, 2), NumberStyles.HexNumber);
            if (hex.Length != 6 && hex.Length != 8)
            {
                Mod.Log.Warning($"Bad colour '{hex}', expected #RRGGBB or #RRGGBBAA. Using white.");
                return Color.white;
            }
            return new Color32(P(0), P(2), P(4), hex.Length == 8 ? P(6) : (byte)255);
        }
    }
}
