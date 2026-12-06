# Re-render: python3 erd-1-conceptual.py && rsvg-convert -z 1.5 erd-1-conceptual.svg -o erd-1-conceptual.png
"""ERD-1 Conceptual ERD of BrewForge, drawn on a fixed grid with orthogonal (straight) lines.
Run: python3 erd-1-conceptual.py && rsvg-convert -z 1.5 erd-1-conceptual.svg -o erd-1-conceptual.png"""

INK, MUTED, LINE = "#14233A", "#5B6B80", "#14233A"
W, H = 2460, 1300
BW, BH = 230, 70
OUT = []

AREAS = [  # label, x, y, w, h, fill, stroke
    ("RECIPE &amp; SOP", 30, 200, 960, 750, "#FCF1E8", "#D9A27A"),
    ("PILOT, LAUNCH &amp; SALES", 1210, 80, 300, 420, "#F1ECF7", "#AE9CCB"),
    ("QUALITY", 1210, 520, 300, 280, "#FFF7DB", "#D8C063"),
    ("ORGANISATION", 1770, 200, 620, 610, "#EEF2F7", "#9AA9BC"),
    ("TRAINING &amp; CERTIFICATION", 660, 975, 1530, 300, "#EAF4EC", "#8FBF98"),
]
E = {  # name: (cx, cy, w, h, label)
    "LD": (1360, 150, BW, BH, "Launch Decision"),
    "Pilot": (1360, 300, BW, BH, "Pilot Program"),
    "Sales": (1360, 440, BW, BH, "Sales Record"),
    "Audit": (1360, 600, BW, BH, "Branch Audit"),
    "CA": (1360, 740, BW, BH, "Corrective Action"),
    "Product": (150, 300, BW, BH, "Product"),
    "Recipe": (480, 300, BW, BH, "Recipe"),
    "RV": (830, 590, BW, 640, "Recipe Version|(SOP)"),
    "Ingredient": (150, 600, BW, BH, "Ingredient"),
    "Step": (480, 600, BW, BH, "Recipe Step"),
    "Equipment": (150, 760, BW, BH, "Equipment"),
    "Branch": (1920, 520, BW, 520, "Branch"),
    "User": (2260, 520, BW, BH, "User"),
    "Course": (830, 1060, BW, BH, "Course"),
    "Enrollment": (1360, 1060, BW, BH, "Enrollment"),
    "PE": (1720, 1060, BW, BH, "Practical Evaluation"),
    "Class": (2040, 1060, BW, BH, "Training Class"),
    "Certificate": (1360, 1200, BW, BH, "Certificate"),
}

def box(n):
    cx, cy, w, h, _ = E[n]
    return cx - w / 2, cy - h / 2, cx + w / 2, cy + h / 2

def L(n, side, at=None):
    """Point on an entity's side; `at` = y for left/right, x for top/bottom."""
    x1, y1, x2, y2 = box(n); cx, cy = E[n][0], E[n][1]
    return {"l": (x1, at if at is not None else cy), "r": (x2, at if at is not None else cy),
            "t": (at if at is not None else cx, y1), "b": (at if at is not None else cx, y2)}[side]

def end_mark(p, q, kind):
    """Crow's foot marks at point p of a segment going p→q. kind: one, zone (zero or one), many (one or many), zmany."""
    (px, py), (qx, qy) = p, q
    dx, dy = qx - px, qy - py
    d = (dx * dx + dy * dy) ** 0.5 or 1
    ux, uy = dx / d, dy / d
    nx, ny = -uy, ux
    s = []
    def bar(t):
        bx, by = px + ux * t, py + uy * t
        s.append(f'<line x1="{bx+nx*11:.1f}" y1="{by+ny*11:.1f}" x2="{bx-nx*11:.1f}" y2="{by-ny*11:.1f}" stroke="{LINE}" stroke-width="2.4"/>')
    def circ(t):
        cx, cy = px + ux * t, py + uy * t
        s.append(f'<circle cx="{cx:.1f}" cy="{cy:.1f}" r="7" fill="#FFFFFF" stroke="{LINE}" stroke-width="2.2"/>')
    def crow():
        tx, ty = px + ux * 22, py + uy * 22
        for k in (-1, 0, 1):
            ex, ey = px + nx * 12 * k, py + ny * 12 * k
            s.append(f'<line x1="{tx:.1f}" y1="{ty:.1f}" x2="{ex:.1f}" y2="{ey:.1f}" stroke="{LINE}" stroke-width="2.2"/>')
    if kind == "one": bar(10); bar(18)
    elif kind == "zone": bar(10); circ(26)
    elif kind == "many": crow(); bar(30)
    elif kind == "zmany": crow(); circ(32)
    return "".join(s)

LABELS = []
def rel(points, a_kind, b_kind, label, lab_seg=None, lab_off=(0, -27), hop=None):
    """Orthogonal polyline from entity A (first point) to entity B (last point)."""
    d = "M " + " L ".join(f"{x:.1f} {y:.1f}" for x, y in points)
    OUT.append(f'<path d="{d}" fill="none" stroke="{LINE}" stroke-width="2"/>')
    OUT.append(end_mark(points[0], points[1], a_kind))
    OUT.append(end_mark(points[-1], points[-2], b_kind))
    i = lab_seg if lab_seg is not None else (len(points) - 2) // 2
    (x1, y1), (x2, y2) = points[i], points[i + 1]
    LABELS.append(((x1 + x2) / 2 + lab_off[0], (y1 + y2) / 2 + lab_off[1], label, x1 == x2))

# ---------------- relationships (A end, B end) ----------------
rel([L("Product", "r"), L("Recipe", "l")], "zmany", "one", "made by")
rel([L("Recipe", "r"), L("RV", "l", 300)], "one", "many", "has versions")
rel([L("RV", "l", 600), L("Step", "r")], "one", "many", "consists of")
rel([L("Step", "l"), L("Ingredient", "r")], "zmany", "zmany", "uses")
rel([L("Step", "b"), (480, 760), L("Equipment", "r")], "zmany", "zone", "runs on", lab_seg=1)
rel([L("RV", "r", 300), L("Pilot", "l")], "one", "zmany", "piloted in")
rel([L("Pilot", "t"), L("LD", "b")], "one", "zone", "ends with", lab_off=(52, 6))
rel([L("Sales", "l"), L("RV", "r", 440)], "zmany", "one", "sold as")
rel([L("Audit", "l"), L("RV", "r", 600)], "zmany", "one", "checked against")
rel([L("Audit", "b"), L("CA", "t")], "one", "zone", "raises", lab_off=(40, 6))
rel([L("Branch", "l", 300), L("Pilot", "r")], "many", "zmany", "runs at")
rel([L("Branch", "l", 440), L("Sales", "r")], "one", "zmany", "records")
rel([L("Branch", "l", 600), L("Audit", "r")], "one", "zmany", "audited in")
rel([L("Branch", "r"), L("User", "l")], "zone", "zmany", "employs")
rel([L("RV", "b"), L("Course", "t", 830)], "zone", "zmany", "taught by", lab_off=(58, 6))
rel([L("Course", "r"), L("Enrollment", "l")], "one", "zmany", "has")
rel([L("Course", "t", 900), (900, 950), (1960, 950), L("Class", "t", 1960)], "one", "zmany", "delivered in", lab_seg=1, lab_off=(250, -16))
rel([L("Class", "t", 2000), L("Branch", "b", 2000)], "zmany", "one", "held at", lab_off=(46, 40))
rel([L("Enrollment", "r"), L("PE", "l")], "one", "zmany", "evaluated by", lab_off=(0, -27))
rel([L("Enrollment", "b"), L("Certificate", "t")], "one", "zone", "results in", lab_off=(-62, 4))
rel([L("Certificate", "l"), (650, 1200), (650, 860), L("RV", "l", 860)], "zmany", "zone", "certifies on", lab_seg=0, lab_off=(-160, -16))
rel([L("User", "b", 2260), (2260, 1140), (1420, 1140), L("Enrollment", "b", 1420)], "one", "zmany", "enrols", lab_seg=1, lab_off=(200, -16))
# corrective action → retraining enrolment, with a line hop over "delivered in"
cx = 1360
OUT.append(f'<path d="M {cx} 775 L {cx} 940 A 10 10 0 0 1 {cx} 960 L {cx} 1025" fill="none" stroke="{LINE}" stroke-width="2"/>')
OUT.append(end_mark((cx, 775), (cx, 800), "one"))
OUT.append(end_mark((cx, 1025), (cx, 1000), "zmany"))
LABELS.append((cx + 54, 860, "triggers retraining", True))

# ---------------- render ----------------
svg = [f'<svg xmlns="http://www.w3.org/2000/svg" width="{W}" height="{H}" viewBox="0 0 {W} {H}" font-family="Arial, Helvetica, sans-serif">',
       f'<rect width="{W}" height="{H}" fill="#FFFFFF"/>',
       f'<text x="40" y="52" font-size="30" font-weight="700" fill="{INK}">ERD-1  Conceptual ERD — BrewForge</text>',
       f'<text x="40" y="84" font-size="17" fill="{MUTED}">Business entities and relationships only (no attributes). Crow’s foot notation; boxes are grouped by subject area.</text>']
for lab, x, y, w, h, fill, stroke in AREAS:
    svg.append(f'<rect x="{x}" y="{y}" width="{w}" height="{h}" rx="18" fill="{fill}" stroke="{stroke}" stroke-width="1.5"/>')
    ty = y + h - 16 if lab.startswith("TRAINING") else y + 30
    svg.append(f'<text x="{x+18}" y="{ty}" font-size="15" font-weight="700" letter-spacing="1.5" fill="{MUTED}">{lab}</text>')
svg += OUT
for x, y, t, vertical in LABELS:
    w = len(t) * 8.6 + 14
    svg.append(f'<rect x="{x-w/2:.1f}" y="{y-13:.1f}" width="{w:.1f}" height="24" rx="5" fill="#FFFFFF" fill-opacity="0.92"/>')
    svg.append(f'<text x="{x:.1f}" y="{y+5:.1f}" font-size="15" font-style="italic" fill="{MUTED}" text-anchor="middle">{t}</text>')
for n, (cx, cy, w, h, label) in E.items():
    x1, y1 = cx - w / 2, cy - h / 2
    svg.append(f'<rect x="{x1}" y="{y1}" width="{w}" height="{h}" rx="10" fill="#FFFFFF" stroke="{INK}" stroke-width="2.4"/>')
    svg.append(f'<rect x="{x1}" y="{y1}" width="{w}" height="8" rx="4" fill="{INK}"/>')
    parts = label.split("|")
    for i, p in enumerate(parts):
        yy = cy + 7 + (i - (len(parts) - 1) / 2) * 24
        svg.append(f'<text x="{cx}" y="{yy:.1f}" font-size="{19 if i == 0 else 15}" font-weight="{700 if i == 0 else 400}" fill="{INK}" text-anchor="middle">{p}</text>')
# legend
lx, ly = 40, 1000
svg.append(f'<rect x="{lx}" y="{ly}" width="300" height="270" rx="14" fill="#FFFFFF" stroke="#9AA9BC" stroke-width="1.5"/>')
svg.append(f'<text x="{lx+20}" y="{ly+34}" font-size="16" font-weight="700" fill="{INK}">Cardinality</text>')
for i, (k, t) in enumerate([("one", "exactly one"), ("zone", "zero or one"), ("many", "one or many"), ("zmany", "zero or many")]):
    yy = ly + 78 + i * 52
    svg.append(f'<line x1="{lx+20}" y1="{yy}" x2="{lx+120}" y2="{yy}" stroke="{LINE}" stroke-width="2"/>')
    svg.append(end_mark((lx + 120, yy), (lx + 20, yy), k))
    svg.append(f'<text x="{lx+140}" y="{yy+6}" font-size="16" fill="{INK}">{t}</text>')
svg.append("</svg>")
open("erd-1-conceptual.svg", "w").write("\n".join(svg))
print("ok")
