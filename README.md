# Posegraph

**English** | [简体中文](README.zh-CN.md)

Turn a photo or an illustration into a pose for your FINAL FANTASY XIV character.

**New here? Start with the [step-by-step tutorial](https://extrant.github.io/posegraph/guide/en/)** (searchable, with short animations).

Community: [Discord](https://discord.gg/2z6KdPgacj) · [QQ group](https://qm.qq.com/q/TGuxNR7auq)　|　Support: [Afdian](https://afdian.com/a/Sincraft0515) · [WeChat](#community--support) (everything is free; support is entirely optional)

<p>
  <img src="docs/tutorial/images/ingame-wall.jpg" alt="Leaning on a wall" width="49%">
  <img src="docs/tutorial/images/ingame-kalaripayattu.jpg" alt="Martial arts leap" width="49%">
</p>

Posegraph is a Dalamud plugin with a local AI backend. Pick an image in game, and the backend recognizes the
3D body pose with Meta's [SAM 3D Body](https://github.com/facebookresearch/sam-3d-body), retargets it onto the
FFXIV skeleton of your race, and the plugin applies it to your GPose actor through [Brio](https://github.com/Etheirys/Brio).

**Even if you'd rather not use pose recognition, Posegraph gives you a powerful lighting workspace with plenty of presets.** (See [Lighting in the tutorial](https://extrant.github.io/posegraph/guide/en/lighting/).)

```
Posegraph plugin (in game, ImGui)  ── HTTP (127.0.0.1) ──►  Posegraph backend (local Python)
  status, image picker, overlays,                            SAM 3D Body recognition (once per image)
  3D preview, tuning sliders,                                MHR → FFXIV retargeting (~50 ms per change)
  apply / camera / export          ◄── Brio pose JSON ───   race skeletons, plausibility checks
        │
        └── Brio IPC: freeze actor, load pose
```

## Features

- **Photo and illustration support**, full or half body, fingers included. An *Illustration* preset tones down
  the exaggerated head/neck proportions of drawn art.
- **All playable races, male and female.** The race is read from the character's appearance (or chosen manually).
  Midlander-type and Elezen males are verified in game; Lalafell and Roegadyn/Hrothgar had a body-proportion bug after changing race, fixed in 0.3.2.
  Female skeletons were checked offline against the vanilla bodies with the IVCS skeleton and behave like the male ones; awaiting a retest in game.
- **Live tuning without re-running the AI**: per-region amplitude (spine, neck, head, clavicle, wrist), hand contact
  compensation, gravity correction, ground snapping, helper-bone strength, and manual per-joint offsets in a 3D stick figure.
  Dragging a slider updates the preview; releasing it applies the pose (Brio's undo history stays clean).
- **Image library**: import, organize with folders / tags / favorites, batch recognition with a cache, save to the Brio pose library.
- **Several characters at once** (character list): bind one image to each GPose character and apply them all.
- **Extra views**: attach other angles of the same pose to fix the front/back depth a single photo can't tell.
- **Plausibility hints** with one-click fixes, based on ranges sampled from in-game animations; limbs hidden in the photo are pointed out too.
- **Hand contact compensation**: hands touching the head / chest / hips stay in contact even when your race's
  proportions differ from the person in the photo; elbows stay pure hinges.
- **Camera matching**: reproduces the photo's camera angle, distance and field of view in GPose; depth (MoGe-2) helps estimate the focal length and the floor.
- **Facial expressions (beta)**: the photo's expression becomes the game's face bones, at the photo's actual amount and within the game's limits;
  eyelids, brows, mouth, jaw and gaze can be tuned separately, and face capture also corrects the head direction. The Expression page takes only the expression from another image and leaves the body alone.
- **Keep Brio edits in the library**: bones you change in Brio after applying become this image's correction in one click.
- **Lighting** (works without pose recognition): 53 one-click setups (portrait / cinematic / scenes, searchable, with a ball previewing each on a face) plus "Match the photo" (estimates the key light and colors from the photo), placed around the character and camera with full-body coverage and saved with gallery images; drag lights right in the game view or in the 3D lighting window; point, spot, area and tube lights plus fixtures such as softbox, beauty dish, window light and practical light, with per-light falloff, shadows and highlights and effects such as flicker, pulse, strobe and lightning; several people can share one set of lights or get one each (with any set adjustable on its own); lights take any color, and spot / area lights can carry a gobo that casts windows, stained glass, leaves and more (slide position, size, tilt and blur adjustable, with a second layer, 27 blend modes, your own images and GIFs).
- **Framing and screenshots**: one-click auto compose, framing guide, guides, equivalent full-frame focal length, photo overlay, one-click screenshots of the game's own render.
- **Video motion (beta)**: recognizes the motion, expressions and camera movement of a video frame by frame and plays it in GPose (camera-following or walking through the scene, several camera styles); several people at once; timeline corrections (keep bones changed in Brio as keyframes, copy and paste them to other frames); the video's music in sync.
- **Pose in the game**: *Edit in game* on the 3D tab lets you drag control points on the character in GPose — IK for hands and feet,
  elbow / knee direction, waist / chest / head turning, fingers, gaze; G to move / R to rotate, X / Y / Z axis lock (global or the bone's
  own axis, with direction guides), a filled wedge with degrees while rotating and centimeters while moving, X / Y / Z angles you can read
  and type in the panel; pin, mirror, symmetric editing, undo / redo. Edits are saved into the image's corrections. An illustrated tutorial
  opens the first time.
- **Hand snapping**: drag a hand near a body (yours or someone else's) and the palm settles on it with the fingers following the surface;
  *Place on body part* (experimental) places the hand on a clicked spot as a small refinement of your rough pose.
- **Convert to idle**: right-click a library image to turn its pose into a looping standing, sitting or dozing idle (pick the /cpose slot and races), keeping the original breathing, saved as a Penumbra mod.
- **Export** Brio `.pose` files.
- **Low-VRAM friendly**: Auto / GPU / CPU modes, the model is unloaded right after each recognition by default,
  and CPU mode uses no VRAM at all.
- **English and Simplified Chinese UI**, following the game client language by default.

## Requirements

- FINAL FANTASY XIV with Dalamud (API 15) and **Brio** installed and enabled
- Windows 10/11 64-bit
- For GPU inference: an NVIDIA GPU or a ROCm-capable AMD GPU (RX 9000, RX 7900 / 7800 / 7700 and others; the installer detects
  your GPU and picks the right build), with about **1.7 GB free VRAM** on NVIDIA (below 3 GB the model runs on the GPU in parts, slightly slower; version 0.10.0 and earlier need about 3 GB) or 3 GB on AMD.
  Without it, Posegraph runs on the CPU: about 3–20 s per image depending on the CPU, and about 4 GB RAM.
- About 10 GB of disk space for the backend (about 16 GB while installing)

## Installation

### 1. Backend (installer)

1. Download **[Posegraph-Installer.zip](https://github.com/extrant/Posegraph/releases/download/backend-components-1/Posegraph-Installer.zip)** (under 100 KB), unpack it and double-click `Install-Posegraph.bat`.
2. Choose the install location (English-only path), the compute mode (detected and recommended: NVIDIA CUDA 12.8 / 12.6,
   AMD ROCm or CPU) and the network, then wait for it to finish (about 3–6 GB). If it's interrupted, run it again to resume.
3. If the game isn't running when it finishes, the backend location is filled into the plugin settings.
   See the [installer notes](installer/README.md).

### 2. Plugin

Posegraph is not in the official Dalamud repository; install it from the custom repository:

1. In game: `/xlsettings` → *Experimental* → *Custom Plugin Repositories*, add
   `https://raw.githubusercontent.com/extrant/DalamudPlugins/main/pluginmaster.json`, tick it and save.
2. Search for **Posegraph** in the plugin installer and install it.

Alternatively, download `Posegraph.zip` from the [Releases page](https://github.com/extrant/Posegraph/releases), extract it
and add `Posegraph.dll` under *Dev Plugin Locations*.

### 3. First start

1. `/posegraph` opens the main window.
2. *Settings* → **Choose backend package folder…** → select the install folder (skip this if the installer already filled it in).
3. Click the **status dot** at the bottom of the main window's left navigation and then *Start backend*. Optionally enable *Start the backend when the plugin loads* in Settings.

### Updating

- **Plugin**: updates automatically through the plugin repository.
- **Backend**: after the plugin updates, *Settings* shows "Backend …, plugin …". When the backend is older,
  click the download button next to it. The plugin downloads the matching source from this repository's tag
  (`archive/refs/tags/vX.Y.Z.zip`) and replaces `backend\src`. Python packages and models that new features need are
  **components** (listed in `backend/src/posegraph/components.json`, files in the
  [backend-components-1](https://github.com/extrant/Posegraph/releases/tag/backend-components-1) release): missing ones are
  downloaded, checked against SHA-256 and unpacked into the backend folder, so older backends get face capture (about 64 MB) and
  depth (about 400 MB) with one click instead of a reinstall.
  The previous version is kept as `backend\src.bak` and restored automatically if the new one fails to start.
  If GitHub is unreachable, set a mirror prefix such as `https://gh-proxy.org/`.
  If downloads fail in the plugin, download and unpack the files by hand: see [Updating the backend by hand](docs/manual-update.md)
  (component archives can be shared between users; checksums included).
- When Python / PyTorch itself changes (the plugin tells you: the backend folder's `runtime.json` is older than what the new
  backend requires), after changing GPUs, or if the backend is broken: **run `Install-Posegraph.bat` again and pick the same
  folder**. It checks every file and only adds what's missing or replaces what's wrong.
- Source installs: update with `git pull` / checkout of the same tag.

## Usage

1. Enter GPose and select the actor (or pick one in the Recognize page's actor dropdown, which shows players, actors created in Brio
   and humanoid NPCs such as retainers).
2. Open the library (*Library* in the left navigation) and double-click an image, or drag an image onto the *Image* tab
   (jpg, png, webp, bmp, gif first frame, tiff, avif). Dragged images are not added to the library; after recognition,
   *Save to library* at the top of the Recognize page saves the image to the library together with your 3D / tuning corrections.
3. The first recognition loads the model (about 10–20 s); after that a recognition takes a few seconds.
   Results are cached by file content, so opening a recognized image again is instant.
4. Check the overlay (*Image* tab: green = detected skeleton, orange = FFXIV skeleton) and the *3D* tab.
5. Tune on the *Tuning* tab, read the *Hints* tab, then **Apply** (▶). Use the camera button to match the photo camera,
   the clock button to restore the pose from before the first apply, and the disk button to export a `.pose` file or save it to the
   Brio pose library.

### Edit in game

In GPose, open the 3D tab and click *Edit in game*; control points appear on the character. Click to select, drag for free mode;
with a point selected press G to move or R to rotate, X / Y / Z to lock an axis (first the character's left-right / up-down / front-back,
again for the bone's own axis, a third time to unlock), and type numbers directly. P pins, M mirrors; undo / redo with the buttons at the top.
*Done* saves into the image's corrections. The in-plugin *Tutorial* and [pose editor pages of the tutorial](https://extrant.github.io/posegraph/guide/en/editor/) cover everything.

### Library

- Images live in `Documents\Posegraph\Images` (imports, folder imports up to 500 images, and clipboard pastes are copied
  there; images already in the library are detected by content and not copied again). Existing folders can be added as
  sources without copying.
- Organize with subfolders, tags (search with `#tag`) and favorites; rename, move (also by dragging onto a folder) and
  delete to the Recycle Bin.
- Batch-recognize a selection; recognized images show a green check. Recognition results are cached in
  `Documents\Posegraph\Cache`.
- *Save to the Brio pose library* writes `.pose` files with a preview image and tags to `Documents\Brio\Poses\Posegraph`,
  where they show up in Brio's library (tick **Position** in the import options when loading, or kneeling, sitting and lying poses will float).

Library batches are recognized one image at a time by default. With *Settings → Recognition backend → Batch recognition concurrency (experimental)*
set to 2–8, several images in a batch share one model and run together (about 35% less time per batch on an RTX 4060 laptop, ~300 MB more VRAM);
single images and auxiliary views are always one at a time. The backend lowers the count to fit free VRAM / RAM, and falls back to one at a time
(with a single notice) if the shared model is unavailable. See [parallel recognition notes](docs/parallel-recognition.md).

The main window has a navigation on the left: Recognize, Characters (several actors, merge), Composition and Video are pages
that can be popped out into their own windows; Lighting and Library are separate windows. The status dot at the bottom sums up
Brio, GPose, IVCS (shown once an actor is selected in GPose), backend, VRAM and RAM and names the problem when something is wrong;
click it for details and to start / stop the backend.

### Settings

| Setting | Default | Notes |
|---|---|---|
| Language | Auto | Chinese if the game client is Chinese, otherwise the Dalamud UI language decides; English if neither is Chinese |
| Device | Auto | GPU when enough VRAM is free (about 1.7 GB on NVIDIA, 3 GB on AMD), otherwise CPU. *GPU* forces the GPU, *CPU* never touches VRAM |
| Batch recognition concurrency (experimental) | 1 | Batch recognition only; 2–8 share one model and run together. Effective next batch; 1 = one at a time |
| Unload model | Right after recognition | Frees VRAM/RAM for the game; the next recognition reloads the model (~5–10 s) |
| Keep MHR on the CPU | On | Saves ~750 MB VRAM in GPU mode, ~0.5 s slower |
| Auto-apply (bottom of the Recognize page) | On | Applies when you release a slider; turn off to apply manually |

### Races

| Skeleton group | Races | Status |
|---|---|---|
| Midlander-type ♂ | Midlander, Highlander, Miqo'te, Au Ra, Viera | verified in game |
| Elezen ♂ | Elezen | verified in game |
| Roegadyn-type ♂ | Roegadyn, Hrothgar | fixed in 0.3.2, awaiting a retest in game |
| Lalafell | Lalafell ♂ / ♀ | fixed in 0.3.2, awaiting a retest in game |
| Female skeletons | all | checked offline, awaiting a retest in game |

If the detected race is wrong (race-changing mods, Customize+ scaling), choose it manually in the race list next to the Recognize page's actor dropdown.
The choice is remembered per actor for the GPose session; switching between actors does not clear their poses in Brio.

The skeleton data comes from IVCS. Actors without the IVCS skeleton work too: the bend of each finger's third joint is
merged into the second, and the IVCS item in the status dot's panel turns yellow.

## Known limitations

- Single-image depth is ambiguous (e.g. a hand in front of or behind the head).
- No collision avoidance yet: Lalafell's raised arms can pass through the head, and Roegadyn/Hrothgar thighs can
  sink into the belly in high-knee poses.
- Very strong elbow flexion creases more than in-game animations (~145° vs ~130°).
- Jumping / airborne images are pulled to the ground unless *Snap to ground* is turned off.
- Several people in one image (merge mode) needs each person painted first (or an auto draft); when people are tightly packed or overlap, who is in front can come out wrong and needs fixing by hand.
- Video: fingers come straight from the recognition model and are often wrong for small or blurry hands - fix them with timeline corrections; for videos with cuts, select one continuous shot; motion and expressions get worse when the person is small in the frame.
- Facial expressions: sticking out the tongue isn't possible; a one-eyed wink and a squinting smile are sometimes confused; faces in illustrations are rarely found.
- The CPU mode speed depends heavily on the CPU (~10 s per image on a 20-thread laptop CPU with an older version; ~3 s on CPUs with AVX512_BF16, such as Ryzen 7000 and later).

## Building from source

### Plugin

```powershell
cd Posegraph
dotnet build -c Release      # output: Posegraph\bin\Release\Posegraph\latest.zip
```

The project uses `Dalamud.NET.SDK` 15 and `Brio.API`. For XIVLauncherCN the Dalamud path is picked up automatically.

### Backend (development install)

```powershell
cd backend
powershell -ExecutionPolicy Bypass -File scripts\setup_sam3d.ps1     # venv, CUDA/ROCm PyTorch, upstream source, weights (SHA256-checked)
.venv\Scripts\python -m posegraph.app                               # http://127.0.0.1:42430
```

Weights come from ModelScope by default (no login); `-Source hf` uses the official gated Hugging Face repository.
Environment variables (prefix `POSEGRAPH_`): `DEVICE` (auto|cuda|cpu), `PRECISION` (auto|bf16|fp16|fp32), `MHR_ON_CPU`,
`MIN_FREE_VRAM_MB`, `RELEASE_AFTER` (seconds, 0 = right away, -1 = keep), `PRELOAD`, `SAVE_SESSIONS` (save each recognition as an npz under `outputs/ui`), `PORT`, `BRIDGE_URL`, `SAM3D_REPO`, `SAM3D_CKPT`.
`RECOGNITION_PARALLELISM`: batch recognition concurrency (1–8, default 1; the plugin sets it before each batch). `DISABLE_PARALLEL=1` turns parallel recognition off entirely.

### Backend package

```powershell
powershell -ExecutionPolicy Bypass -File packaging\build_backend_package.ps1 `
    -Python C:\Path\To\Python311 -Venv backend\.venv `
    -Sam3d backend\third_party\sam-3d-body -Weights backend\checkpoints\sam-3d-body-vith `
    -Out D:\dist -Zip
```

It copies a regular CPython 3.11 install as a portable interpreter, the venv's site-packages, the backend source,
the SAM 3D Body source and weights, and the license files. The package is no longer published on its own: it is the
reference for the installer, and `packaging/make_installer_lock.py` generates `installer/lock.json` from a tested package
(see the [installer notes](installer/README.md)).

### Developer tools (`backend/scripts`, Chinese output)

| Script | Purpose |
|---|---|
| `photo_to_game.py`, `image_to_pose.py`, `push_pose.py`, `preview_overlay.py` | Command-line pipeline without the plugin UI |
| `verify_devices.py`, `bench_sam3d.py` | Compare CPU/GPU outputs, measure VRAM and speed (see `docs/benchmark.md`) |
| `build_retarget_data.py` | Regenerate skeleton data from IVCS `.sklb` files |
| `sample_frames.py` | Sample in-game animation frames (used to fit helper-bone rules) |
| `export_race_compare.py`, `blender_race_compare.py`, `build_body_extents.py` | Multi-race comparison scenes in Blender and body-size tables |

## HTTP interfaces

The plugin also runs a small local server (127.0.0.1:42429) used by the backend for camera matching and by the
command-line tools: `GET /status`, `GET /actors`, `GET|POST /pose?actor=N`, `GET|POST /camera`.
The backend (127.0.0.1:42430) exposes `GET /health`, `POST /sessions`, `GET /sessions/{id}/image`,
`POST /sessions/{id}/retarget`, `POST /sessions/{id}/camera`, `POST /model/load|unload|config`, `GET /races`, `GET /presets`,
`POST /shutdown`. Both listen on localhost only.

## Community & support

Everything in Posegraph is free; support is entirely optional. Questions or feature ideas are welcome in the community.

- Discord: <https://discord.gg/2z6KdPgacj>
- QQ group "Posegraph交流": <https://qm.qq.com/q/TGuxNR7auq>
- Afdian: <https://afdian.com/a/Sincraft0515>
- WeChat tip code:

<img src="docs/images/wechat-sponsor.jpg" alt="WeChat tip code" width="240">

In the plugin you find these under *Support* in the main window's navigation and in *Settings → About & support*.

## License

Posegraph's own code (plugin, backend, scripts) is licensed under the [MIT License](LICENSE)
(versions up to 0.3.8 were released under the PolyForm Noncommercial License 1.0.0).
Third-party components keep their own licenses; in particular, the SAM 3D Body code and weights the installer puts in the
backend are under Meta's SAM License.

## Credits

See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md). SAM 3D Body (code and weights) is © Meta and released under the SAM License;
the FFXIV skeleton data is extracted from Illusio Vitae Custom Skeletons.

FINAL FANTASY XIV © SQUARE ENIX CO., LTD. Posegraph is a fan-made tool, not affiliated with or endorsed by Square Enix.
