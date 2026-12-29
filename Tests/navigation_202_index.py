"""Offline C0 inventory. Python stdlib only. No game, credentials or screenshot copying."""
import argparse
from collections import Counter
from hashlib import sha256
from pathlib import Path
import json
import re
import struct
import zipfile


def digest(path):
    return sha256(path.read_bytes()).hexdigest()


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def require(ok, message):
    if not ok:
        raise ValueError(message)


def incident(path):
    # Whitelist numeric fields only. Neither the filename nor raw text enters the fixture.
    rows = path.read_text(encoding="utf-8-sig").splitlines()
    def event(name):
        return [(i, line) for i, line in enumerate(rows, 1) if f" {name}:" in line]

    def number(line, key):
        return int(re.search(r"\b" + key + r"=(-?\d+)", line)[1])

    def millis(line):
        m, s, ms = map(int, re.search(r"\d\d:(\d\d):(\d\d)\.(\d\d\d)", line).groups())
        return 60000*m + 1000*s + ms

    (tick, wheel), = event("ROW_SCROLL_TICK")
    (settle, accepted), = event("ROW_SCROLL_SETTLE_ACCEPT")
    (wait, _), = event("VIEWPORT_WAIT_ALIGNMENT")
    (stop, rejection), = event("ROW_SCROLL_RELEASE_UNCONFIRMED")
    (end, terminal), = event("SCAN_TERMINAL")
    input_ms = millis(wheel)
    frames = []
    anchors = event("WHEEL_ANCHOR_RELEASE")
    release = event("ROW_SCROLL_RELEASE_EVIDENCE")
    require(len(anchors) == len(release) == 95, "incomplete release series")
    for i, ((a, anchor), (b, line)) in enumerate(zip(anchors, release), 1):
        require(a+1 == b and number(anchor, "sample") == number(line, "sample") == i
                and "stable=True," in line and "stableMatches=1/2," in line
                and "decision=OneRow," in line and "anchorVerdict=Unique" in anchor
                and number(anchor, "stableFrames") == i, "release order or decision")
        scores = list(map(int, re.search(r"scores=0:(\d+)\|1:(\d+)\|2:(\d+)", line).groups()))
        frames.append([b, millis(line)-input_ms, number(anchor,"anchorRow"),
                       number(anchor,"anchorColumn"), number(anchor,"anchorBest"),
                       number(line,"directionalScrollbarDelta"), number(line,"frameDistance"), *scores])
    require("scan_navigation_failed" in terminal and "partial=True" in terminal
            and "still_settling_after_release" in rejection and "freshSamples=95/24" in rejection
            and "decision=OneRow" in accepted, "wrong trace")
    return dict(schema=1, physicalRows=None, oldGridScores=None, tick=tick, delta=number(wheel,"delta"),
                accepted=settle, wait=wait, rejected=stop, end=end, printedMatches=1,
                requiredMatches=2, initialLimit=24, finalMatches=number(rejection,"releaseStable"),
                visited=number(terminal,"visited"), completed=number(terminal,"completed"),
                failed=number(terminal,"failed"), code="scan_navigation_failed",
                fields="line,msSinceTick,row,column,best,thumbDelta,frameDistance,anchor0,anchor1,anchor2",
                frames=frames)


def artifacts(root):
    report = read(root/"publish-report-2.0.1.json")
    require(report["scannerSourceRevisionId"] == "df58a950ed8a67adec1f5cb200286c78977fa01f", "wrong A")
    result = {}
    for package in report["packages"]:
        key = package["id"]
        require(key in ("win-x64-fdd","win-x64-self-contained"), "unexpected package")
        path = root/f"ZZZ-Scanner.Next-{key}.zip"
        require(digest(path) == package["sha256"].lower(), "zip mismatch")
        with zipfile.ZipFile(path) as z:
            dll = "ZZZ-Scanner.Next.dll"
            sha = sha256(z.read(dll)).hexdigest()
            require(any(f["path"] == dll and f["sha256"].lower() == sha for f in package["files"]), "dll mismatch")
        result[key] = dict(zip=package["sha256"], dll=sha)
    require(len(result)==2,"package missing")
    return result


def inventory(root):
    groups = ["probe-1080-continuous-dxgi","probe-1080-continuous-gdi","probe-1600-continuous-fixed",
              "probe-1280-dxgi-verify","probe-1280-gdi-verify"]
    captures = ["capture-1280-dxgi","capture-1280-gdi","capture-1600-dxgi","capture-1600-gdi","dxgi","gdi"]
    files, pairs, labels = {}, [], {}
    def add(bag, paths, expected, kind):
        ids = []
        for path in paths:
            name = path.relative_to(root).as_posix()
            if name not in files:
                data = path.read_bytes()
                w,h = struct.unpack(">II",data[16:24])
                files[name] = dict(sha=sha256(data).hexdigest(), width=w, height=h)
            ids.append(name)
        key = f"p{len(pairs)+1:04}"
        times = None
        if kind == "motion":
            stamps = {s["file"]: s.get("elapsedMs") for s in meta["samples"]}
            times = [stamps[p.name] for p in paths[1:-1]]
            require(all(t is not None for t in times) and times == sorted(set(times)), "invalid timestamps")
        pairs.append(dict(id=key, **bag, files=ids, motionMs=times))
        labels[key] = dict(rows=expected,source=kind)
    for g in groups+captures:
        probe = g in groups
        candidates = (root/g).glob("*/"+("wheel-anchor-probe-result.json" if probe else "manifest.json"))
        manifest, = [m for m in candidates if (m.parent/("run-001-before.png" if probe else "wheel-before.png")).is_file()]
        meta = read(manifest)
        d = manifest.parent
        h = meta["clientHeight"]
        require(meta["inventoryCount"]==990, "check source grouping")
        bag = dict(height=h, dpi=meta.get("dpi"), backend=meta["captureMode"],
                   x=meta.get("cropX",round(96*h/1080)),y=meta.get("cropY",round(208*h/1080)))
        if probe:
            previous = None
            for row in meta["results"]:
                require(row["Success"] and row["RowsAdvanced"] == 1, "check historical label")
                name = "run-%03d-" % row["run"]
                a,b = d/(name+"before.png"),d/(name+"after.png")
                add(bag,[a,b],1,"historical")
                if previous and meta["continuous"]:
                    add(bag,[previous[1],a],0,"same_view")
                    add(bag,[previous[0],b],2,"composed")
                previous = a,b
        else:
            add(bag,[d/"wheel-before.png",*sorted(d.glob("wheel-motion-*.png")),d/"wheel-after.png"],1,"motion")
            for n in range(1,5):
                add(bag,[d/f"click-r{n}-{s}.png" for s in ["before","after"]],0,"selection")
            if (d/"two-rows-before.png").exists():
                add(bag,[d/"two-rows-before.png",d/"two-rows-after.png"],2,"unverified_double")
    counts = Counter(l["source"] for l in labels.values())
    require(counts == dict(historical=300,same_view=237,composed=237,motion=6,selection=24,unverified_double=2),counts)
    return dict(schema=1,group="warehouse990",split="development",files=files,pairs=pairs),labels


def main():
    p=argparse.ArgumentParser()
    for flag in ("source","release","output"):
        p.add_argument("--"+flag,type=Path,required=True)
    p.add_argument("--incident",type=Path)
    args=p.parse_args()
    samples,labels=inventory(args.source)
    hashes=artifacts(args.release)
    payloads={"frames":samples,"truth":labels,"packages":hashes}
    if args.incident:
        payloads["incident"]=incident(args.incident)
    args.output.mkdir(parents=True,exist_ok=False)
    for name,value in payloads.items():
        path=args.output/(name+".json")
        path.write_bytes((json.dumps(value,sort_keys=True,separators=(',',':'))+"\n").encode())
        print(name,digest(path))


if __name__ == "__main__":
    main()
