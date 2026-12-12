#!/usr/bin/env bash
# One check of what a restore brought back against what the backup held (automaton#2214). Used by restore-drill.sh and
# release-install-check.sh. Lines are tab-separated: kind, name, count, bytes (rows and "-"). Names are table names, never
# contents. The server backup holds only the database; each Runner backs up app data (proved in release-install-check.sh).
#   tables-expected                       rows per table, from `pg_restore --data-only -f -` text on stdin
#   tables-actual                         rows per table, from lines "table<TAB>rows" on stdin (the caller counts them)
#   counts-sql                            the query that prints "table<TAB>rows" for every non-system table (run it in psql -At)
#   compare <expected> <actual>           prints what matched; names every app or table that lost data and exits 1
# A table fails only when it has fewer rows than the dump: the API writes rows (sessions, audit)
# once it is back up, so more rows are reported as grown, not lost.
# Hangfire and CAP rows also expire by themselves, so those tables (except hangfire.schema) only have to exist.
set -euo pipefail

case "${1:-}" in
    tables-expected)
        awk '
            /^COPY / { name = $2; gsub(/"/, "", name); rows[name] = 0; current = name; next }
            /^\\\.$/ { current = ""; next }
            current != "" { rows[current]++ }
            END { for (t in rows) printf "table\t%s\t%d\t-\n", t, rows[t] }' | sort
        ;;
    tables-actual)
        awk -F'\t' '{ printf "table\t%s\t%d\t-\n", $1, $2 }' | sort
        ;;
    counts-sql)
        printf '%s\n' "select schemaname || '.' || tablename || E'\\t' || (xpath('/row/c/text()', query_to_xml(format('select count(*) as c from %I.%I', schemaname, tablename), false, true, '')))[1]::text from pg_tables where schemaname <> 'information_schema' and schemaname !~ '^pg_' order by 1"
        ;;
    compare)
        expected=${2:?expected}; actual=${3:?actual}
        tables=0; grown=0; expiring=0; bad=()
        while IFS=$'\t' read -r kind name count bytes; do
            [[ -n "$kind" ]] || continue
            got=$(awk -F'\t' -v k="$kind" -v n="$name" '$1 == k && $2 == n { print $3 "\t" $4 }' "$actual")
            tables=$((tables + 1))
            if [[ -z "$got" ]]; then bad+=("table $name: not found in the restore")
            elif [[ "$name" != hangfire.schema && ( "$name" == hangfire.* || "$name" == cap_*.* ) ]]; then expiring=$((expiring + 1))
            elif (( ${got%%$'\t'*} < count )); then bad+=("table $name: the dump has $count rows, the restore has ${got%%$'\t'*}")
            elif (( ${got%%$'\t'*} > count )); then grown=$((grown + 1))
            fi
        done < "$expected"
        if ((${#bad[@]})); then printf 'Restore does not match the backup:\n'; printf '  %s\n' "${bad[@]}"; exit 1; fi
        printf 'compared %d tables; no table lost rows (%d grew after the restore; %d job and message tables expire rows, so only their presence was checked)\n' "$tables" "$grown" "$expiring"
        ;;
    *) echo 'Usage: restore-compare.sh tables-expected|tables-actual|compare ...' >&2; exit 2 ;;
esac
