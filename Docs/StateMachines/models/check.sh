#!/usr/bin/env bash
# Checks the models with TLC and prints one PASS/FAIL line per run with its state counts.
#
#   Docs/StateMachines/models/check.sh                 every run marked "ci" in Docs/StateMachines/models/*/runs.txt
#   Docs/StateMachines/models/check.sh --all           the "manual" runs too (larger, slower)
#   Docs/StateMachines/models/check.sh QuasarLifecycle        only that model's runs (add --all for its manual ones)
#   Docs/StateMachines/models/check.sh QuasarLifecycle/Fixed.cfg   one configuration, whatever its mark
#
# runs.txt: one run per line, "<configuration> <module> <expectation> <ci|manual>". The expectation is
# "pass" (TLC must find no error) or "violates:<name>" (TLC must report that invariant or property
# violated: the run shows that the model catches a known defect). The counterexample of every run is in
# its log under $MODELS_STATE_DIR/<model>/<configuration>/tlc.log.
#
# Environment: MODELS_HEAP (default 4g), MODELS_WORKERS (default 4), MODELS_STATE_DIR (default
# ${TMPDIR:-/tmp}/quasar-models; TLC's state files go there, never into the repository).
set -uo pipefail

root="$(cd "$(dirname "$0")" && pwd)"
heap="${MODELS_HEAP:-4g}"
workers="${MODELS_WORKERS:-4}"
state="${MODELS_STATE_DIR:-${TMPDIR:-/tmp}/quasar-models}"

all=0
filter=""
for arg in "$@"; do
    case "$arg" in
        --all) all=1 ;;
        -h | --help) sed -n '2,16p' "$0" | sed 's/^# \{0,1\}//'; exit 0 ;;
        *) filter="$arg" ;;
    esac
done

"$root/get-tlc.sh" || exit 2
jar="$root/.tools/tla2tools.jar"

failed=0
ran=0
for runs in "$root"/*/runs.txt; do
    model="$(basename "$(dirname "$runs")")"
    while read -r cfg module expect mark; do
        case "$cfg" in "" | \#*) continue ;; esac
        if [ -n "$filter" ]; then
            case "$filter" in
                "$model/$cfg") ;;
                "$model") [ "$mark" = ci ] || [ "$all" = 1 ] || continue ;;
                *) continue ;;
            esac
        else
            [ "$mark" = ci ] || [ "$all" = 1 ] || continue
        fi
        ran=$((ran + 1))
        out="$state/$model/${cfg%.cfg}"
        rm -rf "$out"
        mkdir -p "$out"
        log="$out/tlc.log"
        started=$(date +%s)
        (
            cd "$root/$model" &&
                java "-Xmx$heap" -XX:+UseParallelGC -cp "$jar" tlc2.TLC \
                    -workers "$workers" -metadir "$out/states" -config "$cfg" "$module"
        ) >"$log" 2>&1
        seconds=$(($(date +%s) - started))
        counts="$(grep -E '^[0-9]+ states generated' "$log" | tail -1 |
            sed -E 's/^([0-9]+) states generated, ([0-9]+) distinct states found.*/\1 generated, \2 distinct/')"
        rm -rf "$out/states"
        case "$expect" in
            pass)
                if grep -q 'Model checking completed. No error has been found.' "$log"; then
                    result=PASS
                else
                    result=FAIL
                fi
                note="no error expected"
                ;;
            violates:*)
                name="${expect#violates:}"
                if grep -qE "Invariant $name is violated|Action property $name is violated" "$log" ||
                    { grep -q 'Temporal properties were violated' "$log" &&
                        grep -qE "^PROPERT(Y|IES)[[:space:]].*\b$name\b|^[[:space:]]+$name\b" "$root/$model/$cfg"; }; then
                    result=PASS
                else
                    result=FAIL
                fi
                note="expected violation of $name"
                ;;
            *)
                result=FAIL
                note="unknown expectation '$expect'"
                ;;
        esac
        [ "$result" = PASS ] || failed=$((failed + 1))
        printf '%s  %-34s %-44s %s, %ss\n' "$result" "$model/$cfg" "($note)" "${counts:-no state count}" "$seconds"
        [ "$result" = PASS ] || echo "      log: $log"
    done <"$runs"
done

if [ "$ran" = 0 ]; then
    echo "check.sh: no run matched" >&2
    exit 2
fi
echo "$((ran - failed)) of $ran runs as expected"
[ "$failed" = 0 ]
