#include "dn2cpp_core.h"
#include "dn2cpp_metadata_native.h"
#include "dn2cpp_metadata.cpp"
#include <array>
#include <cstdio>
#include <cstdlib>
#include <initializer_list>
#include <limits>
#include <string>
#include <utility>

namespace {
void require(bool condition, const char* invariant)
{
    if (!condition)
    {
        std::fprintf(stderr, "metadata codec: %s\n", invariant);
        std::exit(1);
    }
}

template<class Action> void require_rejected(Action action, const char* invariant)
{
    bool rejected = false;
    try { action(); }
    catch (Dn2CppException& ex)
    {
        rejected = ex.obj != nullptr && ex.obj->type == &dn2cpp_invalid_operation_exception_type;
        dn2cpp_exc_inflight_pop(ex.obj);
    }
    require(rejected, invariant);
}

struct Record
{
    alignas(2) std::array<uint8_t, 512> bytes{};
    std::size_t length = 0;
};

void append_unsigned(Record& record, uint64_t value)
{
    do
    {
        uint8_t byte = static_cast<uint8_t>(value & 127);
        value >>= 7;
        record.bytes[record.length++] = byte | (value != 0 ? 128 : 0);
    } while (value != 0);
}

Record record(uint64_t block, uint64_t presence,
    std::initializer_list<uint64_t> values, std::size_t padded_length = 0)
{
    Record payload;
    append_unsigned(payload, presence);
    for (uint64_t value : values)
        append_unsigned(payload, value);
    std::size_t total = padded_length;
    for (;;)
    {
        Record result;
        append_unsigned(result, block);
        append_unsigned(result, total);
        std::size_t required = (result.length + payload.length + 1) & ~std::size_t(1);
        if (total < required)
        {
            total = required;
            continue;
        }
        require(total <= result.bytes.size() && (total & 1) == 0, "record extent");
        std::memcpy(result.bytes.data() + result.length, payload.bytes.data(), payload.length);
        result.length = total;
        return result;
    }
}

const Dn2CppTypeInfo original_type{};
const Dn2CppTypeInfo substituted_type{};
constexpr char empty[] = "";
constexpr char unicode[] = "共有接尾辞_Ω_𐐀";
const void* const pointers[] = { &original_type, empty, unicode, &substituted_type };
const Record image_method = record(0, 0, {});
const Record image_ctor = record(0, 0, {});
const Record overrun_ctor = record(1, 0, {});
const Record last_slot_ctor = record(15, 0, {});
const Record next_group_method = record(16, 0, {});
const Record final_group_method = record(128, 0, {});
const Record wrong_block_method = record(18, 0, {});

const Dn2CppBindingSignature field_signature{ 6 };

Dn2CppObject* identity_getter(Dn2CppObject* object) { return object; }

DN2CPP_NATIVE_FIELDS(local_fields,
    { unicode, &original_type, &original_type, DN2CPP_FLDA_PUBLIC, identity_getter,
        nullptr, nullptr, 0, 0x6, INT32_MAX, INT64_MIN, identity_getter, &field_signature },
    { empty, &original_type, nullptr, 0, nullptr, nullptr, nullptr, 0, 0x6 });
DN2CPP_NATIVE_METADATA_STORAGE(local_fields);
constexpr auto packed_local_fields = Dn2CppMetadataTable<Dn2CppFieldInfo>::from_static(local_fields_storage.records.data());
DN2CPP_NATIVE_TYPE_REFLECTION(local_type, packed_local_fields, 2);
static constexpr Dn2CppMethodInfo event_methods_rows[] = { {} };
alignas(2) constexpr uint8_t event_method_record[] = { 0, 4, 0, 0 };
constexpr auto packed_event_method = Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_static(event_method_record);
static constexpr Dn2CppMetadataHandle<Dn2CppMethodInfo> event_others[] = { packed_event_method, &event_methods_rows[0] };
static constexpr Dn2CppEventInfo event_rows[] = {
    { unicode, &original_type, &substituted_type, packed_event_method, &event_methods_rows[0],
        packed_event_method, event_others, 2, DN2CPP_MTHA_PUBLIC, 0x200, nullptr, 0, 0x14000001, &field_signature },
};
DN2CPP_NATIVE_METADATA_STORAGE(event);
constexpr auto packed_event = Dn2CppMetadataHandle<Dn2CppEventInfo>::from_static(event_storage.records.data());
const Dn2CppMethodInfo initializer_row{};
const Dn2CppGenericTypeMetadata generic_type_metadata{};
DN2CPP_NATIVE_TYPE_REFLECTION(initializer_type,
    nullptr, 0, nullptr, 0, nullptr, 0, nullptr, 0, nullptr, 0, nullptr, 0,
    nullptr, 0, nullptr, 0, 0, nullptr, 0, nullptr, nullptr, nullptr, &initializer_row, &generic_type_metadata, Dn2CppMetadataTable<Dn2CppEventInfo>::from_static(event_storage.records.data()), 1);
DN2CPP_NATIVE_METADATA_STORAGE(initializer_type);
constexpr auto packed_initializer_type = Dn2CppMetadataHandle<Dn2CppTypeReflection>::from_static(initializer_type_storage.records.data());
DN2CPP_NATIVE_METADATA_STORAGE(local_type);
constexpr auto packed_local_type = Dn2CppMetadataHandle<Dn2CppTypeReflection>::from_static(local_type_storage.records.data());
constexpr int32_t packed_activation_bits = static_cast<int32_t>(0x80000000u
    | DN2CPP_TA_UNALLOCATED | DN2CPP_TA_OMITTED_PUBLIC_DEFAULT_CTOR
    | DN2CPP_TA_DECLARED_PUBLIC_CCTOR | DN2CPP_TA_DECLARED_NONPUBLIC_CCTOR
    | DN2CPP_TA_PUB_CCTOR_BEFORE_PUB_CTOR | DN2CPP_TA_PUB_CCTOR_BEFORE_NONPUB_CTOR
    | DN2CPP_TA_NONPUB_CCTOR_BEFORE_PUB_CTOR | DN2CPP_TA_NONPUB_CCTOR_BEFORE_NONPUB_CTOR
    | DN2CPP_TA_BODILESS_PUBLIC_DEFAULT_CTOR | DN2CPP_TA_BODILESS_NONPUBLIC_DEFAULT_CTOR
    | DN2CPP_TA_MULTIPLE_PUBLIC_DEFAULT_CTOR | DN2CPP_TA_MULTIPLE_NONPUBLIC_DEFAULT_CTOR
    | DN2CPP_TA_MULTIPLE_PUBLIC_CCTOR | DN2CPP_TA_MULTIPLE_NONPUBLIC_CCTOR
    | DN2CPP_TA_MODIFIED_PUBLIC_ZERO_ARG_CTOR | DN2CPP_TA_MODIFIED_NONPUBLIC_ZERO_ARG_CTOR
    | DN2CPP_TA_FIRST_PUB_CTOR_VARARG | DN2CPP_TA_FIRST_NONPUB_CTOR_VARARG
    | DN2CPP_TA_NONPUB_CTOR_BEFORE_PUB_CTOR | DN2CPP_TA_INVALID_CCTOR);
DN2CPP_NATIVE_TYPE_REFLECTION(activation_type,
    nullptr, 0, nullptr, 0, nullptr, 0, nullptr, 0, nullptr, 0, nullptr, 0,
    nullptr, 0, nullptr, 0, 0, nullptr, 0, nullptr, nullptr, nullptr, nullptr, nullptr, nullptr, 0,
    packed_activation_bits);
DN2CPP_NATIVE_METADATA_STORAGE(activation_type);
constexpr auto packed_activation_type = Dn2CppMetadataHandle<Dn2CppTypeReflection>::from_static(activation_type_storage.records.data());

const Dn2CppTypeInfo invocation_owner_def{ "InvokeDiagnostics.Owner`1" };
const Dn2CppTypeInfo* const invocation_owner_args[] = { &dn2cpp_int32_type };
const Dn2CppTypeInfo* const invocation_method_args[] = { &dn2cpp_int64_type };
const Dn2CppTypeInfo invocation_owner = [] {
    Dn2CppTypeInfo type{ "Internal_Mangled_Owner_Int32", &dn2cpp_object_type };
    type.genericDef = &invocation_owner_def;
    type.genericArgCount = 1;
    type.genericArgs = invocation_owner_args;
    return type;
}();

Dn2CppObject* invocation_target()
{
    return reinterpret_cast<Dn2CppObject*>(dn2cpp_string_from_utf8("available", 9));
}

Dn2CppObject* invocation_thunk(void* fn, Dn2CppObject*, Dn2CppObject**, const Dn2CppTypeInfo*)
{
    return reinterpret_cast<Dn2CppObject* (*)()>(fn)();
}

const void* const invocation_pointers[] = { "Diagnostic", &invocation_owner, &dn2cpp_string_type,
    reinterpret_cast<const void*>(&invocation_target), reinterpret_cast<const void*>(&invocation_thunk),
    invocation_method_args };

struct InvocationFault
{
    Dn2CppString* message = nullptr;
    bool described = false;
};

constexpr int32_t invocation_attrs = DN2CPP_MTHA_STATIC | DN2CPP_MTHA_PUBLIC | DN2CPP_MTHA_GENERIC;

Dn2CppMethodInfo invocation_row(int kind)
{
    Dn2CppMethodInfo row{};
    row.name = "Diagnostic";
    row.declaringType = &invocation_owner;
    row.returnType = &dn2cpp_string_type;
    row.attrs = invocation_attrs;
    row.vtableSlot = -1;
    row.fnPtr = kind == 1 ? nullptr : reinterpret_cast<void*>(&invocation_target);
    row.invoker = kind == 0 ? nullptr : reinterpret_cast<void*>(&invocation_thunk);
    row.ilAttrs = 0x16;
    row.genericParamCount = 1;
    row.genericArgs = invocation_method_args;
    return row;
}

template<class Action> InvocationFault invocation_fault(Action action)
{
    try { action(); }
    catch (Dn2CppException& ex)
    {
        Dn2CppString* message = dn2cpp_exception_message(ex.obj);
        auto contains = [message](const char* text) {
            return dn2cpp_str_contains_cmp(message,
                dn2cpp_string_from_utf8(text, static_cast<int32_t>(std::strlen(text))), 4) != 0;
        };
        bool described = ex.obj->type == &dn2cpp_platform_not_supported_exception_type
            && dn2cpp_exception_hresult(ex.obj) == static_cast<int32_t>(0x80131539u)
            && reinterpret_cast<Dn2CppExceptionObject*>(ex.obj)->inner == nullptr
            && dn2cpp_str_contains_cmp(message, dn2cpp_type_tostring(&invocation_owner), 4) != 0
            && contains("Diagnostic") && contains("Int64")
            && contains("reflection found this member but its body was not retained")
            && contains("<type fullname=\"InvokeDiagnostics.Owner`1\"><method name=\"Diagnostic\" />");
        if (!described)
            std::fprintf(stderr, "metadata invocation refusal: %s/%08X, complete diagnosis=%d\n",
                ex.obj->type->name, static_cast<uint32_t>(dn2cpp_exception_hresult(ex.obj)), described);
        dn2cpp_exc_inflight_pop(ex.obj);
        return { message, described };
    }
    return {};
}

const Dn2CppTypeInfo template_owner_def{ "InvokeDiagnostics.Template`1" };
const Dn2CppTypeInfo template_owner = [] {
    Dn2CppTypeInfo type{ "Internal_Mangled_Template_Int32", &dn2cpp_object_type };
    type.flags = DN2CPP_TF_RUNTIME_TEMPLATE;
    type.genericDef = &template_owner_def;
    type.genericArgCount = 1;
    type.genericArgs = invocation_owner_args;
    return type;
}();

// A bodiless template row returning a two-level pointer: its pointer depth bits share
// no bit with the preserve rule's marker.
constexpr int32_t template_row_attrs = DN2CPP_MTHA_STATIC | DN2CPP_MTHA_PUBLIC
    | DN2CPP_MTHA_RETURN_POINTER | (1 << DN2CPP_MTHA_RETURN_POINTER_DEPTH_SHIFT);

Dn2CppMethodInfo template_row(int32_t preservable)
{
    Dn2CppMethodInfo row{};
    row.name = "<Pointer>b__0";
    row.declaringType = &template_owner;
    row.returnType = &dn2cpp_intptr_type;
    row.attrs = template_row_attrs;
    row.vtableSlot = -1;
    row.ilAttrs = 0x16;
    row.preservable = preservable;
    return row;
}

// Whether invoking `row` refuses with a PlatformNotSupportedException whose message
// contains every one of `parts`.
bool template_refusal_names(const Dn2CppMethodInfo& row, std::initializer_list<const char*> parts)
{
    Dn2CppMethodRef method{};
    method.type = &dn2cpp_methodinfo_type;
    method.method = &row;
    method.reflectedType = &template_owner;
    try { (void)dn2cpp_methodref_invoke(&method, nullptr, nullptr); }
    catch (Dn2CppException& ex)
    {
        bool named = ex.obj->type == &dn2cpp_platform_not_supported_exception_type;
        Dn2CppString* message = dn2cpp_exception_message(ex.obj);
        for (const char* part : parts)
            named &= dn2cpp_str_contains_cmp(message,
                dn2cpp_string_from_utf8(part, static_cast<int32_t>(std::strlen(part))), 4) != 0;
        dn2cpp_exc_inflight_pop(ex.obj);
        return named;
    }
    return false;
}

void check_template_refusal_rows()
{
    constexpr int32_t binding_flags = DN2CPP_CTOR_PARAM_ARRAY | DN2CPP_CTOR_VARARGS;
    auto packed = record(0, (1ULL << 5) | (1ULL << 18) | (1ULL << 19)
        | (1ULL << 20) | (1ULL << 21) | (1ULL << 33) | (1ULL << 34) | (1ULL << 35),
        { uint64_t(template_row_attrs) * 2, 14, 2, 1, 18, 1, 4, uint64_t(binding_flags) * 2 });
    auto decoded = *Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_static(packed.bytes.data());
    require(decoded.attrs == template_row_attrs && decoded.preservable == 1
        && decoded.returnRequiredCustomModifierCount == 7
        && decoded.returnOptionalCustomModifiers == pointers[0]
        && decoded.returnOptionalCustomModifierCount == 9
        && decoded.returnCustomAttrs.identity() == pointers[0] && decoded.returnCustomAttrCount == 2
        && decoded.constructorBinding == binding_flags,
        "a packed method row keeps its preserve marker, modifiers, return attributes and constructor binding flags");
    static const Dn2CppMethodInfo closed = template_row(0);
    static const Dn2CppMethodInfo preservable = template_row(1);
    Dn2CppMethodRef display_only{};
    display_only.type = &dn2cpp_methodinfo_type;
    display_only.method = &closed;
    display_only.reflectedType = &template_owner;
    require(dn2cpp_string_equals(dn2cpp_reflection_handle_tostring(reinterpret_cast<Dn2CppObject*>(&display_only)),
        dn2cpp_string_from_utf8("<Pointer>b__0", 13)) != 0,
        "ToString uses the retained name when a template's signature cannot be displayed");

    const Dn2CppBindingSignature missing_relation{5, nullptr, 7};
    const Dn2CppBindingSignature type_argument{5, nullptr, 0};
    const Dn2CppGenericTypeMetadata generic{nullptr, 0, &missing_relation, nullptr, 0, false};
    Dn2CppTypeReflection reflection{};
    reflection.genericMetadata = &generic;
    Dn2CppTypeInfo known_owner{"InvokeDiagnostics.Declaring`1"};
    known_owner.flags = DN2CPP_TF_GENERICDEF;
    Dn2CppTypeInfo reflected{"InvokeDiagnostics.Reflected`1"};
    reflected.flags = DN2CPP_TF_GENERICDEF;
    reflected.reflectionData = &reflection;
    auto inherited = closed;
    inherited.declaringType = &known_owner;
    inherited.returnReflectionSignature = &type_argument;
    display_only.method = &inherited;
    display_only.reflectedType = &reflected;
    require(dn2cpp_string_equals(dn2cpp_reflection_handle_tostring(reinterpret_cast<Dn2CppObject*>(&display_only)),
        dn2cpp_string_from_utf8("<Pointer>b__0", 13)) != 0,
        "ToString does not resolve an unavailable generic base to format an inherited signature");
    require(template_refusal_names(closed, { "this closed generic instantiation has no compiled code; "
            "fix: name the closed generic instantiation statically" }),
        "a template row's pointer depth does not read as a preserve rule");
    require(template_refusal_names(preservable, { "::<Pointer>b__0 in ",
            "reflection found this member but its body was not retained; "
            "fix: [Preserve] on the target, or link.xml <assembly fullname=\"",
            "\"><type fullname=\"InvokeDiagnostics.Template`1\">"
            "<method name=\"&lt;Pointer&gt;b__0\" /></type></assembly>" }),
        "a preservable template row's refusal names its member rule as well-formed link.xml");
}

// Exact metadata-only signatures participate in binding before a missing body
// refuses; an invokable object overload must not hide a more specific string row.
int32_t overloaded_constructed = 0;

void overloaded_ctor(Dn2CppObject*, Dn2CppObject*) { overloaded_constructed++; }

Dn2CppObject* overloaded_ctor_thunk(void* fn, Dn2CppObject* self, Dn2CppObject** args, const Dn2CppTypeInfo*)
{
    reinterpret_cast<void (*)(Dn2CppObject*, Dn2CppObject*)>(fn)(self, args[0]);
    return nullptr;
}

extern const Dn2CppTypeInfo overloaded_type;
const Dn2CppParamInfo overloaded_params[] = { [] {
    Dn2CppParamInfo param{};
    param.paramType = &dn2cpp_object_type;
    param.name = "value";
    return param;
}() };
const Dn2CppParamInfo string_params[] = { [] {
    Dn2CppParamInfo param = overloaded_params[0];
    param.paramType = &dn2cpp_string_type;
    return param;
}() };
const Dn2CppMethodInfo overloaded_ctors[] = { [] {
    Dn2CppMethodInfo row{};
    row.name = ".ctor";
    row.declaringType = &overloaded_type;
    row.returnType = &dn2cpp_void_type;
    row.parameters = overloaded_params;
    row.paramCount = 1;
    row.attrs = DN2CPP_MTHA_PUBLIC;
    row.vtableSlot = -1;
    row.fnPtr = reinterpret_cast<void*>(&overloaded_ctor);
    row.invoker = reinterpret_cast<void*>(&overloaded_ctor_thunk);
    row.ilAttrs = 0x1886;
    return row;
}(), [] {
    Dn2CppMethodInfo row = overloaded_ctors[0];
    row.parameters = string_params;
    row.fnPtr = nullptr;
    row.invoker = nullptr;
    return row;
}() };
const Dn2CppTypeReflection overloaded_reflection = [] {
    Dn2CppTypeReflection reflection{};
    reflection.ctors = overloaded_ctors;
    reflection.ctorCount = 2;
    reflection.assemblyName = "BinderFixture";
    return reflection;
}();
const Dn2CppTypeInfo overloaded_type = [] {
    Dn2CppTypeInfo type{ "BinderFixture.Overloaded", &dn2cpp_object_type };
    type.instanceSize = static_cast<int32_t>(sizeof(Dn2CppObject));
    type.reflectionData = &overloaded_reflection;
    return type;
}();

// Visibility excludes the bodiless string overload from public-only binding;
// omitted parameterless constructors need no argument-signature row.
extern const Dn2CppTypeInfo split_type;
const Dn2CppMethodInfo split_ctors[] = { [] {
    Dn2CppMethodInfo row = overloaded_ctors[0];
    row.declaringType = &split_type;
    return row;
}(), [] {
    Dn2CppMethodInfo row = overloaded_ctors[1];
    row.declaringType = &split_type;
    row.attrs = DN2CPP_MTHA_PRIVATE;
    row.ilAttrs = 0x1881;
    return row;
}() };
const Dn2CppTypeReflection split_reflection = [] {
    Dn2CppTypeReflection reflection{};
    reflection.ctors = split_ctors;
    reflection.ctorCount = 2;
    reflection.activation = DN2CPP_TA_OMITTED_PUBLIC_DEFAULT_CTOR;
    reflection.assemblyName = "BinderFixture";
    return reflection;
}();
const Dn2CppTypeInfo split_type = [] {
    Dn2CppTypeInfo type{ "BinderFixture.Split", &dn2cpp_object_type };
    type.instanceSize = static_cast<int32_t>(sizeof(Dn2CppObject));
    type.reflectionData = &split_reflection;
    return type;
}();

const Dn2CppTypeReflection private_default_reflection = [] {
    Dn2CppTypeReflection reflection{};
    reflection.activation = DN2CPP_TA_OMITTED_NONPUBLIC_DEFAULT_CTOR;
    reflection.assemblyName = "BinderFixture";
    return reflection;
}();
const Dn2CppTypeInfo private_default_type = [] {
    Dn2CppTypeInfo type{ "BinderFixture.PrivateDefault", &dn2cpp_object_type };
    type.instanceSize = static_cast<int32_t>(sizeof(Dn2CppObject));
    type.reflectionData = &private_default_reflection;
    return type;
}();

Dn2CppTypeReflection constructor_metadata(int32_t activation,
    const Dn2CppMethodInfo* constructors = nullptr, int32_t count = 0)
{
    Dn2CppTypeReflection reflection{};
    reflection.activation = activation;
    reflection.ctors = constructors;
    reflection.ctorCount = count;
    reflection.assemblyName = "BinderFixture";
    return reflection;
}

Dn2CppTypeInfo constructor_owner(const char* name, const Dn2CppTypeReflection& reflection)
{
    Dn2CppTypeInfo type{ name, &dn2cpp_object_type };
    type.instanceSize = static_cast<int32_t>(sizeof(Dn2CppObject));
    type.reflectionData = &reflection;
    return type;
}

Dn2CppMethodInfo public_default_ctor_row(const Dn2CppTypeInfo& owner)
{
    Dn2CppMethodInfo row{};
    row.name = ".ctor";
    row.declaringType = &owner;
    row.returnType = &dn2cpp_void_type;
    row.attrs = DN2CPP_MTHA_PUBLIC;
    row.ilAttrs = 0x1886;
    row.vtableSlot = -1;
    return row;
}

const Dn2CppTypeReflection cctor_omitted_reflection = constructor_metadata(
    DN2CPP_TA_OMITTED_PUBLIC_DEFAULT_CTOR | DN2CPP_TA_DECLARED_NONPUBLIC_CCTOR);
const Dn2CppTypeInfo cctor_omitted_type = constructor_owner(
    "BinderFixture.CctorOmitted", cctor_omitted_reflection);

const Dn2CppTypeReflection public_cctor_omitted_reflection = constructor_metadata(
    DN2CPP_TA_OMITTED_PUBLIC_DEFAULT_CTOR | DN2CPP_TA_DECLARED_PUBLIC_CCTOR);
const Dn2CppTypeInfo public_cctor_omitted_type = constructor_owner(
    "BinderFixture.PublicCctorOmitted", public_cctor_omitted_reflection);

extern const Dn2CppTypeInfo cctor_bodiless_row_type;
const Dn2CppMethodInfo cctor_bodiless_row_ctors[] = { public_default_ctor_row(cctor_bodiless_row_type) };
const Dn2CppTypeReflection cctor_bodiless_row_reflection = constructor_metadata(
    DN2CPP_TA_DECLARED_NONPUBLIC_CCTOR, cctor_bodiless_row_ctors, 1);
const Dn2CppTypeInfo cctor_bodiless_row_type = constructor_owner(
    "BinderFixture.CctorBodilessRow", cctor_bodiless_row_reflection);

const Dn2CppTypeInfo private_default_struct_type = [] {
    Dn2CppTypeInfo type{ "BinderFixture.PrivateDefaultStruct", nullptr };
    type.instanceSize = static_cast<int32_t>(sizeof(int32_t));
    type.flags = DN2CPP_TF_VALUETYPE | DN2CPP_TF_SEALED;
    type.reflectionData = &private_default_reflection;
    return type;
}();

const Dn2CppTypeReflection cctor_first_omitted_reflection = constructor_metadata(
    DN2CPP_TA_OMITTED_PUBLIC_DEFAULT_CTOR
        | DN2CPP_TA_DECLARED_NONPUBLIC_CCTOR | DN2CPP_TA_NONPUB_CCTOR_BEFORE_PUB_CTOR);
const Dn2CppTypeInfo cctor_first_omitted_type = constructor_owner(
    "BinderFixture.CctorFirstOmitted", cctor_first_omitted_reflection);

extern const Dn2CppTypeInfo fake_cctor_type;
const Dn2CppMethodInfo fake_cctor_row = [] {
    Dn2CppMethodInfo row{};
    row.name = ".cctor";
    row.declaringType = &fake_cctor_type;
    row.returnType = &dn2cpp_void_type;
    row.attrs = DN2CPP_MTHA_STATIC | DN2CPP_MTHA_PRIVATE;
    row.vtableSlot = -1;
    row.ilAttrs = 0x0896; // SpecialName without RTSpecialName (0x1000)
    return row;
}();
const Dn2CppTypeReflection fake_cctor_reflection = [] {
    auto reflection = constructor_metadata(DN2CPP_TA_OMITTED_PUBLIC_DEFAULT_CTOR);
    reflection.initializer = &fake_cctor_row;
    return reflection;
}();
const Dn2CppTypeInfo fake_cctor_type = constructor_owner(
    "BinderFixture.FakeCctor", fake_cctor_reflection);

extern const Dn2CppTypeInfo fake_ctor_type;
const Dn2CppMethodInfo fake_ctor_rows[] = { [] {
    Dn2CppMethodInfo row = public_default_ctor_row(fake_ctor_type);
    row.ilAttrs = 0x0886; // SpecialName without RTSpecialName (0x1000)
    return row;
}() };
const Dn2CppTypeReflection fake_ctor_reflection = [] {
    auto reflection = constructor_metadata(0, fake_ctor_rows, 1);
    reflection.methods = fake_ctor_rows;
    reflection.methodCount = 1;
    return reflection;
}();
const Dn2CppTypeInfo fake_ctor_type = constructor_owner(
    "BinderFixture.FakeCtor", fake_ctor_reflection);

const Dn2CppTypeReflection bodiless_default_reflection = constructor_metadata(
    DN2CPP_TA_BODILESS_PUBLIC_DEFAULT_CTOR);
const Dn2CppTypeInfo bodiless_default_type = constructor_owner(
    "BinderFixture.BodilessDefault", bodiless_default_reflection);

const Dn2CppTypeReflection multiple_default_reflection = constructor_metadata(
    DN2CPP_TA_OMITTED_PUBLIC_DEFAULT_CTOR | DN2CPP_TA_MULTIPLE_PUBLIC_DEFAULT_CTOR);
const Dn2CppTypeInfo multiple_default_type = constructor_owner(
    "BinderFixture.MultipleDefault", multiple_default_reflection);

// Binding counts a return-modified constructor, then the default factory invokes the bare one.
int32_t private_default_called = 0;
int32_t modopt_default_called = 0;
void private_default_ctor(Dn2CppObject*) { private_default_called++; }
void modopt_default_ctor(Dn2CppObject*) { modopt_default_called++; }
Dn2CppObject* default_ctor_thunk(void* fn, Dn2CppObject* self, Dn2CppObject**, const Dn2CppTypeInfo*)
{
    reinterpret_cast<void (*)(Dn2CppObject*)>(fn)(self);
    return nullptr;
}
const Dn2CppTypeInfo* const modopt_return_modifiers[] = { &dn2cpp_object_type };
extern const Dn2CppTypeInfo modopt_pub_first_type;
const Dn2CppMethodInfo modopt_pub_first_ctors[] = { [] {
    Dn2CppMethodInfo row = public_default_ctor_row(modopt_pub_first_type);
    row.fnPtr = reinterpret_cast<void*>(&modopt_default_ctor);
    row.invoker = reinterpret_cast<void*>(&default_ctor_thunk);
    row.returnOptionalCustomModifiers = modopt_return_modifiers;
    row.returnOptionalCustomModifierCount = 1;
    row.returnCustomModifiersKnown = 1;
    return row;
}(), [] {
    Dn2CppMethodInfo row = public_default_ctor_row(modopt_pub_first_type);
    row.attrs = DN2CPP_MTHA_PRIVATE;
    row.fnPtr = reinterpret_cast<void*>(&private_default_ctor);
    row.invoker = reinterpret_cast<void*>(&default_ctor_thunk);
    row.ilAttrs = 0x1881;
    row.returnCustomModifiersKnown = 1;
    return row;
}() };
const Dn2CppTypeReflection modopt_pub_first_reflection = constructor_metadata(
    DN2CPP_TA_DECLARED_NONPUBLIC_CCTOR, modopt_pub_first_ctors, 2);
const Dn2CppTypeInfo modopt_pub_first_type = constructor_owner(
    "BinderFixture.ModOptPubFirst", modopt_pub_first_reflection);

extern const Dn2CppTypeInfo only_modopt_row_type;
const Dn2CppMethodInfo only_modopt_row_ctors[] = { [] {
    Dn2CppMethodInfo row = modopt_pub_first_ctors[0];
    row.declaringType = &only_modopt_row_type;
    return row;
}() };
const Dn2CppTypeReflection only_modopt_row_reflection = constructor_metadata(
    0, only_modopt_row_ctors, 1);
const Dn2CppTypeInfo only_modopt_row_type = constructor_owner(
    "BinderFixture.OnlyModOptRow", only_modopt_row_reflection);

const Dn2CppTypeReflection only_modopt_bit_reflection = constructor_metadata(
    DN2CPP_TA_MODIFIED_PUBLIC_ZERO_ARG_CTOR);
const Dn2CppTypeInfo only_modopt_bit_type = constructor_owner(
    "BinderFixture.OnlyModOptBit", only_modopt_bit_reflection);

// Vararg constructors take part in binding but cannot serve as default constructors.
int32_t vararg_ctor_called = 0;
int32_t vararg_bare_called = 0;
void vararg_default_ctor(Dn2CppObject*) { vararg_ctor_called++; }
void vararg_bare_ctor(Dn2CppObject*) { vararg_bare_called++; }
extern const Dn2CppTypeInfo vararg_pub_first_type;
const Dn2CppMethodInfo vararg_pub_first_ctors[] = { [] {
    Dn2CppMethodInfo row = public_default_ctor_row(vararg_pub_first_type);
    row.attrs = DN2CPP_MTHA_PUBLIC | DN2CPP_MTHA_NONBARE_CTOR;
    row.constructorBinding = DN2CPP_CTOR_VARARGS;
    row.fnPtr = reinterpret_cast<void*>(&vararg_default_ctor);
    row.invoker = reinterpret_cast<void*>(&default_ctor_thunk);
    return row;
}(), [] {
    Dn2CppMethodInfo row = public_default_ctor_row(vararg_pub_first_type);
    row.attrs = DN2CPP_MTHA_PRIVATE;
    row.fnPtr = reinterpret_cast<void*>(&vararg_bare_ctor);
    row.invoker = reinterpret_cast<void*>(&default_ctor_thunk);
    row.ilAttrs = 0x1881;
    return row;
}() };
const Dn2CppTypeReflection vararg_pub_first_reflection = constructor_metadata(
    DN2CPP_TA_FIRST_PUB_CTOR_VARARG, vararg_pub_first_ctors, 2);
const Dn2CppTypeInfo vararg_pub_first_type = constructor_owner(
    "BinderFixture.VarargPubFirst", vararg_pub_first_reflection);

extern const Dn2CppTypeInfo vararg_only_struct_type;
const Dn2CppMethodInfo vararg_only_struct_ctors[] = { [] {
    Dn2CppMethodInfo row = vararg_pub_first_ctors[0];
    row.declaringType = &vararg_only_struct_type;
    return row;
}() };
const Dn2CppTypeReflection vararg_only_struct_reflection = constructor_metadata(
    0, vararg_only_struct_ctors, 1);
const Dn2CppTypeInfo vararg_only_struct_type = [] {
    Dn2CppTypeInfo type{ "BinderFixture.VarargOnlyStruct", nullptr };
    type.instanceSize = static_cast<int32_t>(sizeof(int32_t));
    type.flags = DN2CPP_TF_VALUETYPE | DN2CPP_TF_SEALED;
    type.reflectionData = &vararg_only_struct_reflection;
    return type;
}();
const Dn2CppTypeInfo vararg_only_struct_array_type = [] {
    Dn2CppTypeInfo type{ "BinderFixture.VarargOnlyStruct[]", &dn2cpp_array_n_type };
    type.elementType = &vararg_only_struct_type;
    type.flags = DN2CPP_TF_ARRAY;
    type.arrayRank = 1;
    return type;
}();

// Per-visibility order: private .ctor(), public .cctor(), public .ctor().
const Dn2CppTypeReflection mixed_order_reflection = constructor_metadata(
    DN2CPP_TA_OMITTED_NONPUBLIC_DEFAULT_CTOR
        | DN2CPP_TA_DECLARED_PUBLIC_CCTOR | DN2CPP_TA_OMITTED_PUBLIC_DEFAULT_CTOR
        | DN2CPP_TA_PUB_CCTOR_BEFORE_PUB_CTOR);
const Dn2CppTypeInfo mixed_order_type = constructor_owner(
    "BinderFixture.MixedOrder", mixed_order_reflection);

// An emitted zero-RVA .ctor() row carries DN2CPP_METHOD_NO_IL_BODY.
extern const Dn2CppTypeInfo bodiless_row_type;
const Dn2CppMethodInfo bodiless_row_ctors[] = { [] {
    Dn2CppMethodInfo row = public_default_ctor_row(bodiless_row_type);
    row.preservable = DN2CPP_METHOD_NO_IL_BODY;
    return row;
}() };
const Dn2CppTypeReflection bodiless_row_reflection = constructor_metadata(
    0, bodiless_row_ctors, 1);
const Dn2CppTypeInfo bodiless_row_type = constructor_owner(
    "BinderFixture.BodilessRow", bodiless_row_reflection);

bool activator_ambiguous_contains(const Dn2CppTypeInfo* type, int32_t flags, const char* fragment)
{
    try
    {
        (void)dn2cpp_activator_create_instance_args(
            dn2cpp_get_type_from_handle(type), nullptr, flags, nullptr, nullptr);
        return false;
    }
    catch (Dn2CppException& ex)
    {
        bool matched = ex.obj->type == &dn2cpp_ambiguous_match_exception_type;
        Dn2CppString* message = dn2cpp_exception_message(ex.obj);
        matched &= dn2cpp_str_contains_cmp(message,
            dn2cpp_string_from_utf8(fragment, static_cast<int32_t>(std::strlen(fragment))), 4) != 0;
        dn2cpp_exc_inflight_pop(ex.obj);
        return matched;
    }
}

template<class Action> const Dn2CppTypeInfo* constructor_fault(const Dn2CppTypeInfo* type,
    const char* signature, Action action)
{
    try
    {
        action();
        return nullptr;
    }
    catch (Dn2CppException& ex)
    {
        const Dn2CppTypeInfo* fault = ex.obj->type;
        if (fault == &dn2cpp_platform_not_supported_exception_type)
        {
            Dn2CppString* message = dn2cpp_exception_message(ex.obj);
            const std::string owner = type->name;
            const std::string expected = owner + "::" + signature + " in BinderFixture: "
                "reflection found this member but its body was not retained; fix: "
                "[Preserve] on the target, or link.xml <assembly fullname=\"BinderFixture\">"
                "<type fullname=\"" + owner + "\"><method name=\".ctor\" /></type></assembly>";
            bool named = dn2cpp_string_equals(message,
                dn2cpp_string_from_utf8(expected.data(), static_cast<int32_t>(expected.size()))) != 0;
            if (!named)
            {
                std::fprintf(stderr, "constructor refusal expected: %s\nconstructor refusal actual: ", expected.c_str());
                for (int32_t i = 0; message != nullptr && i < message->length; i++)
                    std::fputc(message->chars[i] <= 0x7f ? message->chars[i] : '?', stderr);
                std::fputc('\n', stderr);
            }
            require(named, "an unretained constructor's refusal names the constructor rule");
        }
        dn2cpp_exc_inflight_pop(ex.obj);
        return fault;
    }
}

const Dn2CppTypeInfo* activator_fault(const Dn2CppTypeInfo* type,
    Dn2CppArrayRef* args, int32_t flags, const char* signature = "Void .ctor(System.String)")
{
    return constructor_fault(type, signature, [&] {
        Dn2CppObject* made = dn2cpp_activator_create_instance_args(
            dn2cpp_get_type_from_handle(type), args, flags, nullptr, nullptr);
        require(made != nullptr && made->type == type, "a bound constructor builds its own type");
    });
}

bool activator_refused(const Dn2CppTypeInfo* type, Dn2CppObject* argument, int32_t flags)
{
    Dn2CppArrayRef* args = dn2cpp_newarr_ref(1);
    dn2cpp_gc_store_ref(&args->data[0], argument);
    const Dn2CppTypeInfo* fault = activator_fault(type, args, flags);
    require(fault == nullptr || fault == &dn2cpp_platform_not_supported_exception_type,
        "a compatible constructor either runs or refuses its unretained body");
    return fault != nullptr;
}

void check_constructor_binding()
{
    auto* exact = static_cast<Dn2CppObject*>(dn2cpp_alloc(sizeof(Dn2CppObject)));
    exact->type = &dn2cpp_object_type;
    Dn2CppObject* text = reinterpret_cast<Dn2CppObject*>(dn2cpp_string_from_utf8("s", 1));
    constexpr int32_t publicInstance = 0x14, createInstanceOnly = 0x200;
    require(!activator_refused(&overloaded_type, exact, publicInstance) && overloaded_constructed == 1,
        "an exact object argument selects its kept constructor beside a bodiless string row");
    require(!activator_refused(&overloaded_type, exact, createInstanceOnly) && overloaded_constructed == 2,
        "flags without a lookup bit bind public instance constructors");
    require(activator_refused(&overloaded_type, text, publicInstance)
        && activator_refused(&overloaded_type, nullptr, publicInstance)
        && overloaded_constructed == 2,
        "a more specific bodiless string constructor refuses before the kept object body runs");
    constexpr int32_t nonPublicInstance = 0x24, anyInstance = 0x34;
    require(!activator_refused(&split_type, text, publicInstance) && overloaded_constructed == 3,
        "a bodiless constructor of another visibility does not outrank a kept one");
    require(activator_refused(&split_type, text, anyInstance)
        && activator_refused(&split_type, text, nonPublicInstance)
        && activator_refused(&split_type, nullptr, nonPublicInstance) && overloaded_constructed == 3,
        "a compatible non-public string row refuses only when the lookup admits it");
    auto* invalid = dn2cpp_newarr_ref(1);
    dn2cpp_gc_store_ref(&invalid->data[0], exact);
    require(activator_fault(&split_type, invalid, nonPublicInstance) == &dn2cpp_missing_method_exception_type,
        "an incompatible argument does not select a bodiless constructor of the same arity");
    require(activator_fault(&overloaded_type, dn2cpp_newarr_ref(2), publicInstance)
            == &dn2cpp_missing_method_exception_type,
        "a wrong argument count does not select a bodiless constructor");
    Dn2CppMethodRef missing{};
    missing.type = &dn2cpp_runtimeconstructorinfo_type;
    missing.method = &overloaded_ctors[1];
    missing.reflectedType = &overloaded_type;
    require(constructor_fault(&overloaded_type, "Void .ctor(System.String)",
            [&] { (void)dn2cpp_ctorref_invoke(&missing, invalid); })
            == &dn2cpp_argument_exception_type,
        "direct constructor invocation checks an invalid argument before its missing body");
    require(constructor_fault(&overloaded_type, "Void .ctor(System.String)",
            [&] { (void)dn2cpp_ctorref_invoke(&missing, nullptr); })
            == &dn2cpp_target_parameter_count_exception_type,
        "direct constructor invocation checks its argument count before its missing body");
    require(activator_fault(&split_type, nullptr, publicInstance, "Void .ctor()")
            == &dn2cpp_platform_not_supported_exception_type
        && activator_fault(&split_type, nullptr, nonPublicInstance, "Void .ctor()")
            == &dn2cpp_missing_method_exception_type,
        "an omitted public parameterless constructor refuses only when visible");
    require(activator_fault(&overloaded_type, nullptr, publicInstance, "Void .ctor()")
            == &dn2cpp_missing_method_exception_type,
        "a type without a parameterless constructor reports a genuine miss");
    require(activator_fault(&private_default_type, nullptr, publicInstance, "Void .ctor()")
            == &dn2cpp_missing_method_exception_type
        && activator_fault(&private_default_type, nullptr, nonPublicInstance, "Void .ctor()")
            == &dn2cpp_platform_not_supported_exception_type,
        "an omitted non-public parameterless constructor refuses only when visible");
    constexpr int32_t staticNonPublic = 0x28, staticPublic = 0x18,
        staticNonPublicInstance = 0x2C, staticPublicInstance = 0x1C, allConstructors = 0x3C;
    require(activator_fault(&split_type, nullptr, staticNonPublic, "Void .ctor()")
            == &dn2cpp_missing_method_exception_type
        && activator_fault(&split_type, nullptr, staticNonPublicInstance, "Void .ctor()")
            == &dn2cpp_missing_method_exception_type
        && activator_fault(&split_type, nullptr, allConstructors, "Void .ctor()")
            == &dn2cpp_platform_not_supported_exception_type,
        "static lookup without a declared initializer does not activate an omitted default constructor");
    require(activator_fault(&cctor_omitted_type, nullptr, staticNonPublic, "Void .ctor()")
            == &dn2cpp_platform_not_supported_exception_type
        && activator_fault(&cctor_omitted_type, nullptr, staticNonPublicInstance, "Void .ctor()")
            == &dn2cpp_platform_not_supported_exception_type
        && activator_fault(&cctor_omitted_type, nullptr, allConstructors, "Void .ctor()")
            == &dn2cpp_ambiguous_match_exception_type
        && activator_fault(&cctor_omitted_type, nullptr, staticPublic, "Void .ctor()")
            == &dn2cpp_missing_method_exception_type
        && activator_fault(&cctor_omitted_type, nullptr, nonPublicInstance, "Void .ctor()")
            == &dn2cpp_missing_method_exception_type,
        "a declared non-public initializer without a metadata row drives static binding and ambiguity");
    require(activator_fault(&public_cctor_omitted_type, nullptr, staticPublic, "Void .ctor()")
            == &dn2cpp_platform_not_supported_exception_type
        && activator_fault(&public_cctor_omitted_type, nullptr, staticNonPublic, "Void .ctor()")
            == &dn2cpp_missing_method_exception_type
        && activator_fault(&public_cctor_omitted_type, nullptr, staticPublicInstance, "Void .ctor()")
            == &dn2cpp_ambiguous_match_exception_type,
        "a declared public initializer matches Static | Public and collides with a public default constructor");
    require(activator_fault(&cctor_bodiless_row_type, nullptr, staticNonPublic, "Void .ctor()")
            == &dn2cpp_platform_not_supported_exception_type
        && activator_fault(&cctor_bodiless_row_type, nullptr, allConstructors, "Void .ctor()")
            == &dn2cpp_ambiguous_match_exception_type,
        "a declared initializer collides with a bodiless default constructor row");
    require(activator_fault(&private_default_struct_type, nullptr, publicInstance, "Void .ctor()")
            == &dn2cpp_missing_method_exception_type
        && activator_fault(&private_default_struct_type, nullptr, nonPublicInstance, "Void .ctor()")
            == &dn2cpp_platform_not_supported_exception_type,
        "a value type with an explicit non-public default constructor does not fall back to zero-init under public flags");
    require(activator_ambiguous_contains(&cctor_omitted_type, allConstructors, "Void .ctor()")
        && activator_ambiguous_contains(&cctor_first_omitted_type, allConstructors, "Void .cctor()"),
        "ambiguous zero-arg activation names the first declared constructor candidate");
    require(activator_fault(&fake_cctor_type, nullptr, staticNonPublic, "Void .ctor()")
            == &dn2cpp_missing_method_exception_type
        && activator_fault(&fake_cctor_type, nullptr, allConstructors, "Void .ctor()")
            == &dn2cpp_platform_not_supported_exception_type,
        "a static .cctor row without RTSpecialName is not treated as a type initializer");
    require(activator_fault(&fake_ctor_type, nullptr, publicInstance, "Void .ctor()")
            == &dn2cpp_missing_method_exception_type,
        "an instance .ctor row without RTSpecialName is not treated as a constructor");
    for (const auto* type : { &bodiless_default_type, &bodiless_row_type })
    {
        bool bodiless_refused = false;
        try
        {
            (void)dn2cpp_activator_create_instance_args(
                dn2cpp_get_type_from_handle(type), nullptr, publicInstance, nullptr, nullptr);
        }
        catch (Dn2CppException& ex)
        {
            Dn2CppString* msg = dn2cpp_exception_message(ex.obj);
            bodiless_refused = ex.obj->type == &dn2cpp_platform_not_supported_exception_type
                && dn2cpp_str_contains_cmp(msg, dn2cpp_string_from_utf8("constructor has no IL body", 26), 4) != 0
                && dn2cpp_str_contains_cmp(msg, dn2cpp_string_from_utf8("[Preserve]", 10), 4) == 0;
            dn2cpp_exc_inflight_pop(ex.obj);
        }
        require(bodiless_refused, "a zero-RVA default constructor refuses without suggesting [Preserve]");
    }
    require(activator_ambiguous_contains(&multiple_default_type, publicInstance, "Void .ctor()"),
        "multiple public parameterless constructors raise AmbiguousMatchException naming Void .ctor()");
    {
        Dn2CppType* t = dn2cpp_get_type_from_handle(&modopt_pub_first_type);
        require(constructor_fault(&modopt_pub_first_type, "Void .ctor()",
                [&] { (void)dn2cpp_activator_create_instance(t); })
                == &dn2cpp_missing_method_exception_type,
            "public CreateInstance(Type) skips a modopt 0-arg constructor and rejects a private bare one");
        Dn2CppObject* a = dn2cpp_activator_create_instance_nonpublic(t, 1);
        Dn2CppObject* b = dn2cpp_activator_create_instance_args(t, nullptr, publicInstance, nullptr, nullptr);
        Dn2CppObject* c = dn2cpp_activator_create_instance_args(t, nullptr, staticNonPublic, nullptr, nullptr);
        require(a != nullptr && a->type == &modopt_pub_first_type
            && b != nullptr && b->type == &modopt_pub_first_type
            && c != nullptr && c->type == &modopt_pub_first_type
            && private_default_called == 3 && modopt_default_called == 0,
            "Stage 1 single match (public modopt or .cctor) and nonPublic default delegate to Stage 2 bare void () .ctor()");
    }
    require(constructor_fault(&only_modopt_row_type, "Void .ctor()",
            [&] { (void)dn2cpp_activator_create_instance(dn2cpp_get_type_from_handle(&only_modopt_row_type)); })
            == &dn2cpp_missing_method_exception_type
        && activator_fault(&only_modopt_row_type, nullptr, publicInstance, "Void .ctor()")
            == &dn2cpp_missing_method_exception_type
        && constructor_fault(&only_modopt_bit_type, "Void .ctor()",
            [&] { (void)dn2cpp_activator_create_instance(dn2cpp_get_type_from_handle(&only_modopt_bit_type)); })
            == &dn2cpp_missing_method_exception_type
        && activator_fault(&only_modopt_bit_type, nullptr, publicInstance, "Void .ctor()")
            == &dn2cpp_missing_method_exception_type
        && modopt_default_called == 0,
        "a type with only a return-modified 0-arg .ctor() fails Stage 2 with MissingMethodException");
    require(activator_ambiguous_contains(&mixed_order_type, staticPublicInstance, "Void .cctor()")
        && activator_ambiguous_contains(&mixed_order_type, allConstructors, "Void .ctor()"),
        "per-visibility declaration order chooses Void .cctor() under Public and Void .ctor() under All");
    {
        Dn2CppArrayRef* fakeCtors = dn2cpp_type_get_constructors(
            dn2cpp_get_type_from_handle(&fake_ctor_type), publicInstance);
        Dn2CppMethodRef* fakeRef = dn2cpp_type_get_method(
            dn2cpp_get_type_from_handle(&fake_ctor_type),
            dn2cpp_string_from_utf8(".ctor", 5), publicInstance);
        require(fakeCtors != nullptr && fakeCtors->length == 0
            && fakeRef != nullptr && fakeRef->type == &dn2cpp_methodinfo_type
            && dn2cpp_methodref_is_constructor(fakeRef) == 0
            && dn2cpp_memberinfo_member_type(reinterpret_cast<Dn2CppObject*>(fakeRef)) == 0x08,
            "an ordinary non-RTSpecialName .ctor row mints MethodInfo with IsConstructor == false and MemberType == Method");
    }
    {
        Dn2CppType* vt = dn2cpp_get_type_from_handle(&vararg_pub_first_type);
        require(constructor_fault(&vararg_pub_first_type, "Void .ctor()",
                [&] { (void)dn2cpp_activator_create_instance(vt); })
                == &dn2cpp_missing_method_exception_type,
            "Stage 2 public CreateInstance skips a DN2CPP_MTHA_NONBARE_CTOR vararg row");
        Dn2CppObject* made = dn2cpp_activator_create_instance_args(vt, nullptr, publicInstance, nullptr, nullptr);
        require(made != nullptr && made->type == &vararg_pub_first_type
            && vararg_ctor_called == 0 && vararg_bare_called == 1,
            "Stage 1 counts a DN2CPP_MTHA_NONBARE_CTOR vararg row and delegates to Stage 2 bare void () .ctor()");
        Dn2CppType* st = dn2cpp_get_type_from_handle(&vararg_only_struct_type);
        Dn2CppObject* sObj = dn2cpp_activator_create_instance(st);
        require(sObj != nullptr && sObj->type == &vararg_only_struct_type && vararg_ctor_called == 0,
            "struct with only a DN2CPP_MTHA_NONBARE_CTOR row zero-initializes without invoking it");
        int32_t storage = 0;
        dn2cpp_runtime_type_call_default_struct_constructor(st, reinterpret_cast<uint8_t*>(&storage));
        Dn2CppArrayN* arr = dn2cpp_newarr_n(1, static_cast<int32_t>(sizeof(int32_t)));
        arr->type = &vararg_only_struct_array_type;
        dn2cpp_array_initialize(arr);
        require(vararg_ctor_called == 0,
            "CallDefaultStructConstructor and Array.Initialize skip DN2CPP_MTHA_NONBARE_CTOR rows");
        require(activator_ambiguous_contains(&vararg_pub_first_type, anyInstance, "Void .ctor(...)"),
            "ambiguity with a first vararg constructor names Void .ctor(...)");
    }
    require(overloaded_constructed == 3, "constructor refusals and validation never run an unrelated retained body");
}

// A static read-only field whose getter refuses: under the getter's own identity after
// initializing the type (a box it may not hand out), or under no call because the type
// initializer was not retained.
const Dn2CppTypeInfo initonly_owner{ "FieldFixture.Settings", &dn2cpp_object_type };
Dn2CppObject* initonly_unboxed_getter(Dn2CppObject*);
Dn2CppObject* initonly_unboxed_getter(Dn2CppObject*)
{
    dn2cpp_throw_invoker_missing("FieldFixture.Settings::Default: box refused",
        reinterpret_cast<const void*>(&initonly_unboxed_getter));
}
Dn2CppObject* initonly_uninitialized_getter(Dn2CppObject*)
{
    dn2cpp_throw_invoker_missing("FieldFixture.Settings::.cctor: initializer not retained", nullptr);
}

// The exception type SetValue raises on the static read-only field `getter` reads.
const Dn2CppTypeInfo* initonly_store_fault(Dn2CppObject* (*getter)(Dn2CppObject*))
{
    static Dn2CppFieldInfo rows[2];
    Dn2CppFieldInfo& row = rows[getter == &initonly_unboxed_getter ? 0 : 1];
    row.name = "Default";
    row.declaringType = &initonly_owner;
    row.fieldType = &dn2cpp_string_type;
    row.attrs = DN2CPP_FLDA_STATIC | DN2CPP_FLDA_PUBLIC | DN2CPP_FLDA_INITONLY;
    row.getter = getter;
    row.ilAttrs = 0x36;
    Dn2CppFieldRef field{};
    field.type = &dn2cpp_fieldinfo_type;
    field.field = &row;
    field.reflectedType = &initonly_owner;
    try { dn2cpp_fieldref_set_value(&field, nullptr, nullptr); }
    catch (Dn2CppException& ex)
    {
        const Dn2CppTypeInfo* type = ex.obj->type;
        dn2cpp_exc_inflight_pop(ex.obj);
        return type;
    }
    return nullptr;
}

void check_initonly_store_refusals()
{
    require(initonly_store_fault(&initonly_unboxed_getter) == &dn2cpp_field_access_exception_type,
        "a static read-only store refuses as .NET does once the getter initialized the type");
    require(initonly_store_fault(&initonly_uninitialized_getter) == &dn2cpp_platform_not_supported_exception_type,
        "a static read-only store reports a type initializer the image did not retain");
}

void check_invocation_rows()
{
    std::puts("metadata missing invocation diagnostics begin");
    bool all_described = true;
    // Native invocation plans retain row identity; each shape needs an immutable row.
    static const Dn2CppMethodInfo rows[] = { invocation_row(0), invocation_row(1), invocation_row(2) };
    constexpr uint64_t presence = (1ULL << 0) | (1ULL << 1) | (1ULL << 2) | (1ULL << 5)
        | (1ULL << 6) | (1ULL << 12) | (1ULL << 15) | (1ULL << 16);
    for (bool packed : { false, true })
    {
        // A callable row is the control for both missing-pointer paths.
        for (int kind : { 2, 0, 1 })
        {
            Record bytes = kind == 0
                ? record(2, presence | (1ULL << 7), { 1, 2, 3, invocation_attrs * 2, 1, 4, 0x16 * 2, 2, 6 })
                : kind == 1
                ? record(2, presence | (1ULL << 8), { 1, 2, 3, invocation_attrs * 2, 1, 5, 0x16 * 2, 2, 6 })
                : record(2, presence | (1ULL << 7) | (1ULL << 8),
                    { 1, 2, 3, invocation_attrs * 2, 1, 4, 5, 0x16 * 2, 2, 6 });
            Dn2CppMetadataHandle<Dn2CppMethodInfo> handle = packed
                ? Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_static(bytes.bytes.data()) : &rows[kind];
            Dn2CppMethodRef method{};
            method.type = &dn2cpp_methodinfo_type;
            method.method = handle;
            method.reflectedType = &invocation_owner;
            Dn2CppReflBind bind{};
            bind.type = &dn2cpp_reflbind_type;
            bind.method = handle;
            bind.declaring = &invocation_owner;
            bind.mode = DN2CPP_DGBIND_OPEN_STATIC;
            auto invoke = [&] { return dn2cpp_methodref_invoke(&method, nullptr, nullptr); };
            auto unwrapped = [&] { return dn2cpp_methodref_invoke(&method, nullptr, nullptr, false); };
            auto bound = [&] { return dn2cpp_reflbind_invoke(&bind, nullptr, nullptr); };
            bool count_rejected = false;
            try { (void)dn2cpp_methodref_invoke(&method, nullptr, dn2cpp_newarr_ref(1)); }
            catch (Dn2CppException& ex)
            {
                count_rejected = ex.obj->type == &dn2cpp_target_parameter_count_exception_type;
                dn2cpp_exc_inflight_pop(ex.obj);
            }
            require(count_rejected, "argument count precedes a missing body or invoker");
            if (kind == 2)
            {
                for (Dn2CppObject* value : { invoke(), unwrapped(), bound() })
                    require(dn2cpp_string_equals(reinterpret_cast<Dn2CppString*>(value),
                        dn2cpp_string_from_utf8("available", 9)) != 0,
                        "native and packed callable rows still run through every entry");
                continue;
            }
            std::printf("metadata missing %s %s\n", packed ? "packed" : "native",
                kind == 0 ? "invoker" : "body");
            InvocationFault first = invocation_fault(invoke);
            InvocationFault second = invocation_fault(unwrapped);
            InvocationFault third = invocation_fault(bound);
            all_described &= first.described && second.described && third.described
                && dn2cpp_string_equals(first.message, second.message) != 0
                && dn2cpp_string_equals(first.message, third.message) != 0;
        }
    }
    require(all_described, "every missing-row entry shares a complete platform refusal");
    std::puts("metadata missing invocation diagnostics OK");
}

Dn2CppString* default_kind(Dn2CppObject*) { return dn2cpp_string_from_utf8("default", 7); }
Dn2CppString* derived_kind(Dn2CppObject*) { return dn2cpp_string_from_utf8("derived", 7); }

void check_unrecorded_interface_guard()
{
    std::puts("metadata unrecorded interface guard begin");
    static Dn2CppTypeInfo declaration{ "MetadataGuard.IDefaultKind" };
    static Dn2CppTypeInfo derived{ "MetadataGuard.ISelectedKind" };
    static const Dn2CppMethodInfo declaration_row = [] {
        Dn2CppMethodInfo row{};
        row.name = "Kind";
        row.declaringType = &declaration;
        row.returnType = &dn2cpp_string_type;
        row.attrs = DN2CPP_MTHA_PUBLIC;
        row.ilAttrs = DN2CPP_MA_VIRTUAL;
        row.vtableSlot = 0;
        row.metadataToken = 0x06000001;
        row.fnPtr = reinterpret_cast<void*>(&default_kind);
        return row;
    }();
    static const Dn2CppMethodInfo derived_row = [] {
        Dn2CppMethodInfo row = declaration_row;
        row.name = "MetadataGuard.IDefaultKind.Kind";
        row.declaringType = &derived;
        row.metadataToken = 0x06000002;
        row.fnPtr = reinterpret_cast<void*>(&derived_kind);
        return row;
    }();
    static const Dn2CppTypeReflection declaration_reflection = [] {
        Dn2CppTypeReflection reflection{};
        reflection.methods = &declaration_row;
        reflection.methodCount = 1;
        return reflection;
    }();
    static const Dn2CppTypeReflection derived_reflection = [] {
        Dn2CppTypeReflection reflection{};
        reflection.methods = &derived_row;
        reflection.methodCount = 1;
        return reflection;
    }();
    static const void* default_slots[] = { reinterpret_cast<void*>(&default_kind) };
    static const void* derived_slots[] = { reinterpret_cast<void*>(&derived_kind) };
    static const Dn2CppInterfaceEntry derived_interfaces[] = { { &declaration, nullptr } };
    static const Dn2CppInterfaceEntry default_interfaces[] = { { &declaration, default_slots } };
    static const Dn2CppInterfaceEntry selected_interfaces[] = {
        { &declaration, derived_slots }, { &derived, nullptr }
    };
    declaration.flags = DN2CPP_TF_INTERFACE;
    declaration.reflectionData = &declaration_reflection;
    derived.flags = DN2CPP_TF_INTERFACE;
    derived.interfaces = derived_interfaces;
    derived.interfaceCount = 1;
    derived.reflectionData = &derived_reflection;
    static Dn2CppTypeInfo receiver{ "MetadataGuard.UnrecordedReceiver" };
    receiver.base = &dn2cpp_object_type;
    receiver.interfaces = default_interfaces;
    receiver.interfaceCount = 1;
    static Dn2CppObject object{ &receiver };
    static const Dn2CppDelegateMethodIdentity identity{ &declaration, 0x06000001, 0, nullptr, true };
    Dn2CppDelegate delegate{};
    delegate.type = &dn2cpp_object_type;
    delegate.target = &object;
    delegate.identity = &identity;
    delegate.method = reinterpret_cast<void*>(&default_kind);
    auto* method = reinterpret_cast<Dn2CppMethodRef*>(dn2cpp_delegate_get_method(&delegate));
    require(method != nullptr && method->method == &declaration_row,
        "an unrecorded receiver with the declaration default answers its declaration");
    receiver.interfaces = selected_interfaces;
    receiver.interfaceCount = 2;
    delegate.method = reinterpret_cast<void*>(&derived_kind);
    method = reinterpret_cast<Dn2CppMethodRef*>(dn2cpp_delegate_get_method(&delegate));
    require(method != nullptr && method->method == &derived_row,
        "an unrecorded receiver selects a described derived-interface override");
    derived.flags |= DN2CPP_TF_METADATA_STRIPPED;
    derived.reflectionData = nullptr;
    bool rejected = false;
    try { (void)dn2cpp_delegate_get_method(&delegate); }
    catch (Dn2CppException& exception)
    {
        auto* message = dn2cpp_exception_message(exception.obj);
        rejected = exception.obj->type == &dn2cpp_platform_not_supported_exception_type
            && dn2cpp_str_contains_cmp(message, dn2cpp_string_from_utf8(derived.name,
                static_cast<int32_t>(std::strlen(derived.name))), 4) != 0
            && dn2cpp_str_contains_cmp(message, dn2cpp_string_from_utf8("--reflection-root", 17), 4) != 0
            && dn2cpp_str_contains_cmp(message, dn2cpp_string_from_utf8("--reflection-trim-level none", 28), 4) != 0;
        dn2cpp_exc_inflight_pop(exception.obj);
    }
    require(rejected, "an unknown stripped derived-interface selection refuses with its owner and remedies");
    std::puts("metadata unrecorded interface guard OK");
}

// Equal hot rows (including a shared slot vector) need not name the same
// managed method. Selecting an inherited row must keep that exact identity.
void check_interface_method_companions()
{
    static const Dn2CppTypeInfo itf{ "MetadataGuard.IShared" };
    static const Dn2CppTypeInfo left{ "MetadataGuard.Left" };
    static const Dn2CppTypeInfo right{ "MetadataGuard.Right" };
    static const Dn2CppInterfaceMethodTarget left_targets[] = { { &left, 0x06000003 } };
    static const Dn2CppInterfaceMethodTarget right_targets[] = { { &right, 0x06000004 } };
    static const void* shared_slots[] = { nullptr };
    static const Dn2CppInterfaceTableWithMethods<2> left_table{
        { { &itf, nullptr }, { &itf, shared_slots } }, { nullptr, left_targets }
    };
    static const Dn2CppInterfaceTableWithMethods<2> right_table{
        { { &itf, nullptr }, { &itf, shared_slots } }, { nullptr, right_targets }
    };
    static const Dn2CppInterfaceMethodTable tables[] = {
        { right_table.entries, right_table.targets, 2 },
        { left_table.entries, left_table.targets, 2 },
    };
    dn2cpp_set_interface_method_tables(tables, 2);

    Dn2CppTypeInfo base{ "MetadataGuard.WithMap" };
    base.interfaces = left_table.entries;
    base.interfaceCount = 2;
    Dn2CppTypeInfo receiver{ "MetadataGuard.InheritsMap" };
    receiver.base = &base;
    require(dn2cpp_interface_method_targets(&receiver, dn2cpp_dispatch_interface_row_of(&receiver, &itf))
            == left_targets,
        "inherited interface dispatch selects the base row's method targets");
    receiver.interfaces = right_table.entries;
    receiver.interfaceCount = 2;
    require(dn2cpp_interface_method_targets(&receiver, dn2cpp_dispatch_interface_row_of(&receiver, &itf))
            == right_targets,
        "equal slots in a different interface row retain their own method targets");
    static const Dn2CppInterfaceEntry plain[] = { { &itf, shared_slots } };
    require(dn2cpp_aot_interface_method_targets(plain) == nullptr
            && dn2cpp_aot_interface_method_targets(&left_table.entries[0]) == nullptr,
        "plain rows and gaps in a companion column have no method targets");
}

void check_object_virtual_equality_guard()
{
    std::puts("metadata Object virtual equality guard begin");
    auto* root = dn2cpp_type_get_method(dn2cpp_get_type_from_handle(&dn2cpp_object_type),
        dn2cpp_string_from_utf8("ToString", 8), 20);
    require(root != nullptr, "Object virtual equality has its declaration descriptor");
    static Dn2CppTypeInfo described{ "MetadataEquality.Described" };
    static const Dn2CppMethodInfo override_row = [] {
        Dn2CppMethodInfo row{};
        row.name = "ToString";
        row.declaringType = &described;
        row.returnType = &dn2cpp_string_type;
        row.attrs = DN2CPP_MTHA_PUBLIC;
        row.ilAttrs = DN2CPP_MA_VIRTUAL;
        row.metadataToken = 0x06000003;
        return row;
    }();
    static const Dn2CppTypeReflection described_reflection = [] {
        Dn2CppTypeReflection reflection{};
        reflection.methods = &override_row;
        reflection.methodCount = 1;
        return reflection;
    }();
    described.base = &dn2cpp_object_type;
    described.tostring = dn2cpp_object_type.tostring;
    described.flags = DN2CPP_TF_OBJECT_MEMBER_ROWS;
    described.reflectionData = &described_reflection;
    Dn2CppObject receiver{ &described };
    Dn2CppReflBind binding{};
    binding.method = root->method;
    binding.declaring = &dn2cpp_object_type;
    binding.target = &receiver;
    binding.mode = DN2CPP_DGBIND_CLOSED_INSTANCE;
    binding.virtualRow = 1;
    binding.slotKind = DN2CPP_DGBIND_SLOT_OBJECT;
    binding.slot = 0;
    const Dn2CppTypeInfo* owner;
    int32_t token, argc;
    const Dn2CppTypeInfo* const* args;
    require(dn2cpp_reflbind_selected_key(&binding, owner, token, argc, args)
        && owner == &described && token == override_row.metadataToken && argc == 0,
        "Object virtual equality selects an override from rows without a distinct body address");
    static Dn2CppTypeInfo catalog_base{ "MetadataEquality.CatalogBase" };
    static const Dn2CppMethodInfo base_row = [] {
        Dn2CppMethodInfo row = override_row;
        row.declaringType = &catalog_base;
        row.metadataToken = 0x06000004;
        return row;
    }();
    static const Dn2CppDelegateMethodCatalog catalog[] = {
        { &catalog_base, &base_row, 1 }
    };
    catalog_base.base = &dn2cpp_object_type;
    catalog_base.tostring = dn2cpp_object_type.tostring;
    described.base = &catalog_base;
    dn2cpp_set_delegate_method_catalog(catalog, 1);
    require(dn2cpp_reflbind_selected_key(&binding, owner, token, argc, args)
        && owner == &described && token == override_row.metadataToken,
        "a private ancestor row preserves the most derived overriding row");
    dn2cpp_set_delegate_method_catalog(nullptr, 0);
    static Dn2CppTypeInfo opaque{ "MetadataEquality.Opaque" };
    opaque.base = &dn2cpp_object_type;
    opaque.tostring = dn2cpp_object_type.tostring;
    receiver.type = &opaque;
    require(!dn2cpp_reflbind_selected_key(&binding, owner, token, argc, args),
        "Object virtual equality declines an opaque unknown level without throwing");
    described.flags |= DN2CPP_TF_METADATA_STRIPPED;
    receiver.type = &described;
    require(!dn2cpp_reflbind_selected_key(&binding, owner, token, argc, args),
        "Object virtual equality declines a stripped unknown level without throwing");
    std::puts("metadata Object virtual equality guard OK");
}

// The exception type `query` raises, or null when it answers.
template<class Query> const Dn2CppTypeInfo* query_fault(Query query)
{
    try
    {
        query();
    }
    catch (Dn2CppException& ex)
    {
        const Dn2CppTypeInfo* fault = ex.obj->type;
        dn2cpp_exc_inflight_pop(ex.obj);
        return fault;
    }
    return nullptr;
}

// The exception type a GetField(name, flags) on `type` raises, storing its answer.
const Dn2CppTypeInfo* field_lookup_fault(Dn2CppType* type, const char* name, int32_t flags,
    Dn2CppFieldRef*& found)
{
    found = nullptr;
    return query_fault([&] {
        found = dn2cpp_type_get_field(type,
            dn2cpp_string_from_utf8(name, static_cast<int32_t>(std::strlen(name))), flags);
    });
}

// A stripped type's field rows are named-only: they prove an exact-name answer at
// their level, and every request they cannot prove still refuses.
void check_named_field_rows()
{
    std::puts("metadata named field rows begin");
    static Dn2CppTypeInfo wrapper{ "MetadataNamed.Wrapper" };
    static const Dn2CppFieldInfo native_name = [] {
        Dn2CppFieldInfo row{};
        row.name = "NativeName";
        row.declaringType = &wrapper;
        row.fieldType = &dn2cpp_string_type;
        row.attrs = DN2CPP_FLDA_STATIC | DN2CPP_FLDA_PRIVATE | DN2CPP_FLDA_INITONLY;
        row.ilAttrs = 0x31;
        return row;
    }();
    static const Dn2CppTypeReflection wrapper_reflection = [] {
        Dn2CppTypeReflection reflection{};
        reflection.fields = &native_name;
        reflection.fieldCount = 1;
        return reflection;
    }();
    wrapper.base = &dn2cpp_object_type;
    wrapper.tostring = dn2cpp_object_type.tostring;
    wrapper.flags = DN2CPP_TF_METADATA_STRIPPED;
    wrapper.reflectionData = &wrapper_reflection;
    Dn2CppType* type = dn2cpp_get_type_from_handle(&wrapper);
    constexpr int32_t ignoreCase = 1, declaredOnly = 2, isStatic = 8, isPublic = 16, nonPublic = 32;
    Dn2CppFieldRef* found = nullptr;
    require(field_lookup_fault(type, "NativeName", declaredOnly | isStatic | isPublic | nonPublic, found) == nullptr
        && found != nullptr && found->field.native() == &native_name,
        "a stripped type answers an exact-name lookup from its named rows");
    require(field_lookup_fault(type, "NativeName", declaredOnly | isStatic | isPublic, found) == nullptr
        && found == nullptr,
        "a named row the binding flags exclude answers null at a DeclaredOnly level");
    require(field_lookup_fault(type, "Other", declaredOnly | isStatic | isPublic | nonPublic, found)
            == &dn2cpp_platform_not_supported_exception_type,
        "a name absent from the named rows still refuses");
    require(field_lookup_fault(type, "NativeName", ignoreCase | declaredOnly | isStatic | nonPublic, found)
            == &dn2cpp_platform_not_supported_exception_type,
        "a case-insensitive lookup still refuses on a stripped level");
    constexpr int32_t fieldMembers = 4;
    require(query_fault([&] { (void)dn2cpp_type_get_fields(type, declaredOnly | isStatic | nonPublic); })
            == &dn2cpp_platform_not_supported_exception_type,
        "a field enumeration still refuses on a stripped level");
    require(query_fault([&] {
            (void)dn2cpp_type_get_member(type, dn2cpp_string_from_utf8("NativeName", 10), fieldMembers,
                declaredOnly | isStatic | nonPublic);
        }) == &dn2cpp_platform_not_supported_exception_type,
        "a member lookup by a named row's name still refuses on a stripped level");
    std::puts("metadata named field rows OK");
}
}

const void* const dn2cpp_metadata_blocks[129] = { pointers, pointers, invocation_pointers };
static const Dn2CppMetadataExtent fixture_extents[] = {
    { image_method.bytes.data(), image_method.length },
    { image_ctor.bytes.data(), image_ctor.length },
    { overrun_ctor.bytes.data(), overrun_ctor.length - 2 },
    { last_slot_ctor.bytes.data(), last_slot_ctor.length },
    { next_group_method.bytes.data(), next_group_method.length },
    { wrong_block_method.bytes.data(), wrong_block_method.length }, // owner 17, header says 18
    { final_group_method.bytes.data(), final_group_method.length }
};
static const Dn2CppMetadataExtentGroup fixture_groups[9] = {
    { 0, 0x8000000bu }, { 4, 0x5u }, {}, {}, {}, {}, {}, {}, { 6, 1 }
};
const Dn2CppMetadataImage dn2cpp_metadata_image{ nullptr, fixture_groups, fixture_extents };
const std::size_t dn2cpp_metadata_block_count = 129;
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
const Dn2CppBclMessage dn2cpp_bcl_messages[] = {
    { DN2CPP_SR_AMBIGUOUS_MATCH_MEMBER, "Ambiguous match found for '{0} {1}'." },
    { DN2CPP_SR_CREATE_OPEN_GENERIC, "Cannot create an instance of {0} because Type.ContainsGenericParameters is true." }
};
const int32_t dn2cpp_bcl_message_count = 2;
const int32_t dn2cpp_exception_get_message_slot = -1;
bool dn2cpp_argument_exception_store(Dn2CppObject*, Dn2CppString*, Dn2CppObject*) { return false; }
bool dn2cpp_object_disposed_exception_store(Dn2CppObject*, Dn2CppString*) { return false; }
const Dn2CppRuntimeTemplate* const dn2cpp_runtime_templates = nullptr;
const int32_t dn2cpp_runtime_template_count = 0;

int main()
{
    static_assert(sizeof(Dn2CppMetadataHandle<Dn2CppFieldInfo>) == sizeof(void*));
    static_assert(offsetof(Dn2CppMethodInfo, preservable)
        == offsetof(Dn2CppMethodInfo, returnRequiredCustomModifierCount) + sizeof(int32_t));
    static_assert(offsetof(Dn2CppMethodInfo, returnOptionalCustomModifiers)
        == offsetof(Dn2CppMethodInfo, preservable) + sizeof(int32_t));
    static_assert(sizeof(void*) != 8 || (sizeof(Dn2CppMethodInfo) == 232
        && offsetof(Dn2CppMethodInfo, preservable) % alignof(void*) == sizeof(int32_t)));
    static_assert(offsetof(Dn2CppMethodInfo, constructorBinding)
        == offsetof(Dn2CppMethodInfo, returnCustomAttrCount) + sizeof(int32_t));
    static_assert(sizeof(Dn2CppMethodInfo)
        == offsetof(Dn2CppMethodInfo, constructorBinding) + sizeof(int32_t));
    static_assert(std::size(Dn2CppMethodInfo_fields) == 36
        && Dn2CppMethodInfo_fields[19].offset == offsetof(Dn2CppMethodInfo, preservable)
        && Dn2CppMethodInfo_fields[20].offset == offsetof(Dn2CppMethodInfo, returnOptionalCustomModifiers)
        && Dn2CppMethodInfo_fields[31].offset == offsetof(Dn2CppMethodInfo, definitionSignature)
        && Dn2CppMethodInfo_fields[32].offset == offsetof(Dn2CppMethodInfo, initializer)
        && Dn2CppMethodInfo_fields[33].offset == offsetof(Dn2CppMethodInfo, returnCustomAttrs)
        && Dn2CppMethodInfo_fields[34].offset == offsetof(Dn2CppMethodInfo, returnCustomAttrCount)
        && Dn2CppMethodInfo_fields[35].offset == offsetof(Dn2CppMethodInfo, constructorBinding)
        && Dn2CppMethodInfo_fields[35].encoding == Encoding::Signed32);
    auto event = packed_event.operator->();
    require(event->name == unicode && event->declaringType == &original_type
        && event->handlerType == &substituted_type && event->handlerRecipe == &field_signature
        && event->eventAttributes == 0x200 && event->metadataToken == 0x14000001,
        "event schema preserves handler identity, symbolic recipes and event attributes");
    require(event->adder.identity() == packed_event_method.identity()
        && event->remover.identity() == &event_methods_rows[0]
        && event->raiser.identity() == packed_event_method.identity()
        && event->otherCount == 2 && event->others[0].identity() == packed_event_method.identity()
        && event->others[1].identity() == &event_methods_rows[0],
        "event accessors preserve original packed and native method handles");
    require(event_rows[0].adder.identity() == packed_event_method.identity()
        && packed_initializer_type->eventCount == 1
        && packed_initializer_type->events[0].identity() == packed_event.identity(),
        "native event owners retain packed accessor identity and cold type rows retain events");
    require(packed_initializer_type->initializer.identity() == &initializer_row,
        "packed cold rows retain a binding-only initializer handle");
    require(packed_initializer_type->genericMetadata == &generic_type_metadata,
        "native packing and cold decoding preserve the generic descriptor pointer");
    require(packed_activation_type->activation == packed_activation_bits
        && packed_initializer_type->activation == 0,
        "native packing keeps a type's activation bits at full width");
    static const Dn2CppTypeInfo constraint_interface = [] {
        Dn2CppTypeInfo ti{};
        ti.name = "Codec.IConstraint";
        ti.flags = DN2CPP_TF_INTERFACE;
        return ti;
    }();
    static const Dn2CppBindingSignature interface_constraint{8, &constraint_interface};
    static const Dn2CppMethodGenericParameter interface_parameter{"W", 0, &interface_constraint, 1};
    static Dn2CppMethodInfo interface_method{};
    interface_method.name = "InterfaceConstraint";
    interface_method.declaringType = &original_type;
    interface_method.attrs = DN2CPP_MTHA_GENERIC;
    interface_method.genericParamCount = 1;
    interface_method.genericParameters = &interface_parameter;
    Dn2CppMethodRef interface_reference{};
    interface_reference.type = &dn2cpp_methodinfo_type;
    interface_reference.method = &interface_method;
    interface_reference.isGenericDefView = 1;
    auto* interface_formal = reinterpret_cast<Dn2CppType*>(dn2cpp_methodref_get_generic_arguments(&interface_reference)->data[0]);
    require(dn2cpp_type_implement_interface(interface_formal, dn2cpp_get_type_from_handle(&constraint_interface)) != 0,
        "internal interface queries complete cold formal relations before their first read");
    static const Dn2CppBindingSignature missing_constraint{8, nullptr, 0, nullptr, 0, "Missing.Constraint.Type"};
    static const Dn2CppMethodGenericParameter failed_parameter{"U", 0, &missing_constraint, 1};
    static Dn2CppMethodInfo failed_method{};
    failed_method.name = "FailedConstraint";
    failed_method.declaringType = &original_type;
    failed_method.attrs = DN2CPP_MTHA_GENERIC;
    failed_method.genericParamCount = 1;
    failed_method.genericParameters = &failed_parameter;
    Dn2CppMethodRef failed_reference{};
    failed_reference.type = &dn2cpp_methodinfo_type;
    failed_reference.method = &failed_method;
    failed_reference.reflectedType = &original_type;
    failed_reference.isGenericDefView = 1;
    auto* failed_formal = reinterpret_cast<Dn2CppType*>(dn2cpp_methodref_get_generic_arguments(&failed_reference)->data[0]);
    require(std::strcmp(failed_formal->typeInfo->name, "U") == 0
        && dn2cpp_type_generic_parameter_attributes(failed_formal->typeInfo) == 0,
        "unresolved constraints cannot prevent formal identity queries");
    auto* failed_declaring = dn2cpp_type_generic_parameter_declaring_method(failed_formal->typeInfo);
    require(failed_declaring->method.identity() == &failed_method && failed_declaring->isGenericDefView != 0,
        "formal declaring methods preserve token-zero row identity without resolving constraints");
    for (int attempt = 0; attempt < 2; attempt++)
    {
        bool refused = false;
        try { (void)dn2cpp_type_get_generic_parameter_constraints(failed_formal); }
        catch (Dn2CppException& ex)
        {
            refused = ex.obj != nullptr && ex.obj->type == &dn2cpp_platform_not_supported_exception_type;
            dn2cpp_exc_inflight_pop(ex.obj);
        }
        require(refused, "failed constraint initialization must not publish partial answers on retry");
        require(dn2cpp_methodref_get_generic_arguments(&failed_reference)->data[0] == reinterpret_cast<Dn2CppObject*>(failed_formal),
            "a failed relation query preserves the formal identity");
        require(dn2cpp_type_generic_parameter_declaring_method(failed_formal->typeInfo) == failed_declaring,
            "failed constraint completion cannot change a formal declaring method");
    }
    static const Dn2CppGenericTypeMetadata failed_owner_metadata{&failed_parameter, 1, nullptr, nullptr, 0, true};
    static const Dn2CppTypeReflection failed_owner_reflection = [] {
        Dn2CppTypeReflection row{};
        row.genericMetadata = &failed_owner_metadata;
        return row;
    }();
    static const Dn2CppTypeInfo failed_owner = [] {
        Dn2CppTypeInfo ti{};
        ti.name = "FailedOwner`1";
        ti.flags = DN2CPP_TF_GENERICDEF;
        ti.reflectionData = &failed_owner_reflection;
        return ti;
    }();
    static const Dn2CppMethodGenericParameter unconstrained_parameter{"V", 0};
    static Dn2CppMethodInfo owner_method = failed_method;
    owner_method.declaringType = &failed_owner;
    owner_method.genericParameters = &unconstrained_parameter;
    Dn2CppMethodRef owner_reference = failed_reference;
    owner_reference.method = &owner_method;
    auto* owner_formal = reinterpret_cast<Dn2CppType*>(dn2cpp_type_get_generic_arguments(dn2cpp_get_type_from_handle(&failed_owner))->data[0]);
    Dn2CppObject* method_formal = dn2cpp_methodref_get_generic_arguments(&owner_reference)->data[0];
    auto* owner_declaring = dn2cpp_type_generic_parameter_declaring_method(reinterpret_cast<Dn2CppType*>(method_formal)->typeInfo);
    require(owner_declaring->method.identity() == &owner_method && owner_declaring->reflectedType == &failed_owner,
        "a formal declaring method retains its typical owner without resolving owner constraints");
    for (int attempt = 0; attempt < 2; attempt++)
    {
        bool refused = false;
        try { (void)dn2cpp_type_base_type(owner_formal, nullptr, nullptr); }
        catch (Dn2CppException& ex)
        {
            refused = ex.obj != nullptr && ex.obj->type == &dn2cpp_platform_not_supported_exception_type;
            dn2cpp_exc_inflight_pop(ex.obj);
        }
        require(refused && dn2cpp_methodref_get_generic_arguments(&owner_reference)->data[0] == method_formal,
            "unresolved owner relations cannot leave a method parameter context partially initialized");
        require(dn2cpp_type_get_generic_parameter_constraints(reinterpret_cast<Dn2CppType*>(method_formal))->length == 0,
            "an unconstrained method formal does not require its owner's unresolved constraints");
        require(dn2cpp_type_generic_parameter_declaring_method(reinterpret_cast<Dn2CppType*>(method_formal)->typeInfo) == owner_declaring,
            "failed owner completion cannot change a formal declaring method");
    }
    static const Dn2CppTypeInfo layoutless_definition = [] {
        Dn2CppTypeInfo ti{};
        ti.name = "MetadataOnly`1";
        ti.flags = DN2CPP_TF_GENERICDEF;
        return ti;
    }();
    static const Dn2CppBindingSignature closed_child{0, &dn2cpp_int32_type};
    static const Dn2CppBindingSignature closed_constraint{4, &layoutless_definition, 0, &closed_child, 1};
    static const Dn2CppMethodGenericParameter closed_parameter{"U", 0, &closed_constraint, 1};
    static Dn2CppMethodInfo closed_method = failed_method;
    closed_method.genericParameters = &closed_parameter;
    Dn2CppMethodRef closed_reference = failed_reference;
    closed_reference.method = &closed_method;
    auto* closed_formal = reinterpret_cast<Dn2CppType*>(dn2cpp_methodref_get_generic_arguments(&closed_reference)->data[0]);
    auto* closed = reinterpret_cast<Dn2CppType*>(dn2cpp_type_get_generic_parameter_constraints(closed_formal)->data[0]);
    require(!dn2cpp_type_contains_generic_parameters(closed->typeInfo) && dn2cpp_type_metadata_only(closed->typeInfo),
        "a closed constraint recipe without an AOT layout remains metadata-only");
    for (int action = 0; action < 5; action++)
    {
        bool refused = false;
        try
        {
            int32_t length = 1;
            if (action == 0) (void)dn2cpp_box_by_handle(closed->typeInfo, nullptr);
            if (action == 1) (void)dn2cpp_get_uninitialized_object(closed);
            if (action == 2) (void)dn2cpp_activator_create_instance(closed);
            if (action == 3) (void)dn2cpp_array_create_instance(closed, &length, 1);
            if (action == 4)
            {
                auto* arguments = dn2cpp_newarr_ref(1);
                arguments->data[0] = reinterpret_cast<Dn2CppObject*>(closed);
                (void)dn2cpp_type_make_generic(dn2cpp_get_type_from_handle(&layoutless_definition), arguments);
            }
        }
        catch (Dn2CppException& ex)
        {
            refused = ex.obj != nullptr && ex.obj->type == (action == 3
                ? &dn2cpp_not_supported_exception_type : &dn2cpp_platform_not_supported_exception_type);
            dn2cpp_exc_inflight_pop(ex.obj);
        }
        require(refused, "closed metadata-only constraints cannot enter allocation, boxing or executable generic composition");
    }
    auto minimum = record(0, 2, { UINT64_MAX });
    auto minimum_handle = Dn2CppMetadataHandle<Dn2CppEnumMember>::from_static(minimum.bytes.data());
    require(minimum_handle->value == INT64_MIN, "ten-byte unsigned integer preserves signed minimum");
    require(minimum_handle.identity() == minimum.bytes.data() + 1, "static identity is tagged record address");
    require(minimum_handle->name == nullptr, "absent pointer remains null");
    auto maximum = record(0, 2, { UINT64_MAX - 1 });
    require(Dn2CppMetadataHandle<Dn2CppEnumMember>::from_static(maximum.bytes.data())->value == INT64_MAX,
        "signed maximum");
    auto negative = record(0, 2, { 1 });
    require(Dn2CppMetadataHandle<Dn2CppEnumMember>::from_static(negative.bytes.data())->value == -1,
        "zigzag negative one");

    auto field = record(0, (1ULL << 3) | (1ULL << 7) | (1ULL << 9),
        { UINT32_MAX, UINT32_MAX - 1, 1 });
    auto decoded_field = *Dn2CppMetadataHandle<Dn2CppFieldInfo>::from_static(field.bytes.data());
    require(decoded_field.attrs == INT32_MIN && decoded_field.customAttrCount == INT32_MAX
        && decoded_field.metadataToken == -1, "signed 32-bit boundaries remain full width");
    auto type = record(0, 1ULL << 15, { UINT32_MAX });
    require(Dn2CppMetadataHandle<Dn2CppTypeReflection>::from_static(type.bytes.data())->ilAttrs == UINT32_MAX,
        "unsigned 32-bit attributes remain full width");
    auto derived_flags = record(0, 1ULL << 8, { 0x76 * 2 });
    require(Dn2CppMetadataHandle<Dn2CppFieldInfo>::from_static(derived_flags.bytes.data())->attrs
        == (DN2CPP_FLDA_STATIC | DN2CPP_FLDA_PUBLIC | DN2CPP_FLDA_INITONLY | DN2CPP_FLDA_LITERAL),
        "omitted flags derive from recorded ECMA attributes");
    auto explicit_flags = record(0, (1ULL << 3) | (1ULL << 8), { 0, 0x76 * 2 });
    require(Dn2CppMetadataHandle<Dn2CppFieldInfo>::from_static(explicit_flags.bytes.data())->attrs == 0,
        "explicit zero flags remain distinct from omitted flags");

    auto unknown = record(0, 0, {});
    auto known = record(0, (1ULL << 0) | (1ULL << 1) | (1ULL << 9), { 1, 2, 2 });
    auto parameter = *Dn2CppMetadataHandle<Dn2CppParamInfo>::from_static(known.bytes.data());
    require(parameter.paramType == &original_type && parameter.name == empty && parameter.name[0] == 0,
        "pooled pointers and empty names preserve identity");
    require(parameter.requiredCustomModifiers == nullptr && parameter.requiredCustomModifierCount == 0
        && parameter.customModifiersKnown == 1, "known empty modifiers");
    require(Dn2CppMetadataHandle<Dn2CppParamInfo>::from_static(unknown.bytes.data())->customModifiersKnown == 0,
        "unknown modifiers remain distinct from empty");
    auto pass_record = record(0, (1ULL << 10) | (1ULL << 11) | (1ULL << 12),
        { 3, DN2CPP_PASS_BYREF * 2, 1 });
    auto pass = *Dn2CppMetadataHandle<Dn2CppParamInfo>::from_static(pass_record.bytes.data());
    require(pass.genericDefinitionKey == unicode && pass.passKind == DN2CPP_PASS_BYREF
        && pass.passType == &original_type, "parameter invocation descriptors preserve their identity");
    auto dispatch_record = record(0, (1ULL << 23) | (1ULL << 24) | (1ULL << 25) | (1ULL << 26),
        { 3, 4, 0x06000001 * 2, 1 });
    auto dispatch = *Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_static(dispatch_record.bytes.data());
    require(dispatch.genericDefinitionReturnKey == unicode && dispatch.gvmRootDepth == 2
        && dispatch.gvmRootToken == 0x06000001 && dispatch.returnPassType == &original_type,
        "method invocation descriptors preserve generic roots and return types");
    auto function_record = record(0, (1ULL << 5) | (1ULL << 28),
        { DN2CPP_MTHA_RETURN_POINTER * 2, 1 });
    auto function = *Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_static(function_record.bytes.data());
    require(function.returnSignatureType == &original_type && function.returnPassType == nullptr,
        "function-pointer identity remains separate from Invoke's IntPtr boxing marker");
    auto pointer_parameter_record = record(0, (1ULL << 12) | (1ULL << 14), { 1, 4 });
    auto pointer_parameter = *Dn2CppMetadataHandle<Dn2CppParamInfo>::from_static(pointer_parameter_record.bytes.data());
    require(pointer_parameter.passType == &original_type && pointer_parameter.bindingPointeeType == pointers[3],
        "pointer binding identity remains separate from parameter marshalling");
    auto pointer_return_record = record(0, (1ULL << 26) | (1ULL << 29), { 1, 4 });
    auto pointer_return = *Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_static(pointer_return_record.bytes.data());
    require(pointer_return.returnPassType == &original_type && pointer_return.returnBindingPointeeType == pointers[3]
        && pointer_return.returnSignatureType == nullptr,
        "pointer return binding identity crosses the high presence-mask bit without changing boxing");
    auto query_parameter_record = record(0, (1ULL << 12) | (1ULL << 15), { 1, 4 });
    auto query_parameter = *Dn2CppMetadataHandle<Dn2CppParamInfo>::from_static(query_parameter_record.bytes.data());
    require(query_parameter.passType == &original_type && query_parameter.reflectionSignature == pointers[3],
        "query parameter AST relocates independently of Invoke pass type");
    auto query_return_record = record(0, (1ULL << 26) | (1ULL << 30), { 1, 4 });
    auto query_return = *Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_static(query_return_record.bytes.data());
    require(query_return.returnPassType == &original_type && query_return.returnReflectionSignature == pointers[3],
        "query return AST relocates above the high presence-mask bit");
    auto definition_signature_record = record(0, (1ULL << 26) | (1ULL << 31), { 1, 4 });
    auto definition_signature = *Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_static(definition_signature_record.bytes.data());
    require(definition_signature.returnPassType == &original_type && definition_signature.definitionSignature == pointers[3],
        "symbolic MethodDef query recipes relocate independently of Invoke pass types");
    auto named = record(0, 1, { 3 });
    require(Dn2CppMetadataHandle<Dn2CppEnumMember>::from_static(named.bytes.data())->name == unicode,
        "Unicode names remain exact pooled bytes");

    for (std::size_t padded : { std::size_t(126), std::size_t(128), std::size_t(130) })
    {
        auto first = record(127, 2, { 2 }, padded);
        auto second = record(128, 2, { 4 });
        std::memcpy(first.bytes.data() + first.length, second.bytes.data(), second.length);
        auto table = Dn2CppMetadataTable<Dn2CppEnumMember>::from_static(first.bytes.data());
        require(table[0]->value == 1 && table[1]->value == 2, "block and record length varint transitions");
        require(table[1].identity() == first.bytes.data() + padded + 1, "record iteration uses full extent");
        auto cursor = table.scan(2);
        require(cursor && *cursor == table[0], "packed scan starts at the first handle");
        ++cursor;
        require(cursor && *cursor == table[1], "packed scan advances across the full extent");
        ++cursor;
        require(!cursor, "packed scan stops at its row count");
    }

    Dn2CppEnumMember native_rows[] = { { empty, INT64_MIN }, { unicode, INT64_MAX } };
    Dn2CppMetadataTable<Dn2CppEnumMember> native_table = native_rows;
    require(native_table[1].identity() == &native_rows[1] && native_table[1]->value == INT64_MAX,
        "native table identity and stride");
    require(!Dn2CppMetadataTable<Dn2CppEnumMember>{}.scan(0), "empty scan needs no row");
    auto native_cursor = native_table.scan(2);
    require(native_cursor && *native_cursor == native_table[0], "native scan starts at the first handle");
    ++native_cursor;
    require(native_cursor && *native_cursor == native_table[1], "native scan retains row identity");
    ++native_cursor;
    require(!native_cursor, "native scan stops at its row count");
    Dn2CppMetadataHandle<Dn2CppEnumMember> native_handle = &native_rows[0];
    require(native_handle.identity() == &native_rows[0] && native_handle->value == INT64_MIN,
        "native handle remains untagged");
    auto native_view = native_handle.operator->();
    native_rows[0].value = 31;
    require(native_handle.native() == &native_rows[0] && native_view->value == 31,
        "native views read the original row without a decoded snapshot");
    auto decoded_view = minimum_handle.operator->();
    auto copied_view = decoded_view;
    auto moved_view = std::move(copied_view);
    require(minimum_handle.native() == nullptr && moved_view->value == INT64_MIN
        && moved_view.operator->() != decoded_view.operator->(),
        "copied and moved packed views own independent decoded storage");
    require(Dn2CppMetadataHandle<Dn2CppMethodInfo>{}.native() == nullptr,
        "null method handle has no native row");
    require(dn2cpp_metadata_at(nullptr, Dn2CppMetadataKind::EnumMember,
        sizeof(Dn2CppEnumMember), 0) == nullptr, "empty native table needs no pointer arithmetic");
    require_rejected([&] {
        dn2cpp_metadata_at(native_rows, Dn2CppMetadataKind::EnumMember,
            sizeof(Dn2CppEnumMember), SIZE_MAX);
    }, "native table byte extent cannot overflow the address width");
    require_rejected([] {
        metadata_add(reinterpret_cast<const void*>(UINTPTR_MAX - 1), 2);
    }, "relative addition rejects address overflow before pointer reconstruction");
    require_rejected([] {
        metadata_subtract(reinterpret_cast<const void*>(uintptr_t(1)), 2);
    }, "local block subtraction rejects address underflow");

    Record oversized;
    append_unsigned(oversized, 0);
    append_unsigned(oversized, UINT64_MAX - 1);
    require_rejected([&] {
        (void)*Dn2CppMetadataHandle<Dn2CppEnumMember>::from_static(oversized.bytes.data());
    }, "record extent cannot overflow a native address on either pointer width");
    auto invalid_block = record(dn2cpp_metadata_block_count, 1, { 1 });
    require_rejected([&] {
        (void)*Dn2CppMetadataHandle<Dn2CppEnumMember>::from_static(invalid_block.bytes.data());
    }, "record block index must name a registered block before reading its pointer pool");
    auto invalid_pool_index = record(0, 1, { UINT64_MAX });
    require_rejected([&] {
        (void)*Dn2CppMetadataHandle<Dn2CppEnumMember>::from_static(invalid_pool_index.bytes.data());
    }, "pointer pool indices cannot wrap a byte offset");
    auto truncated = record(0, 2, { 1 });
    truncated.bytes[truncated.length - 1] = 0x80;
    require_rejected([&] {
        (void)*Dn2CppMetadataHandle<Dn2CppEnumMember>::from_static(truncated.bytes.data());
    }, "a continued payload integer cannot read beyond its record");

    Dn2CppMethodInfo original{};
    original.declaringType = &original_type;
    original.name = unicode;
    original.metadataToken = INT32_MAX;
    original.returnPassType = &original_type;
    original.returnBindingPointeeType = &substituted_type;
    original.returnReflectionSignature = reinterpret_cast<const Dn2CppBindingSignature*>(&substituted_type);
    original.definitionSignature = reinterpret_cast<const Dn2CppMethodDefinitionSignature*>(&substituted_type);
    original.preservable = 1;
    Dn2CppMethodDelta deltas[] = { { 1, &original, &substituted_type }, { 1, &original, &original_type } };
    auto delta = Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_raw(&deltas[0]);
    require(delta.native() == nullptr, "a method delta is decoded instead of treated as a native row");
    require(delta->declaringType == &substituted_type && delta->name == unicode
        && delta->metadataToken == INT32_MAX && original.declaringType == &original_type
        && delta->returnPassType == &original_type && delta->returnBindingPointeeType == &substituted_type
        && delta->returnReflectionSignature == original.returnReflectionSignature
        && delta->definitionSignature == original.definitionSignature && delta->preservable == 1,
        "constructor delta preserves original metadata and changes only declaring type");
    require(dn2cpp_metadata_at(deltas, Dn2CppMetadataKind::Method, sizeof(Dn2CppMethodInfo), 1) == &deltas[1],
        "constructor delta table uses descriptor stride");
    auto delta_cursor = Dn2CppMetadataTable<Dn2CppMethodInfo>::from_raw(deltas).scan(2);
    require(delta_cursor && *delta_cursor == delta, "delta scan starts at the first handle");
    ++delta_cursor;
    require(delta_cursor && (*delta_cursor).identity() == &deltas[1],
        "delta scan uses descriptor stride without changing identity");
    ++delta_cursor;
    require(!delta_cursor, "delta scan stops at its row count");
    auto image_method_handle = Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_static(image_method.bytes.data());
    auto transient_method = record(0, 0, {});
    auto transient_method_handle = Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_static(transient_method.bytes.data());
    require(dn2cpp_metadata_is_image_method(image_method_handle.identity()),
        "registered image method records may enter the invocation cache");
    require(!dn2cpp_metadata_is_image_method(transient_method_handle.identity())
        && !dn2cpp_metadata_is_image_method(delta.identity())
        && !dn2cpp_metadata_is_image_method(&original)
        && !dn2cpp_metadata_is_image_method(packed_local_fields[0].identity())
        && !dn2cpp_metadata_is_image_method(nullptr),
        "stack records, deltas, local blocks, native rows and null cannot enter the invocation cache");
    require(dn2cpp_metadata_is_image_method(
            Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_static(image_ctor.bytes.data()).identity()),
        "registered image constructor records may enter the invocation cache");
    require(!dn2cpp_metadata_is_image_method(
            Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_static(overrun_ctor.bytes.data()).identity()),
        "a record overrunning its registered extent cannot enter the invocation cache");
    for (const Record* entry : { &last_slot_ctor, &next_group_method, &final_group_method })
        require(dn2cpp_metadata_is_image_method(
                Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_static(entry->bytes.data()).identity()),
            "image method ownership crosses full, empty and partial index groups");
    require(!dn2cpp_metadata_is_image_method(
            Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_static(wrong_block_method.bytes.data()).identity()),
        "an extent from another block cannot enter the invocation cache");
    require(local_type.native() == local_type_rows && local_fields[0].native() == local_fields_rows,
        "runtime-owned metadata macros retain native rows");
    auto builtin = *packed_local_type;
    require(builtin.fieldCount == 2 && builtin.fields == packed_local_fields,
        "local block retains its tagged field-table identity");
    require(builtin.fields[0]->name == unicode && builtin.fields[0]->declaringType == &original_type
        && builtin.fields[0]->literalValue == INT64_MIN && builtin.fields[0]->metadataToken == INT32_MAX,
        "local block preserves pooled pointers and integer boundaries");
    Dn2CppObject object{ &original_type };
    require(builtin.fields[0]->getter(&object) == &object, "local function pointers remain callable");
    require(builtin.fields[0]->valueCheck(&object) == &object
        && builtin.fields[1]->valueCheck == nullptr,
        "local value checks remain callable and omitted checks remain null");
    require(builtin.fields[0]->reflectionSignature == &field_signature
        && builtin.fields[1]->reflectionSignature == nullptr,
        "local field signature descriptors preserve identity and omitted columns");
    bool pointer_refused = false;
    try { (void)dn2cpp_invoke_box_pointer(nullptr, &dn2cpp_void_type, 1); }
    catch (Dn2CppException& ex)
    {
        pointer_refused = ex.obj != nullptr && ex.obj->type == &dn2cpp_not_supported_exception_type;
        dn2cpp_exc_inflight_pop(ex.obj);
    }
    require(pointer_refused, "an image without Pointer refuses boxing with a managed exception");
    require(builtin.fields[1]->name == empty && builtin.fields[1]->attrs == 0
        && builtin.fields[1]->ilAttrs == 0x6, "local block preserves empty names and explicit zero flags");

    auto malformed = record(0, 1ULL << 3, { UINT64_MAX });
    require_rejected([&] {
        (void)*Dn2CppMetadataHandle<Dn2CppFieldInfo>::from_static(malformed.bytes.data());
    }, "out-of-range 32-bit values are rejected rather than truncated");
    check_template_refusal_rows();
    check_constructor_binding();
    check_initonly_store_refusals();
    std::puts("metadata codec boundaries OK");
    bool invoker_rejected = false;
    try { dn2cpp_throw_invoker_missing("missing metadata invoker", &invoker_rejected); }
    catch (Dn2CppInvokerMissing& ex)
    {
        invoker_rejected = ex.obj != nullptr && ex.call == &invoker_rejected
            && ex.obj->type == &dn2cpp_platform_not_supported_exception_type
            && dn2cpp_exception_hresult(ex.obj) == static_cast<int32_t>(0x80131539u);
        dn2cpp_exc_inflight_pop(ex.obj);
    }
    require(invoker_rejected, "missing invoker carries the PlatformNotSupportedException HResult");
    std::puts("metadata invoker refusal fields OK");
    check_invocation_rows();
    check_unrecorded_interface_guard();
    check_interface_method_companions();
    check_object_virtual_equality_guard();
    check_named_field_rows();
    std::fflush(stdout);
    dn2cpp_main_exit(0);
    return 0;
}
