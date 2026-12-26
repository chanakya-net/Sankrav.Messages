# Sankrav Identity packages 1.1.0-preview.11

| | |
| --- | --- |
| Repository | chanakya-net/Sankrav.Identity |
| Commit | `36307d90d16d396ca08f1a03a73ad773afef9518` (main) |
| Build | `.github/workflows/build.yml`, push to main, run 51998408313, attempt 1, success |
| Artifact | `identity-packages-36307d90d16d396ca08f1a03a73ad773afef9518`, ID 17933605223, expires 2027-03-26 |
| Artifact ZIP SHA-256 | `e2d3e924520db9fa7701a87e871ec433321fc4ee0e3578c15a7e0cb930ad3ae5` |

Verification on 2026-12-27

- The downloaded ZIP has the same SHA-256 that GitHub reports for the artifact.
- All three packages have version `1.1.0-preview.11` and name the commit above in their nuspec.
- AspNetCore depends on Client, and Client on Contracts, at this version.

The local feed manifest in [identity-feed/SHA256SUMS](identity-feed/SHA256SUMS) records the hashes of these three files.

This CI candidate is for local verification. Before publishing or deploying this product, obtain the official
Identity packages and release checksums, check all three package versions and source commits, and rerun
restore, build and integration tests if any bytes differ. Keep the three packages, pins, verification and
manifest together. Builds with a `.local.*` suffix have different hashes.
