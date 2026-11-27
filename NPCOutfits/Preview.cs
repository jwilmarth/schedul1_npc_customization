using System;
using System.Collections.Generic;
using Il2CppScheduleOne.Avatar;
using Il2CppScheduleOne.NPCs;
using UnityEngine;

namespace NPCOutfits
{
    /// <summary>
    /// The editor's preview "studio": a private copy of the selected NPC's avatar (body, clothes, shapes; none of the
    /// NPC's behaviour, AI or networking), placed high above a corner of the map with its own camera and light.
    /// It works whether the real NPC is nearby, indoors or across the map. Edits still go to the real NPC and the
    /// save file; the copy is re-dressed to match whenever something changes.
    /// </summary>
    public static class Preview
    {
        public static RenderTexture Texture;
        public static float Yaw = 0f;        // degrees around the avatar; 0 = facing the camera
        public static float Distance = 2.6f;
        public static bool UpperBody;
        public static bool Light = true;

        static readonly Vector3 StudioPos = new(-3000f, 600f, -3000f);

        static GameObject _holder;     // inactive parent: copies are made here so their scripts don't start
        static GameObject _studio;     // active parent at StudioPos
        static GameObject _copy;
        static AvatarAppearance _copyApp;
        static string _copyFor;
        static bool _dirty;
        static float _nextDress;

        static GameObject _camGo;
        static Camera _cam;
        static Light _light;

        // Scripts kept on the copy: what's needed to show and dress an avatar. Everything else (AI, animation
        // controllers that expect an NPC, ragdoll, effects, UI, networking) is removed before it ever runs.
        static readonly HashSet<string> Keep = new()
        {
            "Avatar", "AvatarAppearance", "AttachmentAnchorProviderComponent", "EyeController", "EyebrowController",
            "Eye", "Eyebrow", "AvatarObject", "AvatarAttachment", "SkinnedAvatarAttachment", "HairAvatarObject",
            "FaceAvatarObject", "AttachmentColorApplicator", "AvatarLODBoundsUpdater",
        };

        /// <summary>Ask for the copy to be re-dressed from the current config (cheap to call often).</summary>
        public static void MarkDirty() => _dirty = true;

        public static void Update(NPC npc, string id)
        {
            if (npc == null || npc.Avatar == null || id == null) { if (_cam != null) _cam.enabled = false; return; }
            EnsureCamera();

            if (_copyFor != id || _copy == null) { BuildCopy(npc, id); _dirty = true; }
            if (_copy == null) { _cam.enabled = false; return; }
            if (_dirty && Time.unscaledTime >= _nextDress) { _dirty = false; _nextDress = Time.unscaledTime + 0.15f; Dress(npc, id); }

            KeepVisible(); // the culling logic may flip it back
            _cam.enabled = true;
            _light.enabled = Light;
            var root = _copy.transform;
            var centre = root.position + Vector3.up * (UpperBody ? 1.35f : 0.95f);
            var dist = UpperBody ? Distance * 0.55f : Distance;
            var dir = Quaternion.AngleAxis(Yaw, Vector3.up) * root.forward;
            _cam.transform.position = centre + dir * dist;
            _cam.transform.LookAt(centre);
        }

        static void EnsureCamera()
        {
            if (_camGo != null) return;
            _camGo = new GameObject("NPCOutfits_PreviewCamera");
            UnityEngine.Object.DontDestroyOnLoad(_camGo);
            _cam = _camGo.AddComponent<Camera>();
            Texture = new RenderTexture(512, 768, 24) { name = "NPCOutfits_Preview" };
            Texture.Create();
            _cam.targetTexture = Texture;
            _cam.fieldOfView = 30f;
            _cam.nearClipPlane = 0.05f;
            _cam.farClipPlane = 30f;
            _cam.depth = -50f;
            _cam.clearFlags = CameraClearFlags.SolidColor;
            _cam.backgroundColor = new Color(0.16f, 0.17f, 0.2f, 1f);

            var lightGo = new GameObject("NPCOutfits_PreviewLight");
            lightGo.transform.SetParent(_camGo.transform, false);
            _light = lightGo.AddComponent<Light>();
            _light.type = LightType.Point;
            _light.range = 8f;
            _light.intensity = 1.6f;
            _light.shadows = LightShadows.None;
        }

        static void BuildCopy(NPC npc, string id)
        {
            Mod.Trace($"preview: copying avatar of {id}");
            DestroyCopy();
            _copyFor = id;
            try
            {
                var src = npc.Avatar.gameObject;
                if (_holder == null)
                {
                    _holder = new GameObject("NPCOutfits_PreviewHolder");
                    _holder.SetActive(false);
                    UnityEngine.Object.DontDestroyOnLoad(_holder);
                }
                if (_studio == null)
                {
                    _studio = new GameObject("NPCOutfits_PreviewStudio");
                    _studio.transform.position = StudioPos;
                    UnityEngine.Object.DontDestroyOnLoad(_studio);
                }

                // Copy under the inactive holder: nothing on the copy wakes up until we've stripped it.
                var copy = UnityEngine.Object.Instantiate(src, _holder.transform);
                copy.name = "NPCOutfits_Preview_" + id;
                // Hide the flat far-distance placeholder ("impostor") on the copy before its scripts are removed.
                foreach (var imp in copy.GetComponentsInChildren<Il2CppScheduleOne.Avatar.Impostors.AvatarImpostor>(true))
                    if (imp != null && imp.gameObject != copy) imp.gameObject.SetActive(false);
                int removed = 0;
                foreach (var mb in copy.GetComponentsInChildren<MonoBehaviour>(true))
                {
                    if (mb == null) continue;
                    var type = mb.GetIl2CppType().Name;
                    if (Keep.Contains(type)) continue;
                    try { UnityEngine.Object.DestroyImmediate(mb); removed++; } catch { }
                }
                foreach (var c in copy.GetComponentsInChildren<Collider>(true)) if (c != null) c.enabled = false;
                foreach (var rb in copy.GetComponentsInChildren<Rigidbody>(true)) if (rb != null) { rb.isKinematic = true; rb.detectCollisions = false; }
                foreach (var a in copy.GetComponentsInChildren<AudioSource>(true)) if (a != null) a.enabled = false;
                foreach (var ps in copy.GetComponentsInChildren<ParticleSystemRenderer>(true)) if (ps != null) ps.enabled = false;
                foreach (var cv in copy.GetComponentsInChildren<Canvas>(true)) if (cv != null) cv.gameObject.SetActive(false);

                copy.transform.SetParent(_studio.transform, false);
                copy.transform.localPosition = Vector3.zero;
                copy.transform.localRotation = Quaternion.identity;
                copy.SetActive(true);

                _copy = copy;
                _copyApp = copy.GetComponentInChildren<AvatarAppearance>(true);
                if (_copyApp == null) { Mod.Log.Warning("Preview copy has no AvatarAppearance"); DestroyCopy(); return; }
                _copyAvatar = copy.GetComponentInChildren<Il2CppScheduleOne.AvatarFramework.Avatar>(true);
                // Turn on exactly what the game normally shows (the copied NPC may have been hidden/culled).
                try { _copyAvatar?.SetVisible(true); } catch { }
                // NPCs carry helper shapes (interaction/collision volumes) that are never meant to be seen.
                foreach (var mr in copy.GetComponentsInChildren<MeshRenderer>(true))
                    if (mr != null && (mr.gameObject.name == "Capsule" || mr.gameObject.name == "Sphere")) mr.enabled = false;
                KeepVisible();
                if (Mod.VerboseLogging) Mod.Log.Msg($"Preview copy for {id}: removed {removed} scripts");
            }
            catch (Exception e)
            {
                Mod.Log.Error($"Could not build preview for {id}: {e.Message}");
                DestroyCopy();
            }
        }

        /// <summary>Dress the copy with the NPC's current look: original body/outfit plus this save's rule.</summary>
        static void Dress(NPC npc, string id)
        {
            Mod.Trace($"preview: dressing copy of {id}");
            try
            {
                var real = npc.Avatar.Appearance;
                var rule = ConfigStore.Find(id);

                var baseNaked = OutfitPatches.BaseNaked(real);
                if (baseNaked != null)
                    _copyApp.ApplyNakedAppearance(rule?.Body == null ? baseNaked.Clone() : OutfitPatches.BuildNaked(baseNaked, rule.Body));

                var baseItems = OutfitPatches.BaseOutfit(real);
                if (baseItems != null && baseItems.Count > 0)
                    _copyApp.ApplyOutfit(OutfitPatches.ToIl2CppList(rule == null ? baseItems : OutfitPatches.BuildOutfit(baseItems, rule)));

                BodyMorphs.ApplyValues(_copyApp, _copy.transform, BodyMorphs.ValuesFrom(rule?.Body));

                // The game may have changed the copy's scale for height; keep it standing at the studio spot.
                _copy.transform.localPosition = Vector3.zero;
            }
            catch (Exception e)
            {
                Mod.Log.Warning($"Could not dress preview: {e.Message}");
            }
        }

        static Il2CppScheduleOne.AvatarFramework.Avatar _copyAvatar;

        /// <summary>
        /// The avatar culls itself by distance to the player's camera (hiding the body and showing a flat
        /// placeholder "impostor"). The studio is far from the player, so switch that off for the copy.
        /// </summary>
        static void KeepVisible()
        {
            try
            {
                if (_copyAvatar == null) return;
                _copyAvatar._cullingRange = 1e7f;
                if (_copyAvatar.BodyContainer != null && !_copyAvatar.BodyContainer.gameObject.activeSelf)
                    _copyAvatar.BodyContainer.gameObject.SetActive(true);
                // Only touch an impostor that is part of the copy (never the real NPC's).
                var imp = _copyAvatar._impostor;
                if (imp != null && _copy != null && imp.transform.IsChildOf(_copy.transform) && imp.gameObject != _copy && imp.gameObject.activeSelf)
                    imp.gameObject.SetActive(false);
            }
            catch { }
        }

        static void DestroyCopy()
        {
            if (_copy != null) UnityEngine.Object.Destroy(_copy);
            _copy = null; _copyApp = null; _copyFor = null; _copyAvatar = null;
        }

        public static void Destroy()
        {
            DestroyCopy();
            if (_camGo != null) UnityEngine.Object.Destroy(_camGo);
            if (Texture != null) { Texture.Release(); UnityEngine.Object.Destroy(Texture); }
            _camGo = null; _cam = null; _light = null; Texture = null;
        }
    }
}
