#!/usr/bin/env bash
# Agent tool adapter: Muse Code (muse, Meta). Contract: run <model> <prompt> (headless, unattended; env AGENT_EFFORT low|medium|high
# becomes --reasoning-effort), models (one "id<TAB>label" per line), check (exit 0: installed and signed in).
# No --trust-workspace: it loads the checkout's .mcp.json and enables subagents, and review runs check out pull request branches.
set -uo pipefail
export PATH=$HOME/.local/bin:$PATH
case "${1:-}" in
  run)
    # muse runs without subagents here, like agy: the finish step (agent-issue-finish.sh) posts the reviews with the runner's other
    # logins, one fresh run per review job (PROMPT_FILE .agents/jobs/review-*.md), which must not get the skip-reviews note.
    # muse never sees the Claude token.
    note="

You cannot start subagents in this run. Do every step of the job except the reviews and the security pass: open the pull request with its description and stop there. The next step of this job posts the reviews and merges through the gate."
    case "${PROMPT_FILE:-}" in *review-*) note="" ;; esac
    effort=(); case "${AGENT_EFFORT:-}" in low|medium|high) effort=(--reasoning-effort "$AGENT_EFFORT") ;; esac
    # "<model>-contributor" is the model with --contributor-mode on (content shared with Meta); any other id is --contributor-mode off,
    # explicit so the saved default of the machine never decides.
    model=$2; contributor=off
    case "$model" in *-contributor) model=${model%-contributor}; contributor=on ;; esac
    exec env -u CLAUDE_CODE_OAUTH_TOKEN muse exec --model "$model" --contributor-mode "$contributor" --approval-mode never "${effort[@]}" "$3$note" < /dev/null 2>&1 ;;
  models) muse exec --list-models 2>/dev/null | awk '$1 ~ /^muse-[A-Za-z0-9._-]+$/ { print $1 "\t" $1 }'
    printf 'muse-spark-1.3-contributor\tmuse-spark-1.3-contributor\nmuse-spark-1.2-contributor\tmuse-spark-1.2-contributor\n' ;; # hidden by --list-models
  check) command -v muse >/dev/null && [ -s "$HOME/.config/muse/auth.json" ] ;;
  *) echo "usage: muse.sh run <model> <prompt> | models | check" >&2; exit 2 ;;
esac
