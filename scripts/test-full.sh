#!/usr/bin/env sh
# Runs the full test suite. The work is done by test-full.cs.
exec dotnet run --file "$(dirname "$0")/test-full.cs" -- "$@"
