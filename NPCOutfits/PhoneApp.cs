using System;
using System.Text;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppScheduleOne.DevUtilities;
using Il2CppScheduleOne.UI.Phone;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace NPCOutfits
{
    /// <summary>
    /// Adds an "NPC Style" icon to the phone's home screen, made from the game's own app-icon prefab.
    /// Tapping it closes the phone and opens the editor.
    ///
    /// Deliberately uses NO Harmony hooks on the phone: a hook puts .NET code in the middle of the game's call, and
    /// if the game hits an internal error inside a hooked function, that error can't unwind through the .NET code
    /// and the game aborts. Two crashes when opening the phone (Tab) pointed at exactly that, so the icon is added by
    /// checking for the home screen from the mod's own update instead.
    /// </summary>
    public static class PhoneApp
    {
        static GameObject _icon;
        static Sprite _sprite;
        static bool _loggedLayout;
        static float _nextIconCheck;
        static GameObject _holder;

        static void Ensure(HomeScreen hs)
        {
            try
            {
                if (_icon != null || hs == null || hs.appIconPrefab == null || hs.appIconContainer == null) return;

                // Copy the template under an inactive holder first so none of its scripts start, and strip any game
                // scripts (home-screen navigation etc. expect to be set up by the game's own code and can error
                // when the phone opens). Only plain Unity UI pieces are kept.
                if (_holder == null)
                {
                    _holder = new GameObject("NPCOutfits_IconHolder");
                    _holder.SetActive(false);
                    UnityEngine.Object.DontDestroyOnLoad(_holder);
                }
                var icon = UnityEngine.Object.Instantiate(hs.appIconPrefab, _holder.transform);
                icon.name = "NPCOutfits_AppIcon";
                var stripped = new System.Collections.Generic.List<string>();
                foreach (var mb in icon.GetComponentsInChildren<MonoBehaviour>(true))
                {
                    if (mb == null) continue;
                    var type = mb.GetIl2CppType();
                    var ns = type.Namespace ?? "";
                    if (ns.StartsWith("UnityEngine")) continue; // Image, Text, Button, Mask, layout...
                    stripped.Add(type.Name);
                    try { UnityEngine.Object.DestroyImmediate(mb); } catch { }
                }
                icon.transform.SetParent(hs.appIconContainer, false);
                icon.SetActive(true);
                _icon = icon;

                if (!_loggedLayout)
                {
                    _loggedLayout = true;
                    Mod.Log.Msg("Phone icon layout: " + Describe(_icon.transform, 0));
                    Mod.Log.Msg("Phone icon: removed game scripts from the copy: " + (stripped.Count == 0 ? "none" : string.Join(", ", stripped)));
                }

                // Label: the first Text that isn't part of the notification badge.
                foreach (var t in _icon.GetComponentsInChildren<Text>(true))
                {
                    if (t.name.IndexOf("notif", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        t.transform.parent != null && t.transform.parent.name.IndexOf("notif", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    t.text = "NPC Style";
                    break;
                }

                // Hide the notification badge if the prefab has one.
                foreach (var tr in _icon.GetComponentsInChildren<Transform>(true))
                    if (tr != _icon.transform && tr.name.IndexOf("notif", StringComparison.OrdinalIgnoreCase) >= 0) tr.gameObject.SetActive(false);

                // Icon picture: the deepest Image under the root (the root Image is usually the button background).
                Image iconImage = null; int bestDepth = -1;
                foreach (var img in _icon.GetComponentsInChildren<Image>(true))
                {
                    if (img.gameObject == _icon) continue;
                    int depth = 0; for (var p = img.transform; p != null && p != _icon.transform; p = p.parent) depth++;
                    if (depth > bestDepth) { bestDepth = depth; iconImage = img; }
                }
                if (iconImage != null) { iconImage.sprite = MakeSprite(); iconImage.color = Color.white; }

                var button = _icon.GetComponent<Button>() ?? _icon.GetComponentInChildren<Button>(true);
                if (button != null)
                {
                    button.onClick.RemoveAllListeners();
                    button.onClick.AddListener(DelegateSupport.ConvertDelegate<UnityAction>(new Action(OnClicked)));
                }
                else Mod.Log.Warning("Phone icon has no Button; use F10 to open the editor.");

                Mod.Log.Msg("Added NPC Style app to the phone");
            }
            catch (Exception e)
            {
                Mod.Log.Warning($"Could not add phone app icon (F10 still opens the editor): {e.Message}");
            }
        }

        static bool _closePhonePending;

        // Called by the game's UI code (button click): guard it so an error can't escape into the game.
        static void OnClicked()
        {
            try
            {
                Mod.Trace("phone app tapped");
                // Close the phone the same way Esc does (next frame, outside the UI click), then open the editor.
                _closePhonePending = true;
                Editor.OpenSoon(0.15f);
            }
            catch (Exception e) { Mod.Log.Error($"Phone app click failed: {e.Message}"); }
        }

        static void ClosePhoneProperly()
        {
            Mod.Trace("closing phone for editor");
            try { PersistentSingleton<Il2CppScheduleOne.GameInput>.Instance?.Exit(Il2CppScheduleOne.ExitType.Primary); }
            catch (Exception e) { Mod.Log.Warning($"Phone close via exit failed: {e.Message}"); }
            try
            {
                var phone = PlayerSingleton<Phone>.Instance;
                if (phone != null && phone.IsOpen) phone.SetIsOpen(false); // fallback
            }
            catch { }
        }

        // ---- leftover phone model ("silhouette") clean-up ----
        // Opening the editor can interrupt the phone's put-away animation, leaving its 3D model on screen after the
        // phone is logically closed. After the editor closes we check, hide the model if needed, and show it again
        // the next time the phone opens.
        static float _checkAt = -1f;
        static bool _weHidModel;

        public static void CheckPhoneSoon(float delay = 1.0f) => _checkAt = Time.unscaledTime + delay;

        public static void Update()
        {
            if (_closePhonePending) { _closePhonePending = false; ClosePhoneProperly(); }

            // Add the icon once the home screen exists (checked once a second, no hooks).
            if (_icon == null && Time.unscaledTime >= _nextIconCheck)
            {
                _nextIconCheck = Time.unscaledTime + 1f;
                try { Ensure(PlayerSingleton<HomeScreen>.Instance); } catch { }
            }

            // If we hid a leftover phone model, show it again as soon as the phone opens.
            if (_weHidModel)
            {
                try
                {
                    var phone = PlayerSingleton<Phone>.Instance;
                    if (phone != null && phone.IsOpen && phone.phoneModel != null)
                    {
                        phone.phoneModel.SetActive(true);
                        _weHidModel = false;
                    }
                }
                catch { }
            }

            if (_checkAt < 0 || Time.unscaledTime < _checkAt) return;
            _checkAt = -1f;
            try
            {
                var phone = PlayerSingleton<Phone>.Instance;
                if (phone == null || phone.phoneModel == null) return;
                bool modelShown = phone.phoneModel.activeInHierarchy;
                Mod.Log.Msg($"Phone after editor: open={phone.IsOpen} anyAppOpen={phone.IsAnyAppOpen} modelActive={modelShown} " +
                            $"modelPos={phone.phoneModel.transform.localPosition}");
                if (!phone.IsOpen && modelShown)
                {
                    phone.phoneModel.SetActive(false);
                    _weHidModel = true;
                    Mod.Log.Msg("Hid leftover phone model");
                }
            }
            catch (Exception e) { Mod.Log.Warning($"Phone check failed: {e.Message}"); }
        }

        // Backup for Esc: the pause menu may not open while the editor is up (or for a moment after Esc closes it).
        [HarmonyPatch(typeof(Il2CppScheduleOne.UI.PauseMenu), nameof(Il2CppScheduleOne.UI.PauseMenu.CanTogglePause))]
        static class PauseMenu_CanTogglePause
        {
            static void Postfix(ref bool __result)
            {
                if (Editor.IsOpen || Time.unscaledTime < Editor.BlockPauseUntil) __result = false;
            }
        }

        /// <summary>A simple generated icon: a purple-to-pink gradient with a white hanger-ish shape.</summary>
        static Sprite MakeSprite()
        {
            if (_sprite != null) return _sprite;
            const int S = 128;
            var tex = new Texture2D(S, S, TextureFormat.RGBA32, false) { name = "NPCOutfits_Icon" };
            var top = new Color(0.55f, 0.25f, 0.85f); var bottom = new Color(0.95f, 0.35f, 0.6f);
            for (int y = 0; y < S; y++)
                for (int x = 0; x < S; x++)
                {
                    var c = Color.Lerp(bottom, top, y / (float)S);
                    float u = (x - S / 2f) / S, v = (y - S / 2f) / S;
                    // shirt silhouette: shoulders + body
                    bool body = Mathf.Abs(u) < 0.17f && v > -0.3f && v < 0.18f;
                    bool sleeves = v > 0.02f && v < 0.18f && Mathf.Abs(u) < 0.32f && (0.18f - v) > (Mathf.Abs(u) - 0.17f) * 0.9f;
                    bool collar = v > 0.12f && v < 0.18f && Mathf.Abs(u) < 0.06f;
                    if ((body || sleeves) && !collar) c = Color.white;
                    tex.SetPixel(x, y, c);
                }
            tex.Apply();
            _sprite = Sprite.Create(tex, new Rect(0, 0, S, S), new Vector2(0.5f, 0.5f), 100f);
            _sprite.name = "NPCOutfits_Icon";
            UnityEngine.Object.DontDestroyOnLoad(tex);
            UnityEngine.Object.DontDestroyOnLoad(_sprite);
            return _sprite;
        }

        static string Describe(Transform t, int depth)
        {
            var sb = new StringBuilder();
            sb.Append(t.name);
            if (t.GetComponent<Image>() != null) sb.Append("[Image]");
            if (t.GetComponent<Text>() != null) sb.Append("[Text]");
            if (t.GetComponent<Button>() != null) sb.Append("[Button]");
            if (t.childCount > 0 && depth < 4)
            {
                sb.Append(" { ");
                for (int i = 0; i < t.childCount; i++) { if (i > 0) sb.Append(", "); sb.Append(Describe(t.GetChild(i), depth + 1)); }
                sb.Append(" }");
            }
            return sb.ToString();
        }
    }
}
