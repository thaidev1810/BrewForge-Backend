"""Replace any curved link segment in a PlantUML SVG by right-angle segments, then rasterise.
Usage: python3 straighten.py in.svg out.png"""
import re, sys, subprocess
src, png = sys.argv[1], sys.argv[2]
s = open(src).read()
fixed = 0
def fix(m):
    global fixed
    tag = m.group(0)
    if 'fill="none"' not in tag and "fill:none" not in tag: return tag
    d = re.search(r' d="([^"]+)"', tag).group(1)
    if "C" not in d: return tag
    out, cur = [], None
    for c, args in re.findall(r"([MLC])([^MLC]*)", d):
        v = list(map(float, re.findall(r"-?\d+\.?\d*", args)))
        ps = [(v[i], v[i + 1]) for i in range(0, len(v), 2)]
        if c == "M":
            out.append(f"M{ps[0][0]},{ps[0][1]}"); cur = ps[0]; continue
        step = 3 if c == "C" else 1
        for i in range(0, len(ps), step):
            seg = ps[i:i + step]; end = seg[-1]
            pts = [cur] + seg
            if c == "C" and (max(p[0] for p in pts) - min(p[0] for p in pts) > 2) and (max(p[1] for p in pts) - min(p[1] for p in pts) > 2):
                # keep the direction of the segment's start: horizontal first if its first control point moves in x
                c1 = seg[0]
                if abs(c1[0] - cur[0]) >= abs(c1[1] - cur[1]):
                    out.append(f"L{end[0]},{cur[1]}")
                else:
                    out.append(f"L{cur[0]},{end[1]}")
                fixed += 1
            out.append(f"L{end[0]},{end[1]}"); cur = end
    return tag.replace(d, " ".join(out))
s = re.sub(r"<path[^>]*/>", fix, s)
open(src, "w").write(s)
subprocess.run(["rsvg-convert", "-z", "1.0", src, "-o", png], check=True)
print(src, "straightened", fixed)
