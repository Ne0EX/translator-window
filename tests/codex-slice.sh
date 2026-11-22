#!/bin/bash
# codex-slice.sh <session-id> <worktree> <log-tag> <prompt>: one ~9 min foreground slice of a Codex session
S="${CODEX_NOTES:?set CODEX_NOTES to a writable notes folder}"
cd "$2"
timeout 540 codex exec -c model="gpt-6-astra" -c service_tier="priority" -c model_reasoning_effort="ultra" -c sandbox_mode="workspace-write" -c "sandbox_workspace_write.writable_roots=['$S','$2','D:/Codingspace/translater-window/.cache/implement-spec/qa']" -o "$S/codex-$3-out.md" resume "$1" "$4" < /dev/null >> "$S/codex-$3-chunks.log" 2>&1
code=$?
echo "exit $code"
grep -a -A1 "^codex$" "$S/codex-$3-chunks.log" | grep -av "^--\|^codex$" | tail -2
