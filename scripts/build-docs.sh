#!/usr/bin/env sh
# Builds the API reference site with DocFX. The work is done by build-docs.cs.
exec dotnet run --file "$(dirname "$0")/build-docs.cs" -- "$@"
