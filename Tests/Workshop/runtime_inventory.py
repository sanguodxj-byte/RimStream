"""Join the two GABS runtime inventories to the exact scanned Workshop directories."""
import argparse
import csv
import json
import ntpath
import xml.etree.ElementTree as ET
from collections import Counter, defaultdict
from pathlib import Path

def key(path):
    if not path or not ntpath.isabs(path):
        raise ValueError("runtime root must be absolute")
    return ntpath.normcase(ntpath.normpath(path))

def pair_inventory(profile, hosts, clients):
    if not profile or len(set(profile)) != len(profile):
        raise ValueError("expected unique profile entries")
    if len(hosts) != len(profile) or len(clients) != len(profile):
        raise ValueError("incomplete runtime inventory")
    seen = set()
    for order, (pkg, host, client) in enumerate(zip(profile, hosts, clients)):
        for item in (host, client):
            if item["packageId"].lower() != pkg or item.get("loadedInSession", True) is not True:
                raise ValueError(f"load order or inactive package at {order}: {pkg}")
        root = key(host["rootDir"])
        if root != key(client["rootDir"]) or root in seen:
            raise ValueError(f"mismatched or duplicate runtime directory for {pkg}")
        seen.add(root)
        if host.get("version") != client.get("version"):
            raise ValueError(f"version mismatch for {pkg}")
        yield order, pkg, root, host

def select(sample_by_path, pkg, root, workshop):
    sample = sample_by_path.get(root)
    if sample is not None:
        if sample["PackageId"].lower() != pkg:
            raise ValueError(f"runtime and About.xml disagree for {pkg}")
        return sample["Workshop"]
    if ntpath.dirname(root) == key(workshop):
        raise ValueError(f"unscanned Workshop directory for {pkg}")
    return ""

def build(profile, runtime, scan, workshop):
    with (scan/"packages.csv").open(encoding="utf-8-sig") as f:
        packages = {r["workshop"]:r for r in csv.DictReader(f)}
    samples = json.loads((scan/"samples.json").read_text(encoding="utf8"))
    by_path = {key(s["Root"]):s for s in samples}
    alternatives = defaultdict(set)
    for sample in samples:
        alternatives[sample["PackageId"]].add(sample["Workshop"])
    actions = defaultdict(Counter)
    with (scan/"cases.csv").open(encoding="utf-8-sig") as f:
        for row in csv.DictReader(f):
            actions[row["workshop"]][row["scenario"]] += 1
    for order, pkg, root, host in pair_inventory(profile, *runtime):
        wid = select(by_path, pkg, root, workshop)
        info = packages.get(wid, {})
        excluded = sorted(alternatives[pkg] - {wid})
        candidates = actions[wid]
        yield dict(order=order, package=pkg, name=host["name"], workshop=wid, excluded=",".join(excluded),
                   version=host.get("version",""), root=host["rootDir"], scan=info.get("status","LOCAL_OR_CORE"),
                   dll=info.get("dll",""), defs=info.get("defs",""), patches=info.get("patches",""),
                   cases=sum(candidates.values()), scenarios=" | ".join(sorted(candidates)),
                   load="MATCH", interaction="NOT_RUN")

def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("--runtime", type=Path, required=True, help="JSON pair of ordered host and client package arrays")
    cli.add_argument("--scan", type=Path, required=True)
    cli.add_argument("--profile", type=Path, default=Path(__file__).resolve().parents[2]/"Docs/profiles/mods_200_profile.xml")
    cli.add_argument("--workshop", default="D:/Steam/steamapps/workshop/content/294100")
    cli.add_argument("--out", type=Path, required=True)
    args = cli.parse_args()
    profile = [node.text.strip().lower() for node in ET.parse(args.profile).findall("./activeMods/li")]
    runtime = json.loads(args.runtime.read_text(encoding="utf-8-sig"))
    rows = list(build(profile, runtime, args.scan, args.workshop))
    with args.out.open("w", encoding="utf-8-sig", newline="") as f:
        writer = csv.DictWriter(f, fieldnames=rows[0].keys())
        writer.writeheader()
        writer.writerows(rows)
    print(len(rows), "matched,", sum(bool(r["workshop"]) for r in rows), "Workshop roots,",
          sum(r["cases"] for r in rows), "candidate scenarios")

if __name__ == "__main__":
    main()
