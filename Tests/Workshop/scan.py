"""Offline inventory and case generation. No loading of third-party code or user config."""
import argparse
import csv
from collections import Counter
import json
from pathlib import Path
import subprocess
import xml.etree.ElementTree as ET

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
KINDS = {"GeneDef": "Gene", "HediffDef": "HediffComp", "AbilityDef": "AbilityComp", "WorldObjectDef": "WorldObjectComp"}
ACTIONS = {"ThingDef": "thing.spawn-inspect", "RecipeDef": "bill.add-remove", "ResearchProjectDef": "research.select",
           "TerrainDef": "terrain.designate", "MainButtonDef": "tab.open-close", "DesignationCategoryDef": "designator.open",
           "GeneDef": "gene.identity", "AbilityDef": "ability.identity", "HediffDef": "hediff.identity",
           "JobDef": "job.start-stop", "WorkGiverDef": "work.priority", "PawnKindDef": "pawn.spawn-select",
           "WorldObjectDef": "world.select", "XenotypeDef": "xenotype.inspect", "PolicyDef": "policy.edit"}

def ids(value):
    return {s.strip().lower() for s in (value or "").split(",") if s.strip()}

def enabled(node, active):
    any_ids = ids(node.get("IfModActive") or node.get("MayRequireAnyOf"))
    return ((not any_ids or bool(any_ids & active)) and
            ids(node.get("IfModActiveAll") or node.get("MayRequire")) <= active and
            not (ids(node.get("IfModNotActive")) & active))

def version(value):
    parts = value.lower().removeprefix("v").split(".")
    return tuple(map(int, parts)) if 2 <= len(parts) <= 4 and all(p.isdigit() for p in parts) else ()

def folders(base, active, current):
    config = base/"LoadFolders.xml"
    if config.exists():
        groups = list(ET.parse(config).getroot())
        eligible = [n for n in groups if version(n.tag) and version(n.tag) <= current]
        group = max(eligible, key=lambda n: version(n.tag), default=next((n for n in groups if n.tag.lower()=="default"), None))
        if group is not None:
            for n in reversed(group):
                if not enabled(n, active):
                    continue
                path = (base/(n.text or "").strip().strip("/\\")).resolve()
                if not path.is_relative_to(base.resolve()):
                    raise ValueError("load folder outside mod")
                yield path
            return
    dirs = {version(d.name):d for d in base.iterdir() if d.is_dir() and version(d.name)}
    if dirs:
        yield dirs.get(current[:2]) or dirs[max((k for k in dirs if k <= current), default=min(dirs))]
    if (base/"Common").is_dir():
        yield base/"Common"
    yield base

def files(bases, sub, pattern):
    seen = set()
    for base in bases:
        for p in sorted((base/sub).rglob(pattern)):
            rel = p.relative_to(base).as_posix()
            if rel not in seen and p.is_file():
                seen.add(rel)
                yield p

def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("--workshop",type=Path,default=Path("D:/Steam/steamapps/workshop/content/294100"))
    cli.add_argument("--game",type=Path,default=Path("D:/Steam/steamapps/common/RimWorld"))
    cli.add_argument("--profile",type=Path,default=ROOT/"Docs/profiles/mods_200_profile.xml")
    cli.add_argument("--out",type=Path,required=True)
    cli.add_argument("--check",action="store_true",help="build and run real package hashes, handshake and synthetic relay tests")
    a = cli.parse_args()
    out = a.out.resolve()
    out.mkdir(parents=True,exist_ok=True)
    current = version((a.game/"Version.txt").read_text(encoding="utf-8-sig").split()[0])
    if current[:2] != (1,7):
        cli.error("expected RimWorld 1.7")
    profile = {n.text.strip().lower() for n in ET.parse(a.profile).findall("./activeMods/li")}
    if not profile:
        cli.error("empty profile")
    packages, owners, cases, issues, vectors = {}, {}, set(), [], set()
    def add(wid, kind, target, action, source):
        cases.add((wid,packages[wid]["package"],kind,target,action,source,"NOT_RUN"))
    samples = {}
    for base in sorted(a.workshop.resolve().iterdir()):
        if not base.is_dir():
            continue
        wid = base.name
        row = packages[wid] = dict(workshop=wid,package="",name="",profile=False,declared17=False,status="NO_METADATA",dll=0,defs=0,patches=0)
        try:
            meta = ET.parse(base/"About/About.xml").getroot()
            pkg = (meta.findtext("packageId") or "").strip().lower()
            row.update(package=pkg,name=meta.findtext("name","").strip(),profile=pkg in profile)
            if not pkg:
                raise ValueError("missing packageId")
            row["declared17"] = any(version(n.text.strip())[:2] == (1,7)
                                    for n in meta.findall("./supportedVersions/li") if n.text)
            active = profile | {pkg}
            paths = list(folders(base,active,current))
            samples[wid]=dict(Workshop=wid,PackageId=pkg,Name=row["name"],Root=str(base.resolve()),
                              Folders=[str(f.resolve()) for f in paths],Modules=[])
            row.update(status="SCANNED")
            for dll in files(paths,"Assemblies","*.dll"):
                owners[str(dll)] = wid
                row["dll"] += 1
            for sub in ("Defs","Patches"):
                for path in files(paths,sub,"*.xml"):
                    source = path.resolve().relative_to(base.resolve()).as_posix()
                    try:
                        xml = ET.parse(path).getroot()
                    except (ET.ParseError,OSError,ValueError) as e:
                        issues.append([wid,source,str(e)])
                        row["status"]="PARTIAL"
                        continue
                    if sub=="Patches":
                        row["patches"] += 1
                        add(wid,"XMLPatch",source,"patch.effective-def",source)
                        continue
                    for d in xml:
                        name = (d.findtext("defName") or "").strip()
                        if not name or d.get("Abstract","").lower()=="true" or not enabled(d,active):
                            continue
                        row["defs"] += 1
                        kind = d.tag.split(".")[-1]
                        if kind in ACTIONS:
                            add(wid,kind,name,ACTIONS[kind],source)
                        if kind in KINDS:
                            vectors.add((wid,pkg,KINDS[kind],name))
        except (OSError,ValueError,ET.ParseError) as e:
            issues.append([wid,"metadata/folders",str(e)])
            if row["package"]: row["status"]="PARTIAL"
    if not samples: raise RuntimeError("no Workshop packages selected")
    (out/"dlls.json").write_text(json.dumps(list(owners)),encoding="utf8")
    subprocess.run(["dotnet","run","--project",str(HERE/"Workshop.csproj"),"-c","Release","--",
                    str(out/"dlls.json"),str(a.game/"Assembly-CSharp.dll"),str(out/"metadata.json")],check=True)
    data=json.loads((out/"metadata.json").read_text(encoding="utf8"))
    for path,module in data["modules"].items():
        if path in owners:
            samples[owners[path]]["Modules"].append(module)
    (out/"samples.json").write_text(json.dumps(list(samples.values())),encoding="utf8")
    for err in data["errors"]:
        path,_,msg=err.partition(" | ")
        wid=owners[path]
        issues.append([wid,Path(path).name,msg])
        packages[wid]["status"]="PARTIAL"
    for r in data["results"]:
        wid=owners[r["file"]]
        source=r["module"]
        kind=r["root"]
        name=r["type"]
        if r["patch"]: add(wid,"HarmonyPatch",name,"patch.side-effects",source)
        if not kind: continue
        methods=set(r["methods"])
        if kind in ("ThingComp","MapComponent","WorldComponent","GameComponent","Gene","HediffComp","AbilityComp","WorldObjectComp"):
            add(wid,kind,name,"state.roundtrip" if methods & {"ExposeData","PostExposeData","CompExposeData"} else "state.transient-review",source)
            if any(m.endswith(("Tick","Update","TickInterval","TickLong","TickRare","PostTick","PostTickInterval")) for m in methods):
                add(wid,kind,name,"lifecycle.side-effects",source)
            if kind in KINDS.values(): add(wid,kind,name,"relay.identity",source)
        else:
            action={"Window":"window.confirm-cancel","MainTabWindow":"tab.open-close","ITab":"inspect.edit",
                    "FloatMenuOptionProvider":"menu.invalidated","Command_Toggle":"toggle.mixed-group",
                    "Command_Target":"target.confirm-cancel","Command_VerbTarget":"target.confirm-cancel",
                    "Designator":"designation.drag","Thing":"thing.spawn-inspect","Ability":"ability.identity",
                    "Hediff":"hediff.identity"}.get(kind,"command.native-vs-remote")
            add(wid,kind,name,action,source)
        for method in sorted(methods & {"CompGetGizmosExtra","CompGetWornGizmosExtra","CompGetGizmos","GetGizmos",
                                        "CompFloatMenuOptions","CompMultiSelectFloatMenuOptions","GetFloatMenuOptions","GetCaravanGizmos"}):
            add(wid,kind,name,"ui."+method,source)
    counts=Counter(c[0] for c in cases)
    for wid,row in packages.items():
        row["cases"]=counts[wid]
    def csvfile(name,header,rows):
        with (out/name).open("w",encoding="utf-8-sig",newline="") as f:
            writer=csv.writer(f)
            writer.writerow(header)
            writer.writerows(rows)
    csvfile("packages.csv",list(next(iter(packages.values()))),[r.values() for r in packages.values()])
    csvfile("cases.csv",["workshop","package","kind","target","scenario","moduleOrPath","status"],sorted(cases))
    csvfile("issues.csv",["workshop","source","issue"],issues)
    (out/"vectors.json").write_text(json.dumps(sorted(vectors)),encoding="utf8")
    summary=dict(version=current,folders=len(packages),status=Counter(r["status"] for r in packages.values()),
                 declared17=sum(r["declared17"] for r in packages.values()),profile=len(profile),inProfile=sum(r["profile"] for r in packages.values()),dll=len(owners),
                 cases=len(cases),casePackages=len(counts),byKind=Counter(c[2] for c in cases),
                 vectors=len(vectors),vectorPackages=len({v[0] for v in vectors}),issues=len(issues))
    print(json.dumps(summary,indent=2))
    (out/"summary.json").write_text(json.dumps(summary,indent=2),encoding="utf8")
    if a.check:
        import hashlib
        import sys
        sys.path.insert(0,str(ROOT/"Tests"))
        from run_offline import parse
        project=ROOT/"Tests/Universal/UniversalChecks.csproj"
        subprocess.run(["dotnet","build",str(project),"-c","Release","-warnaserror","-v","quiet",
                        "-p:RimWorldDir="+str(a.game.resolve())],check=True,cwd=ROOT)
        test=project.parent/"bin/Release/net10.0/UniversalChecks.dll"
        dll=test.with_name("RimStream.dll")
        sha=lambda p: hashlib.sha256(p.read_bytes()).hexdigest()
        before=sha(dll)
        log=out/"checks.log"
        with log.open("wb") as f:
            rc=subprocess.run(["dotnet",str(test),"-savedatafolder="+str(out/"Data"),"--workshop",str(out)],
                              cwd=ROOT,stdout=f,stderr=subprocess.STDOUT).returncode
        results,error=parse(log.read_text(encoding="utf-8-sig",errors="replace"))
        expected=Counter("Workshop."+wid+".Manifest" for wid in samples)
        expected.update("Workshop."+wid+"."+k+"."+name for wid,_,k,name in vectors)
        names=Counter(p["PackageId"] for p in samples.values())
        expected.update("Workshop.Duplicate."+k for k,n in names.items() if n>1)
        if 1<len(names)<=2048:
            expected.update(["Workshop.ManifestBatch"])
        complete=Counter(c["name"] for c in results)==expected
        stable=before==sha(dll)==sha(ROOT/"1.7/Assemblies/RimStream.dll")
        ok=not rc and not error and complete and stable
        report=dict(status="PASS" if ok else "FAIL",dllSha256=before,stable=stable,complete=complete,
                    expected=sum(expected.values()),passed=sum(c["status"]=="PASS" for c in results),
                    failures=[c for c in results if c["status"]!="PASS"],error=error,exit=rc,
                    scenarioStatus="NOT_RUN",samplesSha256=sha(out/"samples.json"),vectorsSha256=sha(out/"vectors.json"))
        print(json.dumps(report,ensure_ascii=True))
        (out/"checks.json").write_text(json.dumps(report,indent=2),encoding="utf8")
        if not ok:
            raise SystemExit(1)

if __name__=="__main__":
    main()
