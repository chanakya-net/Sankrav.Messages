> **Historical reference.** The current pipeline only builds and validates. Release, infrastructure and deployment workflows mentioned here have been removed.

The [Phase 4 package cutover](phase-4.md#cutover-order) requires a matching producer schema migration for DispatchScope. Keep old consumers offline after enabling scoped ID reuse.

# Package Publishing

## Phase 2 package pairing

Build all three packages from one revision and assign a new common release version when publishing. Test the package set before promotion. Phase 2 introduces `Contracts.V2`, `PublishUtilityAsync` and `EnqueueUtilityAsync`. Existing protected outbox columns are reused. Follow the [reader-first rollout and compatibility matrix](phase-2.md#compatibility-and-rollback). This change publishes no packages.

Release matching contracts, publisher and outbox versions together. Use the [compatibility matrix](phase-1.md#release-compatibility) and verify v1 decoding before upgrading a dispatcher.

The current pipeline builds and validates packages. Publication requires an independently authorized release.

## Published packages

- `MessageBridge.Contracts`
- `MessageBridge.Publisher`
- `MessageBridge.Publisher.EntityFrameworkCore`

`MessageBridge.Publisher.EntityFrameworkCore` requires
`Microsoft.EntityFrameworkCore` 11.0.1 or later. All three packages target `net11.0`.
The package must compile against the same `ExecuteUpdateAsync`/`SetPropertyCalls`
surface used by its host.

## Current package metadata

The repo already carries the shared package metadata in `Directory.Build.props`:

- repository URL: `https://github.com/chanakya-net/whatsapp-messaging`
- package project URL: `https://github.com/chanakya-net/whatsapp-messaging`
- package license: `AGPL-3.0-only`
- symbol package format: `snupkg`

The three .NET 11 producer packages default to `2.0.0-preview.1` in Directory.Build.props. The .NET 10 line retains
its existing artifacts. Verify version availability in the target registry before promotion. MessageBridge.Admin
alone consumes the private Sankrav Identity packages. Keep those packages out of producer dependencies.

## Required GitHub configuration

Set these repository secrets before enabling publishing:

- `NUGET_SOURCE_URL` - private NuGet feed endpoint.
- `NUGET_API_KEY` - feed credential or API key.

If the chosen private feed uses a different authentication scheme, keep the workflow gated and adapt the secret names and push command to match that operator decision. Do not hard-code secrets into the repo.

## Triggers

The workflow in `.github/workflows/publish-packages.yml` supports two publish paths:

- manual dispatch with `publish=true` and a `package_version` input
- tag push matching `v*`, where the workflow strips the leading `v` and uses the tag as the package version

Use tags such as `v1.2.3` for release publishing.

## Release flow

1. Verify the private feed secret values are configured in GitHub.
2. Run the publish workflow in validation-only mode first if you want a dry run.
3. For a real release, either:
   - dispatch the workflow with `publish=true` and `package_version=1.2.3`, or
   - push a signed release tag such as `v1.2.3`
4. The workflow restores the solution, builds in `Release`, runs package-focused tests, packs all MessageBridge NuGet packages, and only then pushes the `.nupkg` files to the configured feed.

## Safety

- Normal CI does not publish packages.
- The publish workflow is isolated from `main` and pull-request builds.
- The publish job fails early if the required feed secrets are missing.

Check the [Phase 5 compatibility matrix](phase-5-verification.md#compatibility) before publishing. Reporting adds no product outbox migration.
