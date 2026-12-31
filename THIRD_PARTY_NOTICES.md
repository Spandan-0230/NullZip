# Third-Party Notices

NullZip is an independent application. It does not include code, icons, text,
or other assets from 7-Zip.

NullZip uses the following third-party components, including the XZ Utils liblzma
decoder. Their licenses apply to those components only.

## SharpCompress

- Project: https://github.com/adamhathcock/sharpcompress
- NuGet package: `SharpCompress` (MIT)
- Use: archive format reading, extraction, and creation

### SharpCompress license text

```text
The MIT License (MIT)

Copyright (c) 2014 Adam Hathcock
Copyright (c) 2000 - 2011 The Legion Of The Bouncy Castle (http://www.bouncycastle.org)

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## liblzma (XZ Utils)

- Project: https://tukaani.org/xz/ (https://github.com/tukaani-project/xz)
- Version: 5.8.5
- License: BSD Zero Clause License (0BSD)
- Use: bundled native decoder for LZMA, LZMA2, XZ, and LZip streams, supplied as
  `NullZip.Lzma.dll` for `win-x64` and `win-arm64` in the app, worker, CLI, and SFX
  runtime, with a managed SharpCompress fallback
- Source: unmodified upstream liblzma C sources and headers vendored in
  `src/NullZip.Core/Native/liblzma`; upstream license texts are in `COPYING` and
  `COPYING.0BSD` in that directory
- Build: `tools/build-lzma.ps1` compiles the vendored sources with Zig into
  `src/NullZip.Core/Native/<runtime>/NullZip.Lzma.dll`
- Provenance: liblzma is an independent upstream component; no liblzma or NullZip
  archive-engine code is copied from 7-Zip.

### liblzma license text (0BSD)

```text
Permission to use, copy, modify, and/or distribute this
software for any purpose with or without fee is hereby granted.

THE SOFTWARE IS PROVIDED "AS IS" AND THE AUTHOR DISCLAIMS ALL
WARRANTIES WITH REGARD TO THIS SOFTWARE INCLUDING ALL IMPLIED
WARRANTIES OF MERCHANTABILITY AND FITNESS. IN NO EVENT SHALL
THE AUTHOR BE LIABLE FOR ANY SPECIAL, DIRECT, INDIRECT, OR
CONSEQUENTIAL DAMAGES OR ANY DAMAGES WHATSOEVER RESULTING FROM
LOSS OF USE, DATA OR PROFITS, WHETHER IN AN ACTION OF CONTRACT,
NEGLIGENCE OR OTHER TORTIOUS ACTION, ARISING OUT OF OR IN
CONNECTION WITH THE USE OR PERFORMANCE OF THIS SOFTWARE.
```

## Inter

- Project: https://github.com/rsms/inter
- Version: 4.1
- License: SIL Open Font License 1.1
- Use: UI typography (bundled font files in `src/NullZip.App/Assets/Fonts`)
- Full license text: `src/NullZip.App/Assets/Fonts/Inter-LICENSE.txt`

## .NET runtime and Windows desktop libraries

- Project: https://github.com/dotnet/runtime
- License: MIT
- Use: application runtime, WPF, Windows Forms `NotifyIcon` tray hosting, and
  `System.Drawing` overlay icon rendering (bundled by the self-contained build)
- License text: https://github.com/dotnet/runtime/blob/main/LICENSE.TXT

NullZip targets the .NET 10 Windows Desktop runtime and ships self-contained builds
that include the runtime and desktop libraries. No separate runtime installation is
required on the user's PC.

## Checksum algorithms

The checksum implementations in `src/NullZip.Core/Hashing` are clean-room
C# written for NullZip from the public algorithm specifications and published
test vectors. No source code from the reference implementations is included.
The algorithm definitions and their upstream projects are credited below.

- **CRC-32** (IEEE 802.3) and **CRC-64** (ECMA-182): public checksum
  definitions and catalogue parameters from the CRC RevEng catalogue
  (https://reveng.sourceforge.io/crc-catalogue/), no copyright claimed.
- **SHA-1, SHA-256, SHA-384, SHA-512**: FIPS 180-4, implemented through the
  .NET runtime's `System.Security.Cryptography.IncrementalHash`; no bundled
  third-party code.
- **XXH64**: xxHash by Yann Collet (https://github.com/Cyan4973/xxHash),
  BSD 2-Clause License. Clean-room implementation of the published algorithm;
  the license text of the reference project is reproduced below.
- **BLAKE2s / BLAKE2sp**: BLAKE2 reference specification by Jean-Philippe
  Aumasson and Samuel Neves (https://github.com/BLAKE2/BLAKE2), released under
  CC0 1.0 Universal / OpenSSL license. Clean-room implementation of the
  published algorithm and the official known-answer test vectors.
- **BLAKE3**: BLAKE3 team (https://github.com/BLAKE3/BLAKE3), dual-licensed
  under CC0 1.0 Universal and Apache License 2.0. Clean-room implementation of
  the published specification and the official test vectors.

### XXH64 license text (BSD 2-Clause)

```text
xxHash Library
Copyright (c) 2012-2021 Yann Collet
All rights reserved.

BSD 2-Clause License (https://www.opensource.org/licenses/bsd-license.php)

Redistribution and use in source and binary forms, with or without modification,
are permitted provided that the following conditions are met:

* Redistributions of source code must retain the above copyright notice, this
  list of conditions and the following disclaimer.

* Redistributions in binary form must reproduce the above copyright notice, this
  list of conditions and the following disclaimer in the documentation and/or
  other materials provided with the distribution.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND
ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED
WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE FOR
ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES
(INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES;
LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON
ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS
SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

### BLAKE2 and BLAKE3 license notes

The BLAKE2 reference project is distributed under CC0 1.0 Universal
(https://creativecommons.org/publicdomain/zero/1.0/). The BLAKE3 project is
distributed under CC0 1.0 Universal or the Apache License 2.0
(https://www.apache.org/licenses/LICENSE-2.0). Only the algorithms themselves
were used; full upstream license texts are available at those projects.
