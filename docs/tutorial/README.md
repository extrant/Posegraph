# Posegraph tutorial

**English** | [简体中文](README.zh-CN.md)

This tutorial takes you from installation to putting a photo's pose on your GPose character, then covers the image
library, extra views, posing several characters, lighting, video motion and posing right in the game (pose editor, hand snapping). The numbers in each screenshot match the notes on its right.
If you only want lighting, you can use it without recognizing any photo ([section 14](#14-lighting)); it comes with more than 50 presets.
The UI screenshots are made with the [offline screenshot tool](../../tools/UiPreview); the sample photos are credited at the end.

**Results**: the tutorial's four sample photos recognized and put on an in-game character (Midlander male, with the photo's camera matched):

<table>
  <tr>
    <td><img src="images/ingame-wall.jpg" alt="Leaning on a wall" width="400"></td>
    <td><img src="images/ingame-arms-open.jpg" alt="Arms open" width="400"></td>
  </tr>
  <tr>
    <td align="center">Leaning on a wall</td>
    <td align="center">Arms open</td>
  </tr>
  <tr>
    <td><img src="images/ingame-sit-wall.jpg" alt="Sitting on a ledge" width="400"></td>
    <td><img src="images/ingame-kalaripayattu.jpg" alt="Martial arts leap" width="400"></td>
  </tr>
  <tr>
    <td align="center">Sitting on a ledge</td>
    <td align="center">Martial arts leap (two people in the photo; only the one in the air is posed here - use merge mode to pose both, see section 10)</td>
  </tr>
</table>

## Contents

1. [Before you start](#1-before-you-start)
2. [Set up the backend](#2-set-up-the-backend)
3. [The main window](#3-the-main-window)
4. [Recognize your first image and apply it](#4-recognize-your-first-image-and-apply-it)
5. [3D tab: check and fine-tune joints](#5-3d-tab-check-and-fine-tune-joints)
6. [Tuning tab: amplitude and corrections](#6-tuning-tab-amplitude-and-corrections)
7. [Hints tab](#7-hints-tab)
8. [Image library](#8-image-library)
9. [Extra views: fixing front/back depth](#9-extra-views-fixing-frontback-depth)
10. [Several characters: the character list](#10-several-characters-the-character-list)
11. [Camera matching, export and restore](#11-camera-matching-export-and-restore)
12. [Facial expressions (beta)](#12-facial-expressions-beta)
13. [Keeping Brio edits in the library](#13-keeping-brio-edits-in-the-library)
14. [Lighting](#14-lighting)
15. [Framing and screenshots](#15-framing-and-screenshots)
16. [Video motion (beta)](#16-video-motion-beta)
17. [Convert to idle](#17-convert-to-idle)
18. [Edit in game (pose editor)](#18-edit-in-game-pose-editor)
19. [Hand snapping and "Place on body part" (experimental)](#19-hand-snapping-and-place-on-body-part-experimental)
20. [Updates](#20-updates)
21. [FAQ](#21-faq)
22. [Community & support](#22-community--support)

---

## 1. Before you start

You need:

- FFXIV with Dalamud and **[Brio](https://github.com/Etheirys/Brio)** enabled
- The **Posegraph backend**: download [Posegraph-Installer.zip](https://github.com/extrant/Posegraph/releases/download/backend-components-1/Posegraph-Installer.zip), unpack it and double-click `Install-Posegraph.bat`.
  Choose the install location (an **English-only path** such as `D:\Posegraph-Backend`), compute mode and network, and wait
  for it to finish (about 3–6 GB). Your GPU is detected and a compute mode recommended. See the [installer notes](../../installer/README.md)
- For GPU recognition, an NVIDIA card or a ROCm-capable AMD card (RX 9000, RX 7900 / 7800 / 7700 and others) with about 3 GB of free VRAM; without one it runs on the CPU (about 10–20 s per image)

Install the plugin:

1. In game, type `/xlsettings` → **Experimental** → Custom Plugin Repositories, add
   `https://raw.githubusercontent.com/extrant/DalamudPlugins/main/pluginmaster.json`, tick it and save.
2. Search for **Posegraph** in the plugin installer and install it.
3. Type `/posegraph` to open the main window. The changelog pops up the first time; hold the "Hold to close" button to dismiss it.

## 2. Set up the backend

Click **Settings** in the main window's left navigation:

![Settings tab](images/en/tut-settings.png)

1. Click **Choose backend package folder…** and pick the folder the installer set up (it contains `python` and `backend`). If the game was closed while installing, the installer already filled it in.
2. "Paths OK" and "Up to date" mean you're set.
3. Click the **status dot** at the bottom of the navigation and then **Start backend** in the panel that opens. Tick "Start the backend when the plugin loads" in Settings so you don't have to every time.
4. Leave the device on **Auto**: it uses the GPU when there is enough VRAM and falls back to the CPU otherwise.

The status dot at the bottom of the navigation sums up Brio, GPose, IVCS (once a character is selected in GPose), backend, VRAM
and RAM: green "Ready" means you're set. When something is wrong it changes color and names the most important problem
(No Brio, Backend offline, Model error, low VRAM, an update available, Not in GPose…). Click it for the details of each item and
to start / stop the backend or preload / unload the model:

![Status dot](images/en/tut-status.png)

## 3. The main window

![Main window](images/en/tut-empty.png)

The navigation is on the left:

- **Recognize**: pick an image, recognize it, check and tune it, then apply it to the character (sections 4–7).
- **Characters**: one image per character, or the people in one group photo shared between several characters ([section 10](#10-several-characters-the-character-list)).
- **Composition**: framing guide, photo reference and screenshots ([section 15](#15-framing-and-screenshots)).
- **Video**: video motion ([section 16](#16-video-motion-beta)).
- **Expression**: take only the expression from another image and put it on your character ([section 12](#12-facial-expressions-beta)).
- **Lighting** and **Library**: the two items with ↗ are separate windows; click to open or close them and keep them next to the main window ([section 14](#14-lighting), [section 8](#8-image-library)).
- At the bottom: **Support** (community & support, see [section 22](#22-community--support)), **Settings** and the **status dot** (see the previous section).

Characters, Composition, Video and Expression have **Pop out** at the top right to turn them into their own window next to the Recognize page;
a popped-out window has a "Back to main window" button in its title bar. When the main window is narrow the navigation shows icons only.

On the Recognize page the top row holds tools (recognize again, save to library, extra views); the second row picks the **character to pose**,
the person in the image and the **race skeleton**. The race is detected from the character's appearance, so you rarely need to change it.
The bottom row has apply, camera matching, photo focal length, restore, export and "Auto-apply" (apply changes as soon as you release a slider).

## 4. Recognize your first image and apply it

1. Enter GPose and select the character to pose (or pick one from the dropdown in the Recognize page's second row).
2. Drop an image on the **Image** tab, or click the dashed area to pick one from the library. The first recognition loads
   the model (about 10–20 s); after that it takes a few seconds per image. Recognized images are cached and reopen instantly.
3. Check the overlay: **green** is the skeleton recognized from the photo, **orange** is the FF14 skeleton for your race.
   If they roughly line up, you're good.
4. Click **Apply** (▶) at the bottom left and the pose is on your character.

![Recognition result](images/en/tut-image.png)

The result (this one also used "Match camera" below, so the camera matches the photo too):

![After applying](images/ingame-wall.jpg)

Tips:

- For illustrations choose **Tuning → Preset → Illustration**; it tones down exaggerated head and neck proportions.
- Images dropped on the main window are not added to the library automatically; click "Save to library" at the top of the Recognize page if you want to keep them.

## 5. 3D tab: check and fine-tune joints

![3D tab](images/en/tut-3d.png)

- Drag to rotate, scroll to zoom, drag with the right or middle button to pan, double-click to reset the view. Looking from the side reveals depth problems you can't see in the photo.
- **Click a joint** to select it: three rotation rings appear on it (red, green and blue, one per axis; drag a ring to rotate, like in Brio), and sliders for that joint (manual offsets) appear below.

![Rotation rings](images/en/tut-rings.png)

- Yellow / red dots mark joints whose angles are outside the usual in-game range and may clip.
- When you're happy, click **Save correction** at the top left: the offsets and the Tuning tab's values are stored with this
  image and restored the next time you open it.
- **Edit in game** at the top of the tab lets you drag points on the character right in GPose, and **Tutorial** explains it with
  pictures; see [section 18](#18-edit-in-game-pose-editor).

## 6. Tuning tab: amplitude and corrections

![Tuning tab](images/en/tut-tuning.png)

- **Amplitude**: 1 = as in the photo, below 1 calmer, above 1 stronger. Right-click a slider to reset it.
- **Hand contact compensation**: keeps hands on the head, chest or hips (your race's proportions differ from the person in the photo).
- **Stance**: gravity correction (straightens the body when the photo's camera is tilted), snapping to the ground, and "Flatten planted feet" (feet standing on the ground are laid flat like in game; only the foot turns, the legs stay).
  **Turn off snapping for jumps and mid-air poses.**
- **Helper bones**: how strongly the skin helpers at elbows, knees, shoulders etc. follow.
- **Whole-body rotation / offset**: when the whole person leans or needs raising or lowering (someone sitting on a chair), rotate around the hips or move everything; camera matching turns and moves with the person, so the framing still matches the photo.
- New images start from the defaults; keep this image's values with **Save correction** at the top, which also tells you about unsaved changes.

## 7. Hints tab

![Hints tab](images/en/tut-hints.png)

Lists joints outside the usual in-game range; red is more serious than yellow. The buttons below apply the suggested amplitude.

Things the photo doesn't show, so the pose is a guess, are listed here too:

- **Hidden in the photo**: this arm or leg can hardly be seen; adjust it by hand if it looks wrong. Limbs that are simply outside the picture get one grey line.
- **Taken from above / below and not straightened**: the body will lean toward or away from the camera. If the person was upright, click **Straighten** next to it; if they really were bending, ignore it.
- **Hands very small in the photo**: their orientation may be off; use a larger original if you have one.

Images recognized before this version don't have the "hidden" hint until you recognize them again.

(The screenshot was made offline without a game character, which is why it also says the race could not be determined. You won't see that in game.)

## 8. Image library

Click **Library** in the main window's left navigation (it opens as a separate window).

![Library](images/en/tut-library.png)

- **Import** images (multi-select), whole folders, the clipboard, or drop files on the library window. Duplicates are detected by content.
- **Add folder** adds an existing image folder as a source (nothing is copied).
- Organize with folders, tags (search `#tag`) and favorites; rename, move, or delete to the Recycle Bin.
- A green check means the image has been recognized; select several and right-click → Recognize to batch them.
- **Sorting**: the drop-down left of the thumbnail size sorts by name, modified (the image changed or you saved corrections or lighting for it in Posegraph, whichever is latest) or added; the button next to it switches ascending / descending.
- **Double-click** opens an image in the main window; **right-click** has extra views, save to the Brio pose library and more.

## 9. Extra views: fixing front/back depth

The hardest thing to tell from a single photo is depth: is the hand in front of the body or behind it, is the leg raised
forward or to the side? If you have **the same pose from another angle**, attach it as an extra view. The plugin fuses it
automatically and only corrects depth; **the pose you see in the main image stays the same**.

In the library, right-click the main image → **Extra views** (or use the extra views button at the top of the Recognize page):

![Extra views menu](images/en/tut-aux.png)

- **Add from files** / **Paste from the clipboard**, or attach other images selected in the library. Extra views don't show up in the library grid.
- Images named "main-1", "main-2" are attached to "main" automatically when imported.
- The menu shows the detected camera angle (left / right / back / almost the same angle) and warns when an image doesn't match the main pose.
- Untick "Use extra views" on the 3D tab to compare.

What makes a good extra view:

| Good | Not helpful |
|---|---|
| A **side view** at about 90° | A back view (same depth axis as the front) |
| Full body, the same pose | Less than 30° from the main image |
| Camera roughly at eye level | Images where an AI changed the pose (you'll get a "doesn't match" warning) |

When generating a side view with AI, ask for "exactly the same pose, the same hands and feet on each side, a 90° side view with the camera at chest height", then check that left and right weren't swapped.

## 10. Several characters: the character list

Click **Characters** in the main window's left navigation. The list sits inside the main window; **Pop out** at the top right opens it as its own window (docked to the right of the main window by default) so you can see it next to the Recognize page.
The top of the window has two modes: **Split** (one image per character) and **Merge** (the people in one image go to several characters).

### Split: one image per character

![Character list](images/en/tut-split.png)

1. In GPose the list shows every character you can pose.
2. **Drag an image from the library onto the box** to the left of a character, one image per character.
3. Click **Apply all**: each image uses its own saved correction (or the defaults), and extra views are fused automatically.
4. To fine-tune one character, click **Edit**: the main window switches to the Recognize page with that character selected and its image open. Save the correction on the 3D tab when you're done.

Bindings only last for the current GPose session.

Three characters, one image each, after "Apply all":

![Several characters posed together](images/ingame-split.jpg)

### Merge: several people in one image

1. Open the group photo in the main window. When it finds two or more people, the Recognize page says so and "Characters" in the navigation gets a yellow mark: go to the Characters page and click **Merge** at the top (if Merge is already selected you go straight in).
2. Mark out each person, either way:
   - **Auto draft**: pick the detector next to it (Auto / Photo / Illustration) and click "Auto draft". It finds the people, recognizes them and turns the result into paint; then fix mistakes in the paint window.
   - **Paint**: open the paint window. Each person gets a layer; paint a rough area (the visible part plus the hidden part) and the painted area becomes that person's box. Rough is fine, but cover the whole person, including visible hands and feet.
3. Tick the people to recognize and click **Recognize (N)**: they are recognized together with the same image and camera.
4. Pick a GPose actor for each person and click **Apply all (N)**.
5. To fine-tune one person, click **Edit** on their row: the main window switches to them, and each person keeps their own adjustments.
6. Tick **Replicate positions** to place them as in the photo; you can set one person as the position base (their actor stays put and the others are placed around them).

If the group comes out tilted, fix it with the overall rotation / offset on the Adjust tab, or click bones to fix them. If the backend says it is too old for merge mode, update it on the settings tab and restart it.

## 11. Camera matching, export and restore

Buttons at the bottom of the main window:

- **Match camera** (camera icon): moves the GPose camera to the photo's position, distance and angle. Needs the Posegraph HTTP service (Settings, on by default). Clicking it offers three options:
  - **Normal**: matches the photo as it is.
  - **Roll right / roll left**: for portrait shots. The game keeps rendering in landscape and the camera rolls 90° (ReShade's SSAO and depth of field don't break the way they do in portrait mode), so the photo's width spans the game's height and the person fills the screen.
    With roll right the person's head points left in the game, with roll left it points right; the framing guide and photo reference lie down with it, and screenshots are turned back upright. The composition window shows which mode is on and can switch back to normal.
- **Photo focal length** (the button such as "25mm" next to Match camera): the full-frame equivalent focal length used for recognition; camera matching takes its angle of view and distance from it.
  A photo's EXIF focal length is used when present, otherwise the depth model estimates it from the image; close-ups and plain studio backdrops are often guessed too wide, and long-lens portraits aren't recognized as such.
  If the person looks distorted or the matched camera is too wide, pick 24 / 35 / 50 / 85 / 135mm or type one in: the photo is recognized again with it and saved in the recognition cache, so it stays next time; "Auto" switches back.
- **Restore** (clock icon): goes back to the pose before the first apply.
- **Export** (disk icon): export a `.pose` file, or save to the Brio pose library (with preview and tags). When loading it in Brio, tick **Position** in the import options, or kneeling, sitting and lying poses will float.

After matching, the status text at the bottom of the Recognize page shows the camera position and framing error (0.4 cm and 6.2% here):

![Camera matching](images/ingame-arms-open.jpg)

## 12. Facial expressions (beta)

Turns the expression in the photo into the game's face bones: eyes closing or squinting, brows, mouth corners, open or crooked
mouths and gaze follow the photo's actual amount, up to what each part of the face can move in game, so nothing gets distorted.

**The first time**, type `/posegraph facedump` in game (or click "Export game expression data")
to export the game's own expression animations once (a minute or two).

### Only the expression: the Expression page

For when the pose is done and you just want a different face. Click **Expression** in the main window's left navigation:

1. Pick the character and drop in the image whose expression you want (or browse, or paste from the clipboard). Faces are found automatically; with several
   faces, click another box on the image. If none is found, or for illustrations, frame the face yourself by dragging a box.
2. Once a face is found it goes onto the character's face; **the body pose doesn't change**.
3. Adjust **Strength** and the parts below it; unticked parts keep the character's own look. **Mirror** swaps left and right;
   **Complete side views** copies the visible half when the far half of a turned face can't be seen.
4. **Restore expression** puts back the face from before the first apply. After changing the pose, or editing the face in Brio, click **Apply again**.
5. **Save to library** stores it in the library's "Expression" category (separate from pose images); double-click it later to use it again.

### Together with the pose: the Tuning tab

Uses the expression of the same image the pose came from:

1. On the Tuning tab open **Facial expression (test)**, tick **Apply to character**, then apply.
2. **Per-part weights (recommended)**: eyelids, brows, mouth, jaw and gaze can be tuned separately. Adjust just the part that looks off,
   which works better than the overall "Strength": e.g. raise "Jaw" if the mouth doesn't open enough, lower "Gaze" if the eyes wander. Right-click a slider to reset it to 1.
3. **Head follows face**: face capture corrects the head direction, so tilted and turned heads are more accurate. 0.5 by default (half each);
   0 uses only the whole-body recognition, 1 follows the face fully. This works even with expressions off, and shows how far the face and the recognized head differ.

Not possible yet: sticking out the tongue (the game's animations never move it, and face capture can't measure it); a one-eyed wink and a
squinting smile are sometimes confused. Face capture rarely finds faces in illustrations and then simply isn't used.

## 13. Keeping Brio edits in the library

If you rotate bones in Brio after applying a pose, the Recognize page shows "Detected N bones changed in Brio" at the top:

- **Keep as correction and save to library** turns the edits into joint offsets on the 3D tab (the same thing as dragging bones there)
  and saves them in this image's correction. They come back the next time you open the image, re-applying after changing Tuning values
  no longer wipes them, and you can keep fine-tuning them on the 3D tab.
- **Ignore** takes the current pose as the new baseline; you'll be told again only after further edits.

Poses changed with "Edit in game" ([section 18](#18-edit-in-game-pose-editor)) are saved into the correction as soon as you click
"Done"; you don't need this bar for them.

Only body bone rotations are kept. Face bones and bone positions or scale are not; helper bones such as shoulders and elbows follow their
main bones automatically, so edits to helper bones alone can't be kept either.

## 14. Lighting

Click **Lighting** in the main window's left navigation to open the lighting window (a separate window you can keep next to the main window).
**It works without recognizing a photo**: enter GPose, select a character and click a setup to light it. Lights are placed relative to the
character and the camera.

![Lighting](images/en/tut-lighting.png)

The window has three parts from top to bottom: setups → light list → the selected light.

**Setups**

- Tabs: **Portrait** (Loop, Rembrandt, Butterfly, Split, Three-point, ID photo…), **Cinematic** (Low key, Neon tubes, Film noir, Teal & orange,
  Concert…), **Scenes** (Golden hour, Moonlight, Adventurer's campfire, Rainy neon street, Cathedral window, Police lights, Thunderstorm, Disco…),
  **Experimental** (shows how to use the new fixtures) and **Mine** (your own setups) - more than 50 built in. The ball on each card shows how the
  setup lights a face; the search box on the right finds setups by name or description.
- **Match the photo**: estimates where the key light comes from, how hard it is, how warm or cool, and the light ratio from the shading on the
  face in the main window's photo, and places the lights to match. Without a face it uses the bare skin on the body, and with little bare skin it
  forces a rough estimate from the shading on the clothes. The first click per photo takes a few seconds.
- **Photo colors**: keeps the lights where they are and only recolors them from the photo; if the photo's background isn't dark, a background
  light aimed behind the character is added.
- **Overall brightness** and **Warm / cool** under the cards change every light; **More** adds light distance, fill (lower fill gives a higher
  light ratio; turn it down when the scene itself is already bright) and "Reset to default". Right-click a slider to reset just that one.
- On the **Mine** tab, type a name and click "Save as my setup" to keep the current lights (including per-light changes) for any map or spot.

**Light list**

One row per light: the eye turns it on or off, the swatch is its color, its type follows the name, and the number is its brightness (drag left /
right, double-click to type). The crosshair is **Solo** (light only this one to see its effect); "…" restores or deletes the light (changed lights
get a * after their name). Click a row to adjust that light below.

- **Add light**: key, fill, rim, hair light, kicker, top light, under light, catchlight, background, ambient or color accent, plus ready-made
  fixtures: **Light tube**, **Softbox**, **Beauty dish**, **Hard spotlight**, **Window light** and **Practical light** (desk lamps, lanterns).
  With no lights yet you can start from scratch one light at a time. With several people the light goes to the set chosen under "Adjust"
  (every set when adjusting all sets together).
- **Reset whole setup**: goes back to how the setup was when applied. Lights built from scratch have no original until you save them as your
  own setup; after that, resetting goes back to the saved version.

**The selected light**

- **Type**: point (glows in every direction), spot (a cone), flat (a square of parallel light) or light tube (a long glowing tube that leaves a
  long streak in the eyes); **Shadows** makes it cast shadows (costs performance).
- **Direction ball**: drag the dot to change where the light comes from (seen from the camera, right is the right of the picture). Filled means
  the light is in front of the character, hollow means behind; the button below switches front and back.
- **Distance**, **brightness** and **color**: "Color temperature" (drag the K value; overall warm / cool applies) or "Custom color" (pick
  anything, with preset swatches below). Clicking a swatch under "Photo colors" applies that color to the selected light.
- Three folds below, each showing its current value on the right:
  - **Light shape**: reach (linear: reaches far into the background, like a big window; square: a real lamp; cubic: only nearby, like a candle
    or desk lamp), beam angle and edge softness; flat lights can also rotate and throw the beam at a slant (light slanting in through a window);
    light tubes set their length and orientation.
  - **Pattern**: gobos, see the next subsection.
  - **Effects and advanced**: flicker, pulse, orbit, color cycle, **Alternating strobe** (the lights of a set take turns, like red and blue police
    lights) and **Lightning** (dark most of the time, a burst of flashes every few seconds); plus scenery shadows (experimental) and a
    specular switch (turn it off for fill and ambient lights to brighten without extra reflections).

> **Warning**: alternating strobe and lightning flash quickly and may trigger photosensitive epilepsy. Please don't use them if you are
> sensitive to flashing light, and take care when sharing screenshots or recordings.

![The selected light with a custom color](images/en/tut-light-color.png)

**Buttons along the top**

- **Undo / redo**: the ↶ / ↷ buttons in the window; the lighting and 3D lighting windows share one history. Posegraph doesn't use
  Ctrl+Z: Brio uses it too and would undo your camera.
- **Re-place**: after the character moves or changes pose, click to re-read the face position and direction.
- **Place lights on screen** (pointing hand): drag lights right in the game view. Drag a light to circle the face, Shift+drag to change its
  distance; click a light to select it and drag the selected light's diamond to aim it. The mouse wheel stays with the game.
- **3D lighting** (cube): a separate window docked to the right of the lighting window that shows every light, the character and the camera:
  drag a light to move it, drag the diamond to turn the light head; switch between camera view, front, side and top. The ball at the top right
  previews the lighting ratio.
- **Save to this image** (disk): stores the current lights with the main window's image; they are restored whenever that image's pose is
  applied. Saved lights can be updated or deleted.
- **Options** (cog):
  - **Follow camera**: the lights turn with the camera; **Follow character**: they are placed again when Posegraph changes the character's
    pose or the character is moved or turned.
  - **Light area**: face / half body / full body. "Auto" (the default) follows how much the game camera shows; for larger areas the lights move
    further away and widen so the whole character is lit.
  - **Light who**: one person (only the character chosen in the main window); as a group (one set of lights covering everyone, for consistent
    light); each person; auto (people within about 2.5 m share a set, people further away get their own). With many people and lights, the
    groups furthest from the camera are left unlit first (the window says so). With several sets, pick one under "Adjust" to change only that
    set; "Same as the other sets" undoes the separate changes.
  - **Remove all lights** (can be undone).

Status messages appear in the lighting window's title bar. Lights are removed automatically when you leave GPose.

### Gobos (projected patterns, experimental)

Spot and area lights can have a patterned slide in the middle of the beam (a gobo or cucoloris in photography) that casts windows,
stained glass, blinds, dappled leaves and more. Pick one directly in the selected light's **Pattern** fold, or click
the button next to it to open the **gobo window**: "Pick a pattern" shows thumbnails, "Adjust the slide" fine-tunes it. The gobo window
places itself next to the lighting window and remembers where you move it. The slide sits between the light and the character,
so adjusting it never moves, turns or dims the light itself.

![Gobo window](images/en/tut-gobo.png)

- **Apply to**: which light gets it (the one selected in the lighting window by default); "Remove" takes the gobo off that light.
- **Thumbnails**: curated Windows, Stained glass and Light patterns, plus "More game textures". Under "Custom images", "Open folder" opens
  Documents\Posegraph\Gobos; put your own images there (PNG, JPG, BMP, WEBP, TIFF): white lets light through, black blocks it, colors
  cast colored light. "Thumbnails replace:" chooses whether a click replaces the main image or the overlay; you can also right-click a
  thumbnail and choose. A GIF among your custom images can be played like a projector: tick **Play GIF** in the lighting window's "Pattern" fold.

![Adjust the slide](images/en/tut-gobo-adjust.png)

- **Preview on the left** (Adjust the slide): "3D" shows the light, the beam, the slide (teal frame, the short line marks its top) and what lands on the character;
  drag to orbit, scroll to zoom. "Flat" shows the whole beam the light casts: drag to move the slide, scroll to resize, right-click to recenter.
- **"Slide" tab**:
  - **Position**: how far the slide is from the light (0% at the light, 100% at the character). At the same size, closer to the light means
    a bigger pattern; with blur on, closer to the light also means softer.
  - **Width / Height**: the slide's size in meters, automatic by default (just covers the beam). The chain button locks the ratio; unlock it to
    stretch one side; "Original ratio" restores the image's own ratio.
  - **Move / Rotate**: shift the slide left / right and up / down, or turn it around the beam.
  - **Tilt up/down / Tilt left/right**: tilt the slide around its own horizontal / vertical center line; the pattern gets a perspective,
    trapezoid shape (hovering a slider draws the axis as a yellow line in the preview). "Stand up" makes the slide vertical to the ground and
    facing the light, like a window or a screen; "Face light" makes it square to the beam (both tilts back to zero).
  - **Blur**: simulates the size of the light; bigger means softer shadow edges. **Slide transmission**: lets a little light through even
    the black parts.
  - **Tile**: repeats the slide endlessly; **Block outside slide**: off, light passes normally around the slide; on, light only comes through
    the slide.
- **"Layers" tab** (like the Photoshop layers panel): the main image at the bottom, the overlay on top. 27 blend modes (Multiply, Screen,
  Overlay, Soft light, Color…); hover a mode in the list to preview it first. Opacity and the overlay's own size, move, rotate, invert and tile
  are all adjustable; the buttons on the right swap the layers or remove the overlay. With the overlay selected, dragging in the flat preview
  moves the overlay (blue frame).

![Layers](images/en/tut-gobo-layers.png)

- "Reset all" restores every slide and overlay setting; every change can be undone with the undo button.
- The gobo window only shows while the lighting window is open; while you drag a slider the light gets a small draft image, and the full one
  after you let go.

## 15. Framing and screenshots

Click **Composition** in the main window's left navigation; **Pop out** at the top right opens it as its own window.

![Composition and screenshots](images/en/tut-composition.png)

- **Auto compose** looks at the character's current pose and picks the framing, angle and focal length, avoiding walls. It only moves the camera, never the character.
  **Try another** gives a different kind of shot; **Restore camera** puts back the camera from before the first auto shot. To choose and fine-tune shots yourself, open **Pick the shot yourself** below.
- **Show framing guide** draws a frame of the chosen aspect ratio over the game, dims the outside and can add guides such as the rule of thirds; switch between landscape and portrait.
- **Fit to photo** takes the ratio and orientation from the photo; with the photo ratio you can still force landscape or portrait (the ratio is flipped and part of the photo is cropped). "Photo reference" overlays the photo inside the frame so you can line up the camera; you can also overlay the skeleton recognized from it.
- In GPose it shows and sets the **equivalent full-frame focal length** (the 35 mm, 85 mm photographers talk about).
- **Screenshot** captures the game's own render inside the frame, saved to Documents\Posegraph\Screenshots by default; the button next to it opens the folder. The screenshot folder and "Compatibility mode" are under the cog on the right (turn it on if the game crashes when you shoot; it also captures ReShade).
- When the camera was matched with roll right / roll left (see section 11), the framing guide and photo reference lie on their side and screenshots are turned back upright automatically; the page shows a note, and "Back to normal" only changes the guide and screenshots.

## 16. Video motion (beta)

Recognize the motion in a video frame by frame and play it in GPose like an animation, then correct it. Click **Video** in the main window's left navigation; **Pop out** at the top right opens it as its own window. The page follows three steps: ① open a video or clip, ② choose the range and people and start, ③ play and correct.

**Recognize**

1. "Open video…" (mp4 / mov / webm / mkv / avi). The first 10 seconds are selected by default: scrub to where you want and click "Set start" / "Set end".
2. Scrub to a frame where the person is clear, click "Find people" and click the person in the frame. For couple dances, hugs or sparring you can **pick several**: the first one is the lead, then choose a game character for each.
3. Pick the "Frame rate": 5 / 10 fps is enough for slow motion, use 15 / 30 for fast dancing. "Smoothing" removes frame-to-frame jitter; too much makes fast moves sluggish.
   Tick "Expression" to capture the face frame by frame (more conservative than for photos).
4. "Recognize". The backend works through the frames (about half a second per frame on GPU, so a one-minute video at 10 fps takes about 5 minutes). You can close the window; the clip is saved and loaded when it's done.
   Clips are saved in Documents\Posegraph\Clips; open them again with "Open clip…".

**Play**

- Enter GPose, choose the character and press play. "Music" plays the video's music (or an audio file with the same name in the same folder) in sync.
- **Follow**: the character stays in place and the camera moves with the video's framing every frame - handheld and tracking shots look closest to the original.
- **Walk**: the character moves through the scene like in the video, feet planted. "Shot" offers Original camera, Fixed camera, Smooth follow or Fixed-point pan;
  "When the actor is off screen" can replace the parts where the original camera looks away with an automatic camera.
- **Camera adjustments**: dolly, zoom, shift, orbit, tilt and roll; the "Tracking point" sets whether the automatic camera aims at the head, chest, hips or whole body; "Keep whole body in frame" keeps raised hands and kicks in frame.
  Saved per clip.
- When the playing character's race or body changes (Glamourer), the clip is rebuilt for the new skeleton automatically, without recognizing again.
- "Save current frame to Brio pose library" saves the frame on screen as a Brio pose.

**Timeline corrections**

Fix what recognition got wrong (fingers especially) by hand; corrections are saved in the clip and kept when rebuilding for another race. Open "Timeline corrections" below the player:

1. Pause on the frame to fix and move bones directly in **Brio**.
2. The panel says "The pose at x s was changed in Brio"; click **Keep as correction** and that frame becomes a keyframe (a diamond on the track). "Revert" discards the change.
3. Select a keyframe to change its "Range": **Ease in and out** (over the transition time on each side: fully corrected close to the keyframe, then blending back to the original motion)
   or **Hold to next** (held until the next keyframe of these bones). You can also remove the correction on a single bone.
4. **Copy correction** copies the selected keyframe's change, which follows the original motion wherever you paste it; **Copy pose** copies how a bone group looks on the current frame
   (left hand, right hand, both hands, arms, head and neck, whole body) and pastes it as is - use this when you need the same hand gesture many times.
5. **Paste to current frame**, or mark a range with "In" and "Out" and **Paste to range**: held across the range, fading out after the out point.
6. On the track, click empty space to jump to that frame, drag a diamond to move it, right-click a diamond to copy or delete it; undo if you change your mind, redo if you undid too much.

Each change only rebuilds the affected frames (a few dozen frames take a second or two). The first correction after opening an older clip rebuilds the whole clip once to read the character's current bone lengths.
Face bones and helper bones such as shoulders and elbows can't be kept (helper bones follow the main bones automatically).

Current limits: fingers come straight from the recognition model and are often wrong for small or blurry hands - fix them with timeline corrections; for videos with cuts, select one continuous shot;
when the person is small in the frame (wide shots), motion and expressions get worse.

## 17. Convert to idle

Turns the pose of a library image into an idle that loops while your character stands, sits or dozes, saved as a Penumbra mod
(Penumbra required). It uses the image's saved correction, so fine-tune it on the 3D / Tuning tabs first.

![Convert to idle](images/en/tut-idle.png)

1. Right-click the image in the library and choose **Convert to idle…**.
2. Pick the **Type** (standing / chair sit / ground sit / doze) and the **Slot**: "default" is the one used without `/cpose`, the numbers are the `/cpose` variations.
3. Tick the races to **build for** (male and female separately); your current character's race has a *. Some races borrow another race's animation for a slot, and the window tells you which race changes too.
4. Click **Preview position**: the side / front views on the right loop the motion, grey is the original animation and teal the result. Scroll to zoom, drag to pan, double-click to reset; "Preview zoom" only exaggerates the motion in the preview so the breathing is visible.
5. Adjust the position if needed: **forward / back, up / down, left / right** (cm) move the body, **lean, turn, tilt** (degrees) rotate it around the pelvis. Sitting and lying poses put the pelvis where the original animation has it (so they sit on the chair); standing poses are put on the floor automatically.
6. **How much each part follows the original**: 0% holds the pose, 100% moves like the original. By default only the torso breathes and arms, legs and pelvis stay still (the original's arm swings and weight shifts look odd on another pose and make the feet slide).
7. Enter a **Mod name** and click **Build and enable**. A taken name makes a new "Name 2"; saving the same image again overwrites the mod you just made; tick "Add to an existing mod with the same name" to collect several slots in one mod.

Switch to that pose in game (use `/cpose` for standing) to see it. In Penumbra the mod has one group per race and one option per slot, so each can be turned on or off or deleted.
Facial expressions aren't part of the idle; other players only see it through a sync plugin such as Mare.

## 18. Edit in game (pose editor)

When a recognized pose is almost right, you don't have to fix it on the small stick figure of the 3D tab: drag points on the
character right in the game. Enter GPose, select the character and click **Edit in game** at the top of the **3D tab**. A set of
dots (control points) appears on the character and the editor panel opens in the main window. An illustrated tutorial opens the
first time (hold its button for 5 seconds to close it); open it again any time with **Tutorial**.

![Editor panel](images/en/tut-editor.png)

**Control points**

- **Blue** are hands and feet: drag one and the whole arm / leg follows (IK). **Green** are elbows and knees: which way they bend.
  **White** are pelvis, waist, chest, neck and head: waist / chest / neck / head turn toward the mouse, the pelvis moves the whole body.
  **Purple** are shoulders and toes.
- Selecting a hand shows its five finger points: drag a fingertip toward the palm to curl, outward to straighten. Selecting the head
  or neck shows the gaze point; drag it to change where the eyes look.
- The **neck** point (below the back of the head) turns only the neck and the head follows; the **head** point turns neck and head
  together. If this character has Brio's "Face control" on, the game turns head, neck and gaze toward the camera every frame and
  your changes get turned back: switch it off in Brio first.
- A dot turning yellow / red means the joint is beyond the usual range of game animations; tick "Keep within normal range" to limit it.

**Controls**

- **Click** to select (an orange ring appears), **press and drag** for free mode. Hold Shift while dragging for fine control;
  right-click cancels the drag.
- With a point selected press **G to move** or **R to rotate**, then move the mouse; left-click or Enter confirms, right-click or Esc
  cancels. You can type a number: centimeters for moving, degrees for rotating (e.g. R, Z, 9, 0 turns 90° around Z).
- **P** pins the selected hand / foot (square marker; it stays put when the body moves; both feet are pinned by default), **M** mirrors
  this side to the other, "Symmetric editing" moves both sides together. **Esc** deselects.
- The row at the top of the main window: **Done** (green), **Undo / Redo**, **Discard** (red), **Tutorial**. Undo / redo are buttons
  only, not Ctrl+Z: Brio uses Ctrl+Z too and would undo your free camera.
- Click **Done** when finished: the edits are saved into this image's correction (joint rotations, the whole-body position and the
  gaze) and come back the next time you open it. **Discard** (click twice) throws away all edits of this session and puts the
  character back.

**Axis lock and direction guides**

During G or R, press **X / Y / Z** to lock an axis. A direction guide is then drawn:

- **The first press is the global axis (solid line)**: X is the character's left / right, Y up / down, Z front / back, no matter how
  the bone is tilted.
- **Pressing the same key again uses the bone's own axis (dashed line)**: it follows the bone's orientation, e.g. twisting the wrist
  along the forearm. A third press unlocks.
- A guide line runs across the screen, and next to the point the three directions of that set of axes are drawn (red X, green Y,
  blue Z); the locked one has an arrow and a "+" on its positive side, with a label saying which kind of axis it is.

![Axis lock: global or the bone's own](images/en/tut-editor-help.png)

**Reading and typing angles**

- While rotating, a circle is drawn around the point and the filled wedge is the angle turned, labeled in degrees; while moving, a
  dashed line goes back to the start with the distance in cm. Next to the mouse you also see how much X / Y / Z changed.
- With a point selected, **Rotate X / Y / Z** in the panel are the bone's current angles (relative to its parent bone; X first, then Y,
  then Z). Drag a number left / right to adjust it or Ctrl+click to type; it can be undone like R.

The editor saves into the image's correction through the backend: after a plugin update click **Update backend** in Settings,
otherwise the gaze and the whole-body position can't be saved.

## 19. Hand snapping and "Place on body part" (experimental)

Touching a face, a hand on a shoulder or the hip, holding someone's arm... poses where a hand rests on a body are hard to recognize
from a single photo. The editor has two ways to put the hand there:

- **Hand snapping**: with it ticked, drag a hand near a body (yours or another character in GPose) and the palm settles on it while
  the fingers follow the surface; hand and fingers don't sink in. The small green circle marks the contact. Hold Alt while dragging to
  toggle it temporarily. **Fit** goes from "Loose" (a small gap) to "Pressed" (palm and finger pads press into the skin a little);
  soft areas such as the buttocks, chest, belly and thighs are pressed a bit more automatically.
- **Place on body part…** (experimental, yellow exclamation mark next to the button): select a hand, click it, move the mouse over a
  body to highlight the part under the cursor, and click; the hand places itself there. Esc or right-click cancels.

Recommended use of "Place on body part": **first pose the hand roughly near the spot with the palm facing it, then click
"Place on body part"**. It only refines your pose, keeping your hand direction and elbow as much as possible with the elbow hanging
naturally; it moves only that arm and never bends or turns the body. When the spot is out of reach, or only reachable by twisting the
wrist / shoulder unnaturally, nothing moves and the status text at the bottom of the main window explains why (e.g. use the other hand, move the two closer, pose the
hand roughly there first). Not happy? Click "Undo" at the top.

While a hand rests on a surface, **P** pins it to the surface (diamond marker): on your own body the hand then follows when you turn
the chest or bend over.

## 20. Updates

- **Plugin**: updates automatically through the plugin repository. The changelog pops up the first time you open the main window after an update.
- **Backend**: after a plugin update the Settings tab shows the backend version. When it's older, click the download button next to it:
  it downloads the matching backend code and **adds whichever components new features need (face capture about 64 MB, depth about 400 MB)**,
  verifying each download, so you never need to reinstall the backend. The backend is stopped first and restarted afterwards; if the new
  version doesn't start, the old one is restored. If GitHub is unreachable or slow, fill in a download mirror prefix; if a download breaks,
  just click again — finished components aren't downloaded twice.
- **Downloads fail in the plugin**: download the files from GitHub in a browser or get the archives from a friend and unpack them into the backend folder yourself; see [Updating the backend by hand](../manual-update.md).
- **Python / PyTorch needs replacing (the plugin tells you), you changed GPUs, or the backend is broken**: run `Install-Posegraph.bat` again and pick the same folder; it only adds what's missing and replaces what's wrong.

![Changelog](images/en/tut-changelog.png)

## 21. FAQ

**Recognition is slow / not enough VRAM**
Keep the device on Auto; with less than 3 GB of VRAM it uses the CPU automatically. CPU recognition takes about 10–20 s
per image, and recognized images are cached. Setting "Unload model" to "Keep loaded" saves the loading time but keeps the VRAM or RAM in use.
"Fast recognition" is on by default (about 0.6 s for one person). "Depth-assisted recognition" makes the focal length and floor more accurate
but adds about 0.5 s per image and about 1.3 GB of peak VRAM; turn it off if your machine is tight.

**The backend closes right after starting, and the log says "Cannot create thread" or "System error #1455"**
Windows has run out of memory including virtual memory (the game alone takes over 10 GB). Enlarge the page file or set it to
system-managed, or restart the game and close programs you don't need before recognizing.

**Hands go into the body / don't reach the head**
"Hand contact compensation" on the Tuning tab keeps contact; try a larger "Full effect" distance. Otherwise drag the hand there with
"Edit in game" and let hand snapping or "Place on body part" put it on ([section 19](#19-hand-snapping-and-place-on-body-part-experimental)),
or select the joint on the 3D tab and adjust it by hand.

**"Place on body part" does nothing and says it can't reach / turn**
It moves only that arm and never bends the body or twists joints to get there. Use the other hand, or pose the hand roughly near the
spot with the palm facing it first.

**G / R do nothing in the editor**
Click a point first to select it (orange ring); while a text box of the game or another plugin has focus, keys go to that box.

**A leg or arm points the wrong way front/back**
That's the depth ambiguity of a single photo. A side view as an extra view fixes it best; you can also adjust it on the 3D tab.

**A jump gets pushed to the ground**
Tuning → Stance → turn off "Snap to ground".

**Wrong race**
Pick it manually in the race dropdown at the right of the Recognize page's second row (happens with race-changing mods or Customize+).

**Fingers are off**
Fingers are more accurate with the IVCS skeleton. Without it the IVCS item in the status dot's panel is yellow and the third finger joint's bend is folded into the second.

More questions? Ask on [Discord](https://discord.gg/2z6KdPgacj), in the [QQ group](https://qm.qq.com/q/TGuxNR7auq) or open a [GitHub issue](https://github.com/extrant/Posegraph/issues).

## 22. Community & support

Everything in Posegraph is free; support is entirely optional. In the plugin, click **Support** at the bottom of the main window's navigation
or **About & support** at the bottom of Settings:

![Support Posegraph](images/en/tut-support.png)

- Discord: <https://discord.gg/2z6KdPgacj>
- QQ group "Posegraph交流": <https://qm.qq.com/q/TGuxNR7auq>
- Afdian: <https://afdian.com/a/Sincraft0515>
- WeChat tip code: scan it in the "Support Posegraph" window

---

### Sample image credits

The sample photos are CC0 (public domain) from Wikimedia Commons, downscaled:

| File | Original |
|---|---|
| `images/sample-lean-wall.jpg` | [Arkansas woman poses (Unsplash)](https://commons.wikimedia.org/wiki/File:Arkansas_woman_poses_(Unsplash).jpg) |
| `images/sample-sit-wall.jpg` | [Smile in Air (Unsplash)](https://commons.wikimedia.org/wiki/File:Smile_in_Air_(Unsplash).jpg) |
| `images/sample-arms-open.jpg` | [Woman posing by drainpipe (Unsplash)](https://commons.wikimedia.org/wiki/File:Woman_posing_by_drainpipe_(Unsplash).jpg) |
| `images/sample-kalaripayattu.jpg` | [Kalaripayattu mock combat in rural Kerala](https://commons.wikimedia.org/wiki/File:Kalaripayattu_mock_combat_in_rural_Kerala.jpg) |
