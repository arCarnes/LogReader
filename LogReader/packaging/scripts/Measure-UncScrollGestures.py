"""Run the completed-file UNC comparison on an unobstructed Windows desktop."""

import argparse
from itertools import permutations
import json
from math import ceil
from pathlib import Path
from statistics import median
import subprocess
from hashlib import file_digest
from tempfile import TemporaryDirectory
from uuid import uuid4


VARIANTS = ("stock", "adaptive", "reuse")
RUNTIME = {"WeezTail.dll", "LogReader.Core.dll", "LogReader.Infrastructure.dll"}
RECIPE = "large-log-ui-gestures-v1"
OPERATIONS = {
    ("unc-single", "dashboard-load"): "single-index-ms",
    ("unc-batch", "dashboard-load"): "batch-index-ms",
    ("unc-single", "scroll-dump"): "single-dense-jump-ms",
    ("unc-batch", "scroll-dump"): "batch-dense-jump-ms",
    ("unc-contention", "raw-preview"): "contended-preview-ms",
}


def fingerprint(path):
    with path.open("rb") as stream:
        return file_digest(stream, "sha256").hexdigest().upper()


def write_json(path, data):
    with TemporaryDirectory(dir=path.parent) as staging:
        pending = Path(staging) / path.name
        with pending.open("x", encoding="utf-8") as stream:
            json.dump(data, stream, indent=2, allow_nan=False)
            stream.write("\n")
        pending.rename(path)


def read_json(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def read_resumable_json(path):
    if not path.exists():
        return None
    try:
        data = read_json(path)
    except (json.JSONDecodeError, UnicodeDecodeError):
        # Preserve partial files from runs made before reports were published atomically.
        partial = path.with_name(f"{path.stem}.interrupted-{uuid4().hex}.json")
        path.rename(partial)
        print(f"Preserved incomplete evidence as {partial.name}", flush=True)
        return None
    if not isinstance(data, dict):
        raise ValueError(f"Expected an object in {path.name}.")
    return data


def check_bundles(bundles):
    hashes = {
        variant: {str(path.relative_to(bundle)): fingerprint(path)
                  for path in bundle.rglob("*") if path.is_file() and path.suffix != ".pdb"}
        for variant, bundle in bundles.items()
    }
    for variant, expected in (("adaptive", RUNTIME), ("reuse", {"WeezTail.dll"})):
        base = hashes["stock" if variant == "adaptive" else "adaptive"]
        current = hashes[variant]
        changes = {name for name in base.keys() | current.keys() if base.get(name) != current.get(name)}
        if changes != expected or not expected <= base.keys() & current.keys():
            raise ValueError(f"{variant} bundle does not have the expected runtime-only differences: {sorted(changes)}")
    return hashes


def run(executable, arguments, log):
    with log.open("x", encoding="utf-8") as stream:
        result = subprocess.run([executable, *arguments], stdout=stream, stderr=subprocess.STDOUT,
                                timeout=620, check=False)
    if result.returncode != 0:
        raise RuntimeError(f"{log.stem} failed with exit code {result.returncode}. See its local log.")


def next_log(output, stem):
    path = output / (stem + ".log")
    attempt = 0
    while path.exists():
        attempt += 1
        path = output / f"{stem}-retry-{attempt}.log"
    return path


def changes(frames, name):
    return [current for prior, current in zip(frames, frames[1:]) if current[name] != prior[name]]


def during(frames, start, end):
    return [frame["Milliseconds"] for frame in frames if start <= frame["Milliseconds"] <= end]


def largest_gap(events, start, end):
    times = [start, *events, end]
    return max(next_time - prior for prior, next_time in zip(times, times[1:]))


def gesture_metrics(gesture):
    frames = gesture["Frames"]
    inputs = gesture["Inputs"]
    drag = gesture["Name"] == "thumb-drag"
    motion = [item for item in inputs if item["Kind"] == ("move" if drag else "wheel")]
    wheel_events = gesture["WheelEvents"]
    if len(motion) != (100 if drag else 10) or (not drag and not 1 <= len(wheel_events) <= 10):
        raise ValueError("The gesture trace has incomplete desktop input.")
    start = motion[0]["Milliseconds"]
    end = inputs[-1]["Milliseconds"]
    final = gesture["FinalLine"]
    if len(frames) < 2 or frames[-1]["ViewportLine"] != final:
        raise ValueError("The gesture trace does not cover the visible indexed destination.")

    viewport = changes(frames, "ViewportLine")
    if frames[0]["ViewportLine"] != gesture["StartLine"]:
        viewport.insert(0, frames[0])
    viewport_times = during(viewport, start, end)
    final_frame = next(frame for frame in reversed(viewport) if frame["ViewportLine"] == final)
    metrics = {
        "viewport-updates-during": [len(viewport_times)],
        "viewport-updates-total": [len(viewport)],
        "viewport-longest-gap-ms": [largest_gap(viewport_times, start, end)],
        "final-rows-ms": [max(0.0, final_frame["Milliseconds"] - end)],
    }
    if drag:
        thumb = changes(frames, "ThumbY")
        if frames[0]["RequestedLine"] != gesture["StartLine"]:
            thumb.insert(0, frames[0])
        last_matched = -1
        latencies = []
        matched_frames = []
        for frame in thumb:
            time = frame["Milliseconds"]
            # Compare the rendered center to injected cursor positions. A frame normally
            # skips several input positions. Do not attribute a frame to a skipped move.
            match = next((i for i in range(len(motion) - 1, last_matched, -1)
                          if motion[i]["Milliseconds"] <= time
                          and abs(motion[i]["CursorY"] - frame["ThumbY"]) <= 2), None)
            if match is not None:
                last_matched = match
                latencies.append(time - motion[match]["Milliseconds"])
                matched_frames.append(frame)
        thumb_times = during(matched_frames, start, end)
        if not thumb_times or not latencies:
            raise ValueError("No rendered thumb movement could be matched to native mouse input.")
        metrics.update({"thumb-updates-during": [len(thumb_times)],
                        "thumb-longest-gap-ms": [largest_gap(thumb_times, start, end)],
                        "thumb-input-to-render-ms": latencies,
                        "thumb-backtracking-frames": [sum(current["ThumbY"] < prior["ThumbY"] - 2
                            for prior, current in zip(frames, frames[1:]) if start <= current["Milliseconds"] <= end)]})
    else:
        latencies = []
        for frame in viewport:
            step = (frame["ViewportLine"] - gesture["StartLine"]) // 3
            if not 1 <= step <= len(wheel_events):
                raise ValueError("Unexpected rendered viewport during the wheel sequence.")
            latencies.append(frame["Milliseconds"] - wheel_events[step - 1]["Milliseconds"])
        metrics["wheel-event-to-rows-ms"] = latencies
        metrics["wheel-events-routed"] = [len(wheel_events)]
    return {f"{gesture['Name']}/{name}": values for name, values in metrics.items()}


def check_report(report, manifest_hash, hashes):
    if (report["measurementRecipe"] != RECIPE or report["manifestHash"] != manifest_hash
            or not report["desktopRequired"] or not report["ownedWorkDrained"]
            or report["diagnostics"] is not None):
        raise ValueError("Incompatible, incomplete or instrumented timing report.")
    if {item["name"] + ".dll": item["sha256"] for item in report["artifacts"]} != {
            name: hashes[name] for name in RUNTIME | {"LogReader.Tests.dll"}}:
        raise ValueError("The reported binaries do not match this variant's verified bundle.")
    samples = {(sample["Fixture"], sample["Operation"]): sample for sample in report["samples"]}
    if len(samples) != len(report["samples"]) or not OPERATIONS.keys() <= samples.keys():
        raise ValueError("The timing report is missing a required scenario or contains duplicate samples.")
    gestures = {(item["Name"], item["Iteration"]): item for item in report["gestures"]}
    expected = {("thumb-drag", i) for i in range(1, 11)} | {("wheel-spaced", 1), ("wheel-rapid", 1)}
    if len(gestures) != len(report["gestures"]) or gestures.keys() != expected:
        raise ValueError("The timing report is missing a required gesture or contains duplicates.")
    exact = {key: (item["ExactResultSha256"], item["Units"], item["PublicationKind"])
             for key, item in samples.items()}
    metrics = {label: [samples[key]["Milliseconds"]] for key, label in OPERATIONS.items()}
    for gesture in gestures.values():
        for label, values in gesture_metrics(gesture).items():
            metrics.setdefault(label, []).extend(values)
    return exact, metrics


def describe(values):
    ordered = sorted(values)
    return {"count": len(values), "median": median(values), "p95": ordered[ceil(len(values) * .95) - 1],
            "worst": ordered[-1]}


def summarize(rounds):
    summary = {}
    for key in sorted(rounds[0]["stock"]):
        entry = {variant: describe([value for group in rounds for value in group[variant][key]])
                 for variant in VARIANTS}
        entry["rounds"] = [{variant: describe(group[variant][key]) for variant in VARIANTS} for group in rounds]
        entry["paired"] = {}
        for baseline, candidate in (("stock", "adaptive"), ("stock", "reuse"), ("adaptive", "reuse")):
            comparisons = {}
            for statistic in ("median", "p95", "worst"):
                differences = [group[candidate][statistic] - group[baseline][statistic] for group in entry["rounds"]]
                comparisons[statistic] = {"deltas": differences, "medianDelta": median(differences)}
                if key.endswith("-ms"):
                    comparisons[statistic]["over30MsRounds"] = sum(delta > 30 for delta in differences)
            entry["paired"][candidate + "-vs-" + baseline] = comparisons
        summary[key] = entry
    return summary


def drag_sensitivity(output, round_count):
    """Compare corresponding drags, then repeat without triplets with reverse thumb movement."""
    drag_prefix = "thumb-drag/"
    latency_metrics = ("thumb-input-to-render-ms", "thumb-longest-gap-ms", "viewport-longest-gap-ms", "final-rows-ms")
    comparisons = (("stock", "adaptive"), ("stock", "reuse"), ("adaptive", "reuse"))
    samples = []
    backtracking = []
    for number in range(1, round_count + 1):
        gestures = {variant: {item["Iteration"]: gesture_metrics(item)
                              for item in read_json(output / f"round-{number}-{variant}.json")["gestures"]
                              if item["Name"] == "thumb-drag"}
                    for variant in VARIANTS}
        flagged = {variant: [i for i, metrics in gestures[variant].items()
                             if metrics[drag_prefix + "thumb-backtracking-frames"][0] > 0]
                   for variant in VARIANTS}
        backtracking.append(flagged)
        for i in range(1, 11):
            metrics = {variant: {key: describe(gestures[variant][i][drag_prefix + key])["p95"]
                                 for key in latency_metrics} for variant in VARIANTS}
            samples.append((any(i in flagged[variant] for variant in VARIANTS), metrics))

    def compare(group):
        results = {}
        for base, variant in comparisons:
            key = f"{variant}-vs-{base}"
            results[key] = {}
            for metric in latency_metrics:
                deltas = [sample[variant][metric] - sample[base][metric] for sample in group]
                if deltas:
                    results[key][metric] = {**describe(deltas), "over30MsDrags": sum(delta > 30 for delta in deltas)}
        return results

    return {"backtrackingIterationsByRound": backtracking,
            "allDrags": compare([sample for _, sample in samples]),
            "withoutBacktracking": compare([sample for flagged, sample in samples if not flagged])}


def local_path(value):
    path = Path(value).resolve()
    if str(path).startswith("\\\\"):
        raise argparse.ArgumentTypeError("Bundles, reports and the private manifest must use local paths.")
    return path


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for argument in ("manifest", "verifier", "stock", "adaptive", "reuse", "output"):
        parser.add_argument("--" + argument, required=True, type=local_path)
    parser.add_argument("--resume", action="store_true", help="Continue an incomplete comparison with identical inputs.")
    args = parser.parse_args()
    bundles = {variant: getattr(args, variant) for variant in VARIANTS}
    hashes = check_bundles(bundles)
    manifest_hash = fingerprint(args.manifest)
    orders = list(permutations(VARIANTS))
    provenance = {"manifestHash": manifest_hash, "orders": [list(order) for order in orders], "hashes": hashes}
    if args.resume:
        if read_json(args.output / "provenance.json") != provenance or (
                read_resumable_json(args.output / "summary.json") is not None):
            raise ValueError("Resumption requires an incomplete comparison with identical inputs and orders.")
    else:
        args.output.mkdir()
        write_json(args.output / "provenance.json", provenance)
    run(args.verifier, ["verify-large", args.manifest], next_log(args.output, "verify-before"))
    rounds = []
    expected = None
    for number, order in enumerate(orders, start=1):
        metrics_by_variant = {}
        for variant in order:
            stem = f"round-{number}-{variant}"
            report_path = args.output / (stem + ".json")
            report = read_resumable_json(report_path) if args.resume else None
            pending = None
            if report is not None:
                print(f"Round {number}/{len(orders)} - {variant} (preserved)", flush=True)
            else:
                print(f"Round {number}/{len(orders)} - {variant}", flush=True)
                log = next_log(args.output, stem)
                pending = log.with_suffix(".partial.json")
                run(bundles[variant] / "LogReader.Tests.exe", ["ui-large-gestures", args.manifest, pending], log)
                report = read_json(pending)
            exact, metrics_by_variant[variant] = check_report(report, manifest_hash, hashes[variant])
            if expected is None:
                expected = exact
            elif exact != expected:
                raise ValueError(f"Exact index and viewport outputs differ at {stem}.")
            if pending is not None:
                pending.rename(report_path)
        rounds.append(metrics_by_variant)
        round_metrics = args.output / f"round-{number}-metrics.json"
        current = summarize(rounds[-1:])
        preserved = read_resumable_json(round_metrics) if args.resume else None
        if preserved is not None:
            if preserved != current:
                raise ValueError(f"Preserved round {number} metrics differ from the timing reports.")
        else:
            write_json(round_metrics, current)
    run(args.verifier, ["verify-large", args.manifest], next_log(args.output, "verify-after"))
    if fingerprint(args.manifest) != manifest_hash or check_bundles(bundles) != hashes:
        raise ValueError("Benchmark inputs changed during the run.")
    write_json(args.output / "summary.json", {"orders": orders, "metrics": summarize(rounds),
                                             "dragSensitivity": drag_sensitivity(args.output, len(rounds))})


if __name__ == "__main__":
    main()
