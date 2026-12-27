# Identity SDK

Run `sh eng/verify-identity-feed.sh` from the repository root before a clean restore, Docker build or Compose build. Requires Python 3.10+, sh and sha256sum or shasum. The version is pinned in [Directory.Packages.props](../src/backend/Directory.Packages.props). The three package digests are in [SHA256SUMS](identity-feed/SHA256SUMS).

A clean trusted CI restore uses GitHub Packages with a job token. Local builds, forks and the image publishing job fetch identical public assets from the [Identity releases](https://github.com/chanakya-net/Sankrav.Identity/releases) without credentials. Leave GITHUB_TOKEN unset locally. A matching cached feed works offline. Docker verifies the files again inside the build. Credentials must never enter Docker.

Review dependency PRs as one change to the three exact versions and the manifest. Check the release tag, attestation and SHA-256 values before approval. If a download is corrupt, remove the affected ignored archive and rerun verification. Never accept an unexpected hash or commit archives.
