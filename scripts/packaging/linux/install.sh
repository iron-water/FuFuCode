#!/bin/sh
# Install or remove an extracted FuFuCode Linux package for the current user. No root needed.
#   ./install.sh [--prefix DIR]     install (or replace) into DIR, default ~/.local/lib/fufucode
#   ./install.sh --uninstall [--prefix DIR]
# User data (FUFUCODE_DATA_ROOT, default ~/.local/share/FuFuCode) is never touched here.
set -eu
src=$(dirname "$(readlink -f "$0")")
prefix=${FUFUCODE_INSTALL_DIR:-$HOME/.local/lib/fufucode}
mode=install
while [ "$#" -gt 0 ]; do
    case "$1" in
        --prefix) [ "$#" -ge 2 ] || { echo "--prefix needs a directory" >&2; exit 2; }; prefix=$2; shift 2 ;;
        --uninstall) mode=uninstall; shift ;;
        -h|--help) sed -n '2,5p' "$0" | sed 's/^# \{0,1\}//'; exit 0 ;;
        *) echo "Unknown option: $1" >&2; exit 2 ;;
    esac
done
case "$prefix" in /*) ;; *) prefix=$(pwd)/$prefix ;; esac
prefix=${prefix%/}
data_home=${XDG_DATA_HOME:-$HOME/.local/share}
data_root=${FUFUCODE_DATA_ROOT:-$data_home/FuFuCode}
bin_dir=$HOME/.local/bin
desktop=$data_home/applications/fufucode.desktop
icon=$data_home/icons/hicolor/256x256/apps/fufucode.png

# Only a directory this installer created may be replaced or removed.
# Accepts both 3.0 CLI+FUI+Host packages and legacy 2.x packages that also contained app/.
ours() {
    [ -f "$1/integrity-native.sha256.json" ] &&
    [ -f "$1/bin/fufucode" ] &&
    [ -f "$1/cli/FuFuCode.Cli" ] &&
    [ -f "$1/fui/fui" ] &&
    [ -f "$1/host/FumoHost" ]
}

unlink_ours() {
    for name in fufucode ffc fui; do
        link=$bin_dir/$name
        if [ -L "$link" ] && [ "$(readlink "$link")" = "$prefix/bin/$name" ]; then rm -f "$link"; fi
    done
}

if [ "$mode" = uninstall ]; then
    unlink_ours
    rm -f "$desktop" "$icon"
    if [ -d "$prefix" ]; then
        ours "$prefix" || { echo "Refusing to remove $prefix: it is not a FuFuCode installation." >&2; exit 1; }
        rm -rf "$prefix"
    fi
    echo "Removed FuFuCode from $prefix. Data kept in $data_root."
    exit 0
fi

ours "$src" || { echo "Run install.sh from an extracted FuFuCode package." >&2; exit 1; }
case "$prefix/" in "${data_root%/}/"*) echo "The install directory must not be inside the data directory." >&2; exit 1 ;; esac
if [ "$src" != "$prefix" ]; then
    if [ -e "$prefix" ] && ! ours "$prefix"; then
        echo "Refusing to replace $prefix: it exists and is not a FuFuCode installation." >&2; exit 1
    fi
    mkdir -p "$(dirname "$prefix")"
    staging=$prefix.new.$$
    cp -a "$src" "$staging"
    # A running process keeps its open files; the directory swap only changes what the next launch uses.
    if [ -e "$prefix" ]; then mv "$prefix" "$prefix.old.$$"; fi
    mv "$staging" "$prefix"
    rm -rf "$prefix.old.$$"
fi

chmod +x "$prefix/bin/fufucode" "$prefix/bin/ffc" "$prefix/bin/fui" "$prefix/cli/FuFuCode.Cli" "$prefix/fui/fui" "$prefix/host/FumoHost"
if [ -f "$prefix/app/FuFuCode.App" ]; then
    chmod +x "$prefix/app/FuFuCode.App"
fi

mkdir -p "$bin_dir"
for name in fufucode ffc fui; do
    link=$bin_dir/$name
    if [ -e "$link" ] && [ ! -L "$link" ]; then echo "Skipped $link: a file that is not a link already exists." >&2; continue; fi
    ln -sfn "$prefix/bin/$name" "$link"
done

# Linux 3.0 ships CLI + FUI + FumoHost; desktop App is temporarily unsupported on Linux,
# so remove any stale .desktop launcher left by an older installation.
rm -f "$desktop" "$icon"
if [ -d "$(dirname "$desktop")" ] && command -v update-desktop-database >/dev/null 2>&1; then
    update-desktop-database "$(dirname "$desktop")" >/dev/null 2>&1 || true
fi

ver=""
if [ -f "$prefix/cli/build-info.json" ]; then
    ver=$(sed -n 's/.*"version": *"\([^"]*\)".*/\1/p' "$prefix/cli/build-info.json" | head -1)
fi
echo "Installed FuFuCode ${ver:-3.0} (CLI + FUI + FumoHost) to $prefix"
echo "Run 'fui' for the terminal workbench or 'fufucode' / 'ffc' for the CLI."

has_fontconfig=0
if command -v ldconfig >/dev/null 2>&1 && ldconfig -p 2>/dev/null | grep -q 'libfontconfig\.so\.1'; then
    has_fontconfig=1
elif [ -e /usr/lib/libfontconfig.so.1 ] || [ -e /usr/lib64/libfontconfig.so.1 ] || [ -e /usr/lib/x86_64-linux-gnu/libfontconfig.so.1 ] || [ -e /usr/lib/aarch64-linux-gnu/libfontconfig.so.1 ]; then
    has_fontconfig=1
fi
if [ "$has_fontconfig" -eq 0 ]; then
    echo "Note: libfontconfig.so.1 was not detected; install fontconfig (e.g. 'sudo apt install libfontconfig1') for FUI image/diagram rendering." >&2
fi

case ":$PATH:" in *":$bin_dir:"*) ;; *) echo "Add $bin_dir to PATH to run fufucode, ffc and fui from a terminal." ;; esac
