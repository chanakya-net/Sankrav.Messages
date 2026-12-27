#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/../../.."
ruby -ryaml -e '
  workflow = YAML.safe_load(File.read(".github/workflows/packages.yml"))
  raise unless (workflow["on"] || workflow[true]).keys == ["workflow_dispatch"]
  raise unless workflow["permissions"] == {}
  jobs = workflow.fetch("jobs")
  raise unless jobs.keys.sort == %w[build finish publish verify]
  jobs.each do |name, job|
    writes = job.fetch("permissions").select { |_, grant| grant == "write" }.keys.sort
    expected = {"publish" => %w[attestations contents id-token packages], "finish" => ["contents"]}
    raise unless writes == expected.fetch(name, [])
    raise if writes.any? && job["environment"] != "nuget-release"
  end
'
if grep -Ei 'ghcr\.io|docker/|NUGET_API_KEY|NUGET_SOURCE_URL|nuget\.org' .github/workflows/packages.yml ||
   grep -E 'dotnet nuget push|scripts/packages/release.py publish' .github/workflows/{_validation,build,pr-validation}.yml; then
  echo 'Keep NuGet publication separate from image publication and PR checks.' >&2
  exit 1
fi
