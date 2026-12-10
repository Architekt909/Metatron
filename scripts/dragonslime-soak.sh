#!/usr/bin/env sh
# Runs the DragonSlime selfcheck campaign over a block of seeds. The work is done by dragonslime-soak.cs.
exec dotnet run --file "$(dirname "$0")/dragonslime-soak.cs" -- "$@"
