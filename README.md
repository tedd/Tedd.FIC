# Tedd.FIC

[![Build](https://github.com/tedd/Tedd.FIC/actions/workflows/nuget-publish.yml/badge.svg)](https://github.com/tedd/Tedd.FIC/actions/workflows/nuget-publish.yml)
[![NuGet](https://img.shields.io/nuget/v/Tedd.FIC.svg)](https://www.nuget.org/packages/Tedd.FIC)
[![NuGet downloads](https://img.shields.io/nuget/dt/Tedd.FIC.svg)](https://www.nuget.org/packages/Tedd.FIC)

Tedd.FIC is a lossless image format for tightly packed RGB and RGBA pixels, with a .NET library and a JavaScript module. Its independent strips can encode and decode in parallel in .NET. The `.fic` file container starts with `FIC` followed by a NUL byte, supports optional Deflate, GZip, Zstandard, or Brotli payload compression, and can preserve EXIF metadata.

Across the 5,000-image corpus below, FIC Fast produced **24.6% fewer bytes** than SkiaSharp PNG and spent **57× less aggregate time encoding** the same decoded pixels. Results depend on image content, codec settings, hardware, and runtime; run the included benchmark on representative images before making a format choice.

## Install

```sh
dotnet add package Tedd.FIC
```

The package targets .NET 10 and .NET 11.

## Use

```csharp
using Tedd.FIC;

// rgb contains width * height * 3 bytes in row-major RGB order.
byte[] file = Fic.Encode(rgb, width, height, channels: 3, effort: FicEffort.Fast);
File.WriteAllBytes("image.fic", file);

byte[] pixels = Fic.Decode(File.ReadAllBytes("image.fic"),
    out int decodedWidth, out int decodedHeight, out int channels);
```

RGBA uses `channels: 4`. `FicEffort.Default` trades encoding time for size; `FicEffort.Max` tries an additional byte mode. The decoder accepts all effort levels. `threads` controls strip parallelism; encoded bytes are independent of the thread count.

The default `FicCompression.Auto` uses no outer compression for `FicEffort.Fast`, Zstandard quality 2 for `FicEffort.Default`, and Brotli quality 5 for `FicEffort.Max`. Explicit `FicCompression.Zstd` at Fast effort uses quality 1. Choose `None`, `Deflate`, `Gzip`, `Zstd`, or `Brotli` with the `compression` argument. The encoder stores the raw FICQ payload when compression would increase its size. Uncompressed output uses version `00`; compressed requests use version `02`.

`FicEffort.Max` encodes with two strip partitions and retains the smaller complete file, including outer compression when requested. This adds encoding time and temporary memory but cannot increase output size relative to its original 64-row pass.

Pass `zstdLevel: 3` with `compression: FicCompression.Zstd` to favor size over encoding speed. The default level is determined by effort; this override does not change the format byte.

```csharp
byte[] file = Fic.Encode(rgb, width, height, channels: 3,
    effort: FicEffort.Fast, compression: FicCompression.Zstd, zstdLevel: 3);

// Caller-owned output buffer; the outer compressor writes to a Span<byte>.
byte[] buffer = new byte[checked((int)Fic.GetMaxEncodedLength(width, height, 3))];
if (!Fic.TryEncode(rgb, width, height, 3, buffer, out int written,
    effort: FicEffort.Fast, compression: FicCompression.Zstd, zstdLevel: 3))
    throw new InvalidOperationException("Buffer too small");
```

EXIF is passed as a raw TIFF EXIF payload and returned unchanged. Callers obtain this payload from an image metadata parser; FIC does not interpret EXIF tags.

```csharp
byte[] file = Fic.Encode(rgba, width, height, channels: 4, exif: exifTiffBytes);
if (Fic.TryGetExif(file, out ReadOnlySpan<byte> exif))
    Console.WriteLine($"EXIF bytes: {exif.Length}");
```

For untrusted files, use `Fic.TryGetInfo` to inspect dimensions before pixel allocation, or `Fic.Decode` with a suitable `maxPixels` limit. Compressed payloads are limited to 256 MiB after expansion by default; the `maxCompressedPayloadBytes` argument can change that limit. `Fic.TryDecode` writes into a caller-owned buffer and verifies the pixel checksum by default.

### JavaScript

The [JavaScript module](js/fic.js) works in browsers and Node.js. `encode` and `decode` support uncompressed, Deflate, GZip, Zstandard, and Brotli payloads without platform compression APIs. `decodeAsync` remains available for existing callers. The module accepts all current Fast and Compact strip codecs and verifies the pixel CRC-32C. Its encoder writes Fast-tier literal strips, so its output may be larger than the optimized .NET encoder's output. A requested outer codec is stored only when it reduces the payload size.

The [TypeScript source](ts/fic.ts) generates the official JavaScript module and its [type declarations](js/fic.d.ts). Run `npm ci --prefix ts` and `npm run build --prefix ts` from the repository root.

```js
import { encode, decode, decodeAsync, getInfo } from './js/fic.js';

const file = encode(rgba, width, height, 4, new Uint8Array(), 'Zstd'); // Uint8Array of RGBA pixels
const info = getInfo(file);                   // dimensions before decoding
const { pixels, width: w, height: h, channels } = decode(file);
const response = await fetch('from-dotnet.fic');
const decodedFromDotNet = await decodeAsync(new Uint8Array(await response.arrayBuffer()));
```

The [browser converter](http://tedd.no/Tedd.FIC/#convert) accepts JPEG, PNG, WebP, and FIC files. It reports actual file-size ratios, displays the converted image, and provides a download. Browser-produced WebP and JPEG may be lossy.

## Container

| Offset | Field |
| ---: | --- |
| 0–3 | ASCII `FIC` followed by NUL (`00`) |
| 4 | Container version: `00`, `01`, `02`, or `03` |
| 5 | Versions `01`/`02`/`03`: compression type |
| 5–8 (`00`), 6–9 (`01`/`02`/`03`) | EXIF payload length, unsigned little-endian 32-bit integer |
| 10–13 (`02`/`03`) | Expanded FICQ payload length, unsigned little-endian 32-bit integer |
| 9… (`00`), 10… (`01`), 14… (`02`/`03`) | Raw EXIF TIFF payload, at most 16 MiB |
| next… | Lossless image payload with strip table and pixel CRC-32C |

EXIF is optional (`length = 0`). Version `00` stores FICQ uncompressed. The decoder remains 100% backwards-compatible with version `01` (`0` = none, `1` = Zstandard) and version `02` (whole-payload compression: `0` = none, `1` = raw Deflate, `2` = GZip, `3` = Zstandard, `4` = Brotli). Version `03` uses **per-strip embedded compression** inside FICQ (setting `FlagStripCompression = 8` in FICQ flags) with compression IDs `0` = none, `3` = Zstandard, `4` = Brotli, and `5` = built-in zero-dependency 4-way Order-0 rANS (Deflate and GZip are retired from v3 encoding and remain decode-only for legacy v2 files). Each strip compresses and decompresses in parallel while hot in CPU cache, incompressible strips are automatically stored raw, `Rans` decodes natively across .NET, C, x86/x64 assembly, and TypeScript/JS with zero external dependencies, and `TryGetInfo` reads dimensions without decompressing any strip. The expanded length is checked against the configurable 256 MiB default limit before allocation. The pixel checksum covers decoded pixels, not EXIF bytes.

## Benchmarks

### Outer compression on real images

The span-based `Fic.TryEncode` and `Fic.TryDecode` APIs (FIC v3 per-strip embedded compression) were measured on **500 real images** (1,130–1,136 megapixels: 100 images each from `Google Photos`, `test2017`, `train2017`, `unlabeled2017`, and `val2017` under seed `20260926`). Explicit Zstandard used quality 1 at Fast and quality 2 at Default/Max, Brotli used quality 4, and rANS used the built-in zero-dependency 4-way Order-0 encoder. Deflate and GZip were retired from v3 encoding (Zstandard is 5.5× faster at Fast and Brotli is smaller and 2× faster at Default/Max) and remain decode-only for legacy v2 files. Source decoding, file I/O, and caller-owned output buffer allocation were excluded. Eight independent images ran concurrently; reported times are summed per-image single-threaded codec times. Every output was decoded and compared byte for byte with its input. Measurements used an AMD Ryzen 9 5950X, Windows, and .NET 11.0.1.

| FIC effort | Strip codec | Output MB | Saved vs none | Encode s | Decode s | Enc MP/s | Dec MP/s |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Fast | None | 1,031.50 | — | 6.51 | 2.85 | 174.4 | 397.8 |
| Fast | rANS (built-in) | 927.90 | 10.04% | 12.92 | 5.69 | 87.9 | 199.7 |
| Fast | Zstandard q1 | 925.58 | 10.27% | 7.96 | 4.05 | 142.7 | 280.5 |
| Fast | Brotli q4 | 923.44 | 10.48% | 21.69 | 9.58 | 52.3 | 118.5 |
| Default | None | 771.62 | — | 6.46 | 4.89 | 175.8 | 232.2 |
| Default | rANS (built-in) | 754.43 | 2.23% | 10.95 | 6.61 | 103.7 | 171.8 |
| Default | Zstandard q2 | 748.80 | 2.96% | 8.35 | 5.18 | 136.0 | 219.2 |
| Default | Brotli q4 | 733.49 | 4.94% | 18.57 | 9.56 | 61.2 | 118.8 |
| Max | None | 769.80 | — | 12.99 | 4.62 | 87.4 | 246.0 |
| Max | rANS (built-in) | 750.88 | 2.46% | 21.90 | 6.53 | 51.9 | 173.9 |
| Max | Zstandard q2 | 737.92 | 4.14% | 16.80 | 5.19 | 67.6 | 218.6 |
| Max | Brotli q4 | 731.12 | 5.03% | 35.22 | 9.22 | 32.2 | 123.2 |

With 8-thread per-image strip parallelism on 80 large real images (688.0 MP), per-strip embedded compression reaches **866 MP/s** encode / **1,977 MP/s** decode for `Fast + Zstd q1` (-11.33%), **871 MP/s** encode / **1,476 MP/s** decode for `Default + Zstd q1` (-3.40%), and **478 MP/s** encode / **898 MP/s** decode for `Default + Brotli q4` (-5.48%, 6× faster than whole-image Brotli). `FicEffort.Fast` defaults to no compression.

The outer compressors use .NET 11 span APIs and write into caller-owned buffers. The whole encoder is not allocation-free: the FICQ strip encoders still allocate internal scratch. The local CSV retains per-image sizes, timings, and measured thread allocations. The selection manifest remains local because it contains private file names. Re-run with `tools/OuterCompressionStudy` and a corpus selection manifest.

### Real-image corpus

The corpus benchmark selects 1,000 decodable images without replacement from each of `Google Photos`, `test2017`, `train2017`, `unlabeled2017`, and `val2017` under `I:\Images`. It shuffles each folder with seed `20260926`, writes the complete selection before timing, and uses that same list for all ten codecs. Two unreadable JPEG candidates were excluded while selecting the 5,000-image sample. The manifest stays local because it contains file names. Its SHA-256 is `dd7f86a141af583b7c0f28f40cfd5d057d6fb32ec77574cc3543be32b06c8531`.

Images retain their original dimensions. Source JPEG decoding is outside the timed sections. Eight independent images run concurrently; reported encode and decode seconds are sums of per-image codec operation times under that load, **not wall-clock duration**. Speed in MP/s is total megapixels divided by that sum. All codecs receive the same decoded RGBA pixels without source metadata. FIC, PNG, and lossless WebP outputs are verified byte for byte against the decoded input. JPEG and lossy WebP outputs use quality 90; their sizes are not equivalent-quality comparisons.

ImageSharp WebP uses encoding method 4 with transparent RGB preservation; SkiaSharp WebP uses explicit lossless or lossy compression. Both WebP encoders use quality 90, which controls compression effort in lossless mode rather than visual quality. SkiaSharp can discard RGB values behind fully transparent pixels; such an image fails the benchmark's strict lossless verification.

Results below were measured on 2026-10-08 on an AMD Ryzen 9 5950X (16 cores, 32 logical processors), Windows 10.0.26200, and .NET 11 preview with ImageSharp 3.1.12 and SkiaSharp 4.151.2.

Across all 5,000 images (11,880.902 megapixels):

| Codec | Output GB | Encode s | Decode s |
| --- | ---: | ---: | ---: |
| FIC Fast | 10.607 | 54.776 | 30.234 |
| FIC Default | 7.904 | 61.340 | 58.565 |
| ImageSharp PNG | 13.772 | 3,892.502 | 151.523 |
| SkiaSharp PNG | 14.070 | 3,115.069 | 158.347 |
| ImageSharp WebP lossless | 7.858 | 12,033.328 | 321.521 |
| SkiaSharp WebP lossless | 9.494 | 4,891.501 | 181.490 |
| ImageSharp JPEG q90 (lossy) | 2.526 | 102.512 | 78.810 |
| SkiaSharp JPEG q90 (lossy) | 2.469 | 229.043 | 103.311 |
| ImageSharp WebP q90 (lossy) | 1.877 | 5,115.811 | 274.780 |
| SkiaSharp WebP q90 (lossy) | 1.867 | 1,450.581 | 174.108 |

Lossless output size by folder, in decimal MB (1,000 images per row):

| Folder | FIC Fast | FIC Default | ImageSharp PNG | SkiaSharp PNG | ImageSharp WebP lossless | SkiaSharp WebP lossless |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Google Photos | 8,843.9 | 6,425.5 | 11,568.4 | 11,915.1 | 6,393.3 | 7,902.7 |
| test2017 | 439.8 | 369.0 | 550.3 | 538.5 | 365.6 | 396.8 |
| train2017 | 439.4 | 368.9 | 549.7 | 537.0 | 365.1 | 397.1 |
| unlabeled2017 | 449.3 | 377.5 | 561.1 | 548.0 | 374.1 | 406.1 |
| val2017 | 434.6 | 362.7 | 542.9 | 530.9 | 359.6 | 391.1 |

Summed per-image operation time by folder (1,000 images per row):

| Folder | FIC Fast encode s | SkiaSharp PNG encode s | FIC Fast decode s | SkiaSharp PNG decode s |
| --- | ---: | ---: | ---: | ---: |
| Google Photos | 47.276 | 2,858.440 | 27.436 | 138.654 |
| test2017 | 1.877 | 63.954 | 0.666 | 4.894 |
| train2017 | 1.877 | 64.030 | 0.667 | 4.928 |
| unlabeled2017 | 1.901 | 64.404 | 0.712 | 4.975 |
| val2017 | 1.845 | 64.241 | 0.753 | 4.896 |

FIC Default produced 43.8% fewer bytes than SkiaSharp PNG overall, with 50.8× less summed encode time. The folder selector on the [project site](https://tedd.no/Tedd.FIC/) shows lossless sizes for FIC, PNG, and WebP, plus encode and decode speeds for all ten codecs.

The original JPEG files total 3.700 GB. Their smaller size reflects lossy compression; the FIC, PNG, and lossless WebP figures are lossless encodings of the decoded pixels.

```sh
dotnet run --project src/Tedd.FIC.Benchmark/Tedd.FIC.Benchmark.csproj -c Release -f net11.0 -- --corpus I:\Images 1000 20260926 8
```

### Synthetic reference

Measured on AMD Ryzen 9 5950X, Windows 10.0.26200, .NET 11.0.1, 512×512 RGBA synthetic images. Each cell is the median of three launches, each with 100 warmups and seven timed repetitions per operation. FIC used no outer compression. Encoding includes allocation of the output buffer; decoding includes materializing pixels. The benchmark checks lossless round trips. JPEG and WebP at quality 90 are lossy, so their sizes are **not** directly comparable as equivalent output quality. Explicit lossless WebP is included in the pixel-exact comparison.

| Image | Codec | Bytes | Encode ms | Decode ms |
| --- | --- | ---: | ---: | ---: |
| Gradient | FIC Fast | 292,045 | 1.432 | 0.842 |
| Gradient | FIC Default | 235,802 | 1.528 | 0.902 |
| Gradient | ImageSharp PNG | 391,293 | 112.080 | 4.380 |
| Gradient | SkiaSharp PNG | 353,053 | 81.727 | 3.416 |
| Gradient | ImageSharp WebP lossless | 218,720 | 263.200 | 5.386 |
| Gradient | SkiaSharp WebP lossless | 271,150 | 58.325 | 5.298 |
| Gradient | ImageSharp JPEG q90 | 63,462 | 3.419 | 2.046 |
| Gradient | SkiaSharp JPEG q90 | 58,310 | 5.434 | 2.257 |
| Gradient | ImageSharp WebP q90 | 60,164 | 121.207 | 7.265 |
| Gradient | SkiaSharp WebP q90 | 60,058 | 40.934 | 5.402 |
| Graphics | FIC Fast | 1,977 | 1.635 | 0.257 |
| Graphics | FIC Default | 1,633 | 0.393 | 0.256 |
| Graphics | ImageSharp PNG | 2,368 | 7.960 | 1.225 |
| Graphics | SkiaSharp PNG | 2,426 | 11.530 | 0.452 |
| Graphics | ImageSharp WebP lossless | 220 | 25.033 | 0.834 |
| Graphics | SkiaSharp WebP lossless | 298 | 2.401 | 0.324 |
| Graphics | ImageSharp JPEG q90 | 7,352 | 1.162 | 0.885 |
| Graphics | SkiaSharp JPEG q90 | 3,686 | 3.135 | 1.638 |
| Graphics | ImageSharp WebP q90 | 2,748 | 30.639 | 1.999 |
| Graphics | SkiaSharp WebP q90 | 2,762 | 12.609 | 1.148 |
| Noise | FIC Fast | 835,271 | 1.212 | 0.773 |
| Noise | FIC Default | 934,915 | 5.343 | 1.082 |
| Noise | ImageSharp PNG | 900,102 | 57.350 | 5.239 |
| Noise | SkiaSharp PNG | 918,060 | 45.870 | 4.727 |
| Noise | ImageSharp WebP lossless | 786,512 | 150.271 | 7.455 |
| Noise | SkiaSharp WebP lossless | 786,684 | 12.361 | 5.532 |
| Noise | ImageSharp JPEG q90 | 235,387 | 5.178 | 3.597 |
| Noise | SkiaSharp JPEG q90 | 216,215 | 8.869 | 3.815 |
| Noise | ImageSharp WebP q90 | 220,106 | 140.714 | 21.924 |
| Noise | SkiaSharp WebP q90 | 219,642 | 62.751 | 18.340 |

The benchmark uses ImageSharp 3.1.12 and SkiaSharp 4.151.2. Run it with:

```sh
dotnet run --project src/Tedd.FIC.Benchmark/Tedd.FIC.Benchmark.csproj -c Release -f net11.0 -- 7
```

These generated samples are useful for regression checks, not a substitute for a representative photo and graphics corpus. ImageSharp has separate licensing terms; consult its package license before adopting it in an application.

## Build

```sh
dotnet test src/Tedd.FIC.Tests/Tedd.FIC.Tests.csproj -c Release
dotnet pack src/Tedd.FIC/Tedd.FIC.csproj -c Release
```

License: MIT.
