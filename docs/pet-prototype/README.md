# Skyreach pet creation plan

Keep creation separate from selection. Skyreach's chat tools already expose `list_settings` with group `general` and `change_settings` with `changes` entries containing `setting` and `value`. The `pet` choice resolves a catalog display name to a directory. An empty path defaults to DeepSeek Whale. See its [artwork notice](../../assets/pets/deepseek-whale/NOTICE.md) for provenance and unresolved redistribution rights. The other controls are `pet_idle_mode` (always, timed, never) and `pet_idle_seconds` (1–3600). These tools do not draw, import or play individual actions. See AppSettingsCatalog, PetCatalog and OverlayViewModel.

## Proposed on-demand skill

1. Advertise only a name and a single trigger sentence for creating a Skyreach pet. Load the standalone SKILL.md, action table and helpers only when invoked. Keep frame loops, validation logs and image bytes out of main chat. Return the candidate name, local preview and folder links, checks and any decision needed.
2. For a supplied image, check the intended subject and permitted use, identify silhouette, markings, colors and left/right details, and ask about hidden features only if needed. Separate the subject from the background and draw missing poses from a consistent model. For text, specify species, proportions, palette, signature detail and exclusions first. Proof a neutral pose and one extreme at overlay size before drawing the rest.
3. Stage a unique folder outside both catalogs. Pack frames, check dimensions, alpha margins, blanks, continuity and gaze order. Render a timed preview and test with temporary settings. After explicit selection, copy to a fresh child of the active config's pets folder, refresh choices, check for name collisions, apply by display name and read back. Preserve the previous choice for rollback. No skill or installation is part of this sample.

## Format and action sheet

The ChatGPT Pets validator tool advertises static sheet inputs in PNG or WebP, eight 192 × 208 cells across, 1536 × 1872 for v1 or 1536 × 2288 for v2. ChatGPT creation uses an upload session and service checks. Local loading does not establish service acceptance. Skyreach reads pet.json and a referenced bitmap, also decodes other formats and crops the first image by fixed coordinates. A successful manifest lookup alone cannot verify pixels. Use transparent unused cells and the frame durations in PetAnimations.All. The table describes Skyreach playback, including priority of error over listening, reading and processing.

| Row | Frames | Action | Skyreach trigger | Piplet direction |
|---|---:|---|---|---|
| 0 | 6 | idle | Rest | Breathe, blink once, settle fins |
| 1 | 8 | running-right | Drag right | Look ahead, trail tail left, alternate feet |
| 2 | 8 | running-left | Drag left | Reverse travel, keep pouch on viewer right |
| 3 | 4 | waving | No overlay trigger | Raise paw beside cheek |
| 4 | 5 | jumping | No overlay trigger | Compress, lift, tuck and land |
| 5 | 8 | failed | Error | Droop gills, wince and shake |
| 6 | 6 | waiting | Free mic hearing or dictation starting/listening | Cock head, lift gills toward sound |
| 7 | 6 | running | Reply pending or dictation finishing | Jog in place, bounce mail |
| 8 | 6 | review | Reading aloud | Look down and scan a letter |
| 9–10 | 16 total | gaze | v2 idle with nearby moving pointer | Start up, clockwise every 22.5°, eyes lead |

Piplet is a hatless apricot axolotl postal clerk. Keep the broad cream muzzle, three coral gill branches per side, dark plum outline and teal satchel legible at half size. Anchor standing feet and move joints separately. Keep the envelope seal gold and the forehead bare. For gaze, hold body and feet still. PetSprite returns to normal idle after five seconds without pointer motion. Drag overrides the underlying state until release.
