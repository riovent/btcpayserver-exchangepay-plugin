#!/usr/bin/env bash
# The plugin's database migrations are made with the Entity Framework Core tools ("dotnet ef"), never
# by hand. This script calls the tools with the three things they need every time: the project that
# holds the migrations (the plugin), the project the tools start (tools/ExchangePay.Migrations, which
# carries BTCPay Server and the tools' design package) and the context. The version of the tools is
# pinned in dotnet-tools.json. No command here needs a database, apart from "update".
#
#   scripts/migrations.sh add NameOfTheChange   compare the model with the snapshot and write the migration
#   scripts/migrations.sh check                 fail when the model changed and no migration says so
#   scripts/migrations.sh list                  the migrations, oldest first
#   scripts/migrations.sh script [FROM [TO]]    the SQL the migrations run (FROM 0 = from an empty database)
#   scripts/migrations.sh update [TO]           bring a database of your own to a migration (0 = take all back)
#
# "update" takes the connection string from the environment variable EXCHANGEPAY_MIGRATIONS_DATABASE.
# Without it the script asks for it and does not show what is typed; from a pipe it reads one line.
# It is never an argument, of this script or of the tools: a command's arguments show in the process
# list to everybody on the machine, and a connection string holds a password.
#
# After "add": read the three files it wrote. What the model cannot describe (a trigger, an exclusion
# constraint, moving rows) is added to Up as plain SQL, and taken back in Down. Then run the plugin's
# tests: they hold every migration to what the tools write for its model, and take each one back.
# A migration that was released is never changed afterwards; a correction is a new migration.
set -euo pipefail

cd "$(dirname "$0")/.."
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

plugin=src/BTCPayServer.Plugins.ExchangePay
folder=Data/Migrations
ef=(--project "$plugin" --startup-project tools/ExchangePay.Migrations --context ExchangePayDbContext)

usage() { sed -n '2,22p' "$0" | sed 's/^# \{0,1\}//'; exit 64; }

command="${1:-}"
[ -n "$command" ] || usage
shift

dotnet tool restore > /dev/null

case "$command" in
  add)
    name="${1:-}"
    [[ "$name" =~ ^[A-Z][A-Za-z0-9]*$ ]] || { echo "Give the migration a name in one word, like AddPayoutNotes." >&2; exit 64; }
    newest="$(ls "$plugin/$folder" | grep -E '^[0-9]{14}_[A-Za-z0-9]+\.cs$' | sort | tail -n 1)"
    snapshot="$plugin/$folder/ExchangePayDbContextModelSnapshot.cs"
    kept="$(mktemp)"
    cp "$snapshot" "$kept"
    dotnet ef migrations add "$name" "${ef[@]}" --output-dir "$folder"
    made="$(ls "$plugin/$folder" | grep -E "^[0-9]{14}_${name}\.cs$" | sort | tail -n 1)"
    # A migration's id starts with the time it was made, and the migrations run in the order of their
    # ids. The tools take the time from this machine's clock and do not look at the ids that exist. A
    # new id that sorts before an existing one would run before it on an empty database, so it is
    # refused here: nothing is kept, and the snapshot is put back.
    if [[ -n "$newest" && ! "$made" > "$newest" ]]; then
      rm -f "$plugin/$folder/${made%.cs}.cs" "$plugin/$folder/${made%.cs}.Designer.cs"
      cp "$kept" "$snapshot"
      rm -f "$kept"
      echo "Refused: the new migration ${made%.cs} would sort before ${newest%.cs}." >&2
      echo "This machine's clock (UTC) is behind the newest migration's id. Nothing was kept." >&2
      exit 1
    fi
    rm -f "$kept"
    echo "Written: $plugin/$folder/${made%.cs}.cs, its .Designer.cs, and the snapshot."
    ;;
  check)
    dotnet ef migrations has-pending-model-changes "${ef[@]}" "$@"
    ;;
  list)
    dotnet ef migrations list "${ef[@]}" --no-connect "$@"
    ;;
  script)
    dotnet ef migrations script "${ef[@]}" "$@"
    ;;
  update)
    # The tools get the connection string in their environment, where the one class of
    # tools/ExchangePay.Migrations reads it. A migration's name has no "=", a connection string has.
    if [[ "${1:-}" == *=* ]]; then
      echo "The connection string is not given as an argument: arguments show in the process list." >&2
      echo "Set EXCHANGEPAY_MIGRATIONS_DATABASE to it, or run the command and type it when asked." >&2
      exit 64
    fi
    if [ -z "${EXCHANGEPAY_MIGRATIONS_DATABASE:-}" ]; then
      if [ -t 0 ]; then
        read -rsp "Connection string of your database (not shown): " EXCHANGEPAY_MIGRATIONS_DATABASE
        echo >&2
      else
        IFS= read -r EXCHANGEPAY_MIGRATIONS_DATABASE || true
      fi
    fi
    [ -n "${EXCHANGEPAY_MIGRATIONS_DATABASE:-}" ] || { echo "Name the database: set EXCHANGEPAY_MIGRATIONS_DATABASE to 'Host=...;Database=...;Username=...;Password=...'." >&2; exit 64; }
    export EXCHANGEPAY_MIGRATIONS_DATABASE
    dotnet ef database update "$@" "${ef[@]}"
    ;;
  *)
    usage
    ;;
esac
