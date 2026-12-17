#!/usr/bin/env python3
"""Pack Dynamic Portraits into a .dfmod without Unity.
Usage: build_dfmod.py --packer <dfmod_pack.py> [--version X.Y.Z] [--out dist]
Stages the manifest's files under Assets/Game/Mods/DynamicPortraits and runs dfmod_pack.py from
DFU-Weeberfall-Dev-Tool. The mod code is the committed, precompiled prebuilt/DynamicPortraits.dll.bytes."""
import argparse, json, shutil, subprocess, sys
from pathlib import Path
ROOT = Path(__file__).resolve().parent.parent
ap = argparse.ArgumentParser()
ap.add_argument("--packer", required=True); ap.add_argument("--version"); ap.add_argument("--out", default=str(ROOT / "dist"))
a = ap.parse_args()
manifest = json.loads((ROOT / "DynamicPortraits.dfmod.json").read_text(encoding="utf-8"))
if a.version: manifest["ModVersion"] = a.version
modroot = ROOT / "stage/Assets/Game/Mods/DynamicPortraits"
shutil.rmtree(ROOT / "stage", ignore_errors=True); modroot.mkdir(parents=True)
for entry in manifest["Files"]:
    name = entry.rsplit("/", 1)[1]
    src = ROOT / "prebuilt" / name if name.endswith(".dll.bytes") else ROOT / name
    if not src.exists(): sys.exit("missing " + str(src))
    shutil.copyfile(src, modroot / name)
mf = modroot / "DynamicPortraits.dfmod.json"
mf.write_text(json.dumps(manifest, indent=4), encoding="utf-8")
out = Path(a.out); out.mkdir(parents=True, exist_ok=True)
subprocess.run([sys.executable, a.packer, str(mf), "--out", str(out), "--targets", "win,osx,linux"], check=True)
