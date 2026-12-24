# Only a configured build can watch for additions and removals. The -P probe
# hashes the same files directly.
function(_dn2cpp_declang_glob out_var)
    set(_watch "")
    if(NOT CMAKE_SCRIPT_MODE_FILE)
        set(_watch CONFIGURE_DEPENDS)
    endif()
    file(GLOB_RECURSE _files ${_watch} LIST_DIRECTORIES FALSE ${ARGN})
    set(${out_var} "${_files}" PARENT_SCOPE)
endfunction()

function(_dn2cpp_declang_resources out_dir out_files compiler)
    execute_process(COMMAND "${compiler}" -print-resource-dir
        OUTPUT_VARIABLE _dir OUTPUT_STRIP_TRAILING_WHITESPACE RESULT_VARIABLE _status)
    string(REPLACE "\\" "/" _dir "${_dir}")
    if(NOT _status STREQUAL "0" OR NOT IS_DIRECTORY "${_dir}")
        message(FATAL_ERROR "DeClang cannot report a usable resource directory")
    endif()
    _dn2cpp_declang_glob(_files FOLLOW_SYMLINKS "${_dir}/*")
    set(${out_dir} "${_dir}" PARENT_SCOPE)
    set(${out_files} "${_files}" PARENT_SCOPE)
endfunction()

function(_dn2cpp_declang_ndk_inputs out_fixed out_files ndk root suffix)
    # The probe hashes these in declaration order before the sorted NDK files.
    set(${out_fixed}
        "${CMAKE_CURRENT_FUNCTION_LIST_DIR}/android-declang.toolchain.cmake"
        "${CMAKE_CURRENT_FUNCTION_LIST_DIR}/declang_android_link.cmake"
        "${ndk}/source.properties" PARENT_SCOPE)
    _dn2cpp_declang_glob(_files
        "${root}/lib/clang/*"
        "${root}/sysroot/usr/include/*"
        "${root}/sysroot/usr/lib/aarch64-linux-android/*"
        "${ndk}/build/cmake/*")
    foreach(tool clang clang++ ld.lld llvm-ar llvm-ranlib llvm-readelf llvm-strip)
        list(APPEND _files "${root}/bin/${tool}${suffix}")
    endforeach()
    set(${out_files} "${_files}" PARENT_SCOPE)
endfunction()
