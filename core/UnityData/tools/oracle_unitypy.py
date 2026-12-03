# -*- coding: utf-8 -*-
"""Test oracle: extract TextAssets from one bundle with UnityPy (NOT used at runtime).

Usage:
  python oracle_unitypy.py <bundle __data path> <out dir>
Writes <name>.json files, prints count + total size, and a manifest.json with
name -> sha256 of payload for comparison against the C# implementation.
"""
import hashlib
import json
import os
import sys

import UnityPy

UnityPy.config.FALLBACK_UNITY_VERSION = "6000.3.12f1"

bundle_path = sys.argv[1]
out_dir = sys.argv[2]
os.makedirs(out_dir, exist_ok=True)

env = UnityPy.load(bundle_path)
files = 0
total = 0
manifest = {}
coll = {}
for obj in env.objects:
    if obj.type.name != "TextAsset":
        continue
    data = obj.read()
    name = data.m_Name
    payload = data.m_Script
    if isinstance(payload, str):
        payload = payload.encode("utf-8", "surrogateescape")
    if not payload:
        continue
    fn = name + ".json"
    if fn in manifest:
        fn = "%s_%d.json" % (name, obj.path_id)
    with open(os.path.join(out_dir, fn), "wb") as f:
        f.write(payload)
    manifest[fn] = hashlib.sha256(payload).hexdigest()
    files += 1
    total += len(payload)

print("files=%d total=%d" % (files, total))
with open(os.path.join(out_dir, "_manifest.json"), "w", encoding="utf-8") as f:
    json.dump(manifest, f, indent=0, sort_keys=True)
