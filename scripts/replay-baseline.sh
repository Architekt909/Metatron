#!/usr/bin/env sh
# Re-records the replay-oracle golden fixtures. The work is done by replay-baseline.cs.
exec dotnet run --file "$(dirname "$0")/replay-baseline.cs" -- "$@"
