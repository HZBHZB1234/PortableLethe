# PortableLethe.UnityData

Managed C# extractor for the **TextAsset JSON static data tables** of Limbus Company, read straight
out of the game's Unity Addressables bundle cache. No Python, no Unity assemblies, no native
binaries — net6.0 with the BCL plus one pure-managed NuGet dependency (`K4os.Compression.LZ4`, MIT,
used for the raw LZ4 block decoder; the server already ships managed third-party DLLs).

```csharp
using PortableLethe.UnityData;

ExtractResult? result = StaticDataExtractor.ExtractFromCache(
    @"C:\Program Files (x86)\Steam\steamapps\common\Limbus Company",
    @"E:\out\static",
    Console.WriteLine);

// result.FilesWritten, result.OutputDir, result.BundlePath, result.BundleSha256
```

Output layout (what the OpenLethe server reads):

```
<outputDir>\StaticData\static-data\<TextAssetName>.json   (flat)
<outputDir>\Localize\en\<EN_*.json>                       (only if that bundle has them)
```

Collisions get the SerializedFile `pathId` appended (`name_<pathId>.json`). Empty or obviously
binary payloads are skipped (never the case for Limbus static tables). Per-object failures are
logged and do not abort the run. Each table is written to `<name>.json.tmp` and then moved into
place (`File.Move(..., overwrite: true)`), so an interrupted run never leaves a half-written table
under its real name.

## Build / test

```powershell
dotnet build -c Release core\UnityData\PortableLethe.UnityData.csproj

# acceptance run: two extracts + determinism check + optional UnityPy oracle comparison
dotnet run -c Release --project core\UnityData.Tests -- --oracle <unitypy-oracle-dir>
dotnet run -c Release --project core\UnityData.Tests -- --bundle <__data>   # single bundle
```

`tools/oracle_unitypy.py` builds the oracle directory (test-only, never used at runtime):

```powershell
python tools\oracle_unitypy.py <bundle __data> <oracle dir>
```

## Verified on this machine

* bundle: `%LOCALAPPDATA%Low\Unity\ProjectMoon_LimbusCompany\64bd0105e9544bef32ddae650b8bcb26\53bd9bf9d9a5a77cf8d21801b5ec0323\__data`
* SHA-256 `fa5cddbd6dbf73936eb5367f81d5ba1730f87bc2a49fbc563c512e433c6f1891`, 3 074 794 bytes
* UnityPy 1.25.4 reports **2254** TextAssets, total 55 575 685 bytes; this extractor produces the
  same 2254 files and all **2254/2254 payloads are byte-identical** (SHA-256 per file)
* two consecutive runs: identical file set, count and total size (deterministic)
* bundle decompresses to 56 020 596 bytes from 428 LZ4HC blocks

Note on the famous "2185 files": that number belongs to a *different game build*. The cached bundle
above was downloaded 2026-11-26 and contains 2254 tables. The catalogs currently on disk point at
newer bundle names (`static_s1_0_assets_all_f4948ac0…` remote / `…78f2c1e3…` built-in) that are **not**
present in the local cache, so 2185 cannot be reproduced from this machine's cache. The extractor
does not truncate or filter tables — whatever bundle is resolved is extracted in full. Once the game
re-downloads the current bundle, `ExtractFromCache` will pick it up (see cache resolution below).

Re-verified later against the now-cached `static_s1_0_assets_all_f4948ac0…` bundle
(`…\64bd0105e9544bef32ddae650b8bcb26\f4948ac0eebe88b6f361caf9d39e2034\__data`, 3 092 801 bytes,
SHA-256 `f6107c260f61753f0c53d69877c0cb254b77a0db467528f6205c14d3535927bb`): **2274** TextAssets,
55 795 964 bytes, 430 LZ4HC blocks, 2274/2274 byte-identical to UnityPy, deterministic across runs.

## Format findings

### Addressables binary catalog (`catalog_S1.bin`, magic `0x0DE38942`, version 2)

Only catalog versions **1 and 2** are accepted; both use the location layout below. Any other
version (e.g. v3, which moved fields around) is rejected with `InvalidDataException` naming the
version — it used to be accepted and then parsed as garbage.

All values little-endian. Header: `magic u32`, `version u32`, `keysOffset`, `idOffset`,
`instanceProviderOffset`, `sceneProviderOffset`, `initObjectsArrayOffset`, `buildResultHashOffset`
(all u32).

Encoded strings are an `u32` value: offset in the low 30 bits plus flags
`0x80000000` = UTF-16 and `0x40000000` = "dynamic" segmented string. A basic string stores its byte
length in the `i32` at `offset - 4`; a dynamic string is a chain of `(stringOffset, nextChainOffset)`
pairs terminated by `0xFFFFFFFF`, whose segments are joined **in reverse order** for catalog
version > 1 (the separators differ per field: `'.'` for type/assembly names, `'_'` for the bundle
name, `'/'` for keys/internal ids).

Keys area = offset array of `(keyValue u32, locationListOffset u32)` pairs. A location is 7 `u32`
offsets: `primaryKey`, `internalId`, `providerId`, `dependencies` (offset array), `dependencyHash`,
`data` (DecodeV2), `type` (SerializedType). DecodeV2 for `AssetBundleRequestOptions` contains
`Hash128 hash`, `string bundleName` (separator `_`), `u32 crc`, `u32 size` — that `bundleName` is
the cache's **outer** directory and `size` is the remote (compressed) size.

### UnityFS container

`UnityFS\0`, then all header fields **big-endian**: `u32 version`, null-terminated engine version,
null-terminated revision, `i64 totalSize`, `u32 compressedBlocksInfoSize`,
`u32 uncompressedBlocksInfoSize`, `u32 flags`. The static bundle is UnityFS **format 8** with flags
`0x243` = `0x200` (block info needs 16-byte padding) | `0x40` (blocks+directory combined) | `0x03`
(LZ4HC). For format ≥ 7 the reader is 16-byte aligned after the header; with `0x200` it is aligned
again after the block info (here position 44 → 48 → 1856).

Flags: low 6 bits = compression of the block info and of the data blocks
(0 none, 1 LZMA, 2 LZ4, 3 LZ4HC, 4 LZHAM); `0x40` blocks+directory combined, `0x80` block info at
end of file, `0x100` old web plugin compatibility, `0x200` block-info padding, `0x1400`
(modern flag set) archive encryption. Limbus S1 bundles are unencrypted LZ4HC; LZMA/LZHAM and
encrypted archives are rejected with `NotSupportedException` (no native libs).

Block info payload (big-endian, after optional LZ4/LZ4HC/LZMA decompression to the uncompressed
size): `hash[16]`, `i32 blockCount`, per block `{u32 uncompressedSize, u32 compressedSize,
u16 flags}`, `i32 nodeCount`, per node `{i64 offset, i64 size, u32 flags, cstring path}`. Node
offsets are relative to the concatenation of all decompressed data blocks (here one node,
`CAB-f0c1a8cf301ccdcbe041bb35c6769a32`, which covers the remaining 55 963 924 bytes after the
56 672-byte SerializedFile header/metadata). LZ4 blocks are raw LZ4 block format (no frame), decoded
by `K4os.Compression.LZ4.LZ4Codec.Decode`; malformed blocks surface as `InvalidDataException`.

### SerializedFile (CAB-…)

The 48-byte header of version ≥ 22 is **big-endian**:
`u32 metadataSize(0), u32 fileSize(0), u32 version, u32 dataOffset(0), u8 endianFlag + 3 reserved,
u32 metadataSize, i64 fileSize, i64 dataOffset, i64 unknown`. Everything after the header uses the
file endianness from `endianFlag` (Windows builds: little-endian). The static bundle is
SerializedFile **v22**, metadataSize 56 609, dataOffset 56 672 (16-byte aligned), fileSize
56 020 596.

Metadata: null-terminated Unity version, `i32 targetPlatform`, `bool enableTypeTree`, `i32
typeCount` + types, `i32 objectCount` + objects. A type entry (v22) is
`{i32 classId, u8 isStripped, i16 scriptTypeIndex, hash[16] oldTypeHash}` followed by a type-tree
blob only when `enableTypeTree` (not present here; the extractor can skip trees of v12+ blobs and
v23 `mhtt` trees). All 2255 objects resolve to two types: class **49** (TextAsset, 2254 objects)
and class 142 (AssetBundle). An object entry is 4-byte aligned:
`i64 pathId, i64 byteStart (relative to dataOffset), u32 byteSize, i32 typeId`.

### TextAsset layout (no type tree required)

```
[align 4] i32 nameLength, name (UTF-8), [align 4] i32 scriptLength, script bytes
```

`pathId`, `nameLength` and `scriptLength` are in object endianness (here little-endian). Objects
are data-aligned; the class id 49 layout is stable across Unity versions, so extraction never reads
type trees or parses JSON — payload bytes are written verbatim.

### Cache resolution

```
<cacheRoot>\<ABRO.bundle_name>\<trailing 32-hex of the bundle file name>\__data
```

Verified against the local cache: of 1624 catalog locations with bundle options whose outer
directory exists, **1596 match the bundle-file-name suffix as inner directory and 0 match
`ABRO.hash`** (the `hash` field is the content Hash128, not the directory name); 23 are stale
(cached bundle from an older build). Because the cache can be stale, `CacheLocator` first tries the
exact suffixes (file-name hex, then hash), then falls back to any sibling inner directory under the
same outer name that contains a `UnityFS` `__data` file. This is how the 2026-11-26 bundle is found
today even though the catalog now names a newer one. Cache roots: normal
`%LOCALAPPDATA%Low\Unity\ProjectMoon_LimbusCompany` (and `…\ProjectMoon\LimbusCompany\com.unity.addressables`),
overridable with the `LIMBUS_UNITY_CACHE` environment variable.

## Limitations

* LZMA/LZHAM compressed blocks and Unity CN encrypted archives are rejected (not used by the S1
  bundles; supporting them would need additional native/third-party decoders).
* Only TextAsset (class 49) is extracted; other object kinds are ignored.
* The catalog parser implements the fields needed for bundle resolution (keys, locations,
  DecodeV2 strings/Hash128/AssetBundleRequestOptions); other DecodeV2 types are ignored.
* SerializedFile support targets versions ≥ 9 with the modern header path; object layouts older
  than v16 are handled conservatively but were not exercised on this machine.
* `ExtractFromCache` needs a populated cache and the game installed (remote catalog + built-in
  fallback). It never downloads.
