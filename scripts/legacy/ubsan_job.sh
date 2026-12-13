#!/usr/bin/env bash
# ubsan build + tests; see sanitizer_job.sh for options.
set -Eeuo pipefail
exec "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/sanitizer_job.sh" ubsan
