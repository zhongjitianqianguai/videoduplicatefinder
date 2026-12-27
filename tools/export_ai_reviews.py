"""Export a completed AI audit directory to the VDF GUI's AIReviews.json."""
import argparse
import json
import os
import tempfile
from pathlib import Path


def verdict(finding):
    result = finding["verdict"]
    if result == "uncertain":
        return "Uncertain"
    if result == "clearly_unrelated":
        return "Unrelated"
    if result != "related_or_similar":
        raise ValueError(f"Unknown verdict at {finding['audit_id']}")
    metrics = finding.get("metrics", {})
    if finding.get("byte_identical") or metrics.get("same_file_hash"):
        return "Identical"
    if metrics.get("same_rgb_sequence") or finding.get("relation_detail") == "same_decoded_video_frames_audio_differs":
        return "SameVideo"
    if finding.get("relation_detail") == "strong_visual_match" or "高度吻合" in finding["reason"]:
        return "Strong"
    return "Related"


def export(audit, destination):
    def read(name):
        return json.loads((audit / name).read_text(encoding="utf-8-sig"))

    sources = read("queue-snapshot.json")
    findings = read("findings.json")
    by_id = {r["audit_id"]: r for r in sources}
    if len(sources) != len(by_id) or len(findings) != len(sources):
        raise ValueError("Incomplete audit")
    records = []
    seen = set()
    for finding in findings:
        number = finding["audit_id"]
        row = by_id.pop(number)
        pair = tuple(sorted(row["Path" + side].lower() for side in "AB"))
        if pair in seen or not finding["reason"].strip():
            raise ValueError(f"Duplicate pair or missing reason at {number}")
        seen.add(pair)
        entry = {"Id": number, "Verdict": verdict(finding), "Reason": finding["reason"]}
        for side in "AB":
            path = row["Path" + side]
            if path != finding["Path" + side]:
                raise ValueError(f"Pair mismatch at {number}")
            entry["Path" + side] = path
            entry["Size" + side] = row["FileSize" + side]
            entry["Ticks" + side] = row["LastWriteTimeUtcTicks" + side]
        records.append(entry)
    if not records:
        raise ValueError("Empty audit")
    with tempfile.NamedTemporaryFile(dir=destination, delete=False, mode="w", encoding="utf-8") as tmp:
        staged = Path(tmp.name)
    try:
        staged.write_text(json.dumps(records, ensure_ascii=False), encoding="utf-8")
        os.replace(staged, destination / "AIReviews.json")
    finally:
        staged.unlink(missing_ok=True)
    print(f"Exported {len(records)} pairs")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("audit", type=Path)
    parser.add_argument("destination", type=Path)
    args = parser.parse_args()
    export(args.audit, args.destination)
