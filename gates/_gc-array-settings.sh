#!/usr/bin/env bash
# One shared probe uses the platform CLR for array and setter validation,
# and a native-only contract for the non-compacting Boehm collector.
DN2CPP_GATE_EXTRA_INPUTS="${DN2CPP_GATE_EXTRA_INPUTS:-} gates/_gc-array-settings.sh samples/dotnet/WeakReferences/GcArraySettings.cs"

gc_array_settings_asserts() {
    local out="$1" app="$2"
    shift 2
    local -a oracle=(dotnet "$app") native=()
    if [ "$1" = node ]; then
        native=(node "$2")
        if [ "$#" = 3 ]; then
            native+=("$3")
            oracle+=("$3")
        fi
    else
        native=("$1")
    fi
    gate_capture_ok "$out/gc-array-oracle" run_bounded "${oracle[@]}" gc-array || return 1
    gate_capture_ok "$out/gc-array-native" run_bounded "${native[@]}" gc-array || return 1
    gate_output compare "$out/gc-array-native.stdout" "$out/gc-array-oracle.stdout" --policy crlf || return 1
    gate_output byte-witness "$out/gc-array-native.stdout" 'gc-array:False:OverflowException' \
        'gc-array:True:OverflowException' 'gc-latency-invalid:value' 'gc-loh-invalid:value' \
        'GC array and setting validation end' --count 1 --policy crlf || return 1
    gate_capture_ok "$out/gc-settings-native" run_bounded "${native[@]}" gc-settings-native || return 1
    gate_output byte-witness "$out/gc-settings-native.stdout" \
        'gc-latency-change:PlatformNotSupportedException' 'gc-loh-compact:PlatformNotSupportedException' \
        'GC settings Boehm contract end' --count 1 --policy crlf
}
