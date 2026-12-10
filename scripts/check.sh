#!/usr/bin/env sh
# Checks a change before a pull request: format verify, build, then the full suite. The work is done by check.cs.
exec dotnet run --file "$(dirname "$0")/check.cs" -- "$@"
