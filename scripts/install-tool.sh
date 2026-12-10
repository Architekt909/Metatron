#!/usr/bin/env sh
# Builds and installs the metatron inspector as a global dotnet tool. The work is done by install-tool.cs.
exec dotnet run --file "$(dirname "$0")/install-tool.cs" -- "$@"
