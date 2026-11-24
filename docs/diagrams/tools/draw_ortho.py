"""State machines STM-01…08 and ARCH-01, drawn with right-angle lines only.
Run from docs/diagrams:  python3 tools/draw_ortho.py   (needs rsvg-convert)"""
import os, sys
sys.path.insert(0, os.path.dirname(__file__))
from ortho import N, E, render

BASE = os.path.join(os.path.dirname(__file__), "..")
ST = os.path.join(BASE, "state")
SUB = "UML state machine · label = trigger [guard] / effect"

def P(n, side, off=0):
    return n.port(side, off)

# ---------- STM-01 RecipeVersion ----------
I = N("i", 100, 300, kind="initial"); D = N("d", 380, 300, "DRAFT"); V = N("v", 840, 300, "VALIDATED")
R = N("r", 1300, 300, "RELEASED"); S = N("s", 1760, 300, "SUPERSEDED"); F = N("f", 2000, 300, kind="final")
J = N("j", 840, 540, "REJECTED"); NT = N("n", 1300, 540, "Immutable (BR-01); at most one\nreleased version per recipe (BR-02)", w=360, h=74, kind="note")
render(f"{ST}/stm-01-recipe-version", "STM-01  RecipeVersion (SOP) lifecycle", SUB, [I, D, V, R, S, F, J, NT], [
    E([P(I, "r"), P(D, "l")], "create /\nAI draft"),
    E([P(D, "t", -40), (340, 190), (420, 190), P(D, "t", 40)], "edit / repair", seg=1),
    E([P(D, "r"), P(V, "l")], "submit\n[3 checks pass] (BR-08)"),
    E([P(V, "r"), P(R, "l")], "release (R&D Manager)\n[approver ≠ author] (BR-12)"),
    E([P(R, "r"), P(S, "l")], "newer release / rollback\n/ flag dependants (BR-15)"),
    E([P(S, "r"), P(F, "l")]),
    E([P(V, "b"), P(J, "t")], "review rejects\nor edit in review", dx=14, dy=10, anchor="start"),
    E([P(J, "l"), (380, 540), P(D, "b")], "reopen for repair", seg=0),
    E([P(NT, "t"), P(R, "b")], dashed=True, noarrow=True),
], 2100, 640)

# ---------- STM-02 Course ----------
I = N("i", 100, 300, kind="initial"); D = N("d", 460, 300, "DRAFT"); PA = N("p", 920, 300, "PENDING_APPROVAL", w=250)
PU = N("u", 1380, 300, "PUBLISHED"); AR = N("a", 1840, 300, "ARCHIVED"); F = N("f", 2080, 300, kind="final")
OD = N("o", 1380, 560, "OUT_OF_DATE"); NT = N("n", 1800, 560, "Quiz and practical refused\n(MSG-W05 / MSG-W02)", w=300, h=70, kind="note")
render(f"{ST}/stm-02-course", "STM-02  Course lifecycle", SUB, [I, D, PA, PU, AR, F, OD, NT], [
    E([P(I, "r"), P(D, "l")], "create from released\nversion (BR-29)"),
    E([P(D, "r"), P(PA, "l")], "submit (Trainer)\n[no empty module,\n≥ 1 question] (BR-31)"),
    E([P(PA, "r"), P(PU, "l")], "approve\n(Training Manager)"),
    E([P(PU, "r"), P(AR, "l")], "archive"),
    E([P(AR, "r"), P(F, "l")]),
    E([P(PA, "b", -40), (880, 420), (500, 420), P(D, "b", 40)], "return (Training Manager)", seg=1),
    E([P(PU, "b"), P(OD, "t")], "bound version\nsuperseded (BR-15)", dx=14, dy=10, anchor="start"),
    E([P(OD, "l"), (420, 560), P(D, "b", -40)], "rebuild on new version (Trainer)", seg=0),
    E([P(NT, "l"), P(OD, "r")], dashed=True, noarrow=True),
], 2180, 660)

# ---------- STM-03 Enrollment ----------
y = 420
I = N("i", 100, y, kind="initial"); A = N("a", 400, y, "ASSIGNED"); IP = N("p", 860, y, "IN_PROGRESS")
EL = N("e", 1320, y, "ELIGIBLE"); PS = N("s", 1780, y, "PASSED"); F = N("f", 2020, y, kind="final")
C = N("c", 860, 220, "CLOSED"); F2 = N("f2", 1200, 220, kind="final"); L = N("l", 1320, 640, "LOCKED")
render(f"{ST}/stm-03-enrollment", "STM-03  Enrollment lifecycle", SUB, [I, A, IP, EL, PS, F, C, F2, L], [
    E([P(I, "r"), P(A, "l")], "assign course /\nopen class"),
    E([P(A, "r"), P(IP, "l")], "first module\ncompleted"),
    E([P(IP, "r"), P(EL, "l")], "[all modules done,\nattendance ≥ min] (BR-32)"),
    E([P(EL, "r"), P(PS, "l")], "quiz + practical passed\n/ issue certificate (BR-21)"),
    E([P(PS, "r"), P(F, "l")]),
    E([P(EL, "b"), P(L, "t")], "quiz failed\n[retakes exhausted] (BR-33)", dx=14, dy=10, anchor="start"),
    E([P(L, "l"), (400, 640), P(A, "b")], "reset (Training Manager)", seg=0),
    E([P(A, "t"), (400, 220), P(C, "l")], "close (Training Manager)", seg=1),
    E([P(IP, "t"), P(C, "b")], "close", dx=12, dy=8, anchor="start"),
    E([P(EL, "t"), (1320, 300), (930, 300), P(C, "b", 70)], "close", seg=1),
    E([P(C, "r"), P(F2, "l")]),
], 2120, 740)

# ---------- STM-04 Certificate ----------
I = N("i", 100, 330, kind="initial"); VA = N("v", 460, 330, "VALID"); SU = N("s", 1360, 330, "SUPERSEDED")
F = N("f", 1600, 330, kind="final"); NR = N("n", 900, 560, "NEEDS_RECERT")
NT = N("t", 460, 150, "No create, update or delete API;\nnever deleted (BR-15, BR-21)", w=340, h=70, kind="note")
render(f"{ST}/stm-04-certificate", "STM-04  Certificate lifecycle", SUB, [I, VA, SU, F, NR, NT], [
    E([P(I, "r"), P(VA, "l")], "enrollment PASSED\n(system, BR-21)"),
    E([P(VA, "r"), P(SU, "l")], "certified on a newer version"),
    E([P(SU, "r"), P(F, "l")]),
    E([P(VA, "b", -40), (420, 560), P(NR, "l")], "version superseded (BR-15)", seg=1),
    E([P(NR, "t", -40), (860, 450), (500, 450), P(VA, "b", 40)], "re-certified on same version / renew", seg=1),
    E([P(NR, "r"), (1360, 560), P(SU, "b")], "certified on a newer version", seg=0),
    E([P(NT, "b"), P(VA, "t")], dashed=True, noarrow=True),
], 1700, 660)

# ---------- STM-05 TrainingClass ----------
I = N("i", 100, 320, kind="initial"); PL = N("p", 420, 320, "PLANNED"); RU = N("r", 880, 320, "RUNNING")
CL = N("c", 1340, 320, "CLOSED"); F = N("f", 1580, 320, kind="final"); CA = N("x", 880, 540, "CANCELLED")
F2 = N("f2", 1200, 540, kind="final")
NT = N("t", 420, 150, "Each session trainer must hold a\ncertificate on the bound version (BR-34)", w=380, h=70, kind="note")
render(f"{ST}/stm-05-training-class", "STM-05  TrainingClass lifecycle", SUB, [I, PL, RU, CL, F, CA, F2, NT], [
    E([P(I, "r"), P(PL, "l")], "create class\n(Trainer)"),
    E([P(PL, "r"), P(RU, "l")], "open\n/ enrol branch trainees"),
    E([P(RU, "r"), P(CL, "l")], "close"),
    E([P(CL, "r"), P(F, "l")]),
    E([P(PL, "b"), (420, 540), P(CA, "l")], "cancel", seg=1),
    E([P(RU, "b"), P(CA, "t")], "cancel", dx=12, dy=8, anchor="start"),
    E([P(CA, "r"), P(F2, "l")]),
    E([P(NT, "b"), P(PL, "t")], dashed=True, noarrow=True),
], 1680, 640)

# ---------- STM-06 PilotProgram ----------
I = N("i", 100, 320, kind="initial"); D = N("d", 560, 320, "DRAFT"); RU = N("r", 1020, 320, "RUNNING")
EN = N("e", 1480, 320, "ENDED"); F = N("f", 1940, 320, kind="final"); CA = N("c", 1020, 560, "CANCELLED")
F2 = N("f2", 1340, 560, kind="final")
render(f"{ST}/stm-06-pilot-program", "STM-06  PilotProgram lifecycle", SUB, [I, D, RU, EN, F, CA, F2], [
    E([P(I, "r"), P(D, "l")], "create (R&D Manager)\n[no DRAFT/RUNNING pilot\nfor the version] (BR-28)"),
    E([P(D, "t", -40), (520, 200), (600, 200), P(D, "t", 40)], "edit criteria", seg=1),
    E([P(D, "r"), P(RU, "l")], "start [today ≤ end_date]\n/ freeze criteria (BR-26)"),
    E([P(RU, "r"), P(EN, "l")], "after end_date\n(scheduler)"),
    E([P(EN, "r"), P(F, "l")], "decide ROLLOUT / REVISE /\nDISCONTINUE (once, BR-27)"),
    E([P(D, "b"), (560, 560), P(CA, "l")], "cancel", seg=1),
    E([P(RU, "b"), P(CA, "t")], "cancel", dx=12, dy=8, anchor="start"),
    E([P(CA, "r"), P(F2, "l")]),
], 2040, 660)

# ---------- STM-07 BranchLaunchStatus ----------
I = N("i", 100, 320, kind="initial"); PR = N("p", 440, 320, "PREPARING"); RE = N("r", 900, 320, "READY")
LI = N("l", 1360, 320, "LIVE"); WI = N("w", 1820, 320, "WITHDRAWN"); I2 = N("i2", 1360, 560, kind="initial")
render(f"{ST}/stm-07-branch-launch-status", "STM-07  BranchLaunchStatus (one drink at one branch)",
       SUB + " · PREPARING never goes straight to LIVE (BR-23)", [I, PR, RE, LI, WI, I2], [
    E([P(I, "r"), P(PR, "l")], "plan at branch\n(pilot / rollout)"),
    E([P(PR, "r"), P(RE, "l")], "[certified staff ≥ min]"),
    E([P(RE, "b", -40), (860, 430), (480, 430), P(PR, "b", 40)], "[coverage lost]", seg=1),
    E([P(RE, "r"), P(LI, "l")], "go-live (R&D Manager)\n[coverage met] (BR-23)"),
    E([P(LI, "t", -40), (1320, 200), (1400, 200), P(LI, "t", 40)], "move to newer version [covered]", seg=1),
    E([P(LI, "r"), P(WI, "l")], "withdraw\n(R&D Manager)"),
    E([P(I2, "t"), P(LI, "b")], "EXISTING drink,\nno pilot (BR-36)", dx=14, dy=10, anchor="start"),
    E([P(WI, "b"), (1820, 660), (400, 660), P(PR, "b", -40)], "re-plan", seg=1),
], 1980, 740)

# ---------- STM-08 CorrectiveAction ----------
I = N("i", 100, 320, kind="initial"); OP = N("o", 500, 320, "OPEN"); IP = N("p", 960, 320, "IN_PROGRESS")
CL = N("c", 1420, 320, "CLOSED"); F = N("f", 1660, 320, kind="final")
NT = N("t", 1420, 150, "Final: never edited or deleted (BR-37)", w=360, h=56, kind="note")
render(f"{ST}/stm-08-corrective-action", "STM-08  CorrectiveAction lifecycle", SUB, [I, OP, IP, CL, F, NT], [
    E([P(I, "r"), P(OP, "l")], "branch audit FAILED\n/ notify manager & staff"),
    E([P(OP, "r"), P(IP, "l")], "start\n(Branch Manager / Auditor)"),
    E([P(IP, "r"), P(CL, "l")], "close (Auditor)\n/ closure note"),
    E([P(CL, "r"), P(F, "l")]),
    E([P(OP, "b"), (500, 500), (1420, 500), P(CL, "b")], "close (Auditor)", seg=1),
    E([P(NT, "b"), P(CL, "t")], dashed=True, noarrow=True),
], 1760, 580)

# ---------- ARCH-01 System overview ----------
AR = os.path.join(BASE, "architecture")
G = N("g", 640, 735, "BREWFORGE API — ASP.NET CORE (.NET 10)", w=1060, h=590, kind="group", fill="#F5F7FA")
HO = N("ho", 420, 150, "Head office", sub="Admin, R&D, Trainer,\nTraining Mgr, Auditor", w=330, h=96, kind="actor")
BS = N("bs", 1000, 150, "Branch", sub="Branch Manager, Trainee", w=330, h=96, kind="actor")
POS = N("pos", 1500, 150, "POS export", sub="CSV / XLSX file", w=260, h=80, kind="ext")
WEB = N("web", 710, 340, "BrewForge Web App", sub="React 19 · TypeScript · Vite · Redux", w=460, h=84, kind="box", fill="#FCF1E8")
API = N("api", 380, 580, "Api", sub="controllers · JWT auth · role policies", w=400, h=84, kind="box")
BG = N("bg", 920, 580, "Background services", sub="pilot-end scheduler · notifications", w=380, h=84, kind="box")
APP = N("app", 650, 760, "Application", sub="use cases · ports", w=360, h=84, kind="box")
DOM = N("dom", 380, 930, "Domain", sub="entities · state machines · rules", w=400, h=84, kind="box")
INF = N("inf", 920, 930, "Infrastructure", sub="EF Core · Argon2id · JWT · adapters", w=380, h=84, kind="box")
DB = N("db", 1500, 520, "PostgreSQL 16", sub="SQL via Npgsql · 45 tables", w=300, h=96, kind="db", fill="#EAF4EC")
FS = N("fs", 1500, 660, "File storage", sub="practical videos · evidence", w=300, h=80, kind="box")
OA = N("oa", 1500, 790, "OpenAI API", sub="recipe draft (JSON schema)", w=300, h=80, kind="ext")
SM = N("sm", 1500, 920, "SMTP server", sub="notification e-mail", w=300, h=80, kind="ext")
WP = N("wp", 1500, 1050, "Web Push services", sub="VAPID push", w=300, h=80, kind="ext")
nodes = [G, HO, BS, POS, WEB, API, BG, APP, DOM, INF, DB, FS, OA, SM, WP]
edges = [
    E([P(HO, "b"), (420, 250), (620, 250), P(WEB, "t", -90)], "HTTPS", seg=1),
    E([P(BS, "b"), (1000, 250), (800, 250), P(WEB, "t", 90)], "HTTPS", seg=1),
    E([P(BS, "r"), P(POS, "l")], "exports"),
    E([P(POS, "b"), (1500, 340), P(WEB, "r")], "upload sales file", seg=1),
    E([P(WEB, "b", -150), (560, 505), (380, 505), P(API, "t")], "REST /api/v1\nJSON · Bearer JWT", seg=0, dx=14, dy=10, anchor="start"),
    E([P(API, "b"), (380, 760), P(APP, "l")]),
    E([P(BG, "b"), (920, 760), P(APP, "r")]),
    E([P(APP, "b", -120), P(DOM, "t", 150)]),
    E([P(INF, "t", -150), P(APP, "b", 120)], "implements ports", dx=12, dy=8, anchor="start", dashed=True),
]
for tgt in (DB, FS, OA, SM, WP):
    edges.append(E([P(INF, "r"), (1230, 930), (1230, tgt.y), P(tgt, "l")]))
render(f"{AR}/arch-01-system-overview", "ARCH-01  System overview",
       "Components, external services and main data flows", nodes, edges, 1720, 1140)
print("done")
