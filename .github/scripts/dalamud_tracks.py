"""Writes the Dalamud tracks to test as a GitHub Actions matrix.

Tracks are discovered from goatcorp/dalamud-distrib: the root folder is "release", every other folder
holding a version file is a track. release and stg are always tested; any other track (rc, canary) only
while its version is not older than release, since a stale folder is not what users run.
Next-API tracks (apiNN) are skipped on purpose until Dalamud releases that API: it then reaches stg and
release, which are checked automatically.
Usage: dalamud_tracks.py all|main   (main = release and stg only)
"""
import json
import os
import re
import sys
import urllib.request

BASE = "https://goatcorp.github.io/dalamud-distrib/"


def get(url):
    headers = {"User-Agent": "Emptor-CI"}
    token = os.environ.get("GITHUB_TOKEN")
    if token and url.startswith("https://api.github.com/"):
        headers["Authorization"] = "Bearer " + token
    req = urllib.request.Request(url, headers=headers)
    with urllib.request.urlopen(req, timeout=30) as r:
        return r.read().decode("utf-8")


def numeric(version):
    m = re.match(r"(\d+)\.(\d+)\.(\d+)\.(\d+)(?:-(\d+))?", version)
    return tuple(int(x or 0) for x in m.groups()) if m else (0,)


def main():
    mode = sys.argv[1] if len(sys.argv) > 1 else "all"
    folders = [e["name"] for e in json.loads(get("https://api.github.com/repos/goatcorp/dalamud-distrib/contents/"))
               if e["type"] == "dir" and not e["name"].startswith(".")]
    tracks = [("release", "")]
    for name in sorted(folders):
        tracks.append((name, name + "/"))

    release = None
    rows = []
    for track, prefix in tracks:
        try:
            version = json.loads(get(BASE + prefix + "version"))["AssemblyVersion"]
        except Exception as e:  # a folder without a version file is not a track
            print(f"skip {track}: no version file ({e})", file=sys.stderr)
            continue
        if track == "release":
            release = version
        rows.append({"track": track, "version": version, "url": BASE + prefix + "latest.zip"})

    keep, skipped = [], []
    for r in rows:
        if re.fullmatch(r"api\d+", r["track"]):
            skipped.append((r, "next API, not released yet"))
        elif mode == "main" and r["track"] not in ("release", "stg"):
            skipped.append((r, "push and PR runs test release and stg only"))
        elif r["track"] not in ("release", "stg") and numeric(r["version"]) < numeric(release):
            skipped.append((r, f"older than release {release}"))
        else:
            keep.append(r)
    for r, why in skipped:
        print(f"skip {r['track']} {r['version']}: {why}", file=sys.stderr)

    summary = os.environ.get("GITHUB_STEP_SUMMARY")
    if summary:
        with open(summary, "a", encoding="utf-8") as f:
            f.write("### Dalamud tracks\n\n| Track | Version | |\n|---|---|---|\n")
            f.writelines(f"| {r['track']} | {r['version']} | tested |\n" for r in keep)
            f.writelines(f"| {r['track']} | {r['version']} | skipped: {why} |\n" for r, why in skipped)
            f.write("\n")

    print(json.dumps(keep, indent=1), file=sys.stderr)
    out = os.environ.get("GITHUB_OUTPUT")
    line = "matrix=" + json.dumps({"include": keep})
    if out:
        with open(out, "a", encoding="utf-8") as f:
            f.write(line + "\n")
    else:
        print(line)


if __name__ == "__main__":
    main()
