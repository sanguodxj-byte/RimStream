"""Run RimCoop's offline suites, retaining isolated logs and machine-readable evidence."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import time
from datetime import datetime, timezone

ROOT = Path(__file__).resolve().parents[1]
BRIDGE_TOOLS = ROOT.parent / "rimdevtools/bridge-tools/RimUiAutomation.BridgeTools"
DLL = ROOT / "1.7/Assemblies/RimCoop.dll"
PROJECTS = {p.stem.removesuffix("Checks"): p for p in sorted((ROOT / "Tests").rglob("*Checks.csproj"))
            if not {"bin", "obj"}.intersection(p.relative_to(ROOT).parts)}
EXPECTED = {"Command", "Gameplay", "Native", "Mirror", "Net", "Sync", "UiBridgeTools", "Universal"}
CASE = re.compile(r"^(?:\[(PASS|FAIL)\]|(PASS|FAIL)(?: \d+)?:)\s+(.+)$")
TOTAL = re.compile(r"^(?:ALL (\d+) M\d \w+ CHECKS PASSED\.|(\d+) (?:native component )?checks passed|"
                   r"\w+Checks: (\d+)/(\d+) passed\.|\w+Checks summary: (\d+) passed, (\d+) failed\.)$", re.M)

def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()

def sources():
    entries = {str(p.relative_to(ROOT)): digest(p) for base in ("Source", "Tests")
               for p in sorted((ROOT/base).rglob("*")) if p.suffix in (".cs", ".csproj", ".py")
               and not {"bin", "obj", "__pycache__"}.intersection(p.relative_to(ROOT).parts)}
    for p in sorted(BRIDGE_TOOLS.rglob("*")):
        if p.suffix in (".cs", ".csproj", ".py") and not {"bin", "obj", "__pycache__"}.intersection(p.relative_to(BRIDGE_TOOLS).parts):
            entries[f"bridge-tools/RimUiAutomation.BridgeTools/{p.relative_to(BRIDGE_TOOLS).as_posix()}"] = digest(p)
    return entries

def parse(text):
    cases = []
    for line in text.splitlines():
        if m := CASE.match(line):
            status = m[1] or m[2]
            cases.append({"name": m[3].split(": ", 1)[0] if status == "FAIL" else m[3], "status": status})
    totals = TOTAL.findall(text)
    if len(totals) != 1:
        return cases, "missing or ambiguous test summary"
    a,b,c,d,e,f = totals[0]
    passed = int(a or b or c or e)
    count = int(d) if d else passed + int(f or 0)
    if count == 0 or count != len(cases) or passed != sum(t["status"] == "PASS" for t in cases):
        return cases, f"inconsistent result: summary={passed}/{count}, cases={len(cases)}"
    return cases, None if count == passed else "failed checks"

def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("--suite", choices=sorted(PROJECTS), action="append", help="repeat for multiple suites")
    cli.add_argument("--contracts", action="store_true", help="only the synthetic contracts in Universal")
    cli.add_argument("--timeout", type=int, default=240, help="seconds per command")
    args = cli.parse_args()
    if args.contracts and args.suite:
        cli.error("--contracts cannot be combined with --suite")
    if args.timeout <= 0:
        cli.error("timeout must be positive")
    selected = ["Universal"] if args.contracts else list(dict.fromkeys(args.suite or PROJECTS))
    if not args.suite and not args.contracts and EXPECTED.difference(PROJECTS):
        cli.error(f"missing suites: {sorted(EXPECTED.difference(PROJECTS))}")
    stamp = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%S-%fZ")
    out = ROOT / "_Work/offline" / stamp
    out.mkdir(parents=True)
    print(out, flush=True)
    before = sources()
    (out/"sources.json").write_text(json.dumps(before, indent=2), encoding="utf-8")
    report = {"timestamp": stamp, "mode": "contracts" if args.contracts else "offline",
              "selected": selected, "steps": [], "suites": [], "errors": []}
    def step(name, cmd):
        started = time.monotonic()
        path = out / (name + ".log")
        with path.open("wb") as log:
            try:
                rc = subprocess.run(cmd, cwd=ROOT, stdout=log, stderr=subprocess.STDOUT, timeout=args.timeout,
                                    env={**os.environ, "DOTNET_CLI_UI_LANGUAGE":"en-US"}).returncode
            except (subprocess.TimeoutExpired, OSError) as exc:
                log.write(str(exc).encode("utf-8"))
                rc = -1
        report["steps"].append(dict(command=cmd, log=path.name, exit=rc, seconds=round(time.monotonic()-started, 3)))
        if rc:
            report["errors"].append(f"{name} exited {rc}")
            print(report["errors"][-1], flush=True)
        return rc, path.read_text(encoding="utf-8-sig", errors="replace")

    def build(project, strict=False):
        flags = ["-warnaserror"] if strict else []
        return step("build-"+project.stem, ["dotnet","build",str(project.relative_to(ROOT)),"-c","Release","-v","quiet",*flags])[0]

    if not build(ROOT / "Source/RimCoop.csproj", True):
        report["dllSha256"] = digest(DLL)
        game = Path(os.environ.get("RimWorldDir") or r"D:\Steam\steamapps\common\RimWorld")
        if (game / "Version.txt").exists():
            report["gameVersion"] = (game / "Version.txt").read_text(encoding="utf-8-sig").strip()
        for name in selected:
            proj = PROJECTS[name]
            entry = dict(suite=name, status="ERROR", cases=[])
            report["suites"].append(entry)
            if build(proj):
                continue
            test = proj.parent / "bin/Release/net10.0" / (proj.stem+".dll")
            if digest(DLL) != report["dllSha256"] or (name == "Universal" and
                    digest(test.with_name("RimCoop.dll")) != report["dllSha256"]):
                report["errors"].append(name + ": binary changed")
                break
            entry["sha256"] = digest(test)
            if name == "UiBridgeTools":
                entry["bridgeSha256"] = digest(test.with_name("RimUiAutomation.BridgeTools.dll"))
            data = out / ("Data-"+name)
            data.mkdir()
            cmd = ["dotnet", str(test), "-savedatafolder="+str(data)]
            if args.contracts:
                cmd.append("--contracts")
            rc, text = step(proj.stem, cmd)
            cases, error = parse(text)
            if args.contracts and any(not c["name"].startswith("Contract.") for c in cases):
                error = "unexpected cases in contract-only run"
            entry.update(cases=cases, status="FAIL" if error or rc else "PASS")
            if error:
                report["errors"].append(name+": "+error)
            print(name, entry["status"], len(cases), error or "", flush=True)
        if digest(DLL) != report["dllSha256"]:
            report["errors"].append("DLL changed during run")
    if before != sources():
        report["errors"].append("sources changed during run")
    report["passed"] = sum(c["status"]=="PASS" for s in report["suites"] for c in s["cases"])
    report["failed"] = sum(c["status"]=="FAIL" for s in report["suites"] for c in s["cases"])
    report["notRun"] = [name for name in selected if not any(s["suite"] == name and s["cases"] for s in report["suites"])]
    report["status"] = "FAIL" if report["errors"] or report["notRun"] else "PASS"
    (out/"report.json").write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    print(report["status"], report["passed"], "passed", *report["errors"], sep=" ")
    return int(report["status"] != "PASS")

if __name__ == "__main__":
    sys.exit(main())
