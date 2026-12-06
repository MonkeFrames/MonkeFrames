#!/usr/bin/env bash
# Builds the minimal ffmpeg.exe that MonkeFrames ships for MP4 export.
#
# The stock "essentials" ffmpeg build is ~100 MB because it bundles dozens of codecs and
# libraries MonkeFrames never touches. This build enables only what the export uses:
#
#   CameraManager.StartFfmpegEncoder (MonkeFrames.Editor/Components/CameraManager.cs)
#     input   raw RGBA frames on stdin, replay voice WAV, project music (mp3 / wav / ogg vorbis)
#     filters crop, amix, apad, resampling, rgba -> yuv420p conversion
#     output  H.264 + AAC in an MP4 (+faststart), with -progress reporting on stdout
#
#   HEncodeUtilities.GetGoodEncoder (MonkeFrames.Editor/Utilities/HEncodeUtilities.cs)
#     H.264 encoders: libx264 (CPU) plus the GPU ones it probes, NVIDIA NVENC, AMD AMF and
#     Intel Quick Sync. The GPU encoders load the graphics driver's own DLLs at runtime, so
#     they add little size and simply fail the probe on machines without that GPU.
#     The probe itself encodes a lavfi "color" source to the null muxer.
#
# If you change the ffmpeg arguments in either file, check that every demuxer, decoder,
# filter, encoder and muxer they need is enabled below.
#
# Cross-compiles a static Windows x64 binary on Linux (Ubuntu/Debian). Requirements:
#   sudo apt-get install -y build-essential mingw-w64 nasm pkg-config cmake curl git xz-utils
#   sudo update-alternatives --set x86_64-w64-mingw32-gcc /usr/bin/x86_64-w64-mingw32-gcc-posix
#   sudo update-alternatives --set x86_64-w64-mingw32-g++ /usr/bin/x86_64-w64-mingw32-g++-posix
#
# Usage: Build/Dependencies/ffmpeg/build-ffmpeg.sh [output-dir]
#   output-dir defaults to the directory containing this script.
#
# License: the resulting binary links libx264 and is therefore GPL v2+. The exact sources
# are pinned below, which is what we point to for GPL source availability.

set -euo pipefail

FFMPEG_VERSION="9.0.3"
FFMPEG_SHA256="ca9648b3add91f598ae8fecdddc18d8e58adc210efff22fd14a3ed39664aa7da"
X264_REPO="https://code.videolan.org/videolan/x264.git"
X264_COMMIT="b35605ace3ddf7c1a5d67a2eb553f034aef41d55"   # 'stable' branch
# NVENC headers: the version sets the minimum NVIDIA driver, so use the oldest ffmpeg accepts.
NVHEADERS_REPO="https://github.com/FFmpeg/nv-codec-headers.git"
NVHEADERS_COMMIT="145d4ca80971a97fe3b3908691419fbb56a6b1c4" # n12.1.14.0 (driver 530+)
AMF_REPO="https://github.com/GPUOpen-LibrariesAndSDKs/AMF.git"
AMF_COMMIT="57ee0cfb0e1a08d9041f77435653794c1b012be0"       # v1.5.3 (headers only)
LIBVPL_REPO="https://github.com/intel/libvpl.git"
LIBVPL_COMMIT="778a66d6c6537f08eabb91955dbbf1bce3812894"    # v2.16.0 (Quick Sync dispatcher)

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
OUT_DIR="$(mkdir -p "${1:-$SCRIPT_DIR}" && cd "${1:-$SCRIPT_DIR}" && pwd)"
WORK_DIR="$(mktemp -d)"
PREFIX="$WORK_DIR/prefix"
HOST="x86_64-w64-mingw32"
JOBS="$(nproc 2>/dev/null || echo 4)"
trap 'rm -rf "$WORK_DIR"' EXIT

for tool in "$HOST-gcc" "$HOST-g++" nasm make cmake pkg-config curl git; do
    command -v "$tool" >/dev/null || { echo "Missing required tool: $tool" >&2; exit 1; }
done

# fetch <repo> <commit> <dir>: shallow checkout of one pinned commit
fetch() {
    git init -q "$3"
    git -C "$3" fetch -q --depth 1 "$1" "$2"
    git -C "$3" checkout -q FETCH_HEAD
}

# ---- x264 -------------------------------------------------------------------------
echo "==> Building x264 ($X264_COMMIT)"
fetch "$X264_REPO" "$X264_COMMIT" "$WORK_DIR/x264"
(
    cd "$WORK_DIR/x264"
    ./configure \
        --host="$HOST" \
        --cross-prefix="$HOST-" \
        --prefix="$PREFIX" \
        --enable-static \
        --disable-cli \
        --disable-opencl \
        --disable-avs \
        --disable-swscale \
        --disable-lavf \
        --disable-ffms \
        --disable-gpac \
        --disable-lsmash \
        --bit-depth=8 \
        --chroma-format=420
    make -j"$JOBS"
    make install
)

# ---- NVENC headers ----------------------------------------------------------------
echo "==> Installing nv-codec-headers ($NVHEADERS_COMMIT)"
fetch "$NVHEADERS_REPO" "$NVHEADERS_COMMIT" "$WORK_DIR/nv-codec-headers"
make -C "$WORK_DIR/nv-codec-headers" install PREFIX="$PREFIX"

# ---- AMF headers ------------------------------------------------------------------
echo "==> Installing AMF headers ($AMF_COMMIT)"
git init -q "$WORK_DIR/amf"
git -C "$WORK_DIR/amf" sparse-checkout set --no-cone /amf/public/include/
git -C "$WORK_DIR/amf" fetch -q --depth 1 --filter=blob:none "$AMF_REPO" "$AMF_COMMIT"
git -C "$WORK_DIR/amf" checkout -q FETCH_HEAD
mkdir -p "$PREFIX/include/AMF"
cp -r "$WORK_DIR/amf/amf/public/include/." "$PREFIX/include/AMF/"

# ---- libvpl (Intel Quick Sync) ----------------------------------------------------
echo "==> Building libvpl ($LIBVPL_COMMIT)"
fetch "$LIBVPL_REPO" "$LIBVPL_COMMIT" "$WORK_DIR/libvpl"
cmake -S "$WORK_DIR/libvpl" -B "$WORK_DIR/libvpl/build" \
    -DCMAKE_SYSTEM_NAME=Windows \
    -DCMAKE_C_COMPILER="$HOST-gcc" \
    -DCMAKE_CXX_COMPILER="$HOST-g++" \
    -DCMAKE_RC_COMPILER="$HOST-windres" \
    -DCMAKE_BUILD_TYPE=Release \
    -DCMAKE_INSTALL_PREFIX="$PREFIX" \
    -DCMAKE_INSTALL_LIBDIR=lib \
    -DBUILD_SHARED_LIBS=OFF \
    -DBUILD_TOOLS=OFF \
    -DBUILD_EXAMPLES=OFF \
    -DBUILD_TESTS=OFF \
    -DINSTALL_EXAMPLE_CODE=OFF
cmake --build "$WORK_DIR/libvpl/build" -j "$JOBS"
cmake --install "$WORK_DIR/libvpl/build"

# ---- ffmpeg -----------------------------------------------------------------------
echo "==> Building ffmpeg $FFMPEG_VERSION"
TARBALL="$WORK_DIR/ffmpeg-$FFMPEG_VERSION.tar.xz"
curl -fsSL -o "$TARBALL" "https://ffmpeg.org/releases/ffmpeg-$FFMPEG_VERSION.tar.xz"
echo "$FFMPEG_SHA256  $TARBALL" | sha256sum -c -
tar -xJf "$TARBALL" -C "$WORK_DIR"

(
    cd "$WORK_DIR/ffmpeg-$FFMPEG_VERSION"
    PKG_CONFIG_LIBDIR="$PREFIX/lib/pkgconfig" PKG_CONFIG_PATH="" ./configure \
        --prefix="$PREFIX" \
        --arch=x86_64 \
        --target-os=mingw32 \
        --cross-prefix="$HOST-" \
        --pkg-config=pkg-config \
        --pkg-config-flags=--static \
        --extra-cflags="-I$PREFIX/include" \
        --extra-ldflags="-L$PREFIX/lib -static" \
        --extra-libs="-lstdc++" \
        --enable-static \
        --disable-shared \
        --enable-gpl \
        --enable-libx264 \
        --disable-autodetect \
        --enable-ffnvcodec \
        --enable-nvenc \
        --enable-amf \
        --enable-libvpl \
        --enable-d3d11va \
        --enable-dxva2 \
        --disable-debug \
        --disable-doc \
        --disable-network \
        --disable-ffplay \
        --disable-ffprobe \
        --disable-everything \
        --enable-protocol=file,pipe,fd \
        --enable-demuxer=rawvideo,wav,mp3,ogg \
        --enable-decoder=rawvideo,wrapped_avframe,pcm_u8,pcm_s16le,pcm_s24le,pcm_s32le,pcm_f32le,mp3,mp3float,vorbis \
        --enable-parser=mpegaudio,vorbis \
        --enable-encoder=libx264,h264_nvenc,h264_amf,h264_qsv,aac \
        --enable-muxer=mp4,null \
        --enable-indev=lavfi \
        --enable-filter=buffer,buffersink,abuffer,abuffersink,null,anull,format,aformat,scale,crop,aresample,amix,apad,trim,atrim,setpts,asetpts,color,hwupload \
        --enable-bsf=aac_adtstoasc
    make -j"$JOBS"
    "$HOST-strip" ffmpeg.exe
    cp ffmpeg.exe "$OUT_DIR/ffmpeg.exe"
    # GPL v2+ applies because libx264 is linked in.
    cp COPYING.GPLv2 "$OUT_DIR/LICENSE"
)

cat > "$OUT_DIR/README.txt" <<EOF
Minimal FFmpeg build for MonkeFrames MP4 export.

FFmpeg $FFMPEG_VERSION: https://ffmpeg.org/releases/ffmpeg-$FFMPEG_VERSION.tar.xz
x264 $X264_COMMIT: $X264_REPO
nv-codec-headers $NVHEADERS_COMMIT: $NVHEADERS_REPO
AMF headers $AMF_COMMIT: $AMF_REPO
libvpl $LIBVPL_COMMIT: $LIBVPL_REPO

License: GPL v2 or later (FFmpeg built with --enable-gpl and libx264). See LICENSE.

Built by Build/Dependencies/ffmpeg/build-ffmpeg.sh in the MonkeFrames repository
(https://github.com/MonkeFrames/MonkeFrames), which contains the complete build configuration.
EOF

echo "==> Done: $OUT_DIR/ffmpeg.exe ($(du -h "$OUT_DIR/ffmpeg.exe" | cut -f1))"
