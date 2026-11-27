# Schedule I NPC Customization

A MelonLoader mod for **Schedule I** that lets you restyle NPCs: swap their clothing and colours, change hair,
face, skin and hair colour, and reshape their bodies (height, gender/weight blend, chest, hips, glutes, muscles).
Edits are made live in game through an **NPC Style** app on the phone (or **F10**) and saved per save file.

## Features

- **In-game editor** (phone app or F10, Esc closes)
  - NPC list with search, including NPCs who are indoors or far away
  - Live preview studio with a private copy of the NPC's avatar (drag to spin, scroll to zoom)
  - One picker per clothing slot (Head, Eyes, Neck, Top, Outerwear, Hands, Wrist, Waist, Bottom, Feet) with the
    game's colour palette; NPC-only gear is included and marked "(NPC)"
  - Body sliders: Height (4'10" to 7'0"), Gender, Weight, Chest 1, Chest 2, Hips, Glutes, Muscles
  - Hairstyle, face, skin colour and hair colour pickers
  - **Default** resets an NPC to their stock look; **Use global file** falls back to `NPCOutfits.json`
- **Per-save storage:** editor changes go to `UserData\NPCOutfits\Saves\<steamid>_<SaveGame_N>.json`
- **Global config:** `UserData\NPCOutfits.json` applies to every save and reloads automatically when saved
- **Body shapes** are baked per NPC into shared mesh copies (Unity blend shapes are linear, so a single baked shape
  would stretch into a cone). 3D clothing that follows the body (skirts, jackets, belts...) is reshaped too.

## Requirements

- Schedule I (Steam, IL2CPP build) with [MelonLoader](https://github.com/LavaGang/MelonLoader) 0.7.x installed and
  the game started once (so `MelonLoader\Il2CppAssemblies` exists)
- .NET SDK 6 or later (10 is fine) to build

## Building

The project references the game's generated assemblies. If your game isn't at
`D:\SteamLibrary\steamapps\common\Schedule I`, change `GameDir` in `NPCOutfits/NPCOutfits.csproj`.

```bash
dotnet build NPCOutfits -c Release
```

The build copies `NPCOutfits.dll` into the game's `Mods` folder. If the game is running, the old DLL is moved to
`ModsOld` and the new one is used on the next start.

## Body shapes need the extracted body meshes

The game ships its body and clothing meshes as non-readable, so the mod can't reshape them directly.
`BodyExtractor` reads them from the game's asset files and writes `UserData\NPCOutfits_body.bin`, which the mod
uses to build readable copies. Run it once, and again after game updates that change NPC bodies.

1. Download `classdata.tpk` (the Unity type database used by AssetsTools.NET). It is included in the
   [UABEA release zip](https://github.com/nesrak1/UABEA/releases); put it next to `BodyExtractor/Program.cs`.
2. Run:

```bash
dotnet run --project BodyExtractor
```

Optional arguments: the path to `Schedule I_Data` and the output file.

The extracted file contains the game's own assets: keep it local and don't redistribute it.

## Config format (`UserData\NPCOutfits.json`)

Press **F8** in game to write `UserData\NPCOutfits_dump.txt`: every clothing ID plus every NPC's current outfit
and body, ready to paste.

```json
{
  "Enabled": true,
  "NPCs": {
    "fiona_hancock": {
      "Items": [ { "Id": "tshirt", "Colors": { "MainColor": "#C56625" } } ],
      "Remove": [ "belt" ],
      "Add": [ { "Id": "flats" } ],
      "Body": {
        "Height": 1.75, "Gender": 1, "Weight": 0.3,
        "SkinColor": "#B78A66", "HairColor": "#472B1E",
        "Breasts": 1.0, "BreastWidth": 0.5, "Hips": 0.6, "Glutes": 0.5, "Muscles": 0,
        "Remove": [ "some_hair_id" ], "Add": [ { "Id": "other_hair_id" } ]
      }
    }
  }
}
```

- `Items` replaces the whole outfit; `Remove`/`Add` tweak it. `"*"` as an NPC id applies to everyone without
  their own entry.
- In save files, `"Stock": true` means the game's original look.
- Ranges: `Breasts` (Chest 1) -1 to 1.8, `BreastWidth` (Chest 2) 0 to 1.5, `Hips` -1 to 1.2, `Glutes` -1 to 1.25,
  `Muscles` 0 to 1.5.

## Hotkeys

| Key | Action |
|---|---|
| F10 | Open/close the editor |
| F8 | Write the dump file |
| F9 | Reload `NPCOutfits.json` and re-dress NPCs |

## Troubleshooting

- `MelonLoader\Latest.log`: the mod logs what it loads and `[trace]` lines for notable actions (editor, preview,
  baking shapes, re-dressing), so the end of the log shows what it did last if the game crashes.
- `UI error (details in MelonLoader log)` at the top of the editor names a failing Unity method (this IL2CPP build
  is missing parts of Unity's IMGUI, so the editor only uses methods confirmed to be native).
- The mod avoids hooking the phone: hooks on game functions that can error internally make the game abort.

## Project layout

- `NPCOutfits/`: the mod
  - `Mod.cs` (entry point, hotkeys, dump), `OutfitPatches.cs` (dressing hooks), `ConfigStore.cs`/`Config.cs`
    (global + per-save config), `BodyMorphs.cs` (shapes and muscles), `MeshSubdivider.cs`, `BodyMeshCache.cs`,
    `Editor.cs`/`EditorUI.cs` (editor), `Preview.cs` (preview studio), `Catalog.cs` (clothing slots), `PhoneApp.cs`
- `BodyExtractor/`: reads body and clothing meshes from the game files
