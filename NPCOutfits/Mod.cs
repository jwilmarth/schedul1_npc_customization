using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Il2CppScheduleOne.Avatar;
using Il2CppScheduleOne.Core.Avatar;
using Il2CppScheduleOne.NPCs;
using MelonLoader;
using MelonLoader.Utils;

[assembly: MelonInfo(typeof(NPCOutfits.Mod), "NPC Outfits", "0.1.0", "jay")]
[assembly: MelonGame("TVGS", "Schedule I")]

namespace NPCOutfits
{
    public class Mod : MelonMod
    {
        public static MelonLogger.Instance Log;
        public static bool VerboseLogging = false;

        static string ConfigPath => Path.Combine(MelonEnvironment.UserDataDirectory, "NPCOutfits.json");
        static string DumpPath => Path.Combine(MelonEnvironment.UserDataDirectory, "NPCOutfits_dump.txt");

        const int VK_F8 = 0x77, VK_F9 = 0x78, VK_F10 = 0x79;
        bool _f8Down, _f9Down, _f10Down;

        public override void OnInitializeMelon()
        {
            Log = LoggerInstance;
            var built = File.GetLastWriteTime(typeof(Mod).Assembly.Location);
            Log.Msg($"Build from {built:yyyy-MM-dd HH:mm}");
            LoadConfig();
            Log.Msg("F10 or the phone's NPC Style app = editor. F8 = dump. Saving NPCOutfits.json (or F9) reloads and re-dresses NPCs");
        }

        public override void OnGUI() => Step("Editor drawing", Editor.OnGUI);

        public override void OnApplicationQuit() => Step("Final save", ConfigStore.FlushNow);

        static bool LoadConfig()
        {
            try
            {
                ConfigStore.Global = OutfitConfig.Load(ConfigPath);
                Log.Msg($"Loaded {ConfigStore.Global.NPCs.Count} NPC outfit rule(s) from {ConfigPath}");
                return true;
            }
            catch (Exception e)
            {
                Log.Error($"Could not read {ConfigPath}: {e.Message}");
                Log.Error("Fix the file and save again. NPCs keep their current looks until then.");
                return false;
            }
        }

        DateTime _configWriteTime;
        float _nextConfigCheck;

        // ---- breadcrumbs: a short log line whenever the mod touches the game in a notable way, so if the game ever
        // crashes, the end of MelonLoader\Latest.log shows what the mod was last doing. Repeats are collapsed.
        static string _lastTrace;
        static float _lastTraceAt;
        public static void Trace(string what)
        {
            try
            {
                float now = UnityEngine.Time.unscaledTime;
                if (what == _lastTrace && now - _lastTraceAt < 2f) return;
                _lastTrace = what; _lastTraceAt = now;
                Log.Msg("[trace] " + what);
            }
            catch { }
        }

        // ---- every per-frame step is guarded separately and reports its first error (then once every 10 s)
        static readonly System.Collections.Generic.Dictionary<string, float> _stepErrorAt = new();
        static void Step(string name, Action action)
        {
            try { action(); }
            catch (Exception e)
            {
                float now = UnityEngine.Time.unscaledTime;
                if (!_stepErrorAt.TryGetValue(name, out var t) || now - t > 10f)
                {
                    _stepErrorAt[name] = now;
                    Log.Error($"{name} failed: {e}");
                }
            }
        }

        public override void OnUpdate()
        {
            // Per-save edits: notice when the game loads (or leaves) a save.
            Step("Save tracking", () =>
            {
                string folder = null;
                try
                {
                    var lm = Il2CppScheduleOne.DevUtilities.PersistentSingleton<Il2CppScheduleOne.Persistence.LoadManager>.Instance;
                    if (lm != null) folder = lm.LoadedGameFolderPath;
                }
                catch { }
                if (ConfigStore.TrackSave(folder))
                {
                    Trace(folder == null ? "left save" : "save changed, re-dressing NPCs");
                    if (Editor.IsOpen) Editor.Close();
                    if (ConfigStore.Save != null) OutfitPatches.ReapplyAll();
                }
            });
            Step("Save writing", ConfigStore.Tick);
            Step("Editor update", Editor.Update);
            Step("Config watch", WatchConfig);
            Step("Hotkeys", Hotkeys);
        }

        void Hotkeys()
        {
            if (!GameHasFocus()) return;
            if (Pressed(VK_F8, ref _f8Down)) { Log.Msg("F8 pressed"); Dump(); }
            if (Pressed(VK_F9, ref _f9Down)) { Log.Msg("F9 pressed"); ReloadAndRedress(); }
            if (Pressed(VK_F10, ref _f10Down)) { Trace("F10 pressed"); if (Editor.IsOpen) Editor.Close(); else Editor.Open(); }
        }

        void WatchConfig()
        {
            // Auto-reload: when NPCOutfits.json is saved, reload it and re-dress everyone.
            if (UnityEngine.Time.unscaledTime >= _nextConfigCheck)
            {
                _nextConfigCheck = UnityEngine.Time.unscaledTime + 1f;
                try
                {
                    var t = File.GetLastWriteTimeUtc(ConfigPath);
                    if (_configWriteTime == default) _configWriteTime = t;
                    else if (t != _configWriteTime)
                    {
                        _configWriteTime = t;
                        Log.Msg("NPCOutfits.json changed, reloading");
                        ReloadAndRedress();
                    }
                }
                catch { /* file mid-save; try again next second */ }
            }
        }

        static void ReloadAndRedress()
        {
            if (LoadConfig())
                Log.Msg($"Re-dressed {OutfitPatches.ReapplyAll()} NPC(s)");
        }

        static void Dump()
        {
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("==== Clothing / worn avatar objects (use the Id in NPCOutfits.json) ====");
                var all = AvatarObjectLibrary.GetAllAvatarObjects();
                if (all == null || all.Count == 0) { AvatarObjectLibrary.Initialize(); all = AvatarObjectLibrary.GetAllAvatarObjects(); }
                var objs = Enumerable.Range(0, all?.Count ?? 0).Select(i => all[i]).Where(o => o != null)
                    .OrderBy(o => o.PrimaryType).ThenBy(o => o.Id).ToList();
                foreach (var o in objs)
                {
                    string colors = "";
                    try
                    {
                        var s = o.Serialize();
                        if (s?.Colors != null && s.Colors.Length > 0)
                            colors = "  colours: " + string.Join(", ", s.Colors.Select(c => c.PropertyId));
                    }
                    catch { /* some prefabs can't serialise before being applied */ }
                    sb.AppendLine($"[{o.PrimaryType}] {o.Id}  \"{o.Name}\"{colors}");
                }

                sb.AppendLine();
                sb.AppendLine("==== NPCs in the current scene and what they wear (paste into NPCOutfits.json) ====");
                var npcs = UnityEngine.Object.FindObjectsOfType<NPC>()
                    .Select(n => (npc: n, id: OutfitPatches.SafeId(n)))
                    .ToList();
                int unassigned = npcs.Count(x => x.id == null);
                foreach (var (npc, id) in npcs.Where(x => x.id != null).OrderBy(x => x.id))
                {
                    try
                    {
                        var appearance = npc.Avatar?.Appearance;
                        if (appearance == null) continue;
                        var outfit = new NpcOutfit
                        {
                            Items = OutfitPatches.CurrentOutfit(appearance),
                            Body = OutfitPatches.CurrentBody(appearance),
                        };
                        sb.AppendLine($"// {npc.FullName}");
                        sb.AppendLine($"\"{id}\": {JsonSerializer.Serialize(outfit, OutfitConfig.JsonOptions)},");
                    }
                    catch (Exception e)
                    {
                        sb.AppendLine($"// {id}: could not read outfit ({e.Message})");
                    }
                }
                if (unassigned > 0)
                    sb.AppendLine($"// ({unassigned} NPC bodies in the scene had no identity yet and were skipped)");

                File.WriteAllText(DumpPath, sb.ToString());
                DumpRig(npcs.Where(x => x.id != null).Select(x => x.npc).ToList());
                Log.Msg($"Wrote {objs.Count} avatar objects and {npcs.Count - unassigned} NPC outfits to {DumpPath}");
            }
            catch (Exception e)
            {
                Log.Error($"Dump failed: {e}");
            }
        }

        /// <summary>
        /// Writes NPCOutfits_rig.txt: the body meshes, their blend shapes and the skeleton of one male and one
        /// female NPC. Used to decide how to reshape bodies (bone scaling vs. blend shapes vs. mesh edits).
        /// </summary>
        static void DumpRig(System.Collections.Generic.List<NPC> npcs)
        {
            try
            {
                var sb = new StringBuilder();
                var picks = new[]
                {
                    npcs.FirstOrDefault(n => n.Avatar?.Appearance?.AppliedNakedAppearance?.Gender >= 0.9f),
                    npcs.FirstOrDefault(n => n.Avatar?.Appearance?.AppliedNakedAppearance?.Gender <= 0.05f),
                }.Where(n => n != null).Distinct();

                foreach (var npc in picks)
                {
                    var app = npc.Avatar.Appearance;
                    sb.AppendLine($"==== {npc.FullName} ({OutfitPatches.SafeId(npc)}) gender={app.AppliedNakedAppearance.Gender} weight={app.AppliedNakedAppearance.Weight}");

                    void DescribeRenderer(string label, UnityEngine.SkinnedMeshRenderer r)
                    {
                        if (r == null) return;
                        var m = r.sharedMesh;
                        sb.AppendLine($"-- {label}: '{r.name}' mesh='{m?.name}' verts={m?.vertexCount} subMeshes={m?.subMeshCount} materials={r.sharedMaterials?.Length} rootBone='{r.rootBone?.name}' bones={r.bones?.Length}");
                        if (m != null)
                            for (int i = 0; i < m.blendShapeCount; i++)
                                sb.AppendLine($"     blendshape[{i}] '{m.GetBlendShapeName(i)}' frames={m.GetBlendShapeFrameCount(i)} weight={r.GetBlendShapeWeight(i)}");
                    }

                    var bodies = app._bodyMeshes;
                    for (int i = 0; bodies != null && i < bodies.Length; i++) DescribeRenderer($"body[{i}]", bodies[i]);
                    DescribeRenderer("face", app._faceMesh);

                    // Every skinned mesh under the NPC (clothing attachments, hair, ...)
                    foreach (var r in npc.GetComponentsInChildren<UnityEngine.SkinnedMeshRenderer>(true))
                    {
                        bool isBody = r == app._faceMesh;
                        for (int i = 0; bodies != null && i < bodies.Length; i++) isBody |= r == bodies[i];
                        if (!isBody) DescribeRenderer("other", r);
                    }

                    // Skeleton: walk from the first body mesh's root bone, with local scale so we can see what's scalable.
                    var root = (bodies != null && bodies.Length > 0 ? bodies[0]?.rootBone : null) ?? npc.Avatar.transform;
                    sb.AppendLine("-- skeleton (name  localPos  localScale)");
                    void Walk(UnityEngine.Transform t, int depth)
                    {
                        sb.AppendLine($"{new string(' ', depth * 2)}{t.name}  {t.localPosition}  {t.localScale}");
                        for (int i = 0; i < t.childCount; i++) Walk(t.GetChild(i), depth + 1);
                    }
                    Walk(root, 0);
                    sb.AppendLine();
                }

                var path = Path.Combine(MelonEnvironment.UserDataDirectory, "NPCOutfits_rig.txt");
                File.WriteAllText(path, sb.ToString());
                Log.Msg($"Wrote body rig info to {path}");
            }
            catch (Exception e)
            {
                Log.Error($"Rig dump failed: {e}");
            }
        }

        // ---- hotkeys via Win32 so we don't depend on which Unity input system the game uses ----

        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vKey);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

        static bool GameHasFocus()
        {
            GetWindowThreadProcessId(GetForegroundWindow(), out uint pid);
            return pid == (uint)Environment.ProcessId;
        }

        static bool Pressed(int vk, ref bool wasDown)
        {
            bool down = (GetAsyncKeyState(vk) & 0x8000) != 0;
            bool pressed = down && !wasDown;
            wasDown = down;
            return pressed;
        }
    }
}
