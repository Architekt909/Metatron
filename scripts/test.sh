#!/usr/bin/env sh
# Runs the fast tests of the whole solution. The work is done by test.cs.
exec dotnet run --file "$(dirname "$0")/test.cs" -- "$@"
