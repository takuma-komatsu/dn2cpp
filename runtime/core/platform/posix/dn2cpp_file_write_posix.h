#pragma once

#include <cstdio>
#include <fcntl.h>

// Return the first write error. The caller owns the stream and checks close.
int dn2cpp_file_write_bytes(std::FILE* fp, const void* data, std::size_t count);

#ifdef F_SETNOSIGPIPE
// Console.OpenStandard* also protects the original descriptor used by stdio.
int dn2cpp_console_set_no_sigpipe(int stream, int fd);
#endif
