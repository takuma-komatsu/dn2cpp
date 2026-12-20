# Remove Finder metadata from the copied sources before fingerprinting.
# The macOS editor removes these files when assembling its app bundle.
strip_toolchain_source_finder_metadata() {
    local layout="$1"
    find "$layout/runtime" "$layout/third_party" \
        \( -type f -o -type l \) \( -name '.DS_Store' -o -name '._*' \) -delete
}
