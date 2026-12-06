import re, sys, glob, os
MIG = sys.argv[1]; OUT = sys.argv[2]
sql = ""
for f in sorted(glob.glob(MIG + "/*.sql")):
    sql += "\n".join(l for l in open(f).read().splitlines() if not l.strip().startswith("--")) + "\n"
tables = {}
for m in re.finditer(r"CREATE TABLE (?:IF NOT EXISTS )?(\w+) \((.*?)\n\);", sql, re.S):
    name, body = m.group(1), m.group(2)
    cols, uniques, fks = [], [], []
    for line in body.split("\n"):
        line = line.strip().rstrip(",")
        if not line: continue
        if line.startswith("PRIMARY KEY"): continue
        if line.startswith("UNIQUE"):
            uniques.append([c.strip() for c in re.search(r"\((.*?)\)", line).group(1).split(",")]); continue
        if line.startswith("CHECK"): continue
        if line.startswith("FOREIGN KEY"):
            mm = re.match(r"FOREIGN KEY \((\w+)\) REFERENCES (\w+)\((\w+)\)", line); fks.append((mm.group(1), mm.group(2))); continue
        mm = re.match(r"(\w+)\s+(.+)", line)
        cname, rest = mm.group(1), mm.group(2)
        typ = re.match(r"(BIGINT\[\]|[A-Z]+(?:\(\d+(?:,\d+)?\))?)", rest).group(1)
        cols.append(dict(name=cname, type=typ, nn="NOT NULL" in rest, ident="IDENTITY" in rest))
    tables[name] = dict(cols=cols, uniques=uniques, fks=fks)
for m in re.finditer(r"ALTER TABLE (\w+) ADD CONSTRAINT \w+ FOREIGN KEY \((\w+)\) REFERENCES (\w+)\((\w+)\)", sql):
    tables[m.group(1)]["fks"].append((m.group(2), m.group(3)))
for m in re.finditer(r"ALTER TABLE (\w+)\s+ADD COLUMN IF NOT EXISTS (\w+) (\w+) REFERENCES (\w+)\(", sql):
    tables[m.group(1)]["cols"].append(dict(name=m.group(2), type=m.group(3), nn=True, ident=False))
    tables[m.group(1)]["fks"].append((m.group(2), m.group(4)))
# partial unique indexes
for m in re.finditer(r"CREATE UNIQUE INDEX (?:IF NOT EXISTS )?\w+ ON (\w+)\s*\(([^)]*)\)", sql):
    tables[m.group(1)].setdefault("puniq", []).append([c.strip() for c in m.group(2).split(",")])

def camel(t): return "".join(p.capitalize() for p in t.split("_"))

AREAS = {
 "a-organisation-recipe": ("Organisation, master data and Recipe/SOP",
   ["role","app_user","branch","category","ingredient","standard_equipment","product","recipe","recipe_version","recipe_step","step_dependency","step_ingredient","validation_result","ai_draft_log"]),
 "b-course-training": ("Course authoring and training delivery",
   ["training_regulation","course","course_module","lesson","quiz","quiz_question","question_bank_item","training_class","training_session","session_module","enrollment","module_progress","attendance"]),
 "c-assessment-certification": ("Assessment and certification",
   ["quiz_attempt","practical_schedule","practical_video","practical_evaluation","certificate"]),
 "d-launch-sales-impact": ("Pilot, launch, sales and change impact",
   ["pilot_program","pilot_branch","launch_decision","branch_launch_status","sales_record","change_impact"]),
 "e-quality-system": ("Quality audit, notifications and system",
   ["branch_audit","branch_audit_item","corrective_action","audit_log","notification","push_subscription","system_setting"]),
}
# FKs to app_user are shown only as attributes (FK) to keep the diagram readable, except a few meaningful ones
USER_LINKS = {("app_user","role_id"),("app_user","branch_id"),("enrollment","user_id"),("certificate","user_id"),
              ("training_session","trainer_id"),("branch_audit","auditor_id"),("notification","user_id"),("push_subscription","user_id"),("practical_schedule","trainer_id")}
idx = {"logical":2, "physical":3}
for kind in ("logical","physical"):
    n = 0
    for key,(title,tbls) in AREAS.items():
        n += 1
        L = [f"@startuml erd-{idx[kind]}{key[0]}-{kind}-{key[2:]}", "!include ../_style.iuml",
             "skinparam class {\n  BackgroundColor<<ref>> #F2F2F2\n  BorderColor<<ref>> #9AA5B1\n  FontColor<<ref>> #6B7785\n}",
             f"title ERD-{idx[kind]}{key[0].upper()} {kind.capitalize()} ERD — {title}"]
        if kind=="logical": L.append("left to right direction")
        refs = set()
        rels = []
        for t in tbls:
            for col,parent in tables[t]["fks"]:
                if parent=="app_user" and (t,col) not in USER_LINKS: continue
                if parent not in tbls: refs.add(parent)
                c = next(c for c in tables[t]["cols"] if c["name"]==col)
                uq = [col] in tables[t]["uniques"] or [col] in tables[t].get("puniq",[])
                left = "|o" if uq else "}o"
                right = "||" if c["nn"] else "o|"
                rels.append(f'{(t if kind=="physical" else camel(t))} {left}--{right} {(parent if kind=="physical" else camel(parent))}' )
        for t in tbls:
            d = tables[t]; fkcols = {c for c,_ in d["fks"]}
            uqcols = {u[0] for u in d["uniques"] if len(u)==1}
            ename = t if kind=="physical" else camel(t)
            L.append(f'entity "{ename}" as {ename} {{')
            for c in d["cols"]:
                if c["name"]=="id":
                    L.append("  * id : BIGINT <<PK>>" if kind=="physical" else "  * id <<PK>>"); L.append("  --"); continue
                tags = []
                if c["name"] in fkcols: tags.append("FK")
                if c["name"] in uqcols: tags.append("UQ")
                tg = (" <<" + ",".join(tags) + ">>") if tags else ""
                star = "* " if c["nn"] else "  "
                if kind=="physical":
                    L.append(f'  {star}{c["name"]} : {c["type"]}{" NOT NULL" if c["nn"] else ""}{tg}')
                else:
                    L.append(f'  {star}{c["name"]}{tg}')
            comp = [u for u in d["uniques"] if len(u)>1]
            if kind=="physical" and (comp or d.get("puniq")):
                L.append("  ..")
                for u in comp: L.append(f'  UNIQUE({", ".join(u)})')
                for u in d.get("puniq",[]): L.append(f'  partial UNIQUE({", ".join(u)})')
            L.append("}")
        for r in sorted(refs):
            ename = r if kind=="physical" else camel(r)
            L.append(f'entity "{ename}" as {ename} <<ref>> {{\n  * id {": BIGINT " if kind=="physical" else ""}<<PK>>\n}}')
        L += rels
        L.append("legend bottom left\n  * = mandatory (NOT NULL)   PK primary key   FK foreign key   UQ unique\n  Grey entities belong to another subject area and are shown only for their key.\nendlegend")
        L.append("@enduml")
        fn = f"{OUT}/erd-{idx[kind]}{key[0]}-{kind}-{key[2:]}.puml"
        open(fn,"w").write("\n".join(L)+"\n")
print(len(tables), "tables:", ", ".join(sorted(tables)))
allt = set(sum([v[1] for v in AREAS.values()],[]))
print("missing from areas:", set(tables)-allt)
