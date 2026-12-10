#!/usr/bin/env sh
# Runs every tour sample and the Quickstart. The work is done by run-samples.cs.
exec dotnet run --file "$(dirname "$0")/run-samples.cs" -- "$@"
