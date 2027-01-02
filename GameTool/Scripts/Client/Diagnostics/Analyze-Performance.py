"""CH05K: Analyze GameViewer performance logs (Python 3, standard library)."""
import argparse
import json
import math
import re
from pathlib import Path

SESSION = re.compile(r"^(frame-\d{8}-\d{6}-\d{3}-\d+)(?:_(\d{4,}))?\.log$", re.I)


def session_files(path, single_file=False):
    path = Path(path).absolute()
    match = SESSION.fullmatch(path.name)
    if single_file or not match:
        return [path]
    selected = []
    for candidate in path.parent.glob(match.group(1) + "*.log"):
        other = SESSION.fullmatch(candidate.name)
        if candidate.is_file() and not candidate.is_symlink() and other and other.group(1).lower() == match.group(1).lower():
            selected.append((int(other.group(2) or 0), candidate))
            if len(selected) > 1024:
                raise ValueError("Session exceeds 1024 segments.")
    return [p for _, p in sorted(selected, key=lambda item: (item[0], item[1].name))]


def analyze(path, single_file=False):
    paths = session_files(path, single_file)
    if not paths:
        raise ValueError("No session segments.")
    counts, peaks, landscape, spikes = {}, {}, {}, dict.fromkeys(("over33", "over50", "over250"), 0)
    samples = 0
    seconds = 0.0
    windows = skipped = 0
    low1 = None
    for segment in paths:
        if segment.is_symlink():
            raise ValueError("Linked log file is not supported.")
        with segment.open(encoding="utf-8-sig", errors="replace") as reader:
            while True:
                line = reader.readline(65537)
                if not line:
                    break
                if len(line) > 65536:
                    skipped += 1
                    while line and not line.endswith("\n"):
                        line = reader.readline(65537)
                    continue
                if not line.endswith("\n"):
                    # The active writer may not have completed this record.
                    continue
                for tag in ("PACING", "LANDSCAPE", "GPU", "NETWORK", "RENDER-STALL", "SLOW-TICK"):
                    if re.search(r"\b" + tag + r"\b", line):
                        counts[tag] = counts.get(tag, 0) + 1
                if " PACING " in line:
                    fields = {}
                    for key, value in re.findall(r"(\w+)=(-?\d+(?:\.\d+)?)", line):
                        number = float(value)
                        if math.isfinite(number):
                            fields[key] = number
                    if fields.get("samples", 0) > 0 and fields.get("fps", 0) > 0:
                        windows += 1
                        samples += fields["samples"]
                        seconds += fields["samples"] / fields["fps"]
                        for key in ("p95Ms", "p99Ms", "maxMs"):
                            if key in fields:
                                peaks[key] = max(peaks.get(key, fields[key]), fields[key])
                        if "low1" in fields:
                            low1 = fields["low1"] if low1 is None else min(low1, fields["low1"])
                        for key in spikes:
                            spikes[key] += fields.get(key, 0)
                if " LANDSCAPE " in line:
                    for key, value in re.findall(r"\b(bytes|previewBytes|pendingFullBytes|pendingPreviewUpperBytes|presentedFullTextureEstimateBytes|fullBudgetBytes)=(\d+)", line):
                        number = int(value)
                        landscape[key] = max(landscape.get(key, number), number)
    return {"source": str(path), "sources": [str(p) for p in paths], "record_counts": counts, "pacing_windows": windows,
            "samples": int(samples), "approx_fps": samples/seconds if seconds else None,
            "worst_window_p95_ms": peaks.get("p95Ms"), "worst_window_p99_ms": peaks.get("p99Ms"),
            "max_interval_ms": peaks.get("maxMs"), "worst_window_low1_fps": low1,
            "spike_counts": {k: int(v) for k,v in spikes.items()},
            "landscape_peak_bytes": landscape, "skipped_long_lines": skipped,
            "notes": ["Percentiles are worst window values, not session percentiles.",
                      "FPS is reconstructed from rounded window FPS.",
                      "CPU-side timing is not GPU execution timing.",
                      "Missing pacing windows mean insufficient data, not zero latency.",
                      "Only complete lines in the same directory are analyzed."]}

def frame_folders(root):
    import os
    legacy = Path(os.environ.get("LOCALAPPDATA", str(Path.home()))) / "GameViewer" / "Logs"
    folders = {legacy}
    if root:
        for build in ("Release", "Debug"):
            exe = root / "GameViewer" / "Bin" / build
            for profile in ("GameViewer.json", "GameViewer.Direct.json"):
                for cfg in (exe / "Config" / profile, root / "GameViewer" / "Config" / profile):
                    if not cfg.is_file():
                        continue
                    try:
                        data = json.loads(cfg.read_text(encoding="utf-8-sig"))
                        log = next((v for k, v in data.items() if k.lower() == "logging"), None)
                        if not isinstance(log, dict):
                            continue
                        log = {k.lower(): v for k, v in log.items()}
                        if any(log.get(k) is False for k in ("enabled", "fileenabled", "frameenabled")):
                            continue
                        def resolve(value, base):
                            expanded = re.sub(r"%([^%]+)%", lambda m: os.environ.get(m.group(1), m.group(0)), str(value))
                            return (base / Path(expanded)).resolve()
                        base = resolve(log.get("directory", legacy), exe)
                        folders.add(resolve(log.get("framedirectory", "Frame"), base))
                        if log.get("fallbackdirectory"):
                            folders.add(resolve(log["fallbackdirectory"], exe) / "Frame")
                    except (OSError, ValueError, TypeError) as exc:
                        import sys
                        print(f"Invalid log config {cfg}: {exc}", file=sys.stderr)
    return folders


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("log", nargs="?", type=Path)
    parser.add_argument("--output", type=Path)
    parser.add_argument("--repository-root", type=Path)
    parser.add_argument("--single-file", action="store_true")
    args = parser.parse_args()
    path = args.log
    if path is None:
        root = args.repository_root or next((p for p in Path(__file__).resolve().parents if (p / "GameTool" / "GameTool.csproj").is_file()), None)
        path = max((p for folder in frame_folders(root) for p in folder.glob("frame-*.log")), key=lambda p:p.stat().st_mtime, default=None)
    if path is None or not path.is_file():
        parser.error("No performance log found. EnablePerformanceLog and run the client first.")
    report = analyze(path, args.single_file)
    output = args.output or path.with_suffix(".report.json")
    if output.resolve() in {Path(p).resolve() for p in report["sources"]}:
        parser.error("Output must not overwrite the source log.")
    output.write_text(json.dumps(report, indent=2, ensure_ascii=False), encoding="utf-8")
    print(output)

if __name__ == "__main__":
    main()
