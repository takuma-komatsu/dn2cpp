#include "dn2cpp_core.h"
#include <cstdio>
#include <fcntl.h>
#include <unistd.h>
#ifdef F_SETNOSIGPIPE
#include "platform/posix/dn2cpp_file_write_posix.h"
#include <cerrno>
#include <thread>
#endif

const void* const dn2cpp_metadata_blocks[] = { nullptr };
const Dn2CppMetadataImage dn2cpp_metadata_image{};
const std::size_t dn2cpp_metadata_block_count = 0;
// This native probe supplies the empty generated-image tables required by the runtime.
const Dn2CppTypeRegEntry dn2cpp_type_registry[] = { {} };
const Dn2CppTypeRegistryInfo dn2cpp_type_registry_info = {};
const Dn2CppTypeBind dn2cpp_type_binds[] = { {} };
const int32_t dn2cpp_type_bind_count = 0;
const Dn2CppAssemblyRegEntry dn2cpp_assembly_registry[] = { {} };
const int32_t dn2cpp_assembly_registry_count = 0;
const Dn2CppDelegateReflEntry dn2cpp_delegate_refl_registry[] = { {} };
const int32_t dn2cpp_delegate_refl_registry_count = 0;
const Dn2CppGvmRowDispatch dn2cpp_gvm_row_dispatch[] = { {} };
const int32_t dn2cpp_gvm_row_dispatch_count = 0;
const Dn2CppVirtualMethodTarget* const dn2cpp_virtual_method_targets[] = { nullptr };
const int32_t dn2cpp_virtual_method_target_count = 0;
const Dn2CppItfImplSlots dn2cpp_itf_impl_slots[] = { {} };
const int32_t dn2cpp_itf_impl_slot_count = 0;
const Dn2CppRenamedSlotBody dn2cpp_renamed_slot_bodies[] = { {} };
const int32_t dn2cpp_renamed_slot_body_count = 0;
const Dn2CppBclMessage dn2cpp_bcl_messages[] = { { nullptr, nullptr } };
const int32_t dn2cpp_bcl_message_count = 0;
const int32_t dn2cpp_exception_get_message_slot = -1;
bool dn2cpp_argument_exception_store(Dn2CppObject*, Dn2CppString*, Dn2CppObject*) { return false; }
bool dn2cpp_object_disposed_exception_store(Dn2CppObject*, Dn2CppString*) { return false; }
const Dn2CppRuntimeTemplate* const dn2cpp_runtime_templates = nullptr;
const int32_t dn2cpp_runtime_template_count = 0;

#ifdef F_SETNOSIGPIPE
static bool console_keeps_pipe_protection()
{
    int ends[2];
    int saved = dup(STDERR_FILENO);
    if (saved < 0 || pipe(ends) < 0 || dup2(ends[1], STDERR_FILENO) < 0)
        return false;
    close(ends[1]);

    int handle = -1;
    std::thread reader([&] {
        char first;
        ssize_t count;
        do { count = read(ends[0], &first, 1); } while (count < 0 && errno == EINTR);
        if (count == 1)
            handle = static_cast<int>(dn2cpp_console_stream_open(STDERR_FILENO));
        close(ends[0]);
    });
    // The write cannot finish before the console wrapper claims the same pipe.
    static char payload[128 * 1024];
    int error = dn2cpp_file_write_bytes(stderr, payload, sizeof(payload));
    int restored = dup2(saved, STDERR_FILENO);
    close(saved);
    reader.join();
    bool protected_pipe = handle >= 0 && fcntl(handle, F_GETNOSIGPIPE) > 0;
    if (handle >= 0) close(handle);
    return error == EPIPE && restored >= 0 && protected_pipe;
}
#endif

int main()
{
    for (int stream = 0; stream < 3; stream++)
    {
        int handle = static_cast<int>(dn2cpp_console_stream_open(stream));
        int flags = fcntl(handle, F_GETFD);
        if (handle == stream || flags < 0 || (flags & FD_CLOEXEC) == 0)
        {
            std::fputs("console handles must be independent and close on exec\n", stderr);
            return 1;
        }
        close(handle);
        if (fcntl(stream, F_GETFD) < 0)
        {
            std::fputs("disposing a wrapper must preserve the standard handle\n", stderr);
            return 1;
        }
    }
#ifdef F_SETNOSIGPIPE
    if (!console_keeps_pipe_protection())
    {
        std::fputs("file writes must preserve console pipe protection\n", stderr);
        return 1;
    }
#endif
    std::puts("standard handle lifetime end");
    dn2cpp_main_exit(0);
    return 0;
}
