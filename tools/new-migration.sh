#!/usr/bin/env bash
# Adds a migration to both sets under one name: SQLite (src/Tide.Infrastructure, development and tests) and SQL Server
# (src/Tide.Migrations.SqlServer, production). Then runs CI's "no un-migrated model changes" check for each. The twin of
# tools/new-migration.ps1: see it for the detail.
#
# The SQL Server set is made with TIDE_MIGRATIONS_PROVIDER=SqlServer (AppDbContextFactory reads it at design time), set
# for those commands only; the SQLite set without it, even if the caller's shell has it set. No database is contacted.
# A step that fails stops the script.
#
# Usage (from anywhere in the repository): tools/new-migration.sh AddFlash
set -euo pipefail

name="${1:-}"
if [[ ! "$name" =~ ^[A-Za-z][A-Za-z0-9_]*$ ]]; then
  echo "Usage: tools/new-migration.sh <Name>   a C# class name: a letter, then letters, digits or underscores (AddFlash)" >&2
  exit 2
fi

cd "$(dirname "${BASH_SOURCE[0]}")/.."
unset TIDE_MIGRATIONS_PROVIDER
common=(--startup-project src/Tide.Web --context AppDbContext)
sqlite=(--project src/Tide.Infrastructure)
sqlserver=(--project src/Tide.Migrations.SqlServer)

step() { echo "==> $1"; shift; "$@"; }

step "Restoring dotnet-ef" dotnet tool restore
step "Adding $name to the SQLite set" dotnet ef migrations add "$name" "${sqlite[@]}" "${common[@]}" --output-dir Persistence/Migrations
step "Adding $name to the SQL Server set" env TIDE_MIGRATIONS_PROVIDER=SqlServer \
  dotnet ef migrations add "$name" "${sqlserver[@]}" "${common[@]}" --output-dir Migrations
# The add built everything, the new SQLite migration included: the checks reuse that build.
step "Checking the SQL Server set has no un-migrated model changes" env TIDE_MIGRATIONS_PROVIDER=SqlServer \
  dotnet ef migrations has-pending-model-changes --no-build "${sqlserver[@]}" "${common[@]}"
step "Checking the SQLite set has no un-migrated model changes" \
  dotnet ef migrations has-pending-model-changes --no-build "${sqlite[@]}" "${common[@]}"
echo "Added $name to both sets. Read both generated files: they should make the same change."
