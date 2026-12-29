#!/bin/sh
# Собирает tinyasr.dll на Linux: apt install gcc-mingw-w64-x86-64; rustup target add x86_64-pc-windows-gnu
set -e
cd "$(dirname "$0")"
RUSTFLAGS="-C target-feature=+crt-static -C link-arg=-static" cargo build --release --target x86_64-pc-windows-gnu
cp target/x86_64-pc-windows-gnu/release/ktc_asr.dll ../tinyasr.dll
sha256sum ../tinyasr.dll
