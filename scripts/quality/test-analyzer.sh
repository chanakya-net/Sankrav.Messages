#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/../.."
mkdir -p src/backend/artifacts
probe="$(mktemp -d src/backend/artifacts/quality-probe.XXXXXXXX)"
trap 'rm -rf "$probe"' EXIT
cat >"$probe/Probe.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
</Project>
XML
cat >"$probe/Probe.cs" <<'CS'
namespace Probe;

public class TooLarge(int a1, int b1, int c1, int d1, int e1, int f1, int g1)
{
    public void Check(int a, int b, int c, int d, int e, int f, int g)
    {
        if (a > 0) { if (b > 0) { if (c > 0) { if (d > 0) { if (e > 0) { return; } } } } }
CS
{
  printf '//%150s\n' x
  for ((i=0; i<500; i++)); do echo '        // probe'; done
  printf '    }\n}\n'
} >>"$probe/Probe.cs"
if dotnet build "$probe/Probe.csproj" >"$probe/log" 2>&1; then
  echo 'Invalid code passed the build.' >&2
  exit 1
fi
for id in IB1001 IB1002 IB1003 IB1004 IB1005; do
  grep -q "error $id:" "$probe/log" || { cat "$probe/log"; exit 1; }
done
grep -q 'Probe.cs(3,.*error IB1004:' "$probe/log"
echo 'All five source limits enforced.'
