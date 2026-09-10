#!/usr/bin/env bash

set -Eeuo pipefail

usage() {
    cat <<'USAGE'
Usage:
  run-forma-backup.sh --backupdirectory PATH [options] [-- EXTRA_ARGS...]

Options:
  --backupdirectory PATH       Required backup destination.
  --backupstorotate NUMBER     Backups to retain; 1 means in-place sync (default: 1).
  --executable PATH            FormaBackup executable. Defaults to
                               FORMA_BACKUP_EXECUTABLE, ../publish/FormaBackup,
                               or FormaBackup on PATH.
  -h, --help                   Show this help.

Credentials and account identifiers must be provided through these environment
variables; they are never placed on the command line:
  FORMA_BACKUP_CLIENT_ID
  FORMA_BACKUP_CLIENT_SECRET
  FORMA_BACKUP_ACCOUNT_ID or FORMA_BACKUP_HUB_ID (at least one)

Pass application options such as --dryrun after a standalone --. Credential
options are rejected there to prevent accidental exposure through process lists.
USAGE
}

fail() {
    printf 'Forma Backup: %s\n' "$*" >&2
    exit 2
}

script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
application_root="$(cd -- "$script_dir/.." && pwd -P)"
backup_directory=''
backups_to_rotate='1'
executable_path="${FORMA_BACKUP_EXECUTABLE:-}"
extra_args=()

while (($# > 0)); do
    case "$1" in
        --backupdirectory|--backup-directory)
            (($# >= 2)) || fail "$1 requires a path."
            backup_directory="$2"
            shift 2
            ;;
        --backupdirectory=*|--backup-directory=*)
            backup_directory="${1#*=}"
            shift
            ;;
        --backupstorotate|--backups-to-rotate)
            (($# >= 2)) || fail "$1 requires a positive integer."
            backups_to_rotate="$2"
            shift 2
            ;;
        --backupstorotate=*|--backups-to-rotate=*)
            backups_to_rotate="${1#*=}"
            shift
            ;;
        --executable)
            (($# >= 2)) || fail '--executable requires a path.'
            executable_path="$2"
            shift 2
            ;;
        --executable=*)
            executable_path="${1#*=}"
            shift
            ;;
        --)
            shift
            extra_args=("$@")
            break
            ;;
        -h|--help)
            usage
            exit 0
            ;;
        *)
            fail "Unknown runner option '$1'. Put FormaBackup options after --."
            ;;
    esac
done

[[ -n "$backup_directory" ]] || fail '--backupdirectory is required.'
[[ "$backups_to_rotate" =~ ^[1-9][0-9]*$ ]] || fail '--backupstorotate must be a positive integer.'

required_environment=(
    FORMA_BACKUP_CLIENT_ID
    FORMA_BACKUP_CLIENT_SECRET
)
missing_environment=()

for variable_name in "${required_environment[@]}"; do
    variable_value="${!variable_name-}"
    if [[ -z "${variable_value//[[:space:]]/}" ]]; then
        missing_environment+=("$variable_name")
    fi
done

if ((${#missing_environment[@]} > 0)); then
    fail "Missing required environment variable(s): ${missing_environment[*]}. Credentials are deliberately not accepted as script arguments."
fi

account_id="${FORMA_BACKUP_ACCOUNT_ID-}"
hub_id="${FORMA_BACKUP_HUB_ID-}"
if [[ -z "${account_id//[[:space:]]/}" && -z "${hub_id//[[:space:]]/}" ]]; then
    fail 'Set either FORMA_BACKUP_ACCOUNT_ID or FORMA_BACKUP_HUB_ID. Forma Backup derives the missing identifier from the one provided.'
fi

if ((${#extra_args[@]} > 0)); then
    for argument in "${extra_args[@]}"; do
        lower_argument="$(printf '%s' "$argument" | tr '[:upper:]' '[:lower:]')"
        case "$lower_argument" in
            --clientid|--clientid=*|--clientsecret|--clientsecret=*|--accountid|--accountid=*|--hubid|--hubid=*|--smtppassword|--smtppassword=*)
                option_name="${argument%%=*}"
                fail "Sensitive option '$option_name' is not allowed after --. Use environment variables instead."
                ;;
        esac
    done
fi

mkdir -p -- "$backup_directory" || fail "Could not create backup directory '$backup_directory'."
[[ -d "$backup_directory" ]] || fail "Backup path '$backup_directory' is not a directory."
backup_directory="$(cd -- "$backup_directory" && pwd -P)"

if [[ -z "$executable_path" ]]; then
    for candidate in \
        "$application_root/publish/FormaBackup" \
        "$application_root/publish/FormaBackup.exe" \
        "$application_root/FormaBackup" \
        "$application_root/FormaBackup.exe"; do
        if [[ -f "$candidate" && -x "$candidate" ]]; then
            executable_path="$candidate"
            break
        fi
    done
fi

if [[ -z "$executable_path" ]] && command -v FormaBackup >/dev/null 2>&1; then
    executable_path="$(command -v FormaBackup)"
fi

[[ -n "$executable_path" ]] || fail 'Could not find FormaBackup. Publish it first, use --executable, or set FORMA_BACKUP_EXECUTABLE.'
[[ -f "$executable_path" ]] || fail "FormaBackup executable not found at '$executable_path'."
[[ -x "$executable_path" ]] || fail "FormaBackup executable is not executable: '$executable_path'."

printf "Starting Forma Backup into '%s' (rotation: %s).\n" "$backup_directory" "$backups_to_rotate"
if ((${#extra_args[@]} > 0)); then
    exec "$executable_path" \
        --backupdirectory "$backup_directory" \
        --backupstorotate "$backups_to_rotate" \
        "${extra_args[@]}"
else
    exec "$executable_path" \
        --backupdirectory "$backup_directory" \
        --backupstorotate "$backups_to_rotate"
fi
