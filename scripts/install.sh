#!/usr/bin/env bash
set -euo pipefail

case "$(uname -s)-$(uname -m)" in
    Linux-x86_64) rid=linux-x64 ;;
    Linux-aarch64 | Linux-arm64) rid=linux-arm64 ;;
    Darwin-arm64) rid=osx-arm64 ;;
    Darwin-x86_64) rid=osx-x64 ;;
    *) echo "Hitch supports Linux x64/arm64 and macOS arm64/x64 (found $(uname -s) $(uname -m))." >&2; exit 1 ;;
esac
command -v curl >/dev/null || { echo "Install curl first." >&2; exit 1; }
if command -v sha256sum >/dev/null; then
    verify() { sha256sum -c "$1"; }
elif command -v shasum >/dev/null; then
    verify() { shasum -a 256 -c "$1"; }
else
    echo "Install sha256sum (coreutils) or shasum first." >&2; exit 1
fi

archive="hitch-${rid}.tar.gz"
base_url="https://github.com/kbohara315/hitch-cli-win/releases/latest/download"
temporary_directory="$(mktemp -d)"
trap 'rm -rf "$temporary_directory"' EXIT
curl -fsSL "$base_url/$archive" -o "$temporary_directory/$archive"
curl -fsSL "$base_url/$archive.sha256" -o "$temporary_directory/$archive.sha256"
(cd "$temporary_directory" && verify "$archive.sha256")
tar -xzf "$temporary_directory/$archive" -C "$temporary_directory"
install_root="${HOME}/.local/lib/hitch"
mkdir -p "$install_root"
rm -f "$install_root/hitch-pty" # helper from older releases
install -m 0755 "$temporary_directory/hitch" "$install_root/hitch"
"$install_root/hitch" setup --yes
echo "Hitch installed. Ensure ~/.local/bin is on PATH, then restart your shell."
