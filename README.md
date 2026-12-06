# GoldPlus

Jewelry design tools for **Rhino 8**: 44 commands with dark, live-preview windows, a toolbar, and help pages for each command.
It runs next to Grasshopper Gold and changes nothing in it.

Описание на русском: [README.ru.md](README.ru.md)

![Toolbar icons](docs/icons.png)

## What it does

| Area | Commands |
|---|---|
| **Rings** | ring size circle (RU / EU / US), size of an existing ring, ring blank (circle + its unrolled length), bracelet / shank resizer, cathedral shank, **shank from a library of 126 cross-section profiles**, engraving along the inside of a ring |
| **Gems** | gems along a curve (round, oval, pear, marquise, princess, emerald), prong builder (3–64 prongs, e.g. 12-prong Georgian setting), **prongs in line** (shared prongs between neighboring stones of a row on both sides plus end pairs, edited by hand in the viewport — drag a prong and see its grip on the stone, drag handles for thickness, height and depth — with a side panel: shared or double prongs, one or both sides, 1–3 end prongs, round/ball/flat/pointed heads, taper, lean, minimum gap, a bottom rail around the stones, seat cut, union, mirrored and group moves), editing prongs and gem sets after saving (`GP_Edit`, History), prong guide points, gem report in carats, gem collision check, **gem cutters** (seat + pavilion cone + pilot hole, any girdle shape), **bezel builder** |
| **Curves** | unroll curves to straight lines with length in mm, smart curve (also snapped to a surface), flow along a curve on an object, twisted rope, chain, milgrain |
| **Placement** | flow from mesh to mesh with History, physics drop/hang simulation, drop to surface, scatter, rotate / scale each object |
| **Checks** | thickness at a point, thin spots for casting, closest distance, metal weight in all alloys |
| **Casting** | **supports**: bent bridges between two points or prongs out of one point ("U support / air prongs"); a new bridge gets a real gumball — arrows bend it, scale grips change its thickness, arcs turn the bow — and red/green handles (ends slide on the part), **sprues** that taper into a common trunk |
| **Tools** | 3D text on an object, shell (hollowing cutter with metal savings), shrink-wrap cover, select similar, OBJ / per-object STL export, flip & rotate for drawings |

Windows are live: the command ends and the window stays, so you can select, move, gumball or edit objects in Rhino while it is open, and the preview follows the model; the main button builds from the model as it is now, as one undo step. (Windows that are followed by clicks in the model — supports, sprues, ring size center — stay attached to their command; the views still rotate, pan and zoom.)
When the plug-in loads, a red text-art skull flashes for a moment right over the Rhino window (see-through background, click-through) (skipped with Rhino's `/nosplash` or the `GP_NOSPLASH` variable).
`Ctrl+Shift+F1` during a GoldPlus command opens its help page with a short video (F1 stays Rhino's own help).

| Prong builder | Gems on a curve |
|---|---|
| ![Prong builder window](docs/prong_builder.png) | ![Gems on curve window](docs/gems_on_curve.png) |

| Shank from a profile library | Rope: one closed solid with flat ends |
|---|---|
| ![Ring profile window](docs/ring_profile.jpg) | ![Rope](docs/rope.png) |

## Build

Only Rhino 8 for Windows is needed; the plug-in is compiled with the C# compiler that ships with Windows.

```powershell
.\build.ps1
```

This produces `bin\GoldPlus.rhp`, the toolbar `bin\GoldPlus.rui` and the help pages in `bin\help`.
Drag `GoldPlus.rhp` into Rhino 8 to install; the toolbar opens on its own.

## Repository layout

- `src/` — the plug-in (RhinoCommon + Eto, C# 5)
- `toolbar/` — command list with tooltips (`commands.tsv`), SVG icon sheet and the toolbar generator
- `help/` — help page templates (built into `bin/help` together with the videos)
- `tests/` — Rhino test suite (`rhino_tests.py`) and the scripted demo recorder used for the help videos
- `matrix9/` — the length measure as a standalone script for Matrix 9 (Rhino 5), with a drag-and-drop installer

## Notes

GoldPlus is an independent project, written from scratch. It contains no code from Grasshopper Gold, Matrix or Rhino.
Compiled binaries, demo videos and recorded frames are not part of this repository.
