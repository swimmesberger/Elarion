---
type: Research note
title: "Serving a web UI from a Native AOT executable"
description: "What it costs to carry a 7.5 MB single-page application inside a Native AOT executable: size, start, memory, requests per second and build time of embedded resources (one per file, one for all, compressed only) against MapStaticAssets on disk and from embedded content, and against plain files, on Linux and macOS with .NET 11."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-23T16:40:00Z }
status: draft
stale_after: 2027-12-31
sources:
  - https://github.com/dotnet/aspnetcore/blob/v11.0.0/src/StaticAssets/src/StaticAssetsManifest.cs#L24-L36
  - https://github.com/dotnet/aspnetcore/blob/v11.0.0/src/StaticAssets/src/StaticAssetsEndpointRouteBuilderExtensions.cs#L63-L102
  - https://github.com/dotnet/aspnetcore/blob/v11.0.0/src/StaticAssets/src/StaticAssetsInvoker.cs
  - https://github.com/dotnet/runtime/blob/v11.0.0/src/coreclr/nativeaot/System.Private.Reflection.Execution/src/Internal/Reflection/Execution/ExecutionEnvironmentImplementation.ManifestResources.cs#L80-L90
  - https://www.rfc-editor.org/rfc/rfc9110#section-12.5.3
---
# Serving a web UI from a Native AOT executable

The question: how should an application published as one Native AOT executable carry its built web application, so that
no file lies beside it? The decision taken from this is
[ADR-0259](../decisions/0259-the-web-ui-is-one-resource-inside-the-application.md).

## What the platform does

- **An embedded resource is not loaded, it is mapped.** Under Native AOT `GetManifestResourceStream` returns an
  `UnmanagedMemoryStream` over the bytes in the executable's image. The operating system reads a page from disk when it
  is first touched and may drop it again, so a resource costs page cache, not heap. Copying from that stream into
  Kestrel's response buffer needs no `unsafe` code and no buffer of its own.
- **`MapStaticAssets` needs files.** Its manifest is found with `File.Exists` and read with `File.OpenRead`, and the
  overload that takes a manifest object is internal ("for testing purposes"). The contents may come from any
  `IFileProvider` of the web root, the manifest may not, so an executable without files must first write the manifest to
  a temporary folder.
- **It does not recognise the hashes of Vite.** Only files the .NET SDK fingerprinted itself are served as immutable.
  The hashed files of a Vite build get `no-cache`. A `HEAD` is answered without `Content-Length`.
- **Its manifest is an output of the publish**, made after the application was compiled. Embedding it takes a second
  pass.

## The variants

All are the same slim Kestrel host, published with Native AOT; only the way the files travel differs.

| Name | How the files travel |
| --- | --- |
| No UI | No web UI at all, the baseline |
| Files | A `wwwroot` folder served by `UseStaticFiles`, which sends no compressed form |
| Static assets | `MapStaticAssets` over files on disk: 676 files, of which the manifest is 1.5 MB |
| Static assets, embedded | The same with contents as resources, and the manifest written to a temporary folder at the start |
| Resource per form | Each form of each file is an embedded resource, with a generated index |
| Resource per form, resolved | The same, with every resource looked up once at the start |
| Pack, pointer | One resource with an index and all contents, read through a pointer |
| **Pack, stream** | The same, read through the resource stream: the chosen shape |
| Compressed only | One resource without the uncompressed form, which is made on request by decompressing Brotli |
| Package | `Elarion.AspNetCore.WebUi` as built from the decision |

The web UI is a Vite build with React, three.js, Mermaid and Shiki and one photo: 244 files, 7.47 MB, of which gzip
makes 1.58 MB and Brotli 1.38 MB for the files that gain.

## Linux (arm64, official SDK image, 11.0)

Start is the time from launching the process to the first answered request, the median of 8 starts (minimum in
brackets). "Own" is anonymous memory (`RssAnon`), "mapped" is file pages (`RssFile`), at rest and after every file was
served in all three encodings. CPU is per request with 8 connections, the median of three runs, for a small script, the
largest script (Brotli), and the largest script uncompressed.

| Variant | Executable | Start ms | Own MB | Mapped MB | CPU µs small / large / uncompressed |
| --- | --- | --- | --- | --- | --- |
| No UI | 10.0 MB | 23.4 (20.4) | 30.5 | 10.4 | |
| Files | 10.2 MB + folder | 25.6 (20.6) | 32.0 → 37.0 | 10.6 → 10.6 | 60 / 582 (uncompressed) / 635 |
| Static assets | 11.5 MB + folder | 105.3 (80.5) | 54.6 → 62.2 | 11.7 → 11.7 | 63 / 201 / 628 |
| Static assets, embedded | 23.5 MB | 106.2 (86.7) | 55.2 → 56.4 | 14.2 → 24.0 | 106 / 246 / 554 |
| Resource per form | 20.6 MB | 34.8 (22.0) | 30.7 → 34.9 | 11.0 → 21.0 | 107 / 181 / 413 |
| **Pack, stream** | 20.4 MB | 31.8 (20.4) | 30.6 → 31.7 | 10.9 → 20.6 | 58 / 128 / 436 |
| Compressed only | 15.7 MB | 29.6 (18.8) | 32.0 → 35.4 | 10.9 → 15.6 | 42 / 120 / 2120 |
| **Package** | 20.6 MB | 25.4 (17.9) | 28.7 → 34.0 | 11.1 → 21.0 | 43 / 109 / 375 |

An earlier run of all variants, whose files on disk lay on a slow shared mount, gave the same order for the embedded
ones: no UI 29.1 ms, resource per form 30.0, resolved 39.9, pack by pointer 27.8, pack by stream 28.7, package 26.7.

## macOS (arm64)

| Variant | Executable | Start ms | Footprint MB | CPU µs small / large / uncompressed | Requests/s small / large |
| --- | --- | --- | --- | --- | --- |
| No UI | 9.13 MB | 25.0 (19.3) | | | |
| Files | 9.31 MB + folder | 25.1 (19.4) | 13 → 18 | 137 / 659 (uncompressed) / 648 | 57,900 / 9,000 |
| Static assets | 10.54 MB + folder | 51.1 (44.3) | 35 → 41 | 128 / 207 / 645 | 58,400 / 27,600 |
| Static assets, embedded | 22.67 MB | 52.1 (45.7) | 38 → 44 | 79 / 157 / 424 | 103,700 / not kept |
| Resource per form | 19.91 MB | 26.3 (20.5) | 13 → 17 | 63 / 134 / 443 | 95,000 / 43,200 |
| Resource per form, resolved | 19.89 MB | 35.1 (28.0) | 13 → 16 | 40 / 124 / 444 | 125,100 / not kept |
| Pack, pointer | 19.71 MB | 26.0 (20.1) | 13 → 16 | 30 / 131 / 395 | 115,800 / 38,400 |
| **Pack, stream** | 19.71 MB | 25.6 (21.1) | 13 → 16 | 36.5 / 126 / 462 | 129,400 / 39,400 |
| Compressed only | 14.16 MB | 25.7 (19.2) | 13 → 18 | 40 / 130 / 1651 | 121,900 / not kept |

Under load with uncompressed answers, "compressed only" grew to 122 MB.

## Build time

Compressing the 244 files at the highest levels takes 1.0 to 1.1 s (4.6 s of CPU on many cores), and only when a file of
the web UI changed. The publish took 6 s with the pack and 8 s with static assets.

## What follows

1. Embedding costs neither start time nor memory at rest. The files appear as mapped pages, about their own size, once
   they were all read, and as nothing in the heap.
2. `MapStaticAssets` costs 26 ms (macOS) to 80 ms (Linux) of start and over 20 MB, whether its files are embedded or
   not: it parses the manifest and builds an endpoint for each form of each file.
3. One resource is not faster than many in a way a user notices, but it starts no slower with more files, is slightly
   smaller, and needs no generated code or name mapping.
4. A pointer gains nothing over the stream that would justify `unsafe` code.
5. Leaving out the uncompressed form saves 4.7 MB (Linux) and makes each uncompressed answer four to six times as
   expensive.

## How far the numbers reach

The machine was shared with other work during all runs (load average 5 to 40), so requests per second vary by a factor
of two or more between runs, and are left out of the Linux table. CPU per request and minimum start times are steadier;
differences below 5 ms or 20 µs mean nothing here. macOS executables came from an SDK that links some libraries
dynamically, so only Linux sizes are those of the official SDK. Linux ran in a virtual machine. Windows and x64 were not
measured.
