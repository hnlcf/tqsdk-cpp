#!/usr/bin/env bash
# Daily archive backup wrapper: export DuckDB, verify checksums and optionally
# push the backup to a local/NAS offsite directory or rclone remote.
set -euo pipefail

HOME_DIR="${TQSDK_HOME:-/home/hnlcf/Applications/tqsdk}"
ENV_FILE="${HOME_DIR}/config/backup.env"
if [[ -f "$ENV_FILE" ]]; then
    set -a
    # shellcheck disable=SC1090
    source "$ENV_FILE"
    set +a
fi

"${HOME_DIR}/bin/tqsdk-archive-cli" -c "${HOME_DIR}/config/archive.toml" backup

ARGS=(--home "$HOME_DIR")
if [[ -n "${TQSDK_BACKUP_OFFSITE_DIR:-}" ]]; then
    ARGS+=(--offsite-dir "$TQSDK_BACKUP_OFFSITE_DIR")
fi
if [[ -n "${TQSDK_BACKUP_OFFSITE_KEEP:-}" ]]; then
    ARGS+=(--offsite-keep "$TQSDK_BACKUP_OFFSITE_KEEP")
fi
if [[ -n "${TQSDK_BACKUP_RCLONE_REMOTE:-}" ]]; then
    ARGS+=(--rclone-remote "$TQSDK_BACKUP_RCLONE_REMOTE")
fi
if [[ "${TQSDK_BACKUP_VERIFY_RESTORE:-0}" == "1" ]]; then
    ARGS+=(--verify-restore)
fi

exec /usr/bin/env python3 "${HOME_DIR}/bin/tqsdk_backup_sync.py" "${ARGS[@]}"
