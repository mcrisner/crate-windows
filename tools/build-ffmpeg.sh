#!/usr/bin/env bash
# Builds a small Windows ffmpeg and ffprobe on Linux (mingw-w64 cross compile).
# Only FFmpeg's own codecs plus LAME for MP3, shared libraries, no docs and no
# ffplay: about a sixth of the size of the stock "essentials" build, which links
# every video encoder into each exe twice. Sources are checked against pinned hashes.
# Usage: tools/build-ffmpeg.sh <output folder>
set -euo pipefail
out=$(realpath -m "$1")
FFMPEG_VERSION=9.1
FFMPEG_SHA256=1a4d394ae63d190a526cd052eb4415c156b5c5e2df37efab41a7de0b8fde2433
LAME_VERSION=3.100
LAME_SHA256=ddfe36cab873794038ae2c1210557ad34857a4b6bdc515785d1da9e175b1da1e
host=x86_64-w64-mingw32

work=$(mktemp -d)
cd "$work"
get() { # url sha file
  curl -fsSL --retry 4 --retry-delay 5 -o "$3" "$1"
  got=$(sha256sum "$3" | cut -d' ' -f1)
  [ "$got" = "$2" ] || { echo "$3: expected $2, got $got" >&2; exit 1; }
}
get "https://downloads.sourceforge.net/project/lame/lame/$LAME_VERSION/lame-$LAME_VERSION.tar.gz" "$LAME_SHA256" lame.tgz
get "https://ffmpeg.org/releases/ffmpeg-$FFMPEG_VERSION.tar.xz" "$FFMPEG_SHA256" ffmpeg.txz

deps="$work/deps"
tar xzf lame.tgz
(cd "lame-$LAME_VERSION"
 ./configure --host=$host --prefix="$deps" --enable-static --disable-shared --disable-frontend --disable-decoder --disable-gtktest >/dev/null
 make -j"$(nproc)" >/dev/null && make install >/dev/null)

tar xJf ffmpeg.txz
cd "ffmpeg-$FFMPEG_VERSION"
# --disable-autodetect: nothing from the build machine sneaks in; what's needed is named.
./configure --prefix="$work/inst" --target-os=mingw32 --arch=x86_64 --cross-prefix=$host- \
  --enable-shared --disable-static --disable-autodetect --disable-debug --disable-doc --disable-ffplay \
  --enable-w32threads --enable-schannel --enable-zlib --enable-libmp3lame \
  --extra-cflags="-I$deps/include" --extra-ldflags="-L$deps/lib -static-libgcc" \
  --pkg-config=pkg-config --enable-cross-compile >/dev/null
make -j"$(nproc)" >/dev/null
make install >/dev/null

mkdir -p "$out"
cp "$work/inst/bin/"*.exe "$work/inst/bin/"*.dll "$out/"
# Everything the DLLs and exes load must be Windows itself or one of ours.
for f in "$out"/*; do
  for d in $($host-objdump -p "$f" | awk '/DLL Name:/ {print $3}'); do
    [ -e "$out/$d" ] && continue
    if found=$(find /usr/$host /usr/lib/gcc/$host -iname "$d" -print -quit 2>/dev/null) && [ -n "$found" ] && [[ ! "$d" =~ ^(KERNEL32|USER32|ADVAPI32|GDI32|ole32|OLEAUT32|SHELL32|bcrypt|Secur32|CRYPT32|WS2_32|msvcrt|ucrtbase|api-ms-.*|Psapi|SHLWAPI|USERENV|ncrypt|NCRYPT|mfplat|mfuuid|strmiids|VFW32|AVICAP32)\.dll$ ]]; then
      echo "copying $d (needed by $(basename "$f"))"; cp "$found" "$out/"
    fi
  done
done
ls -la "$out"
du -sh "$out"
