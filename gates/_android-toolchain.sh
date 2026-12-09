#!/usr/bin/env bash
# Match Godot's platform/android/java/app/config.gradle (4.7.2-stable).
DN2CPP_ANDROID_NDK_VERSION=29.0.14206865
DN2CPP_ANDROID_SDK_API=36
DN2CPP_ANDROID_MIN_API=24
DN2CPP_ANDROID_BUILD_TOOLS_VERSION=36.1.0
DN2CPP_ANDROID_JAVA_MAJOR=17

android_ndk_matches() {
    local ndk="$1"
    [ -f "$ndk/build/cmake/android.toolchain.cmake" ] && [ -f "$ndk/source.properties" ] || return 1
    LC_ALL=C awk -F= -v expected="$DN2CPP_ANDROID_NDK_VERSION" '
        $1 ~ /^[[:space:]]*Pkg[.]Revision[[:space:]]*$/ {
            count++
            gsub(/^[[:space:]]+|[[:space:]]+$/, "", $2)
            valid = (NF == 2 && $2 == expected)
        }
        END { exit !(count == 1 && valid) }
    ' "$ndk/source.properties"
}
