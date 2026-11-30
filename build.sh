#!/usr/bin/env bash
set -euo pipefail

project_directory="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
runtime_identifier="${1:-linux-x64}"
build_root="$(dirname -- "$project_directory")/MNX_Builds"
output_directory="${2:-$build_root/ext.format.ms-is_cab/$runtime_identifier}"
work_directory="${3:-$build_root/.build/ext.format.ms-is_cab/$runtime_identifier}"

case "$runtime_identifier" in
    linux-*) ;;
    *) echo "Build Linux NativeAOT libraries on Linux; use build.ps1 on Windows." >&2; exit 1 ;;
esac

mkdir -p "$output_directory" "$work_directory"
output_directory="$(cd -- "$output_directory" && pwd)"
work_directory="$(cd -- "$work_directory" && pwd)"

cmake -S "$project_directory/Native" -B "$work_directory/codec" -DCMAKE_BUILD_TYPE=Release
cmake --build "$work_directory/codec" --config Release
# Keep compiler intermediates and debugging files outside the plugin output.
dotnet publish "$project_directory/ext.format.ms-is_cab.csproj" \
    -c Release -r "$runtime_identifier" \
    -p:CabCodecLibrary="$work_directory/codec/libmnxcabcodec.a" --artifacts-path "$work_directory/artifacts" -o "$work_directory/publish"
cp -- "$work_directory/publish/ext.format.ms-is_cab.mnxp" "$output_directory/ext.format.ms-is_cab.mnxp"
echo "Plugin: $output_directory/ext.format.ms-is_cab.mnxp"
