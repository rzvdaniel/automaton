# Removes the full scan's work directory. ZAP writes into it as another user (uid 1000), so the runner's own rm can fail; an EXIT trap that fails
# would turn a finished scan into exit 1 (#2306). Fall back to removing it as root in the ZAP image, and never fail.
scan_cleanup() { # <dir> <zap image>
    local dir=$1 image=$2
    rm -rf "$dir" 2>/dev/null && return 0
    docker run --rm --user 0 --entrypoint sh -v "$dir:/w" "$image" -c 'rm -rf /w/* /w/.[!.]* 2>/dev/null; true' >/dev/null 2>&1 || true
    rm -rf "$dir" 2>/dev/null || true
    return 0
}
