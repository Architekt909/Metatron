#!/usr/bin/env sh
# Runs the Ink & Echo selfcheck campaign over a block of seeds. The work is done by inkandecho-soak.cs.
exec dotnet run --file "$(dirname "$0")/inkandecho-soak.cs" -- "$@"
