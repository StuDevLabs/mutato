#!/bin/bash
LOG="$CSC_SHIM_LOG"
{
  echo "===== invocation $(date) ====="
  echo "argv: $@"
  for a in "$@"; do
    case "$a" in
      @*) rsp="${a:1}"; echo "----- rsp: $rsp -----"; cat "$rsp";;
    esac
  done
} >> "$LOG"
exec "$CSC_REAL_HOST" "$CSC_REAL_DLL" "$@"
