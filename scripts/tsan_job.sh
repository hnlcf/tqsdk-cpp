#!/usr/bin/env bash
# tsan build + tests; see sanitizer_job.sh for options.
set -Eeuo pipefail
exec "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/sanitizer_job.sh" tsan
