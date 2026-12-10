#!/usr/bin/env sh
# Builds the solution. The work is done by build.cs.
exec dotnet run --file "$(dirname "$0")/build.cs" -- "$@"
