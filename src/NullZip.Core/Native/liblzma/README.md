# liblzma (XZ Utils 5.8.5)

This directory contains the liblzma source subset used to build
`NullZip.Lzma.dll`, the optional native LZMA/LZMA2/XZ/LZip decoder that
accelerates NullZip extraction.

- Upstream project: https://tukaani.org/xz/ (https://github.com/tukaani-project/xz)
- Version: 5.8.5
- License: BSD Zero Clause License (0BSD), see `COPYING` and `COPYING.0BSD`
- Vendored files: the liblzma C sources and public/internal headers required by
  the build (the checked-in files under `src/liblzma` and `src/common`), plus the
  upstream license texts.
- Build script: `tools/build-lzma.ps1` compiles the vendored sources with Zig
  for `win-x64` and `win-arm64` and writes `NullZip.Lzma.dll` into the matching
  `src/NullZip.Core/Native/<runtime>/` directory.
- No liblzma source files were modified for NullZip.

liblzma is an independent upstream component. NullZip's own 7z reader, writer,
and container code remain a separate clean-room implementation; no code from
7-Zip is included.
