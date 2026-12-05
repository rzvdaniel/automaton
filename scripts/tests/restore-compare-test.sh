#!/usr/bin/env bash
# Tests scripts/ci/restore-compare.sh on fixtures. The last part needs Docker (a throwaway PostgreSQL); required in CI.
#   bash scripts/tests/restore-compare-test.sh
set -euo pipefail
repo=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
tool="$repo/scripts/ci/restore-compare.sh"
work=$(mktemp -d)
pg=''
trap 'rm -rf -- "$work"; [[ -z "$pg" ]] || docker rm -f "$pg" >/dev/null' EXIT
fail() { echo "FAIL: $*" >&2; exit 1; }
web=11111111-2222-3333-4444-555555555555
action=66666666-7777-8888-9999-aaaaaaaaaaaa

backup="$work/backup"; vols="$work/vols"
mkdir -p "$backup/app-data" "$vols/ws/workspace/data/$web/data" "$vols/ws/workspace/data/$action" "$vols/cv"
echo hello > "$vols/ws/workspace/data/$web/data/a.txt"; echo nested > "$vols/ws/workspace/data/$web/b.txt"
echo run > "$vols/ws/workspace/data/$action/job.sh"; echo pdf > "$vols/cv/upload.pdf"
tar -C "$vols/ws/workspace/data/$web" -czf "$backup/app-data/1.tar.gz" .
tar -C "$vols/ws/workspace/data/$action" -czf "$backup/app-data/2.tar.gz" .
tar -C "$vols/cv" -czf "$backup/app-data/3.tar.gz" .
printf 'web\t%s\tws\tworkspace/data/%s\t1.tar.gz\nweb\t%s\tws\tworkspace/data/%s\t2.tar.gz\ncompose\tshop\tcv\tuploads\t3.tar.gz\n' "$web" "$web" "$action" "$action" > "$backup/app-data/manifest.tsv"
# The compose volume is read from its root in tests (restore.sh restores it there).
sed -i 's/uploads/./' "$backup/app-data/manifest.tsv"

dump() { printf 'COPY public."Users" (id) FROM stdin;\n1\n2\n\\.\nCOPY public."WebApps" (id) FROM stdin;\n%s\n\\.\nCOPY public."Empty" (id) FROM stdin;\n\\.\n' "$web"; }
dump | bash "$tool" tables-expected > "$work/tables-expected"
grep -q $'^table\tpublic.Users\t2\t-$' "$work/tables-expected" || fail 'Users should have 2 rows'
grep -q $'^table\tpublic.Empty\t0\t-$' "$work/tables-expected" || fail 'an empty table should be listed with 0 rows'

bash "$tool" app-expected "$backup" > "$work/expected"
cat "$work/tables-expected" >> "$work/expected"
[[ $(grep -c '^app' "$work/expected") == 3 ]] || fail "expected 3 apps: $(cat "$work/expected")"

actual() { bash "$tool" app-actual "$backup/app-data/manifest.tsv" "$vols" > "$work/actual"; printf 'public.Users\t%s\npublic.WebApps\t1\npublic.Empty\t0\n' "$1" | bash "$tool" tables-actual >> "$work/actual"; }

actual 2
out=$(bash "$tool" compare "$work/expected" "$work/actual") || fail "a full restore should match: $out"
[[ "$out" == 'compared 3 apps and 3 tables;'* ]] || fail "summary should count apps and tables: $out"

rm -rf "$vols/ws/workspace/data/$action"; mkdir "$vols/ws/workspace/data/$action"
actual 2
out=$(bash "$tool" compare "$work/expected" "$work/actual") && fail 'an emptied app folder should fail'
grep -q "app $action" <<< "$out" || fail "the failure should name the app: $out"
grep -q "app $web" <<< "$out" && fail "the failure should not name the intact app: $out"
grep -q 'job.sh\|echo run' <<< "$out" && fail 'the output must not show contents'
echo run > "$vols/ws/workspace/data/$action/job.sh"

actual 1
out=$(bash "$tool" compare "$work/expected" "$work/actual") && fail 'a table with a missing row should fail'
grep -q 'table public.Users: the dump has 2 rows, the restore has 1' <<< "$out" || fail "the failure should name the table: $out"

actual 3
bash "$tool" compare "$work/expected" "$work/actual" | grep -q '1 grew' || fail 'extra rows after the restore are reported, not failed'
printf 'table\thangfire.job\t5\t-\ntable\tcap_api.published\t5\t-\ntable\thangfire.schema\t1\t-\n' > "$work/jobs-expected"
printf 'table\thangfire.job\t2\t-\ntable\tcap_api.published\t0\t-\ntable\thangfire.schema\t1\t-\n' > "$work/jobs-actual"
out=$(bash "$tool" compare "$work/jobs-expected" "$work/jobs-actual") || fail "expired job and message rows are not a loss: $out"
[[ "$out" == *'2 job and message tables'* ]] || fail "the summary should count the presence-only tables: $out"
printf 'table\thangfire.schema\t0\t-\n' > "$work/jobs-actual"
out=$(bash "$tool" compare "$work/jobs-expected" "$work/jobs-actual") && fail 'missing job tables should fail'
for t in 'hangfire.job: not found' 'cap_api.published: not found' 'hangfire.schema: the dump has 1 rows'; do
    grep -q "table $t" <<< "$out" || fail "the failure should say $t: $out"
done

if ! docker info >/dev/null 2>&1; then
    [[ -z "${CI:-}" ]] || fail 'CI needs Docker for the PostgreSQL part'
    echo 'restore-compare-test ok (PostgreSQL part skipped: no Docker)'
    exit 0
fi
pg=$(docker run -d -e POSTGRES_PASSWORD="test-$RANDOM$RANDOM" postgres:16)
for _ in $(seq 60); do docker exec "$pg" pg_isready -q -h 127.0.0.1 -U postgres && break; sleep 1; done
sql() { docker exec -i "$pg" psql -v ON_ERROR_STOP=1 -U postgres -At -f -; }
sql >/dev/null <<'SQL'
create schema reporting;
create schema hangfire;
create table public."Users" (id int);
create table reporting.events (id int);
create table hangfire.job (id int);
insert into public."Users" values (1), (2);
insert into reporting.events values (1), (2), (3);
insert into hangfire.job values (1);
SQL
docker exec "$pg" sh -c 'pg_dump -U postgres --format=custom postgres | pg_restore --data-only -f -' | bash "$tool" tables-expected > "$work/pg-expected"
counted() { bash "$tool" counts-sql | sql | bash "$tool" tables-actual > "$work/pg-actual"; }
counted
out=$(bash "$tool" compare "$work/pg-expected" "$work/pg-actual") || fail "every schema in the dump should be counted: $out"
[[ "$out" == 'compared 0 apps and 3 tables;'* ]] || fail "expected the 3 tables of all schemas: $out"
sql <<< 'delete from reporting.events where id = 1' >/dev/null
counted
out=$(bash "$tool" compare "$work/pg-expected" "$work/pg-actual") && fail 'a missing row outside public should fail'
grep -q 'table reporting.events: the dump has 3 rows, the restore has 2' <<< "$out" || fail "the failure should name the table: $out"
echo 'restore-compare-test ok'
