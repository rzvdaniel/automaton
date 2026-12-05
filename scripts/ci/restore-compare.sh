#!/usr/bin/env bash
# One check of what a restore brought back against what the backup held (automaton#2214). Used by restore-drill.sh and
# release-install-check.sh. Lines are tab-separated: kind, name, count, bytes (tables: rows and "-"). Names are app ids and
# table names, never contents.
#   app-expected <backup dir>             files and bytes per app id, read from app-data/manifest.tsv and its archives
#   app-actual <manifest> [volume root]   the same, measured in the restored volumes (docker, or <root>/<volume> in tests)
#   tables-expected                       rows per table, from `pg_restore --data-only -f -` text on stdin
#   tables-actual                         rows per table, from lines "table<TAB>rows" on stdin (the caller counts them)
#   counts-sql                            the query that prints "table<TAB>rows" for every non-system table (run it in psql -At)
#   compare <expected> <actual>           prints what matched; names every app or table that lost data and exits 1
# Apps must match exactly. A table fails only when it has fewer rows than the dump: the API writes rows (sessions, audit)
# once it is back up, so more rows are reported as grown, not lost.
# Hangfire and CAP rows also expire by themselves, so those tables (except hangfire.schema) only have to exist.
set -euo pipefail

measure() { # tar listing on stdin -> "files bytes"
    awk '$1 ~ /^-/ { n++; b += $3 } END { printf "%d %d\n", n, b }'
}
manifest_apps() { # <manifest> -> kind key volume sub file
    awk -F'\t' 'NF >= 5'  "$1"
}
sum_by_app() { # lines "key files bytes" -> app lines
    awk '{ f[$1] += $2; b[$1] += $3 } END { for (k in f) printf "app\t%s\t%d\t%d\n", k, f[k], b[k] }' | sort
}

case "${1:-}" in
    app-expected)
        dir=${2:?backup dir}
        [[ -f "$dir/app-data/manifest.tsv" ]] || exit 0
        while IFS=$'\t' read -r _ key _ _ file; do
            read -r files bytes < <(tar -tvzf "$dir/app-data/$file" | measure)
            printf '%s %s %s\n' "$key" "$files" "$bytes"
        done < <(manifest_apps "$dir/app-data/manifest.tsv") | sum_by_app
        ;;
    app-actual)
        manifest=${2:?manifest}; root=${3:-}
        mapfile -t workspace < <(docker volume ls -q --filter label=automaton.resource=machine-workspace-volume 2>/dev/null || true)
        helper=$(docker inspect --format '{{.Config.Image}}' $(docker ps -aq --filter label=com.docker.compose.service=api 2>/dev/null | head -1) 2>/dev/null || true)
        while IFS=$'\t' read -r kind key volume sub _; do
            if [[ -n "$root" ]]; then
                listing=$(tar -C "$root/$volume/$sub" -cf - . 2>/dev/null | tar -tvf - 2>/dev/null || true)
            else
                if ! docker volume inspect "$volume" >/dev/null 2>&1 && [[ "$kind" == web ]] && ((${#workspace[@]} == 1)); then volume=${workspace[0]}; fi
                [[ "$kind" == compose ]] && sub=.
                listing=$(docker run --rm --user 0:0 --entrypoint sh -v "$volume:/v:ro" "$helper" -c 'tar -C "/v/$1" -cf - . 2>/dev/null' _ "$sub" < /dev/null | tar -tvf - 2>/dev/null || true)
            fi
            read -r files bytes < <(measure <<< "$listing")
            printf '%s %s %s\n' "$key" "$files" "$bytes"
        done < <(manifest_apps "$manifest") | sum_by_app
        ;;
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
        apps=0; tables=0; grown=0; expiring=0; bad=()
        while IFS=$'\t' read -r kind name count bytes; do
            [[ -n "$kind" ]] || continue
            got=$(awk -F'\t' -v k="$kind" -v n="$name" '$1 == k && $2 == n { print $3 "\t" $4 }' "$actual")
            if [[ "$kind" == app ]]; then
                apps=$((apps + 1))
                if [[ -z "$got" ]]; then bad+=("app $name: not found in the restore")
                elif [[ "$got" != "$count"$'\t'"$bytes" ]]; then
                    bad+=("app $name: the backup has $count files ($bytes bytes), the restore has ${got%%$'\t'*} files (${got##*$'\t'} bytes)")
                fi
            else
                tables=$((tables + 1))
                if [[ -z "$got" ]]; then bad+=("table $name: not found in the restore")
                elif [[ "$name" != hangfire.schema && ( "$name" == hangfire.* || "$name" == cap_*.* ) ]]; then expiring=$((expiring + 1))
                elif (( ${got%%$'\t'*} < count )); then bad+=("table $name: the dump has $count rows, the restore has ${got%%$'\t'*}")
                elif (( ${got%%$'\t'*} > count )); then grown=$((grown + 1))
                fi
            fi
        done < "$expected"
        if ((${#bad[@]})); then printf 'Restore does not match the backup:\n'; printf '  %s\n' "${bad[@]}"; exit 1; fi
        printf 'compared %d apps and %d tables; every app matched and no table lost rows (%d grew after the restore; %d job and message tables expire rows, so only their presence was checked)\n' "$apps" "$tables" "$grown" "$expiring"
        ;;
    *) echo 'Usage: restore-compare.sh app-expected|app-actual|tables-expected|tables-actual|compare ...' >&2; exit 2 ;;
esac
