"""Tiny engine for diagrams drawn on a grid with orthogonal (right-angle) lines only.
Each diagram module defines NODES and EDGES and calls render(name, title, nodes, edges, w, h)."""
import subprocess

INK, MUTED, FILL = "#14233A", "#5B6B80", "#FFFFFF"
FONT = "Arial, Helvetica, sans-serif"

def esc(t):
    return t.replace("&", "&amp;").replace("<", "&lt;").replace(">", "&gt;")

class N:
    def __init__(self, id, x, y, label="", w=220, h=64, kind="state", sub=None, fill=FILL):
        self.id, self.x, self.y, self.w, self.h, self.label, self.kind, self.sub, self.fill = id, x, y, w, h, label, kind, sub, fill
        if kind in ("initial",): self.w = self.h = 34
        if kind in ("final",): self.w = self.h = 40

    def port(self, side, off=0):
        x, y, w, h = self.x, self.y, self.w, self.h
        return {"t": (x + off, y - h / 2), "b": (x + off, y + h / 2), "l": (x - w / 2, y + off), "r": (x + w / 2, y + off)}[side]

def node_svg(n):
    s = []
    x1, y1 = n.x - n.w / 2, n.y - n.h / 2
    if n.kind == "initial":
        s.append(f'<circle cx="{n.x}" cy="{n.y}" r="17" fill="{INK}"/>')
    elif n.kind == "final":
        s.append(f'<circle cx="{n.x}" cy="{n.y}" r="20" fill="#FFFFFF" stroke="{INK}" stroke-width="2.4"/><circle cx="{n.x}" cy="{n.y}" r="12" fill="{INK}"/>')
    elif n.kind == "note":
        s.append(f'<rect x="{x1}" y="{y1}" width="{n.w}" height="{n.h}" rx="6" fill="#FFF7DB" stroke="#C9A93A" stroke-width="1.5"/>')
    elif n.kind == "db":
        r = 14
        s.append(f'<path d="M {x1} {y1+r} L {x1} {y1+n.h-r} A {n.w/2} {r} 0 0 0 {x1+n.w} {y1+n.h-r} L {x1+n.w} {y1+r}" fill="{n.fill}" stroke="{INK}" stroke-width="2"/>')
        s.append(f'<ellipse cx="{n.x}" cy="{y1+r}" rx="{n.w/2}" ry="{r}" fill="{n.fill}" stroke="{INK}" stroke-width="2"/>')
    elif n.kind == "ext":
        s.append(f'<rect x="{x1}" y="{y1}" width="{n.w}" height="{n.h}" rx="10" fill="#F3F4F6" stroke="{MUTED}" stroke-width="2" stroke-dasharray="7 5"/>')
    elif n.kind == "actor":
        s.append(f'<rect x="{x1}" y="{y1}" width="{n.w}" height="{n.h}" rx="{n.h/2}" fill="#E8EDF3" stroke="{INK}" stroke-width="2"/>')
    elif n.kind == "group":
        s.append(f'<rect x="{x1}" y="{y1}" width="{n.w}" height="{n.h}" rx="16" fill="{n.fill}" stroke="#9AA9BC" stroke-width="1.6"/>')
        s.append(f'<text x="{x1+20}" y="{y1+32}" font-size="17" font-weight="700" fill="{MUTED}" letter-spacing="1">{esc(n.label)}</text>')
        return "".join(s)
    else:  # state / box
        rx = 18 if n.kind == "state" else 10
        s.append(f'<rect x="{x1}" y="{y1}" width="{n.w}" height="{n.h}" rx="{rx}" fill="{n.fill}" stroke="{INK}" stroke-width="2.2"/>')
    if n.label and n.kind not in ("initial", "final"):
        lines = n.label.split("\n")
        bold = n.kind in ("state", "box", "actor", "db", "ext")
        size = 19 if n.kind == "state" else 17
        if n.kind == "note": size, bold = 15, False
        total = len(lines) + (len(n.sub.split("\n")) if n.sub else 0)
        y0 = n.y - (total - 1) * 11 + 6 + (10 if n.kind == "db" else 0)
        for i, ln in enumerate(lines):
            s.append(f'<text x="{n.x}" y="{y0 + i*22:.1f}" font-size="{size}" font-weight="{700 if bold else 400}" fill="{INK}" text-anchor="middle">{esc(ln)}</text>')
        if n.sub:
            for j, ln in enumerate(n.sub.split("\n")):
                s.append(f'<text x="{n.x}" y="{y0 + (len(lines)+j)*22:.1f}" font-size="15" fill="{MUTED}" text-anchor="middle">{esc(ln)}</text>')
    return "".join(s)

def arrow_head(p, q, dashed=False):
    """Arrow head at q for a segment p→q (axis-aligned)."""
    (px, py), (qx, qy) = p, q
    dx, dy = qx - px, qy - py
    L = (dx * dx + dy * dy) ** 0.5 or 1
    ux, uy = dx / L, dy / L
    bx, by = qx - ux * 16, qy - uy * 16
    nx, ny = -uy * 7, ux * 7
    return f'<path d="M {bx+nx:.1f} {by+ny:.1f} L {qx:.1f} {qy:.1f} L {bx-nx:.1f} {by-ny:.1f} Z" fill="{INK}"/>'

def E(points, label=None, seg=None, at=0.5, dx=0, dy=-14, anchor="middle", dashed=False, both=False, noarrow=False):
    return dict(points=points, label=label, seg=seg, at=at, dx=dx, dy=dy, anchor=anchor, dashed=dashed, both=both, noarrow=noarrow)

def render(path, title, subtitle, nodes, edges, W, H):
    out = [f'<svg xmlns="http://www.w3.org/2000/svg" width="{W}" height="{H}" viewBox="0 0 {W} {H}" font-family="{FONT}">',
           f'<rect width="{W}" height="{H}" fill="#FFFFFF"/>',
           f'<text x="40" y="50" font-size="28" font-weight="700" fill="{INK}">{esc(title)}</text>']
    if subtitle:
        out.append(f'<text x="40" y="80" font-size="16" fill="{MUTED}">{esc(subtitle)}</text>')
    for n in nodes:
        if n.kind == "group": out.append(node_svg(n))
    labels = []
    for e in edges:
        pts = e["points"]
        for p in pts:
            assert len(p) == 2, p
        for a, b in zip(pts, pts[1:]):
            assert a[0] == b[0] or a[1] == b[1], f"non-orthogonal segment {a}->{b} in {path}"
        d = "M " + " L ".join(f"{x:.1f} {y:.1f}" for x, y in pts)
        dash = ' stroke-dasharray="8 6"' if e["dashed"] else ""
        out.append(f'<path d="{d}" fill="none" stroke="{INK}" stroke-width="2"{dash}/>')
        if not e["noarrow"]: out.append(arrow_head(pts[-2], pts[-1]))
        if e["both"]: out.append(arrow_head(pts[1], pts[0]))
        if e["label"]:
            i = e["seg"] if e["seg"] is not None else (len(pts) - 2) // 2
            (x1, y1), (x2, y2) = pts[i], pts[i + 1]
            labels.append((x1 + (x2 - x1) * e["at"] + e["dx"], y1 + (y2 - y1) * e["at"] + e["dy"], e["label"], e["anchor"]))
    for n in nodes:
        if n.kind != "group": out.append(node_svg(n))
    for x, y, t, anchor in labels:
        lines = t.split("\n")
        wmax = max(len(l) for l in lines) * 8.4 + 14
        h = 22 * len(lines) + 4
        bx = x - wmax / 2 if anchor == "middle" else (x - 7 if anchor == "start" else x - wmax + 7)
        out.append(f'<rect x="{bx:.1f}" y="{y - h + 10:.1f}" width="{wmax:.1f}" height="{h}" rx="5" fill="#FFFFFF" fill-opacity="0.95"/>')
        for k, ln in enumerate(lines):
            yy = y - (len(lines) - 1 - k) * 22 + 2
            out.append(f'<text x="{x:.1f}" y="{yy:.1f}" font-size="16" fill="{INK}" text-anchor="{anchor}">{esc(ln)}</text>')
    out.append("</svg>")
    open(path + ".svg", "w").write("\n".join(out))
    subprocess.run(["rsvg-convert", "-z", "1.5", path + ".svg", "-o", path + ".png"], check=True)
