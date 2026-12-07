#pragma once

// A single-threaded host can consume changes to its persistent mount once per frame.
// The path is an absolute, canonical mount point.
extern "C" void dn2cpp_wasm_watch_directory(const char* path);
extern "C" bool dn2cpp_wasm_take_directory_changes();

// Whole-file stdio writes bypass the System.Native descriptor paths.
void dn2cpp_wasm_file_truncated(int fd);
