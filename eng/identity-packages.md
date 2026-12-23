# Sankrav Identity packages 1.1.0-preview.10

| | |
| --- | --- |
| Repository | chanakya-net/Sankrav.Identity |
| Commit | `eba761a6dfc94dafbbe9e9c1d1365d2c19d834e8` (main) |
| Build | `.github/workflows/build.yml`, push to main, run 51123572356, attempt 1, success |
| Artifact | `identity-packages-eba761a6dfc94dafbbe9e9c1d1365d2c19d834e8`, ID 17576546658, expires 2027-03-22 |
| Artifact ZIP SHA-256 | `0d058104801c3b198c73d703123b7a51c6a0e46ee6a4b2dd382b3a04c8584fe3` |

Verification on 2026-12-23

- The downloaded ZIP has the same SHA-256 that GitHub reports for the artifact.
- All three packages have version `1.1.0-preview.10` and name the commit above in their nuspec.
- AspNetCore depends on Client, and Client on Contracts, at this version.

The Identity agent supplied the build artifact and the provenance above. The hashes in
[`identity-feed/SHA256SUMS`](identity-feed/SHA256SUMS) were calculated from those packages.
Run `sh eng/verify-identity-feed.sh` from the repository root before restore.

This CI candidate is for local verification. Before publishing or deploying Messages, obtain the official
Identity packages and release checksums, check all three package versions and source commits, and rerun
restore, build and integration tests if any bytes differ. Keep the three packages, pins, verifier and
manifest together. Builds with a `.local.*` suffix have different hashes.
