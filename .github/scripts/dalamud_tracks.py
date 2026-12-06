"""Writes the Dalamud tracks to test as a GitHub Actions matrix.

Tracks are discovered from goatcorp/dalamud-distrib: the root folder is "release", every other folder
holding a version file is a track. release, stg and every apiNN are always tested; any other track
(rc, canary) only while its version is not older than release, since a stale folder is not what users run.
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

    keep = []
    for r in rows:
        always = r["track"] in ("release", "stg") or re.fullmatch(r"api\d+", r["track"])
        if mode == "main" and r["track"] not in ("release", "stg"):
            continue
        if not always and numeric(r["version"]) < numeric(release):
            print(f"skip {r['track']} {r['version']}: older than release {release}", file=sys.stderr)
            continue
        keep.append(r)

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
