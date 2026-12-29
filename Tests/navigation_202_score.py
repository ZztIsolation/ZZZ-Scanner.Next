"""C1/C2 offline verifier. Labels are read after the blind measurement is complete."""
import argparse
from collections import Counter, defaultdict
from statistics import median
import json
from math import remainder
from pathlib import Path
from navigation_202_index import read, digest, require


def rank(costs):
    return costs.index(min(costs)) if costs and costs.count(min(costs)) == 1 else None


def ablations(parts):
    """Omit one region at a time. All remaining informative regions must agree."""
    results = []
    for omit in range(len(parts)):
        votes = {p["Best"] for i, p in enumerate(parts) if i != omit and p["Best"] is not None}
        results.append(next(iter(votes)) if len(votes) == 1 else None)
    return results


def stats(values):
    if not values:
        return None
    s = sorted(values)
    return [round(median(s), 3), round(s[(len(s)*95-1)//100], 3), round(max(s), 3)]


def grid_track(frames, times, track):
    """Recompute the unwrapped displacement from the recorded phase and compare to the border."""
    origin = frames[0]
    pitch = origin["Grid"]["Pitch"]
    y = origin["Border"]["Center"]
    phase = origin["Grid"]["Offset"]
    if not pitch or y is None or phase is None or abs(phase) > pitch*.04:
        return False
    net = furthest = moving = 0
    for i, f in enumerate(frames[1:-3]):
        g, center = f["Grid"], f["Border"]["Center"]
        if (center is None or g["Offset"] is None or not g["BandPitch"] or
                abs(g["BandPitch"]-pitch) > pitch*.04 or g["Residual"] is None or g["Residual"] > pitch*.04 or
                i and not 0 < round(times[i])-round(times[i-1]) <= 120):
            return False
        delta = remainder(phase-g["Offset"], pitch)
        net += delta
        if abs(delta) >= pitch*.45 or abs(y-center-net) > pitch*.08 or furthest-net > pitch*.08:
            return False
        moving += delta > pitch*.04 and .08 < net/pitch < .92
        phase = g["Offset"]
        furthest = max(furthest, net)
    return moving >= 2 and abs(net/pitch-1) <= .08 and abs(net-track["Pixels"]) < .001


def evaluate(index, observations):
    source = read(index/"frames.json")
    truth = read(index/"truth.json")
    header, *records, end = [json.loads(line) for line in observations.read_text(encoding="utf-8-sig").splitlines()]
    require(header["build"] in ("2.0.2-c1-observe", "2.0.2-c4-shadow-observe", "2.0.2-c4-motion-observe", "2.0.2-c4-grid-observe") and
            header["index"].lower() == digest(index/"frames.json"), "wrong candidate or data")
    require(header["parts"] == ["slot","portrait","lock","art"],"wrong feature order")
    ids = [p["id"] for p in source["pairs"]]
    require([r["Id"] for r in records] == ids and len(ids) == len(set(ids))
            and set(ids) == set(truth), "missing or reordered input")
    require(end == dict(complete=True, pairs=len(ids), frames=sum(len(p["files"]) for p in source["pairs"])),
            "incomplete observation")
    groups = defaultdict(lambda: defaultdict(Counter))
    misses = defaultdict(list)
    times, comparisons, errors, offsets, tracks = [], [], [], [], []
    fits = Counter()
    for bag, row in zip(source["pairs"],records):
        label = truth[row["Id"]]
        k, group = label["rows"], label["source"]
        frames = row["frames"]
        require([f["Sequence"] for f in frames] == list(range(1,1+len(bag["files"]))), "frame sequence")
        first, last = frames[0],frames[-1]
        step = bag["height"]*175/1080
        for f in [first,last]:
            grid=f["Grid"]
            for method in ("LabelPitch","BandPitch","BodyPitch"):
                if grid[method] is not None:
                    fits[method]+=1
            if grid["Pitch"] is not None:
                errors.append(abs(grid["Pitch"]-step))
                offsets.append(abs(grid["Offset"]))
        times.extend(f["CostMs"] for f in frames)
        c = row["compare"]
        comparisons.append(c["CostMs"])
        pred = {"whole":rank(row["old"]), "interior":rank(row["interior"]), "all":c["Combined"]["Best"]}
        require(len(c["Parts"]) == len(header["parts"]), "missing region comparison")
        without = ablations(c["Parts"])
        require("Without" not in c or c["Without"] == without, "inconsistent legacy ablation")
        for j, part in enumerate(header["parts"]):
            pred[part] = c["Parts"][j]["Best"]
            pred["without_"+part] = without[j]
        pred["slot_rank_only"] = rank(c["Parts"][0]["Costs"])
        if "endpoint" in row:
            require(row["endpoint"] in (0, 1, 2, None) and type(row["separable"]) is bool,
                    "invalid grid evidence")
            pred["distributed"] = row["DistributedRows"]
            pred["endpoint"] = row["endpoint"]
        if group in ("historical","motion","unverified_double"):
            y0,y1 = first["Border"]["Center"],last["Border"]["Center"]
            pitch = first["Grid"]["Pitch"]
            old0,old1 = first["FixedRow"],last["FixedRow"]
            pred["fixed"] = old0-old1 if old0 and old1 else None
            # Illustration of measurement residual only, never a motion authorization.
            if y0 is not None and y1 is not None and pitch:
                distance = (y0-y1)/pitch
                pred["border"] = round(distance) if abs(distance-round(distance))<.1 else None
            else:
                pred["border"] = None
        if row["motion"]:
            summary = dict(id=row["Id"], height=bag["height"], backend=bag["backend"], **row["motion"])
            if header["build"] in ("2.0.2-c4-motion-observe", "2.0.2-c4-grid-observe"):
                proof = row["witness"]
                require(bag["motionMs"] and len(row["releases"]) == 2 and
                        type(row["supported"]) is bool, "missing motion evidence")
                if row["supported"]:
                    t = proof["Track"]
                    require(t and not t["HasGap"] and not t["Reversed"], "invalid motion")
                    if proof["Status"] == "grid_track":
                        require(header["build"] == "2.0.2-c4-grid-observe" and
                                grid_track(frames, bag["motionMs"], t), "unverified grid motion")
                    else:
                        require(proof["Status"] == "one_row" and proof["Smoothed"]["Pixels"] is not None and
                                proof["LeftPixels"] is not None and proof["RightPixels"] is not None, "unverified motion")
                summary.update(witness=proof["Status"], supported=row["supported"])
                pred["motion_recovery"] = 1 if row["supported"] else None
            tracks.append(summary)
        for signal, result in pred.items():
            outcome = "unknown" if result is None else ("same" if result==k else "different")
            for g in [group, group+"_"+str(bag["height"])]:
                groups[g][signal][outcome]+=1
            if outcome=="different":
                misses[signal].append(row["Id"])
    return dict(fits=fits,distribution=groups,disagreements=misses, motion=tracks, rows=len(records),
                frames=end["frames"], fittedEndpoints=len(errors), pitchErrorPx=stats(errors),
                phasePx=stats(offsets), layoutAnchorMs=stats(times),compareMs=stats(comparisons),
                sourceIndex=header["index"],truthHash=digest(index/"truth.json"),reportHash=digest(observations))


def main():
    p=argparse.ArgumentParser()
    p.add_argument("index",type=Path)
    p.add_argument("observations",type=Path)
    p.add_argument("result",type=Path)
    args=p.parse_args()
    report=evaluate(args.index,args.observations)
    with args.result.open("x",encoding="utf8") as output:
        json.dump(report,output,indent=2)
    for g, table in report["distribution"].items():
        if not g[-1].isdigit():
            print(g," ".join(k+"="+"/".join(str(v[t]) for t in ("same","unknown","different"))
                             for k,v in table.items()))
    print({k:v for k,v in report.items() if k not in ["distribution","disagreements"]})


if __name__=="__main__":
    main()
