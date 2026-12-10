#!/usr/bin/env sh
# Runs the Category=Stress soak tests. The work is done by soak.cs.
exec dotnet run --file "$(dirname "$0")/soak.cs" -- "$@"
