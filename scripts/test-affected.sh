#!/usr/bin/env sh
# Runs the fast tests of only the test projects the staged change can reach. The work is done by test-affected.cs.
exec dotnet run --file "$(dirname "$0")/test-affected.cs" -- "$@"
