#!/usr/bin/env sh
# Runs Stryker mutation testing over the core, then the SQLite adapter. The work is done by mutation.cs.
exec dotnet run --file "$(dirname "$0")/mutation.cs" -- "$@"
