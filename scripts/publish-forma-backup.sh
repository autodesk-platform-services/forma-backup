#!/usr/bin/env bash

set -Eeuo pipefail

usage() {
    cat <<'USAGE'
Usage:
  publish-forma-backup.sh [--configuration NAME] [--runtime RID]
                          [--output PATH] [--self-contained] [--no-restore]

Publishes the FormaBackup .NET application. The default is a framework-dependent
Release build for the current platform in ../publish.
USAGE
}

fail() {
    printf 'Forma Backup publish: %s\n' "$*" >&2
    exit 2
}

script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
application_root="$(cd -- "$script_dir/.." && pwd -P)"
project_path="$application_root/FormaBackup/FormaBackup.csproj"
configuration='Release'
runtime=''
output_directory="$application_root/publish"
self_contained='false'
no_restore='false'

while (($# > 0)); do
    case "$1" in
        --configuration)
            (($# >= 2)) || fail '--configuration requires a value.'
            configuration="$2"
            shift 2
            ;;
        --configuration=*)
            configuration="${1#*=}"
            shift
            ;;
        --runtime)
            (($# >= 2)) || fail '--runtime requires a runtime identifier.'
            runtime="$2"
            shift 2
            ;;
        --runtime=*)
            runtime="${1#*=}"
            shift
            ;;
        --output)
            (($# >= 2)) || fail '--output requires a path.'
            output_directory="$2"
            shift 2
            ;;
        --output=*)
            output_directory="${1#*=}"
            shift
            ;;
        --self-contained)
            self_contained='true'
            shift
            ;;
        --no-restore)
            no_restore='true'
            shift
            ;;
        -h|--help)
            usage
            exit 0
            ;;
        *)
            fail "Unknown option '$1'."
            ;;
    esac
done

[[ -f "$project_path" ]] || fail "Forma Backup project not found at '$project_path'."
command -v dotnet >/dev/null 2>&1 || fail '.NET SDK 9 or later is required; the runtime alone is not sufficient.'

if [[ "$self_contained" == 'true' && -z "$runtime" ]]; then
    fail '--self-contained requires --runtime, for example win-x64, linux-x64, or osx-arm64.'
fi

mkdir -p -- "$output_directory"
output_directory="$(cd -- "$output_directory" && pwd -P)"
publish_arguments=(
    publish "$project_path"
    --configuration "$configuration"
    --output "$output_directory"
)

if [[ -n "$runtime" ]]; then
    publish_arguments+=(--runtime "$runtime")
fi

if [[ "$self_contained" == 'true' ]]; then
    publish_arguments+=(--self-contained true)
else
    publish_arguments+=(--self-contained false)
fi

if [[ "$no_restore" == 'true' ]]; then
    publish_arguments+=(--no-restore)
fi

dotnet "${publish_arguments[@]}"
printf "Published Forma Backup to '%s'.\n" "$output_directory"
