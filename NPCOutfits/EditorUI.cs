using System;
using System.Collections.Generic;
using System.Linq;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Il2CppScheduleOne.Clothing;
using Il2CppScheduleOne.NPCs;
using UnityEngine;

namespace NPCOutfits
{
    // The drawing half of the editor.
    // This game build is missing parts of Unity's IMGUI (text fields fail with "Method unstripping failed", and
    // scroll views / sliders / toggles are suspect), so the editor only uses boxes, labels, buttons and raw
    // mouse/keyboard events, with its own text box, slider, toggle and scrolling lists built from those.
    public static partial class Editor
    {
        static Il2CppReferenceArray<GUILayoutOption> O(params GUILayoutOption[] o) => new(o);
        static GUILayoutOption W(float w) => GUILayout.Width(w);
        static GUILayoutOption H(float h) => GUILayout.Height(h);

        static float _scale = 1f;
        static string _focus;          // id of the focused text box ("npc" or "pick")
        static string _activeSlider;   // id of the slider being dragged
        static readonly Dictionary<string, int> _listOffset = new();
        static int _errors;
        static GUIContent _previewContent;
        static string _lastError;

        public static void OnGUI()
        {
            if (!IsOpen) return;
            try
            {
                var ev = Event.current;
                if (ev != null && ev.type == EventType.MouseUp) _activeSlider = null;

                _scale = Mathf.Clamp(Screen.height / 1080f, 0.75f, 2f);
                GUI.matrix = Matrix4x4.Scale(new Vector3(_scale, _scale, 1f));
                float sw = Screen.width / _scale, sh = Screen.height / _scale;
                if (_window.width == 0) _window = new Rect((sw - 1180) / 2, Mathf.Max(10, (sh - 880) / 2), 1180, 880);

                _windowFunc ??= DelegateSupport.ConvertDelegate<GUI.WindowFunction>(new Action<int>(DrawWindow));
                _window = GUI.Window(WindowId, _window, _windowFunc, "NPC Style  —  Esc to close");
                GUI.matrix = Matrix4x4.identity;
            }
            catch (Exception e)
            {
                Mod.Log.Error($"Editor UI error: {e}");
                Close();
            }
        }

        static void DrawWindow(int id)
        {
            try
            {
                HandleTyping();
                if (_lastError != null) GUI.Label(new Rect(10, 20, 1160, 20), "UI error (details in MelonLoader log): " + _lastError);
                GUILayout.BeginHorizontal(O());
                DrawNpcColumn();
                GUILayout.Space(8);
                DrawPreviewColumn();
                GUILayout.Space(8);
                DrawEditColumn();
                GUILayout.EndHorizontal();
            }
            catch (Exception e)
            {
                var frame = e.StackTrace?.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Contains("UnityEngine.")) ?? "";
                _lastError = e.Message + " " + frame;
                if (_errors++ < 5) Mod.Log.Error($"Editor UI error: {e}");
                else if (_errors == 6) Mod.Log.Error("Editor UI: further errors suppressed");
            }
        }

        // ---------------------------------------------------------------- custom widgets

        static void HandleTyping()
        {
            var ev = Event.current;
            if (_focus == null || ev == null || ev.type != EventType.KeyDown) return;
            string text = (_focus == "pick" ? _pickSearch : _search) ?? "";
            if (ev.keyCode == KeyCode.Backspace) { if (text.Length > 0) text = text.Substring(0, text.Length - 1); ev.Use(); }
            else if (ev.keyCode == KeyCode.Return || ev.keyCode == KeyCode.KeypadEnter) { _focus = null; ev.Use(); }
            else if (ev.character != '\0' && !char.IsControl(ev.character)) { if (text.Length < 40) text += ev.character; ev.Use(); }
            if (_focus == "pick") _pickSearch = text; else _search = text;
        }

        static void TextBox(string id, string text, float width)
        {
            var r = GUILayoutUtility.GetRect(width, 26, GUI.skin.label, O(W(width), H(26)));
            bool focused = _focus == id;
            var caret = focused && (Time.unscaledTime % 1f) < 0.5f ? "|" : "";
            var shown = string.IsNullOrEmpty(text) && !focused ? "click here, then type…" : text + caret;
            if (GUI.Button(r, shown)) _focus = focused ? null : id;
        }

        static bool Toggle(bool value, string label, float width) =>
            GUILayout.Button((value ? "[x] " : "[  ] ") + label, O(W(width), H(26))) ? !value : value;

        static float SliderControl(string id, float value, float min, float max, float width)
        {
            var r = GUILayoutUtility.GetRect(width, 22, GUI.skin.label, O(W(width), H(22)));
            float t = Mathf.InverseLerp(min, max, value);
            GUI.Box(new Rect(r.x, r.y + 9, r.width, 4), "");
            GUI.Box(new Rect(r.x + t * (r.width - 14), r.y + 2, 14, 18), "");

            var ev = Event.current;
            if (ev == null) return value;
            bool hit = r.Contains(ev.mousePosition);
            if ((ev.type == EventType.MouseDown && hit) || (ev.type == EventType.MouseDrag && _activeSlider == id))
            {
                _activeSlider = id;
                float nt = Mathf.Clamp01((ev.mousePosition.x - r.x - 7) / Mathf.Max(1, r.width - 14));
                value = Mathf.Lerp(min, max, nt);
                ev.Use();
            }
            return value;
        }

        /// <summary>A fixed-height list showing `rows` items at a time; mouse wheel or the arrow buttons scroll it.</summary>
        static void ScrollList(string id, int count, int rows, float rowH, float width, Action<Rect, int> drawRow)
        {
            _listOffset.TryGetValue(id, out int off);
            int maxOff = Math.Max(0, count - rows);
            off = Mathf.Clamp(off, 0, maxOff);

            var area = GUILayoutUtility.GetRect(width, rows * rowH, GUI.skin.label, O(W(width), H(rows * rowH)));
            GUI.Box(area, "");
            for (int i = 0; i < rows && off + i < count; i++)
                drawRow(new Rect(area.x + 2, area.y + i * rowH + 1, area.width - 4, rowH - 2), off + i);

            var ev = Event.current;
            if (ev != null && ev.type == EventType.ScrollWheel && area.Contains(ev.mousePosition))
            { off = Mathf.Clamp(off + (ev.delta.y > 0 ? 3 : -3), 0, maxOff); ev.Use(); }

            GUILayout.BeginHorizontal(O(W(width)));
            if (GUILayout.Button("Up", O(W(50), H(22)))) off = Math.Max(0, off - rows + 1);
            GUILayout.Label(count == 0 ? "  empty" : $"  {off + 1}-{Math.Min(count, off + rows)} of {count}", O());
            if (GUILayout.Button("Down", O(W(50), H(22)))) off = Math.Min(maxOff, off + rows - 1);
            GUILayout.EndHorizontal();
            _listOffset[id] = off;
        }

        static bool Swatch(Color c, float size = 24)
        {
            var old = GUI.backgroundColor;
            GUI.backgroundColor = c;
            bool clicked = GUILayout.Button("", O(W(size), H(size)));
            GUI.backgroundColor = old;
            return clicked;
        }

        // ---------------------------------------------------------------- columns

        static List<(NPC npc, string id, string name)> FilteredNpcs() =>
            string.IsNullOrEmpty(_search) ? _npcs
            : _npcs.Where(x => x.name.IndexOf(_search, StringComparison.OrdinalIgnoreCase) >= 0 ||
                               x.id.IndexOf(_search, StringComparison.OrdinalIgnoreCase) >= 0).ToList();

        static void DrawNpcColumn()
        {
            GUILayout.BeginVertical(O(W(250)));
            GUILayout.Label("Search NPCs", O());
            TextBox("npc", _search, 250);
            GUILayout.BeginHorizontal(O());
            if (GUILayout.Button("Nearest NPC", O(H(26)))) SelectNearest();
            if (GUILayout.Button("Refresh", O(W(70), H(26)))) RefreshNpcList(true);
            GUILayout.EndHorizontal();

            var list = FilteredNpcs();
            ScrollList("npcs", list.Count, 24, 28, 250, (r, i) =>
            {
                var (npc, id, name) = list[i];
                bool edited = ConfigStore.Save != null && ConfigStore.Save.NPCs.ContainsKey(id);
                if (GUI.Button(r, (id == _npcId ? "> " : "") + name + (edited ? "  *" : ""))) Select(npc, id);
            });
            GUILayout.Label("*  = edited in this save", O());
            GUILayout.EndVertical();
        }

        static void DrawPreviewColumn()
        {
            GUILayout.BeginVertical(O(W(400)));
            var rect = GUILayoutUtility.GetRect(400, 600, GUI.skin.label, O(W(400), H(600)));
            // GUI.DrawTexture is missing from this build; a GUIContent holding the texture, drawn by the native
            // GUI.Label(Rect, GUIContent, GUIStyle), shows it instead (scaled down to fit the box).
            if (Preview.Texture != null && _npc != null)
            {
                _previewContent ??= new GUIContent("", Preview.Texture, "");
                if (_previewContent.image == null || _previewContent.image.Pointer != Preview.Texture.Pointer) _previewContent.image = Preview.Texture;
                GUI.Label(rect, _previewContent, GUI.skin.box);
            }
            else GUI.Box(rect, _npc == null ? "Pick an NPC" : "");

            var ev = Event.current;
            if (ev != null && rect.Contains(ev.mousePosition))
            {
                if (ev.type == EventType.MouseDrag && _activeSlider == null) { Preview.Yaw = (Preview.Yaw - ev.delta.x * 0.6f) % 360f; ev.Use(); }
                else if (ev.type == EventType.ScrollWheel) { Preview.Distance = Mathf.Clamp(Preview.Distance + ev.delta.y * 0.08f, 1.2f, 5f); ev.Use(); }
            }

            GUILayout.BeginHorizontal(O());
            GUILayout.Label("Spin", O(W(40)));
            Preview.Yaw = SliderControl("yaw", Preview.Yaw, -180f, 180f, 200);
            if (GUILayout.Button("Front", O(W(60)))) Preview.Yaw = 0;
            if (GUILayout.Button("Back", O(W(60)))) Preview.Yaw = 180;
            GUILayout.EndHorizontal();
            GUILayout.BeginHorizontal(O());
            Preview.UpperBody = Toggle(Preview.UpperBody, "Upper body", 130);
            Preview.Light = Toggle(Preview.Light, "Preview light", 140);
            GUILayout.EndHorizontal();
            GUILayout.Label("Drag the picture to spin, scroll to zoom", O());
            GUILayout.EndVertical();
        }

        static void DrawEditColumn()
        {
            GUILayout.BeginVertical(O(W(490)));
            if (_npc == null) { GUILayout.Label("Select an NPC on the left.", O()); GUILayout.EndVertical(); return; }

            string name; try { name = _npc.FullName; } catch { name = _npcId; }
            GUILayout.Label($"{name}   ({_npcId})", O());
            GUILayout.Label($"Look comes from: {ConfigStore.Source(_npcId)}", O());

            if (_pick != PickKind.None) { DrawPicker(); GUILayout.EndVertical(); return; }

            GUILayout.BeginHorizontal(O());
            if (GUILayout.Button(_tab == 0 ? "[ Clothing ]" : "Clothing", O(H(28)))) _tab = 0;
            if (GUILayout.Button(_tab == 1 ? "[ Body ]" : "Body", O(H(28)))) _tab = 1;
            GUILayout.EndHorizontal();
            GUILayout.Space(4);

            GUILayout.BeginVertical(O(W(490), H(650)));
            if (_tab == 0) DrawClothing(); else DrawBody();
            GUILayout.FlexibleSpace();
            GUILayout.EndVertical();

            GUILayout.BeginHorizontal(O());
            if (GUILayout.Button("Default (stock look)", O(H(30)))) ResetToStock();
            if (GUILayout.Button("Use global file", O(H(30), W(130)))) UseGlobal();
            if (GUILayout.Button("Close", O(H(30), W(80)))) Close();
            GUILayout.EndHorizontal();
            GUILayout.EndVertical();
        }

        static Color? ItemColor(ItemSpec item)
        {
            if (item?.Colors == null || item.Colors.Count == 0) return null;
            var hex = item.Colors.TryGetValue("MainColor", out var m) ? m : item.Colors.Values.First();
            return OutfitPatches.ParseHex(hex);
        }

        static void OpenPicker(PickKind kind)
        {
            _pick = kind; _pickSearch = ""; _listOffset["pick"] = 0;
            if (_focus == "pick") _focus = null;
        }

        static void DrawClothing()
        {
            var items = EffectiveItems();
            foreach (var slot in Catalog.Slots)
            {
                if (!Catalog.BySlot.TryGetValue(slot, out var opts) || opts.Count == 0) continue;
                var item = items.FirstOrDefault(i => Catalog.SlotOf.TryGetValue(i.Id, out var s) && s == slot);
                GUILayout.BeginHorizontal(O());
                GUILayout.Label(slot.ToString(), O(W(85)));
                if (GUILayout.Button(item == null ? "- none -" : Catalog.Name(item.Id), O(W(320), H(26))))
                { _pickSlot = slot; OpenPicker(PickKind.SlotItem); }
                if (item != null && Swatch(ItemColor(item) ?? Color.white, 26))
                { _pickItemId = item.Id; OpenPicker(PickKind.ItemColor); }
                GUILayout.EndHorizontal();
            }

            var others = items.Where(i => !Catalog.SlotOf.ContainsKey(i.Id)).ToList();
            GUILayout.Space(10);
            GUILayout.Label("Other items (NPC-only gear)", O());
            foreach (var item in others.Take(6))
            {
                GUILayout.BeginHorizontal(O());
                GUILayout.Label(Catalog.Name(item.Id), O(W(300)));
                if (Swatch(ItemColor(item) ?? Color.white, 26)) { _pickItemId = item.Id; OpenPicker(PickKind.ItemColor); }
                if (GUILayout.Button("Remove", O(W(80), H(26))))
                    SetItems(items.Where(i => !string.Equals(i.Id, item.Id, StringComparison.OrdinalIgnoreCase)).ToList());
                GUILayout.EndHorizontal();
            }
            if (others.Count > 6) GUILayout.Label($"(+{others.Count - 6} more)", O());
            if (GUILayout.Button("+ Add other item", O(W(200), H(26)))) OpenPicker(PickKind.OtherItem);
        }

        static void Slider(string label, float value, float min, float max, float stock, Action<float> set)
        {
            GUILayout.BeginHorizontal(O());
            GUILayout.Label(label, O(W(100)));
            float v = SliderControl(label, value, min, max, 250);
            GUILayout.Label(v.ToString("0.00"), O(W(45)));
            if (GUILayout.Button("reset", O(W(60)))) v = stock;
            GUILayout.EndHorizontal();
            if (Mathf.Abs(v - value) > 0.0001f) set(v);
        }

        // Height: the game's value is very sensitive (about 1.60 to 1.85 covers short to very tall), so the slider
        // works in feet and inches from 4'10" to 7'0" and maps that range linearly onto 1.60 to 1.90.
        const float MinInches = 58f, MaxInches = 84f, MinGameHeight = 1.60f, MaxGameHeight = 1.90f;
        static float ToInches(float game) => MinInches + (game - MinGameHeight) / (MaxGameHeight - MinGameHeight) * (MaxInches - MinInches);
        static float ToGame(float inches) => MinGameHeight + (inches - MinInches) / (MaxInches - MinInches) * (MaxGameHeight - MinGameHeight);
        static string FeetInches(float inches) { int i = Mathf.RoundToInt(inches); return $"{i / 12}'{i % 12}\""; }

        static void HeightSlider(float gameValue, float stockGame)
        {
            float inches = Mathf.Clamp(ToInches(gameValue), MinInches, MaxInches);
            GUILayout.BeginHorizontal(O());
            GUILayout.Label("Height", O(W(100)));
            float v = SliderControl("Height", inches, MinInches, MaxInches, 250);
            v = Mathf.Round(v); // whole inches
            GUILayout.Label(FeetInches(v), O(W(45)));
            bool reset = GUILayout.Button("reset", O(W(60)));
            GUILayout.EndHorizontal();
            if (reset) EditBody(b => b.Height = stockGame);
            else if (Mathf.Abs(v - Mathf.Round(inches)) > 0.01f) EditBody(b => b.Height = ToGame(v));
        }

        static void DrawBody()
        {
            var stock = StockBody();
            var body = ConfigStore.Find(_npcId)?.Body;

            GUILayout.Label("Shape", O());
            HeightSlider(body?.Height ?? stock.Height ?? 1.72f, stock.Height ?? 1.72f);
            Slider("Gender", body?.Gender ?? stock.Gender ?? 0f, 0f, 1f, stock.Gender ?? 0f, v => EditBody(b => b.Gender = v));
            Slider("Weight", body?.Weight ?? stock.Weight ?? 0f, 0f, 1f, stock.Weight ?? 0f, v => EditBody(b => b.Weight = v));
            GUILayout.Space(6);
            GUILayout.Label("Extra shapes", O());
            Slider("Chest 1", body?.Breasts ?? 0f, -1f, 1.8f, 0f, v => EditBody(b => b.Breasts = v));
            Slider("Chest 2", body?.BreastWidth ?? 0f, 0f, 1.5f, 0f, v => EditBody(b => b.BreastWidth = v));
            Slider("Hips", body?.Hips ?? 0f, -1f, 1.2f, 0f, v => EditBody(b => b.Hips = v));
            Slider("Glutes", body?.Glutes ?? 0f, -1f, 1.25f, 0f, v => EditBody(b => b.Glutes = v));
            Slider("Muscles", body?.Muscles ?? 0f, 0f, 1.5f, 0f, v => EditBody(b => b.Muscles = v));

            GUILayout.Space(8);
            GUILayout.Label("Colours", O());
            GUILayout.BeginHorizontal(O());
            GUILayout.Label("Skin", O(W(100)));
            if (Swatch(OutfitPatches.ParseHex(body?.SkinColor ?? stock.SkinColor ?? "#FFFFFF"), 26)) OpenPicker(PickKind.SkinColor);
            GUILayout.Space(20);
            GUILayout.Label("Hair", O(W(50)));
            if (Swatch(OutfitPatches.ParseHex(body?.HairColor ?? stock.HairColor ?? "#FFFFFF"), 26)) OpenPicker(PickKind.HairColor);
            GUILayout.EndHorizontal();

            GUILayout.Space(8);
            var natural = EffectiveNatural();
            var hair = natural.FirstOrDefault(o => Catalog.HairIds.Contains(o.Id));
            var face = natural.FirstOrDefault(o => Catalog.FaceIds.Contains(o.Id));
            GUILayout.BeginHorizontal(O());
            GUILayout.Label("Hairstyle", O(W(100)));
            if (GUILayout.Button(hair == null ? "- none -" : Catalog.Name(hair.Id), O(W(320), H(26)))) OpenPicker(PickKind.Hair);
            GUILayout.EndHorizontal();
            GUILayout.BeginHorizontal(O());
            GUILayout.Label("Face", O(W(100)));
            if (GUILayout.Button(face == null ? "- none -" : Catalog.Name(face.Id), O(W(320), H(26)))) OpenPicker(PickKind.Face);
            GUILayout.EndHorizontal();
        }

        // ---------------------------------------------------------------- pickers

        static void DrawPicker()
        {
            GUILayout.BeginHorizontal(O());
            GUILayout.Label(_pick switch
            {
                PickKind.SlotItem => $"Choose {_pickSlot}",
                PickKind.OtherItem => "Add other item",
                PickKind.ItemColor => $"Colour for {Catalog.Name(_pickItemId)}",
                PickKind.Hair => "Choose hairstyle",
                PickKind.Face => "Choose face",
                PickKind.SkinColor => "Skin colour",
                PickKind.HairColor => "Hair colour",
                _ => "",
            }, O(W(380)));
            if (GUILayout.Button("Cancel", O(W(90), H(26)))) { _pick = PickKind.None; _focus = null; }
            GUILayout.EndHorizontal();

            switch (_pick)
            {
                case PickKind.ItemColor: DrawColorGrid(Catalog.ClothingColors, c => SetItemColor(_pickItemId, c)); return;
                case PickKind.SkinColor: DrawColorGrid(Catalog.SkinTones.ToList(), c => EditBody(b => b.SkinColor = OutfitPatches.ToHex(c))); return;
                case PickKind.HairColor: DrawColorGrid(Catalog.HairColors.ToList(), c => EditBody(b => b.HairColor = OutfitPatches.ToHex(c))); return;
            }

            List<Catalog.Option> options = _pick switch
            {
                PickKind.SlotItem => Catalog.BySlot.TryGetValue(_pickSlot, out var l) ? l : new List<Catalog.Option>(),
                PickKind.OtherItem => Catalog.OtherWorn,
                PickKind.Hair => Catalog.Hair,
                PickKind.Face => Catalog.Faces,
                _ => new List<Catalog.Option>(),
            };

            GUILayout.Label("Filter", O());
            TextBox("pick", _pickSearch, 490);
            var shown = new List<Catalog.Option>();
            if (_pick != PickKind.OtherItem) shown.Add(new Catalog.Option { Id = null, Name = "- none -" });
            shown.AddRange(string.IsNullOrEmpty(_pickSearch) ? options
                : options.Where(o => o.Name.IndexOf(_pickSearch, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                     o.Id.IndexOf(_pickSearch, StringComparison.OrdinalIgnoreCase) >= 0));
            ScrollList("pick", shown.Count, 22, 28, 490, (r, i) =>
            {
                var o = shown[i];
                if (GUI.Button(r, o.Id == null ? o.Name : $"{o.Name}   ({o.Id})")) Choose(o.Id);
            });
        }

        static void Choose(string id)
        {
            _focus = null;
            switch (_pick)
            {
                case PickKind.SlotItem:
                {
                    var items = EffectiveItems();
                    var old = items.FirstOrDefault(i => Catalog.SlotOf.TryGetValue(i.Id, out var s) && s == _pickSlot);
                    var colors = old?.Colors;
                    items.RemoveAll(i => Catalog.SlotOf.TryGetValue(i.Id, out var s) && s == _pickSlot);
                    if (id != null) items.Add(new ItemSpec { Id = id, Colors = colors == null ? null : new(colors) });
                    SetItems(items);
                    break;
                }
                case PickKind.OtherItem:
                {
                    var items = EffectiveItems();
                    if (id != null && !items.Any(i => string.Equals(i.Id, id, StringComparison.OrdinalIgnoreCase)))
                        items.Add(new ItemSpec { Id = id });
                    SetItems(items);
                    break;
                }
                case PickKind.Hair: SetNatural(Catalog.HairIds, id); break;
                case PickKind.Face: SetNatural(Catalog.FaceIds, id); break;
            }
            _pick = PickKind.None;
        }

        static void SetItemColor(string itemId, Color c)
        {
            var items = EffectiveItems();
            var item = items.FirstOrDefault(i => string.Equals(i.Id, itemId, StringComparison.OrdinalIgnoreCase));
            if (item == null) return;
            var key = item.Colors != null && item.Colors.Count > 0
                ? (item.Colors.ContainsKey("MainColor") ? "MainColor" : item.Colors.Keys.First())
                : "MainColor";
            item.Colors ??= new Dictionary<string, string>();
            item.Colors[key] = OutfitPatches.ToHex(c);
            SetItems(items);
        }

        static void DrawColorGrid(List<(string label, Color color)> colors, Action<Color> pick)
        {
            int perRow = 4, i = 0;
            foreach (var (label, color) in colors)
            {
                if (i % perRow == 0) GUILayout.BeginHorizontal(O());
                GUILayout.BeginVertical(O(W(118)));
                if (Swatch(color, 36)) { pick(color); _pick = PickKind.None; }
                GUILayout.Label(label, O(W(118)));
                GUILayout.EndVertical();
                i++;
                if (i % perRow == 0) GUILayout.EndHorizontal();
            }
            if (i % perRow != 0) GUILayout.EndHorizontal();
        }
    }
}
