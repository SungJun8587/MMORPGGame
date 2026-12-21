"""CH05K: Analyze GameViewer performance logs (Python 3, standard library)."""
import argparse
import json
import math
import re
from pathlib import Path

def analyze(path):
    windows = []
    landscape = []
    counts = {}
    for line in path.read_text(encoding="utf-8-sig", errors="replace").splitlines():
        for tag in ("PACING", "LANDSCAPE", "GPU", "NETWORK", "RENDER-STALL", "SLOW-TICK"):
            if re.search(r"\b" + tag + r"\b", line):
                counts[tag] = counts.get(tag, 0) + 1
        if " PACING " in line:
            fields = {}
            for key, value in re.findall(r"(\w+)=(-?\d+(?:\.\d+)?)", line):
                fields[key] = float(value)
            if fields.get("samples", 0) > 0 and fields.get("fps", 0) > 0:
                windows.append(fields)
        if " LANDSCAPE " in line:
            landscape.append({k: int(v) for k,v in re.findall(
                r"\b(bytes|previewBytes|pendingFullBytes|pendingPreviewUpperBytes|presentedFullTextureEstimateBytes|fullBudgetBytes)=(\d+)", line)})
    samples = sum(w["samples"] for w in windows)
    seconds = sum(w["samples"]/w["fps"] for w in windows)
    def maximum(key):
        return max((w[key] for w in windows if key in w), default=None)
    return {"source": str(path), "record_counts": counts, "pacing_windows": len(windows),
            "samples": int(samples), "approx_fps": samples/seconds if seconds else None,
            "worst_window_p95_ms": maximum("p95Ms"),
            "worst_window_p99_ms": maximum("p99Ms"),
            "max_interval_ms": maximum("maxMs"),
            "worst_window_low1_fps": min((w["low1"] for w in windows if "low1" in w), default=None),
            "spike_counts": {k: int(sum(w.get(k,0) for w in windows)) for k in ("over33","over50","over250")},
            "landscape_peak_bytes": {k: max(row[k] for row in landscape if k in row)
                                     for k in sorted(set().union(*landscape))} if landscape else {},
            "notes": ["Percentiles are worst window values, not session percentiles.",
                      "FPS is reconstructed from rounded window FPS.",
                      "CPU-side timing is not GPU execution timing.",
                      "Missing pacing windows mean insufficient data, not zero latency."]}

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("log", nargs="?", type=Path)
    parser.add_argument("--output", type=Path)
    args = parser.parse_args()
    path = args.log
    if path is None:
        import os
        folder = Path(os.environ.get("LOCALAPPDATA", str(Path.home()))) / "GameViewer" / "Logs"
        path = max(folder.glob("frame-*.log"), key=lambda p:p.stat().st_mtime, default=None)
    if path is None or not path.is_file():
        parser.error("No performance log found. EnablePerformanceLog and run the client first.")
    report = analyze(path)
    output = args.output or path.with_suffix(".report.json")
    if output.resolve() == path.resolve():
        parser.error("Output must not overwrite the source log.")
    output.write_text(json.dumps(report, indent=2, ensure_ascii=False), encoding="utf-8")
    print(output)

if __name__ == "__main__":
    main()
