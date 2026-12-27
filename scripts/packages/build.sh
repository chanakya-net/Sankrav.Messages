#!/usr/bin/env bash
set -euo pipefail
version=${1:?provide the package version}
feed=${2:?provide an empty output directory}
[[ $version =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]
mkdir -p "$feed"
feed=$(cd "$feed" && pwd)
for project in MessageBridge.Contracts MessageBridge.Publisher MessageBridge.Publisher.EntityFrameworkCore; do
  dotnet test "src/backend/tests/$project.Tests/$project.Tests.csproj" -c Release -p:Version="$version"
done
for id in MessageBridge.Contracts MessageBridge.Publisher MessageBridge.Publisher.EntityFrameworkCore; do
  dotnet pack "src/backend/src/$id/$id.csproj" -c Release -p:Version="$version" -o "$feed"
done
