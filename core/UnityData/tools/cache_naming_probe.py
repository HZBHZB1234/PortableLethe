# -*- coding: utf-8 -*-
"""Investigate the Unity addressables bundle cache naming rule.

Compares catalog ABRO (bundle_name = outer dir, hash = 16-byte content hash) and
the bundle filename suffix against the cache directory layout:

    <cacheRoot>\\<outer>\\<inner>\\__data

Prints statistics over catalogs + cache.
"""
import os
import sys

sys.path.insert(0, r"E:\desktop\work\LimbusDecompile\tools")
import parse_catalog as pc  # noqa: E402

CAT = r"C:\Users\tester\AppData\LocalLow\ProjectMoon\LimbusCompany\com.unity.addressables\catalog_S1.bin"
CACHE = r"C:\Users\tester\AppData\LocalLow\Unity\ProjectMoon_LimbusCompany"

cat = pc.Catalog(CAT)
locs = []
for key, loc_off in cat.iter_keys():
    if not isinstance(key, str):
        continue
    for loc in cat.keys_for(loc_off):
        data = loc.get("data") if loc else None
        if isinstance(data, dict) and "bundle_name" in data:
            locs.append((key, data))
print("locations with ABRO:", len(locs))

# index cache
cache_inn = {}
for outer in os.listdir(CACHE):
    p = os.path.join(CACHE, outer)
    if not os.path.isdir(p):
        continue
    inner = []
    for name in os.listdir(p):
        ip = os.path.join(p, name)
        if os.path.isdir(ip) and os.path.isfile(os.path.join(ip, "__data")):
            inner.append(name)
    if inner:
        cache_inn[outer] = inner
print("cache outers with __data:", len(cache_inn))

match_suffix = match_hash = match_none = 0
examples = []
for key, data in locs:
    outer = data["bundle_name"]
    if outer not in cache_inn:
        continue
    suffix = key.rsplit("_", 1)[-1].replace(".bundle", "").lower()
    h = data["hash"].lower()
    inners = cache_inn[outer]
    ok_s = suffix in inners
    ok_h = h in inners
    if ok_s:
        match_suffix += 1
    if ok_h:
        match_hash += 1
    if not ok_s and not ok_h:
        match_none += 1
        if len(examples) < 10:
            examples.append((key, outer, inners, data["hash"], data.get("size")))
print("matched by filename suffix:", match_suffix)
print("matched by ABRO hash:", match_hash)
print("matched by neither:", match_none)
for e in examples:
    print("EXAMPLE", e)
