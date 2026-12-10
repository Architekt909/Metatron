#!/usr/bin/env sh
# Formats the solution, or checks it with --verify. The work is done by format.cs.
exec dotnet run --file "$(dirname "$0")/format.cs" -- "$@"
