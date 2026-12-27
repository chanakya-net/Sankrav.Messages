#!/usr/bin/env bash
set -euo pipefail
version=${1:?provide the package version}
feed=$(cd "${2:?provide a package directory}" && pwd)
[[ $version =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT
# Isolate the global package cache and force every MessageBridge dependency through the staged feed.
cat >"$scratch/NuGet.Config" <<'XML'
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="./feed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="local"><package pattern="MessageBridge.*" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
XML
mkdir "$scratch/feed"
for id in MessageBridge.Contracts MessageBridge.Publisher MessageBridge.Publisher.EntityFrameworkCore; do
  cp "$feed/$id.$version.nupkg" "$scratch/feed/"
done
cat >"$scratch/Smoke.csproj" <<XML
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="MessageBridge.Publisher.EntityFrameworkCore" Version="[$version]" />
  </ItemGroup>
</Project>
XML
export NUGET_PACKAGES="$scratch/cache"
dotnet restore "$scratch/Smoke.csproj" --configfile "$scratch/NuGet.Config"
dotnet build "$scratch/Smoke.csproj" --no-restore -c Release
for id in messagebridge.contracts messagebridge.publisher messagebridge.publisher.entityframeworkcore; do
  test -s "$NUGET_PACKAGES/$id/$version/$id.$version.nupkg"
done
