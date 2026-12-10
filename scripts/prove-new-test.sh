#!/usr/bin/env sh
# Proves a new regression test fails against the base commit. The work is done by prove-new-test.cs.
exec dotnet run --file "$(dirname "$0")/prove-new-test.cs" -- "$@"
