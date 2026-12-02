#!/bin/sh
# cosign for the image and promote workflows, put on the job's PATH. The repository allows only GitHub's own actions and the Docker
# ones its Actions settings name, so cosign is fetched here rather than through sigstore/cosign-installer, pinned by version and by the
# checksum its release published (cosign_checksums.txt). Dependabot can't see this pin: move the version and the checksum together, here and in
# docker/messages-server/install-unraid.sh (check_install.py holds them equal).
set -eu
version=v3.1.6
sha256=318a99ade4156a0c4113aa983b46c0a0830fa7896a096c63121ee47b610a94c6
dir="$RUNNER_TEMP/cosign-$version"
mkdir -p "$dir"
curl -fsSL --proto '=https' --tlsv1.2 --retry 3 -o "$dir/cosign" "https://github.com/sigstore/cosign/releases/download/$version/cosign-linux-amd64"
echo "$sha256  $dir/cosign" | sha256sum -c - >/dev/null
chmod 0755 "$dir/cosign"
echo "$dir" >> "$GITHUB_PATH"
"$dir/cosign" version | grep GitVersion
