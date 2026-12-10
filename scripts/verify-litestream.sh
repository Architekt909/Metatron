#!/usr/bin/env sh
# Runs the Litestream replicate-restore-verify check. The work is done by verify-litestream.cs.
exec dotnet run --file "$(dirname "$0")/verify-litestream.cs" -- "$@"
