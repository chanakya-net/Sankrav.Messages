#!/bin/sh
set -eu

# Install only runtime dependencies into a clean tree. Keep the Alpine package
# database and release metadata so scanners can inventory the shipped files.
# Npgsql probes libgssapi_krb5 during connection setup.
apk --root /rootfs --initdb --no-cache --no-scripts \
    --keys-dir /etc/apk/keys --repositories-file /etc/apk/repositories \
    add alpine-release alpine-baselayout-data ca-certificates-bundle \
        libgcc libstdc++ libssl3 zlib krb5-libs icu-libs icu-data-full tzdata

# Retain the non-root account from Microsoft's image and writable temporary storage.
test "$(id -u app)" = 1654
cp /etc/passwd /etc/group /rootfs/etc/
mkdir -p /rootfs/home /rootfs/tmp
cp -a /home/app /rootfs/home/
chmod 1777 /rootfs/tmp

# The self-contained migration bundle needs no second copy of .NET.
if [ -x /usr/share/dotnet/dotnet ]; then
    mkdir -p /rootfs/usr/bin
    cp -a /usr/share/dotnet /rootfs/usr/share/
    ln -s /usr/share/dotnet/dotnet /rootfs/usr/bin/dotnet
    rm -f /rootfs/usr/share/dotnet/shared/Microsoft.NETCore.App/*/createdump
fi
