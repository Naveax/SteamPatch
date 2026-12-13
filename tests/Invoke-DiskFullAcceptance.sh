#!/usr/bin/env bash
set -euo pipefail
export LC_ALL=C
base="$(mktemp -d "${RUNNER_TEMP:-/tmp}/steampatch-enospc.XXXXXX")"
image="$base/volume.img"
lab="$base/mount"
mkdir "$lab"
mounted=0
cleanup() {
    if (( mounted )); then sudo umount "$lab" || return 1; fi
    rm -rf -- "$base"
}
trap cleanup EXIT
truncate -s 128M "$image"
mkfs.ext4 -q -F -m 0 "$image"
sudo mount -o loop "$image" "$lab"
mounted=1
mountpoint -q "$lab"
sudo chown "$(id -u):$(id -g)" "$lab"
touch "$lab/.steampatch-diskfull-fixture"
dotnet run --project SteamPatch.Tests -c Release --no-build -- --disk-full-probe "$lab"
