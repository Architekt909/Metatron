#!/usr/bin/env sh
# The commit hook's gate: format verify, build, then the tests the staged change can reach. The work is done by pre-commit.cs.
exec dotnet run --file "$(dirname "$0")/pre-commit.cs" -- "$@"
