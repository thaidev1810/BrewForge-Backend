# BrewForge design diagrams (Review 2)

Every diagram uses straight, right-angle (orthogonal) lines only.

| Folder | Diagrams | Source |
|---|---|---|
| `architecture/` | ARCH-01 system overview | `tools/draw_ortho.py` → `.svg` → `.png` |
| `erd/` | ERD-1 conceptual | `erd/erd-1-conceptual.py` → `.svg` → `.png` |
| `erd/` | ERD-2A…2E logical, ERD-3A…3E physical (split by subject area) | `.puml` (PlantUML, `skinparam linetype ortho`), generated from `db/migrations` by `tools/gen_erd.py` |
| `state/` | STM-01…08 state machines of the main entities | `tools/draw_ortho.py` → `.svg` → `.png` |
| `activity/` | AD-01…05 activity diagrams of the main workflows | `.puml` (PlantUML activity with swimlanes) |

Re-render (needs Java, PlantUML, Python 3 and `rsvg-convert`), from `docs/diagrams`:

```bash
python3 tools/gen_erd.py ../../db/migrations erd          # after a schema change
java -jar plantuml.jar -tsvg erd/erd-2*.puml erd/erd-3*.puml
for f in erd/erd-2*.svg erd/erd-3*.svg; do python3 tools/straighten.py "$f" "${f%.svg}.png"; done
java -jar plantuml.jar -tpng activity/*.puml
python3 tools/draw_ortho.py
(cd erd && python3 erd-1-conceptual.py && rsvg-convert -z 1.5 erd-1-conceptual.svg -o erd-1-conceptual.png)
```
