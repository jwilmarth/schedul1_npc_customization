using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Il2CppScheduleOne.Clothing;
using Il2CppScheduleOne.DevUtilities;
using Il2CppScheduleOne.NPCs;
using Il2CppScheduleOne.PlayerScripts;
using UnityEngine;

namespace NPCOutfits
{
    /// <summary>
    /// In-game NPC appearance editor (IMGUI). Opened with F10 or the phone's "NPC Style" app.
    /// Every change is applied to the real NPC immediately and saved to the current save's file.
    /// </summary>
    public static partial class Editor
    {
        public static bool IsOpen { get; private set; }

        // ---- state ----
        static NPC _npc;
        static string _npcId;
        static List<(NPC npc, string id, string name)> _npcs = new();
        static float _npcListRefreshAt;
        static string _search = "";
        static Vector2 _npcScroll, _rightScroll, _pickScroll;
        static int _tab; // 0 = clothing, 1 = body
        static float _openAt = -1f;
        static float _bodyApplyAt = -1f;

        // picker (replaces the right-hand panel while choosing)
        enum PickKind { None, SlotItem, OtherItem, ItemColor, Hair, Face, SkinColor, HairColor }
        static PickKind _pick;
        static EClothingSlot _pickSlot;
        static string _pickItemId;   // item whose colour is being picked
        static string _pickSearch = "";

        static Rect _window;
        static GUI.WindowFunction _windowFunc;
        const int WindowId = 0x4E504346;

        // ---------------------------------------------------------------- open / close

        public static void Open()
        {
            if (IsOpen) return;
            if (ConfigStore.Save == null) { Mod.Log.Msg("NPC editor: load a save first."); return; }
            Mod.Trace("editor opening");
            Catalog.Build();
            IsOpen = true;
            _pick = PickKind.None;
            RefreshNpcList(true);
            if (_npc == null || OutfitPatches.SafeId(_npc) == null) SelectNearest();
            SetPlayerControl(false);

            // Take Esc the way the game's own menus do, so it closes the editor instead of pausing.
            try
            {
                _exitDelegate ??= new Action<Il2CppScheduleOne.ExitAction>(OnExitPressed);
                Il2CppScheduleOne.GameInput.RegisterExitListener(_exitDelegate, 100);
            }
            catch (Exception e) { Mod.Log.Warning($"Could not register Esc handler: {e.Message}"); }
            Preview.MarkDirty();
        }

        static Il2CppScheduleOne.GameInput.ExitDelegate _exitDelegate;
        static bool _closeRequested;

        /// <summary>Until this time the pause menu stays shut (covers the frame Esc closes the editor).</summary>
        public static float BlockPauseUntil;

        // Called by the game's own input code: an error escaping from here would land inside the game, so guard it.
        static void OnExitPressed(Il2CppScheduleOne.ExitAction action)
        {
            try
            {
                if (!IsOpen || action == null || action.Used) return;
                action.used = true;
                // Don't close from inside the game's listener loop; do it next Update.
                if (_pick != PickKind.None) _pick = PickKind.None; else _closeRequested = true;
            }
            catch (Exception e) { Mod.Log.Error($"Esc handler failed: {e.Message}"); }
        }

        /// <summary>Open after a delay (used by the phone icon, so the phone can finish its put-away animation first).</summary>
        public static void OpenSoon(float delay = 0.5f) => _openAt = Time.unscaledTime + delay;

        public static void Close()
        {
            if (!IsOpen) return;
            Mod.Trace("editor closing");
            IsOpen = false;
            _closeRequested = false;
            BlockPauseUntil = Time.unscaledTime + 0.3f;
            try { if (_exitDelegate != null) Il2CppScheduleOne.GameInput.DeregisterExitListener(_exitDelegate); } catch { }
            ApplyPendingBody();
            ConfigStore.FlushNow();
            Preview.Destroy();
            SetPlayerControl(true);
            PhoneApp.CheckPhoneSoon();
        }

        static void SetPlayerControl(bool enabled)
        {
            try
            {
                var cam = PlayerSingleton<PlayerCamera>.Instance;
                if (cam != null)
                {
                    if (enabled)
                    {
                        cam.RemoveActiveUIElement("NPCOutfitsEditor");
                        if (cam.ActiveUIElementCount == 0) { cam.SetCanLook(true); cam.LockMouse(true); }
                    }
                    else
                    {
                        cam.AddActiveUIElement("NPCOutfitsEditor");
                        cam.SetCanLook(false);
                        cam.FreeMouse(true);
                    }
                }
                var move = PlayerSingleton<PlayerMovement>.Instance;
                if (move != null) move.CanMove = enabled;
                var inv = PlayerSingleton<PlayerInventory>.Instance;
                if (inv != null) inv.SetEquippingEnabled(enabled); // not SetInventoryEnabled: that dropped the hotbar selection
            }
            catch (Exception e) { Mod.Log.Warning($"Could not change player controls: {e.Message}"); }
        }

        public static void Update()
        {
            PhoneApp.Update();
            if (_openAt >= 0 && Time.unscaledTime >= _openAt) { _openAt = -1f; Open(); }
            if (!IsOpen) return;
            if (_closeRequested) { Close(); return; }

            // Keep the cursor free and the player frozen while open: other game systems (e.g. the phone finishing
            // its close) can re-enable movement or looking after we disabled them, so re-assert every frame.
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
            try
            {
                var cam = PlayerSingleton<PlayerCamera>.Instance;
                if (cam != null && cam.CanLook) cam.SetCanLook(false);
                var move = PlayerSingleton<PlayerMovement>.Instance;
                if (move != null && move.CanMove) move.CanMove = false;
                var phone = PlayerSingleton<Il2CppScheduleOne.UI.Phone.Phone>.Instance;
                if (phone != null && phone.IsOpen) phone.SetIsOpen(false);
            }
            catch { }

            if (_npc != null && (_npc.WasCollected || OutfitPatches.SafeId(_npc) == null)) { _npc = null; _npcId = null; }
            Preview.Update(_npc, _npcId);
            if (_bodyApplyAt >= 0 && Time.unscaledTime >= _bodyApplyAt) ApplyPendingBody();
            // No periodic refresh: FindObjectsOfType costs ~50 ms here. The list is built when the editor opens and
            // when you press Refresh.
        }

        // ---------------------------------------------------------------- NPC list

        static void RefreshNpcList(bool force)
        {
            _npcListRefreshAt = Time.unscaledTime + 3f;
            var list = new List<(NPC, string, string)>();
            foreach (var n in UnityEngine.Object.FindObjectsOfType<NPC>(true)) // include NPCs not loaded in the world (indoors etc.)
            {
                var id = OutfitPatches.SafeId(n);
                if (id == null || n.Avatar?.Appearance == null) continue;
                string name;
                try { name = n.FullName; } catch { name = id; }
                list.Add((n, id, string.IsNullOrWhiteSpace(name) ? id : name));
            }
            _npcs = list.OrderBy(x => x.Item3, StringComparer.OrdinalIgnoreCase).ToList();
        }

        static void Select(NPC npc, string id)
        {
            ApplyPendingBody();
            _npc = npc; _npcId = id; _pick = PickKind.None; Preview.MarkDirty();
            Mod.Trace($"editor selected {id}");
        }

        static void SelectNearest()
        {
            try
            {
                var cam = PlayerSingleton<PlayerCamera>.Instance;
                var from = cam != null ? cam.transform.position : Vector3.zero;
                var best = _npcs.OrderBy(x => (x.npc.transform.position - from).sqrMagnitude).FirstOrDefault();
                if (best.npc != null) Select(best.npc, best.id);
            }
            catch { }
        }

        // ---------------------------------------------------------------- editing model

        static NpcOutfit Clone(NpcOutfit o) => o == null ? null :
            JsonSerializer.Deserialize<NpcOutfit>(JsonSerializer.Serialize(o, OutfitConfig.JsonOptions), OutfitConfig.JsonOptions);

        /// <summary>The save-layer entry for the selected NPC, created from the global rule (or empty) on first edit.</summary>
        static NpcOutfit EditEntry()
        {
            var save = ConfigStore.Save;
            if (save.NPCs.TryGetValue(_npcId, out var e) && e.Stock != true) return e;
            e = (e?.Stock == true ? null : Clone(ConfigStore.Global.Find(_npcId))) ?? new NpcOutfit();
            e.Stock = null;
            ConfigStore.Set(_npcId, e);
            return e;
        }

        static List<ItemSpec> EffectiveItems()
        {
            var app = _npc.Avatar.Appearance;
            var rule = ConfigStore.Find(_npcId);
            var baseItems = OutfitPatches.BaseOutfit(app);
            return rule == null ? baseItems.Select(i => new ItemSpec { Id = i.Id, Colors = i.Colors == null ? null : new(i.Colors) }).ToList()
                                : OutfitPatches.BuildOutfit(baseItems, rule);
        }

        static void SetItems(List<ItemSpec> items)
        {
            var e = EditEntry();
            e.Items = items; e.Remove = null; e.Add = null;
            ConfigStore.MarkDirty();
            OutfitPatches.RedressOutfit(_npc); Preview.MarkDirty();
        }

        static BodySpec StockBody() => OutfitPatches.BodyOf(OutfitPatches.BaseNaked(_npc.Avatar.Appearance)) ?? new BodySpec();

        static void EditBody(Action<BodySpec> change)
        {
            var e = EditEntry();
            e.Body ??= new BodySpec();
            e.Body.Objects = null;
            change(e.Body);
            ConfigStore.MarkDirty();
            if (_bodyApplyAt < 0) _bodyApplyAt = Time.unscaledTime + 0.2f; // throttle while dragging sliders
        }

        static void ApplyPendingBody()
        {
            if (_bodyApplyAt < 0) return;
            _bodyApplyAt = -1f;
            if (_npc != null) OutfitPatches.RedressBody(_npc); Preview.MarkDirty();
        }

        /// <summary>Natural objects (hair, face...) the NPC currently has, after the rule's Remove/Add.</summary>
        static List<ItemSpec> EffectiveNatural()
        {
            var baseNaked = OutfitPatches.BaseNaked(_npc.Avatar.Appearance);
            var objs = baseNaked == null ? new List<ItemSpec>() : OutfitPatches.FromArray(baseNaked.AvatarObjects);
            var body = ConfigStore.Find(_npcId)?.Body;
            return body == null ? objs : OutfitPatches.BuildOutfit(objs, new NpcOutfit { Remove = body.Remove, Add = body.Add });
        }

        /// <summary>Swap the natural object of one kind (hair or face) for another (or none).</summary>
        static void SetNatural(HashSet<string> kindIds, string newId)
        {
            var baseNaked = OutfitPatches.BaseNaked(_npc.Avatar.Appearance);
            var baseIds = baseNaked == null ? new List<string>() : OutfitPatches.FromArray(baseNaked.AvatarObjects).Select(o => o.Id).ToList();
            EditBody(b =>
            {
                var remove = new HashSet<string>(b.Remove ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
                foreach (var id in baseIds) if (kindIds.Contains(id)) remove.Add(id);
                var add = (b.Add ?? new List<ItemSpec>()).Where(a => !kindIds.Contains(a.Id)).ToList();
                if (newId != null)
                {
                    remove.Remove(newId);
                    if (!baseIds.Contains(newId, StringComparer.OrdinalIgnoreCase)) add.Add(new ItemSpec { Id = newId });
                }
                b.Remove = remove.Count > 0 ? remove.ToList() : null;
                b.Add = add.Count > 0 ? add : null;
            });
        }

        static void ResetToStock()
        {
            ConfigStore.Set(_npcId, new NpcOutfit { Stock = true });
            _bodyApplyAt = -1f;
            OutfitPatches.Redress(_npc); Preview.MarkDirty();
        }

        static void UseGlobal()
        {
            ConfigStore.Remove(_npcId);
            _bodyApplyAt = -1f;
            OutfitPatches.Redress(_npc); Preview.MarkDirty();
        }

    }
}
