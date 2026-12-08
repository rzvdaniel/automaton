#!/usr/bin/env bash
# Classify a ZAP automation plan exit code: 0 clean, 2 finished with warnings (the report is still read), anything else an error.
zap_exit_class() {
    case "$1" in
        0) echo clean ;;
        2) echo warnings ;;
        *) echo error ;;
    esac
}
