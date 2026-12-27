# Identity SDK

Run `sh eng/verify-identity-feed.sh` from the repository root before a clean restore, Docker build or Compose build. Requires Python 3.10+, sh and sha256sum or shasum. The version is pinned in [Directory.Packages.props](../src/backend/Directory.Packages.props). The three package digests are in [SHA256SUMS](identity-feed/SHA256SUMS).

Leave `GITHUB_TOKEN` unset locally. Never pass credentials into Docker. Use `sh eng/verify-identity-feed.sh --offline` to check an existing cache.

Review dependency PRs as one change to the three exact versions and the manifest. Check the release tag, attestation and SHA-256 values before approval. If a download is corrupt, remove the affected ignored archive and rerun verification. Never accept an unexpected hash or commit archives.
