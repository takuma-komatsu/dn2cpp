#!/usr/bin/env bash
# Default coverage reuses one full-driver binary for all aggregate assertions. Set
# DN2CPP_REFLECT_INVOKE_FULL=1 for the complete matrix and historical prefixes
# when extending a section or auditing those axes.
# MemberwiseClone parity uses safe empty strings and survives full-driver collections.
# Array.Clone calls and method groups share ICloneable dispatch without collection roots.
# Delegate.Clone class groups preserve class overrides, explicit interface distinctions and null binding.
# String and delegate ICloneable calls and method groups preserve their CLR copy identity.
# SafeHandle method groups share runtime receiver routing, callable and selected-method identity.
# Runtime-owned and intrinsic-base IDisposable slots preserve cleanup and user virtual overrides.
# Runtime-held interface slots retain reflection, serialization, task lifetime and provider dispatch.
# A parameter marker discovered through data supports instance reads through base filters.
# Reflected DateTimeOffset serialization keeps its UTC payload and offset.
# Handle-only DateTimeOffset boxes retain validation callbacks and serialization argument checks.
# Pointer and function-pointer arrays share allocation/query identity and safe reflection validation.
# Runtime-owned class method groups share direct-call dispatch and callable identity.
# Virtual delegate equality and removal retain the selected method under identical-code folding.
# Reflected events retain visibility, accessor identity, symbolic owners and guarded subscription.
# Property accessor arrays retain visibility, order, reflected handle identity and boxed invocation.
# Inherited private property accessors agree across capability, method and value queries.
# A property reports its metadata attributes, and a parameter's custom modifiers are a Type[].
# Invoke boxes a runtime-owned struct as the return type names it and checks one as an argument.
# A framework struct that only reflection boxes keeps its overrides.
# A type whose handle the runtime writes reports the attributes and base of its metadata.
# Reflected interface calls and bound delegates run on the default equality comparer,
# whose calls over objects use the IEquatable<T> of a struct.
# TypeInfo.GetDeclaredMethods with a name known only at run time and a lookup with Type.DefaultBinder
# retain the bodies they can find.
# Property enumeration hides by name and signature while preserving indexer overloads and binding flags.
# Named method enumerations retain only their selection; type-name case choices keep each known branch.
# Delegate method names select strict signatures, inherited private methods and virtual slots.
# Delegate ABI compatibility retains by-ref, pointer and function-pointer signature identity.
# Repeated array copies retain known reflection targets in unmodified slots.
# Unanchored intrinsic pointer pointees retain binding identity independently of Invoke boxing.
# Array shapes and constant nested arguments distinguish runtime pointer overloads.
# Actual array elements and constant leaves retain known type-name inequality without a Type-object cache.
# Closed public generic arguments retain family and child identity without a Type-object cache.
# Known pointee names skip incompatible runtime-generic argument and family overloads.
# Opaque generic pointees and dynamic array arguments preserve overload inequality.
# Named constructors run on existing receivers; cold initializer binds do not initialize.
# Declared static constructors expose metadata on open and closed types and run once through target-taking Invoke.
# Constructor binding fills optional arguments and accepts a prepacked or expanded parameter array.
# Direct initializer calls repeat the body, and constructor Delegate.Method faults.
# Application-derived types retain callable cold initializers from library bases.
# By-value delegate binding matches enums to their exact underlying type by name and MethodInfo.
# Canonical function-pointer descriptors preserve Invoke checks independently of binding identity.
# Unsupported by-ref referents retain distinct identities without enabling Invoke marshalling.
# Runtime-template binding substitutes full location identities while unsafe bodies and Invoke cells stay refused.
# Provably incompatible template overloads permit a fixed body without selecting a coincident wrong target.
# Runtime generic bases project local arguments through permutations and dropped parameters.
# Invoke replaces the canonical Missing singleton with recorded defaults and copies back only after success.
# A delegate constructor refuses a target whose method-load origin was lost.
# Virtual and generic virtual reflection dispatch, by-reference copy-back,
# null-bound delegates, DynamicInvoke and catchable stripped-body refusals, which a
# nested reflective call raises to the outer call as a fault of its target.
# DefaultBinder primitive widening and specificity differ from Invoke's ushort-to-char policy.
# A lookup by argument types that no parameter list names returns what DefaultBinder selects.
# Parameterless Activator binding respects constructor visibility and declared type initializers.
# new T() makes the runtime-owned classes whose constructors have no body.
# A lookup by name selects invocable rows for intrinsic types' members, bound to their call lowering.
# A lookup by name on a runtime-owned type finds a constructor, field, interface method or
# exception property that the type's own tables lack, and the found member runs.
# A lookup by name on an opaque, runtime-owned or closed intrinsic type finds its properties
# and generic methods, and refuses a field that no row reads.
# A constant name finds a member of such a type, or one it inherits, through a receiver only
# object.GetType names. Null still answers for a name the type lacks.
# Int32.GetTypeCode uses the same value directly and through a boxed reflection result.
# typeof(T).IsValueType in a runtime-template body answers for each argument the body serves.
# The metadata codec probe checks shared missing-body/invoker refusals through every entry,
# and that a stripped type's named field rows answer only an exact-name lookup.
# Generic method lookups and enumeration return one definition with stable parameter identities.
# Closed generic methods check constructor and interface constraints before reporting missing AOT code.
# Formal parameters retain their typical declaring methods, defining assembly and allocation guards.
# Open signatures and public compositions preserve formal identities without executable bodies.
# Formal constraints preserve typical type/method parameters, recursive identities and transitive interfaces.
# A closed constraint with no compiled initializer refuses RunClassConstructor instead of skipping it;
# an intrinsic one's runtime-owned statics make the call a no-op.
# A formal parameter's declaring and reflected types share the typical owner, independent of the lookup.
# Special constraints classify formal parameters; unavailable unused signatures never force eager decode.
# Generic definitions retain symbolic declared members, inherited contexts and operation guards.
# Metadata-answerable generic definitions retain formal names and special attributes.
# Formal parameters remain TypeInfo members while reporting a declaring owner and IsNested.
# A metadata-only generic definition retains closed signature types that nothing else reaches.
# Optional definition dependencies are probed without publishing partial or self-expanding layouts.
# Concrete interface dispatch traps retain signature dependencies that relation-only rows do not need.
# Completion-signature layout probes remain bounded to the original owner snapshot.
# A class first named by an abstract slot's signature retains callable attribute constructors.
# Return-parameter attributes retain metadata without bodies, and construct
# selected attributes with named arguments on native and packed definition rows.
# Type.InvokeMember binds methods, accessors, fields, default members and
# constructors with .NET's flag checks and exceptions; a custom Binder, named
# arguments, array-field indexing and a non-constant name refuse catchably.
# MethodInvoker and ConstructorInvoker over a reflected constructor transpile
# and refuse catchably.
# Reflected IntPtr.Size and UIntPtr.Size agree with their direct getters.
# Consolidated reflection-invocation gate. Merges the former reflect dynamic-use
# subset gates into one multi-section program, transpiled once against the
# tree-shaken real CoreLib and diffed exactly against real .NET. Covers:
#   MethodInfo.Invoke (instance/static, args, return boxing, void, private,
#   and target exception wrapping), the receiver, arity and argument checks
#   MethodInfo/ConstructorInfo/PropertyInfo run before the target with .NET's
#   messages and the by-value argument conversions they accept
#   (ReflectInvokeValidationSubset, which also pins that a CreateDelegate-bound
#   delegate skips those checks, that a Nullable<T> result boxes as .NET's, and
#   that a boxed built-in or a string passes the argument check for every CLR
#   interface its type implements and fails it for one it does not),
#   delegate/interface dynamic dispatch via reflection, FieldInfo.GetValue/SetValue
#   (instance/static/value-type/unbox), and a reflection-driven serializer
#   (attribute-named members + enum names).
# Also covers reflected member-handle IDENTITY (ReflectMemberIdentitySubset):
# the runtime interns Field/Method/Property/ConstructorInfo wrappers per
# metadata row like real .NET's RuntimeType member cache, so ReferenceEquals /
# virtual Equals / GetHashCode / HashSet dedup / List<MemberInfo>.Contains
# agree across repeated Get* calls — including the Newtonsoft
# GetSerializableMembers two-enumeration Contains-selection shape whose
# fresh-handle failure silently dropped every unattributed public member from
# the serialization contract (Thrive's MembraneType boot blocker).
# Two non-reflecting sections live here because the surface they exercise is the
# same "the real body reflects, so it is lowered inline" lane: ActivatorSubset
# (Activator.CreateInstance<T> / the new() constraint idiom, including fresh
# System.Object instances, intrinsic reference types and intrinsic value
# types) and EventSubset (field-like `event` += / -= / invoke, whose
# compiler-generated accessors run through Interlocked.CompareExchange, plus the
# integral Interlocked overloads).
# ReflectActivatorGenericSubset pins missing-constructor messages for closed
# generic user and intrinsic types under Activator.CreateInstance<T>().
# MemberwiseCloneSubset's section 5 is in this bucket for the CoreLib surface
# it needs, not for its theme: its SUBJECT is the runtime's instance-extent model, and
# what it asserts is that a clone of an INTRINSIC-represented reference type — a
# StringBuilder, an exception (the opaque shells, whose extent is derived from the
# ALLOCATOR's floor rather than from a stamped number), a CancellationTokenSource, a
# ThreadLocal<T>, a Type handle, a CultureInfo — has the same shallow-copy semantics
# real .NET gives. A truncated clone would still print a plausible line for most of
# them, which is why the exception rows read a field that lives PAST the header. The
# seven types dn2cpp still refuses are frozen in the reflect-types bucket
# (ReflectShallowCloneRefusalSubset); the finalizability of a clone is asserted in the
# finalizers bucket (FinalizerClonedSubset).
# GetInterfaceSubset asserts Type.GetInterface(name[, ignoreCase]) against
# real .NET: simple/namespace-qualified matching, ignoreCase folding the simple-name
# part ONLY (a wrong-cased namespace misses even under ignoreCase), closed generics
# matched by the definition's mangled simple name, AmbiguousMatchException on two
# matching rows, null on no match, ArgumentNullException on a null name. Its tail is
# a second subject: the single-attribute getters (Attribute.GetCustomAttribute, the
# CustomAttributeExtensions member and Assembly forms) throw a catchable — and
# exactly-typed — AmbiguousMatchException when a base-typed filter matches two
# attribute rows, member-level and assembly-level both.
# ReflectedTypeSubset asserts MemberInfo.ReflectedType and the
# (row, reflectedType)-keyed handle identity it forces: typeof(D).GetMethod(m) !=
# typeof(Base).GetMethod(m) for an inherited m (==, .Equals, HashSet count 2)
# while same-type queries stay ReferenceEquals-identical (the Newtonsoft Contains
# selection); plus the mint-side normalizations measured on real .NET —
# delegate.Method and GetBaseDefinition answer the DECLARING-typed instance,
# MakeGenericMethod propagates the receiver's reflected type where
# GetGenericMethodDefinition normalizes it away, a property's GetGetMethod
# inherits the property handle's reflected type, and ParameterInfo.Member is the
# very instance GetParameters was called on.
# ReflectDelegateIdentitySubset asserts Delegate.Method for IL-bound delegates:
# class and generic virtual overrides (new-slot hiders and covariant returns
# included), interface bindings over class, struct, explicit, default and
# generic implementations, array generic arguments, and exact runtime-owned
# declaring methods. Its interface section
# pins the selected method for competing plain and explicit generic bodies in
# either metadata order, and for a derived interface's override of a default
# over class, struct, inherited, typed, generic, identical-body and
# MakeGenericType receivers, and the generic virtual body a MakeGenericType
# receiver runs and reports: a derived interface's generic override and an
# inherited class generic override. Its interface generic dispatch section pins
# which body a call binds: explicit overloads through a plain and a closed generic
# interface, a plain overload beside an explicit sibling, and explicit bodies
# for an interface whose name extends the called one's or differs in arity.
# Its interface redeclaration section pins which class level supplies an
# interface body, plain and generic, for the call and Delegate.Method: a level
# listing the interface again prefers its own public method to a base's
# explicit body, a level that does not list it neither displaces the inherited
# body with a same-name method or hider nor hides a default, a subclass
# override takes the class slot the mapping chose (abstract bases included),
# and a base without the interface fills a listing level's empty slot, over
# closed generic interfaces, shared generic classes and MakeGenericType receivers.
# Its runtime-level section pins the generic virtual body a MakeGenericType
# receiver runs when one of the instantiation's own generic levels declares it,
# and the method Delegate.Method reports on that level: an override of a generic
# base's method with a base call, over a constructed and an unconstructed base,
# a two-parameter level, overrides of a non-generic base's method on the leaf and
# on a middle level (minted, or the image's own abstract type without that
# instantiation), and an interface implementation, beside a plain virtual and
# an interface method of the same instantiations and a delegate created from
# the plain virtual's reflected method row.
# LdftnLocalSubset uses hand-authored IL (gates/fixtures/ldftn-local/Program.cs
# rewrites the built sample) to store method pointers before delegate
# construction, separate ldftn from newobj with a nop or native-int conversion,
# select two targets through one local or a stack join, snapshot a loaded pointer
# before overwriting its local, store ldvirtftn, instance and int64-converted
# pointers, leave an unresolvable ldftn in code that never runs, and call a
# stored raw pointer through calli. The delegate address and method identity
# follow the selected pointer; calli keeps the raw address. Its Object MethodImpl
# section checks differently named slot bodies, inherited overrides and newslot
# hiders through delegates and callvirt. Only the stored-pointer bodies
# carry delegate tags. A local whose address is taken keeps no delegate identity,
# because a byref write would leave it stale: a delegate built from it is refused
# when transpiled, from a native-int or int64 local alike, and one built from a
# copy of it throws NotSupportedException when constructed. Address-taken locals
# beside a delegate in plain C# still transpile.
# LdftnLocalSubset's renamed-override section binds a class slot and the
# differently named MethodImpl body filling it through reflection: one delegate,
# with one hash code, alone and in a chain.
# ReflectToStringSubset asserts MethodInfo/ConstructorInfo/FieldInfo/PropertyInfo/
# ParameterInfo and CustomAttributeData signature display through typed, base, and
# object dispatch, including byref, indexer, generic-method, and attribute arguments.
# RuntimeHandleRelationSubset asserts the CLR relations of objects whose type-info
# the runtime writes by hand — the reflection objects, Assembly and Module,
# StringBuilder, Exception and the exceptions the runtime raises from real faults,
# the synchronization handles, Thread, Task, the culture wrappers — and of
# System.Array: the type test, IsAssignableFrom, BaseType chains, named interface
# membership and the invoke argument checks, then `using`, an IDisposable-typed
# Dispose and a reflected IDisposable.Dispose over the synchronization handles. The
# final section distinguishes Type, TypeInfo and runtime Type object identities,
# preserves Type clone/Object-family answers, and reads closed/open Task interfaces.
# Its greps pin the init-prologue installs those answers come from: the relation rows,
# SystemException spliced under the runtime NullReferenceException's handle, and
# SemaphoreSlim's IDisposable map.
# Mixed native/packed metadata preserves inherited members, closed generics,
# parameter identity, and interface receiver dispatch across cache eviction.
# Disabling compression forces native metadata even for explicit packed selectors.
# The emitted metadata block registry carries a packed block's constructor table
# extent, and an uncompressed image registers none.
# NoCompressMetadata and derived attributes select native owner/member metadata
# through class inheritance without changing containing types or interface users.
# NullDelegateTargetSubset checks delegate construction over a nonvirtual
# instance method: a null receiver faults when bound, before invocation.
# ReflectRouteClassSubset: a recognized lookup admits exactly the selected members;
# what the section needs beyond that is preserved explicitly in link.xml. Its
# attribute-minted section reads the attribute rows of a chain of closed generics
# that only the row before each one names: every level keeps its row, however deep
# the chain.
# ReflectBoundDelegateSubset's template accessor section binds the property
# accessors of MakeGenericType instantiations minted at run time, which are their
# template's rows: static ones open and over their first argument, instance ones
# over a receiver and over null, through every CreateDelegate overload and
# DynamicInvoke, with Delegate.Method, DeclaringType and equality per instantiation.
# ReflectInvokeValidationSubset's pointer return section boxes the unmanaged
# pointer results of Invoke and DynamicInvoke, by-ref ones included, as
# System.Reflection.Pointer and function pointers as IntPtr, and passes such a
# box to a pointer parameter only under .NET's pointer type rules: a pointer
# type counts every level, a function pointer type is its signature and calling
# convention, and a refused argument names the parameter type as .NET formats it.
# Former gates: reflect-invoke, reflect-dispatch, reflect-field-value,
# reflect-serializer, activator-subset, event-subset.
# Empty string MemberwiseClone retains a distinct reference.
# Delegate list removal, original-entry identity, real-body enumeration and GC cache.
# DelegateInvokeTargetSubset asserts that a delegate bound to another delegate's
# Invoke (a delegate-type conversion, an Invoke method group, or an ldvirtftn of
# Invoke) runs the source's invocation list: generic, multicast, by-ref,
# struct-returning, variant and headerless signatures, with .NET's Target, Method,
# DynamicInvoke and null-source answers. Its culture slots section binds class and
# interface slots, which take a literal headerless position raw. The section behind it
# calls slots whose declaration and body spell a culture differently: directly, through
# a delegate, reflection, an iterator, a comparer and a task's result.
# Null-bound delegates over a long chain or a dense cycle of receiver-forwarding
# non-virtual calls run every body .NET's do and fault where .NET's do.
# ReflectDelegateIdentitySubset's settled Object virtual section binds ToString,
# GetHashCode and Equals of an exception subclass that overrides them and of one
# that inherits those overrides: Delegate.Method names the override and its
# GetBaseDefinition Object's method, though the exception levels above carry no
# Object-member rows. A string, a boxed Int32 and an exception that overrides
# nothing inherit the member through such a level and may answer null.
# LdftnLocalSubset's renamed slot filler section binds interface and Object slots
# whose filler is a differently named MethodImpl body, an override of one or a
# newslot hider's inherited one: a delegate through the slot equals one through
# the body. A reflection binding reports the slot row and an ldvirtftn one the
# body, and each hashes by the method it reports, on MakeGenericType
# instantiations and through a variant instantiation of the slot's interface.
# StrippedOverrideRefusals runs the stripped-body refusals in an image of their
# own, so no other section can compile the CoreLib overrides they need stripped.
# There a late-bound call through a base override's generic row runs the
# receiver's override a call site compiled, reached before or after that row's
# dispatcher.
# ReflectBindOnly makes CreateDelegate its program's only reflection call: the
# binding alone reaches each bound body and the types its delegate type names,
# and a bound StartNew keeps the queue the custom scheduler it is given needs.
# UnboxedStructBindOnly binds methods returning or writing back a struct the image
# never boxes, through a delegate type nothing allocates: the bound calls run as
# .NET's do, and MethodInfo.Invoke of such a method refuses before it runs.
# AdmissionFiltersOnly admits no body its recorded filters exclude: a named-argument
# setter under an attribute data read, a same-named field under GetMember's
# MemberTypes.Method, a non-public accessor under an accessor read without nonPublic.
# Template signature projections and constructed open methods retain selected
# attributes without admitting their member bodies or executable closed owners.
# Template planning applies method signatures, property return types and field lookup flags.
# Assembly alternatives keep each known receiver, including array element assemblies.
# Template lookups select the nearest hidden method through execution and generic projection.
# Named delegate binding selects private base methods by name and arity. A known
# Type passed to the static binding overload also retains its AllMethods contract.
# Referenced library bases obey the same selection with and without ILDiet.
# RecognizedReflectionOnly runs every recognized reflection API family and summary
# value form with no preserve, over application and ReflectReturnLib targets: no
# unrecognized-site row names it, an application overload or name no site selects
# keeps its metadata row but compiles no body, and neither the library overload a
# typed lookup's default binder passes over nor the static a name-only lookup's
# nearer one hides compiles a body. A type or member held across await or yield keeps
# its targets.
# ReflectFrameworkBind's last section passes Pointer boxes between methods of the
# application and ReflectReturnLib whose function pointer types name each one's
# same-named types: a box over one assembly's type is refused for a parameter over
# the other's with .NET's ArgumentException.
# Same-module TypeDef-parent MemberRefs bind overloads, instance and generic
# methods; closed generic owners retain their TypeSpec identity.
# Singular field, method and property lookups fold case only under IgnoreCase;
# case collisions remain ambiguous after the requested signature filters,
# except that a shared class public accessor slot hides the later property row.
# Object-family enumeration includes inherited metadata answers under binding flags.
# Pointer field accessors box and validate unmanaged/function addresses with
# packed and native metadata, preserving static-readonly accessor refusal order.
# Array.Initialize on an erased receiver runs explicit struct constructors in framework-named libraries.
# Unused definition signatures may omit unloaded generic layout dependencies;
# loaded dependencies retain their closed types, and body-required layouts still fail.
# Open definition signatures retain their rows without requiring their base's field layout.
# An opaque exception's missing ToString row cannot hide inherited Object delegate methods.
source "$(dirname "$0")/_common.sh"
case "${DN2CPP_REFLECT_INVOKE_FULL:-0}" in
    0|1) DN2CPP_REFLECT_INVOKE_FULL=${DN2CPP_REFLECT_INVOKE_FULL:-0} ;;
    *) echo 'DN2CPP_REFLECT_INVOKE_FULL must be 0 or 1' >&2; exit 1 ;;
esac
DN2CPP_GATE_EXTRA_CONTEXT="${DN2CPP_GATE_EXTRA_CONTEXT:-}|reflect-invoke-full:$DN2CPP_REFLECT_INVOKE_FULL"
if [ "$DN2CPP_REFLECT_INVOKE_FULL" = 1 ]; then
    echo 'reflection coverage: full option matrix and prefix replays'
else
    echo 'reflection coverage: full-driver parity and shared-binary assertions'
    echo 'reflection isolated option and route matrices: skipped (not selected); not counted as passed'
fi
# Task cache storage comparisons use CoreLib IL in every CLR oracle.
export DOTNET_ReadyToRun=0
DN2CPP_GATE_EXTRA_CONTEXT="${DN2CPP_GATE_EXTRA_CONTEXT:-}|clr-oracle:DOTNET_ReadyToRun=0|reflection-measure:${DN2CPP_REFLECTION_MEASURE:-}|existing-constructor-prefix:${DN2CPP_BEFORE_EXISTING_CONSTRUCTOR:-}|cold-activator-prefix:${DN2CPP_BEFORE_COLD_ACTIVATOR:-}|delegate-method-prefix:${DN2CPP_BEFORE_DELEGATE_METHOD:-}|ldftn-local-prefix:${DN2CPP_BEFORE_LDFTN_LOCAL:-}|invoke-validation-prefix:${DN2CPP_BEFORE_INVOKE_VALIDATION:-}|runtime-handle-relations-prefix:${DN2CPP_BEFORE_RUNTIME_HANDLE_RELATIONS:-}"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|interface-selection-prefix:${DN2CPP_BEFORE_INTERFACE_SELECTION:-}|interface-redeclaration-prefix:${DN2CPP_BEFORE_INTERFACE_REDECLARATION:-}|runtime-level-gvm-prefix:${DN2CPP_BEFORE_RUNTIME_LEVEL_GVM:-}"
DN2CPP_GATE_EXTRA_CONTEXT="${DN2CPP_GATE_EXTRA_CONTEXT:-}|typedef-memberref-prefix:${DN2CPP_BEFORE_TYPEDEF_MEMBERREF:-}|primitive-binder-prefix:${DN2CPP_BEFORE_PRIMITIVE_BINDER:-}|optional-arguments-prefix:${DN2CPP_BEFORE_OPTIONAL_ARGUMENTS:-}"
DN2CPP_GATE_EXTRA_INPUTS="${DN2CPP_GATE_EXTRA_INPUTS:-} gates/_ordinary-reflection.sh gates/reflection-gate-inputs.py gates/fixtures/check-recognized-sibling-rows.py samples/dotnet/ReflectFrameworkBind/Program.cs samples/dotnet/ReflectFrameworkBindLib/FrameworkBinder.cs samples/dotnet/ReflectInvoke/OrdinaryAmbiguousMatchSubset.cs samples/dotnet/ReflectInvoke/OrdinaryReflectionLeaves.csproj samples/dotnet/ReflectInvoke/OrdinaryReflectionLeavesProgram.cs samples/dotnet/ReflectInvoke/OrdinaryWideLookupSubset.cs samples/dotnet/ReflectInvoke/ReflectBindOnly.csproj samples/dotnet/ReflectInvoke/ReflectBindOnlyProgram.cs samples/dotnet/ReflectInvoke/ReflectFieldValidationSubset.cs samples/dotnet/ReflectInvoke/ReflectInvoke.csproj samples/dotnet/ReflectInvoke/ReflectMetadataMeasureSubset.cs samples/dotnet/ReflectInvoke/ReflectionMethodGroupsOnly.csproj samples/dotnet/ReflectInvoke/ReflectionMethodGroupsOnlyProgram.cs samples/dotnet/ReflectInvoke/StrippedOverrideRefusals.csproj samples/dotnet/ReflectInvoke/StrippedOverrideRefusalsProgram.cs samples/dotnet/ReflectInvoke/keep-field-initializers.xml samples/dotnet/ReflectInvoke/keep-method-groups.xml samples/dotnet/ReflectInvoke/keep-name-bind-overloads.xml samples/dotnet/ReflectInvoke/keep-event-other-methods.xml"
DN2CPP_GATE_EXTRA_CONTEXT="${DN2CPP_GATE_EXTRA_CONTEXT:-}|ordinary-reflection-leaves-v1|runtime-member-attributes-prefix:${DN2CPP_BEFORE_RUNTIME_MEMBER_ATTRIBUTES:-}|runtime-return-modifiers-prefix:${DN2CPP_BEFORE_RUNTIME_RETURN_MODIFIERS:-}"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|reflection-dispatch-v1|dispatch-prefix:${DN2CPP_BEFORE_REFLECTION_DISPATCH:-}|attribute-minted-prefix:${DN2CPP_BEFORE_ATTRIBUTE_MINTED:-}|template-accessors-prefix:${DN2CPP_BEFORE_TEMPLATE_ACCESSORS:-}|pointer-returns-prefix:${DN2CPP_BEFORE_POINTER_RETURNS:-}|delegate-invoke-targets-prefix:${DN2CPP_BEFORE_DELEGATE_INVOKE_TARGETS:-}|null-bound-chains-prefix:${DN2CPP_BEFORE_NULL_BOUND_CHAINS:-}|renamed-slot-bindings-prefix:${DN2CPP_BEFORE_RENAMED_SLOT_BINDINGS:-}|settled-object-virtual-prefix:${DN2CPP_BEFORE_SETTLED_OBJECT_VIRTUAL:-}|renamed-slot-fillers-prefix:${DN2CPP_BEFORE_RENAMED_SLOT_FILLERS:-}"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|singular-member-lookups:folding,ambiguity,typed,inheritance|singular-member-prefix:before-singular-member-lookups"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|return-parameter-attributes:packed-definition,native|return-parameter-prefix:before-return-parameter-attributes"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|inherited-gvm-remedy-v1|inherited-gvm-remedy-env:${DN2CPP_INHERITED_GVM_REMEDY:-}|inherited-gvm-remedy-replay:no-ildiet,base-link,actual-xml|stripped-class-remedy-wrapper-v1|stripped-class-remedy-argv:class-remedies|stripped-interface-remedy-wrapper-v1|stripped-interface-remedy-argv:interface-remedies|interface-remedy-prefix-argv:before-interface-remedy-rows|stripped-overrides:${DN2CPP_STRIPPED_OVERRIDES:-}|library-struct-prefix:${DN2CPP_BEFORE_LIBRARY_STRUCT_RETURN:-}|function-pointer-identity-prefix:${DN2CPP_BEFORE_FUNCTION_POINTER_IDENTITY:-}"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|pointer-fields-prefix:${DN2CPP_BEFORE_POINTER_FIELDS:-}|object-methods-prefix-argv:before-object-method-enumeration|property-accessors-prefix-argv:before-property-accessors|property-hiding-prefix-argv:before-property-hiding"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|constructor-messages-prefix-argv:before-constructor-messages"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|generic-activator-messages-prefix-argv:before-generic-activator-messages"
DN2CPP_GATE_EXTRA_INPUTS="$DN2CPP_GATE_EXTRA_INPUTS samples/dotnet/ReflectInvoke/link.xml samples/dotnet/ReflectFrameworkBind/link.xml samples/dotnet/ReflectFrameworkBind/keep-library-override.xml samples/dotnet/ReflectInvoke/keep-object-methods.xml"
DN2CPP_GATE_EXTRA_INPUTS="$DN2CPP_GATE_EXTRA_INPUTS samples/dotnet/ReflectInvoke/RecognizedReflectionOnly.csproj samples/dotnet/ReflectInvoke/RecognizedReflectionOnlyProgram.cs samples/dotnet/ReflectReturnLib/ReflectReturnLib.csproj samples/dotnet/ReflectReturnLib/RecognizedTargets.cs"
DN2CPP_GATE_EXTRA_INPUTS="$DN2CPP_GATE_EXTRA_INPUTS samples/dotnet/ReflectReturnLib/ConstructorBindingTargets.cs samples/dotnet/ReflectReturnLib/SelectionTargets.cs"
DN2CPP_GATE_EXTRA_INPUTS="$DN2CPP_GATE_EXTRA_INPUTS samples/dotnet/ReflectInvoke/ReflectPointerFieldsOnly.csproj samples/dotnet/ReflectInvoke/ReflectPointerFieldsPreserved.csproj samples/dotnet/ReflectInvoke/ReflectPointerFieldsOnlyProgram.cs samples/dotnet/ReflectInvoke/keep-pointer-field.xml samples/dotnet/ReflectReturnLib/PointerFields.cs"
DN2CPP_GATE_EXTRA_INPUTS="$DN2CPP_GATE_EXTRA_INPUTS samples/dotnet/ReflectInvoke/UnboxedStructBindOnly.csproj samples/dotnet/ReflectInvoke/UnboxedStructBindOnlyProgram.cs"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|unboxed-struct-invoke-argv:invoke"
DN2CPP_GATE_EXTRA_INPUTS="$DN2CPP_GATE_EXTRA_INPUTS samples/dotnet/ReflectInvoke/AdmissionFiltersOnly.csproj samples/dotnet/ReflectInvoke/AdmissionFiltersOnlyProgram.cs samples/dotnet/ReflectInvoke/keep-admission-bindings.xml"
DN2CPP_GATE_EXTRA_INPUTS="$DN2CPP_GATE_EXTRA_INPUTS samples/dotnet/ReflectReturnLib/NamedBindingTargets.cs"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|library-bindings-prefix-argv:before-library-bindings|typeinfo-declared-methods-prefix-argv:before-typeinfo-declared-methods"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|metadata-projections-prefix-argv:before-metadata-projections|written-generic-arguments-prefix-argv:before-written-generic-arguments"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|selection-filters-prefix-argv:before-selection-filters"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|reflection-alternatives-prefix-argv:before-reflection-alternatives"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|public-type-predicates-prefix-argv:before-public-type-predicates|memberinfo-managed-constructor|module-attribute-data"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|invoke-member-prefix-argv:before-invoke-member|invoke-member-boundary-argv:invoke-member-boundaries"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|type-initializer-prefix-argv:before-type-initializers"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|constructor-arguments-prefix-argv:before-constructor-arguments"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|activator-static-lookup-prefix-argv:before-activator-static-lookup"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|intrinsic-selected-members-prefix-argv:before-intrinsic-selected-members"

gate_python -c 'pass' >/dev/null
source gates/_reflect-invoke-inputs.sh
DN2CPP_GATE_EXTRA_INPUTS="$DN2CPP_GATE_EXTRA_INPUTS gates/_reflect-invoke-inputs.sh gates/reflection-gate-inputs.py gates/fixtures/reflection-gate-inputs.sh gates/fixtures/reflection-gate-inputs-test.py"
source gates/_delegate-identity.sh
source gates/_reflection-signature-types.sh
source gates/_headerless-reference-identity.sh
source gates/_formal-constraint-metadata.sh
source gates/_reflected-events.sh
source gates/_runtime-template-bindings.sh
source gates/_pointer-array-types.sh
source gates/_runtime-lifetime-interfaces.sh
DN2CPP_GATE_EXTRA_CONTEXT="${DN2CPP_GATE_EXTRA_CONTEXT:-}|boxed-type-handle-prefix:before-boxed-type-handle"
runtime_held_interface_asserts() {
    local output="$1" attributes="${2:-0/False}" line route output_file
    local prefixes=() reflection_expected_lines=()
    reflection_assert_lines "$output" 1 \
        '== runtime-held interface calls ==' 'runtime-held interface calls end' \
        '== boxed runtime type handle serialization ==' 'boxed runtime type handle serialization end' \
        'boxed type handle empty=PlatformNotSupportedException' \
        'boxed type handle populated=PlatformNotSupportedException' \
        'attributes type=1/True/True' 'attributes method=1/True/True' \
        'attributes constructor=1/True/True' 'attributes field=1/True/True' \
        'attributes property=1/True/True' 'attributes event=1/True/True' \
        'attributes parameter=1/True/True' \
        'reflect single=Number/Echo/Echo/Value/Value' 'reflect arrays=1/5/1/1/9' \
        'reflect type identities=True/True/True' \
        'serialize plain=completed' 'serialize bcl=completed' 'serialize argument=completed' \
        'serialize argument parameter=value' 'serialize inherited user=completed' 'serialize user=37' \
        'serialize raised DivideByZeroException=completed' 'serialize StringBuilder=completed' \
        'serialize builder payload=2147483647/True/runtime-held/0' 'serialize builder null=info' \
        'serialize Assembly=PlatformNotSupportedException' 'serialize Decimal=completed' 'serialize DateTime=completed' \
        'task cold=True/False/False' 'task handle cold=True/False' \
        'task completed=True/True/False/True/True' 'task disposed=ObjectDisposedException/ObjectDisposedException' \
        'task generic cold=True/False' 'task generic completed=23/True' \
        'task source cold=True/False' 'task source completed=31/True' 'task source disposed=ObjectDisposedException' \
        'task faulted=True/False/True/True' 'task faulted disposed=ObjectDisposedException' \
        'task canceled=True/False/True/True' 'task canceled disposed=ObjectDisposedException' \
        'task incomplete dispose=InvalidOperationException' 'task closed handle=True/ObjectDisposedException' \
        'task closed handle disposed=ObjectDisposedException' 'task factory completed=True/True/False/True' \
        'task factory disposed=True/True/True' 'task cached bool=True/True/True/True' 'task cached int=0/True/True/True' \
        'task uncached int=31/ObjectDisposedException/ObjectDisposedException' 'task continuation cold=True/True/False' \
        'task continuation completed=True/True/True/42' 'task continuation disposed=ObjectDisposedException/ObjectDisposedException' \
        'task delay timed=True/True/True' 'task await untimed=True/True/43' \
        'task delay waitany=0/True/True' \
        'valuetask default int=True/True/True' 'valuetask cached bool=True/True/True' 'valuetask cached int=True/True/True' \
        'valuetask uncached int=True/ObjectDisposedException/ObjectDisposedException' 'valuetask null string=True/True/True' \
        'valuetask value string=True/ObjectDisposedException/ObjectDisposedException' \
        'valuetask value object=True/ObjectDisposedException/ObjectDisposedException' 'valuetask default reference=True/True/True' \
        'valuetask default struct reference=True/ObjectDisposedException/ObjectDisposedException' \
        'clone culture=True/./~' 'clone number=True/./:' 'clone text=True/,/CLONE' 'clone date=True///!' \
        'text deserialization=PlatformNotSupportedException' 'deserialization callbacks=,/12.5' \
        'compare deserialization before=True' 'compare deserialization null=completed/True' \
        'compare deserialization sender=completed/True' \
        'binary integer counts=4/10' 'binary integer bytes=True/4/FFFFFEFE/True/4/FEFEFFFF' \
        'binary integer short=False/0' 'convertible metadata=17/True' 'convertible invoke=Int32/65/65' \
        'provider valid=12~5/True/2/True' 'provider integer=minus12/3/True' \
        'provider wrong=12.5/True/2/True' 'provider null=1,234.0/True/2/True' 'provider exception=provider fault' \
        'provider boxed formattable=12~5/1' 'provider composite=number=12~5;integer=1,234~0/2' \
        'provider boxed ignored=12/12/0012/000C/00001100/0' 'provider boxed negative=minus12/minus0012/2' \
        'provider composite default=default=minus12;empty=12~5/2'
    for line in 'valuetask sync task=' 'valuetask sync task cached int=' 'valuetask sync task uncached int=' \
        'valuetask sync valuetask=' 'valuetask sync valuetask cached int=' 'valuetask sync valuetask uncached int=' \
        'valuetask suspended task=' 'valuetask suspended task int=' \
        'valuetask suspended valuetask=' 'valuetask suspended valuetask int='; do
        prefixes+=("$line")
    done
    for route in from-result value sync; do
        for line in empty 'padded default' 'padded zero' 'padded value' \
            'nested default' 'nested zero' 'nested value' 'nested negative zero' \
            'float zero' 'float negative zero' 'enum default' 'enum value' 'nullable null' 'nullable value' \
            'parallel loop default' 'dependent handle default' 'parallel wrapper default' 'dependent wrapper default' \
            'explicit storage zero' 'explicit storage value' 'sequential storage zero' 'sequential storage value' \
            'alignment storage zero' 'alignment storage value' \
            'date offset default' 'date offset storage zero' 'date offset storage value' \
            'empty storage zero' 'empty storage value' 'yield awaiter storage zero' 'yield awaiter storage value'; do
            prefixes+=("valuetask cache $route $line=")
        done
    done
    for line in explicit sequential alignment; do
        prefixes+=("task cache $line fields=")
    done
    for line in empty padded nested; do
        prefixes+=("valuetask yielded cache $line=")
    done
    reflection_assert_prefixes "$output" 1 "${prefixes[@]}"
    reflection_expected_lines=()
    for line in assembly module; do
        reflection_expected_lines+=("attributes $line=$attributes/True")
    done
    reflection_assert_lines "$output" any "${reflection_expected_lines[@]}"
}

runtime_held_interface_prefix_asserts() {
    local out="$1" axis
    for axis in dotnet native; do
        if [ "$axis" = dotnet ]; then
            if reflection_full_profile; then
                gate_capture_ok "$out/runtime-held-before.$axis" reflection_oracle "$_CG_APP" before-runtime-held-interfaces
            fi
            gate_capture_ok "$out/runtime-held-full.$axis" reflection_oracle "$_CG_APP"
        else
            if reflection_full_profile; then
                gate_capture_ok "$out/runtime-held-before.$axis" run_bounded "$out/ReflectInvoke$EXE_EXT" before-runtime-held-interfaces
            fi
            gate_capture_ok "$out/runtime-held-full.$axis" reflection_native_full "$out" ReflectInvoke
        fi

        if reflection_full_profile; then
            gate_output select "$out/runtime-held-full.$axis.stdout" "$out/runtime-held-prefix.$axis.stdout" --before '== runtime-held interface calls ==' --policy crlf \
                --compare-exact "$out/runtime-held-before.$axis.stdout"
        fi
        runtime_held_interface_asserts "$out/runtime-held-full.$axis.stdout"
    done
    if reflection_full_profile; then
        gate_output compare "$out/runtime-held-before.native.stdout" "$out/runtime-held-before.dotnet.stdout"
    fi
}

runtime_held_interface_diff_axes() {
    local core_definition asserts_definition axis runtime_held_identity_only=false runtime_held_convertible_only=false
    local runtime_held_project=RuntimeHeldInterfacesOnly runtime_held_convertible_route=direct runtime_held_reflected_value_only=false
    local runtime_held_handle_value_only=false
    local flags=()
    core_definition=$(declare -f _corelib_gate_core)
    asserts_definition=$(declare -f gate_extra_asserts || true)
    _corelib_gate_core() {
        local project="$1" out="$2"
        shift 2
        _CG_OUT="$out"
        _CG_CORELIB=$(locate_corelib)
        _CG_EXTRA_REFERENCE_INPUTS=()
        reflection_build_once samples/dotnet/ReflectInvoke/RuntimeHeldInterfacesOnly.csproj "$out/app" \
            -p:RuntimeHeldProviderIdentityOnly="$runtime_held_identity_only" -p:RuntimeHeldReflectionOnly=false \
            -p:RuntimeHeldConvertibleProviderOnly="$runtime_held_convertible_only" \
            -p:RuntimeHeldConvertibleProviderRoute="$runtime_held_convertible_route" \
            -p:RuntimeHeldReflectedValueOnly="$runtime_held_reflected_value_only" \
            -p:RuntimeHeldHandleValueOnly="$runtime_held_handle_value_only"
        _CG_APP="$out/app/$project.dll"
        invoke_cli "$_CG_APP" -r "$_CG_CORELIB" "$@" -o "$out"
    }
    gate_extra_asserts() {
        local out="$1" axis label="$runtime_held_convertible_route"
        gate_capture_ok "$out/runtime-held.raw.dotnet" reflection_oracle "$_CG_APP"
        gate_capture_ok "$out/runtime-held.raw.native" reflection_native_full "$out" RuntimeHeldInterfacesOnly
        for axis in dotnet native; do
            gate_output view "$out/runtime-held.raw.$axis.stdout" "$out/runtime-held.$axis.stdout" --policy crlf
        done
        if [ "$runtime_held_identity_only" = true ]; then
            reflection_assert_lines "$out/runtime-held.raw.native.stdout" any \
                'unused provider identity=True/True' \
                'unused provider unrelated numeric=12.5/-12/23' \
                'unused provider convertible metadata=Int32/17' \
                'unused exception metadata=True'
            if grep -Eq 'UnusedException_GetObjectData_m[0-9]+[[:space:]]*\(' "$out/generated.h" "$out"/generated*.cpp; then
                echo 'FAIL: an unallocated exception retained an unused serialization body' >&2
                return 1
            fi
            if grep -Eq 'UnusedProvider_GetFormat_m[0-9]+[[:space:]]*\(' "$out/generated.h" "$out"/generated*.cpp; then
                echo 'FAIL: provider identity or unrelated numeric formatting retained an unused GetFormat body' >&2
                return 1
            fi
        elif [ "$runtime_held_convertible_only" = true ]; then
            if [ "$label" = direct ]; then label=only; fi
            for axis in dotnet native; do
                test "$(grep -Ec "^provider convertible $label=" "$out/runtime-held.$axis.stdout")" = 1 \
                    || { echo "FAIL: standalone convertible provider witness missing or repeated: $axis/$label" >&2; return 1; }
            done
        elif [ "$runtime_held_reflected_value_only" = true ] || [ "$runtime_held_handle_value_only" = true ]; then
            for axis in dotnet native; do
                reflection_assert_lines "$out/runtime-held.raw.$axis.stdout" 1 \
                    '== handle-only DateTimeOffset callbacks ==' \
                    'handle-only DateTimeOffset callback=completed' \
                    'handle-only DateTimeOffset null serialization=ArgumentNullException/info' \
                    'handle-only DateTimeOffset callbacks end'
                if [ "$axis" = dotnet ]; then
                    gate_capture_ok "$out/handle-value-before.$axis" reflection_oracle "$_CG_APP" before-handle-value
                else
                    gate_capture_ok "$out/handle-value-before.$axis" run_bounded "$out/RuntimeHeldInterfacesOnly$EXE_EXT" before-handle-value
                fi
                gate_output select "$out/runtime-held.raw.$axis.stdout" "$out/handle-value-prefix.$axis.stdout" --before '== handle-only DateTimeOffset callbacks ==' --policy crlf \
                    --compare-exact "$out/handle-value-before.$axis.stdout"
            done
            if [ "$runtime_held_handle_value_only" = true ]; then
                return
            fi
            for axis in dotnet native; do
                printf '%s\n' 'reflected DateTime serialization=completed' 'reflected Decimal callback=completed' > "$out/runtime-held-prefix.expected"
                gate_output prefix "$out/runtime-held.raw.$axis.stdout" "$out/runtime-held-prefix.expected" --policy crlf
                for label in 'reflected DateTime serialization=completed' 'reflected Decimal callback=completed' \
                        '== reflected DateTimeOffset serialization ==' 'reflected DateTimeOffset serialization end'; do
                    gate_output witness "$out/runtime-held.raw.$axis.stdout" "$label" --count 1 --policy crlf \
                        || { echo "FAIL: reflected runtime value witness missing or repeated: $axis/$label" >&2; return 1; }
                done
                for minutes in 0 90 -330; do
                    gate_output match-record "$out/runtime-held.raw.$axis.stdout" \
                        "reflected DateTimeOffset offset=$minutes:ticks=[0-9]+:utc=True:kind=Unspecified:minutes=$minutes" --policy crlf --count 1 \
                        || { echo "FAIL: DateTimeOffset serialization changed its UTC payload or offset: $axis/$minutes" >&2; return 1; }
                done
            done
        else
            runtime_held_interface_asserts "$out/runtime-held.raw.dotnet.stdout" 1/True
            runtime_held_interface_asserts "$out/runtime-held.raw.native.stdout" 1/True
            for axis in dotnet native; do
                if [ "$axis" = dotnet ]; then
                    gate_capture_ok "$out/handle-before.$axis" reflection_oracle "$_CG_APP" before-boxed-type-handle
                else
                    gate_capture_ok "$out/handle-before.$axis" run_bounded "$out/RuntimeHeldInterfacesOnly$EXE_EXT" before-boxed-type-handle
                fi
                gate_output select "$out/runtime-held.raw.$axis.stdout" "$out/handle-prefix.$axis.stdout" --before '== boxed runtime type handle serialization ==' --policy crlf \
                    --compare-exact "$out/handle-before.$axis.stdout"
            done
        fi
    }
    local axes=(default trimmed unshared ildiet identity identity-trimmed convertible convertible-ildiet
        convertible-group convertible-group-ildiet convertible-reflected convertible-reflected-ildiet
        convertible-reflected-delegate convertible-reflected-delegate-ildiet
        convertible-to-type convertible-to-type-ildiet reflected-values reflected-values-ildiet
        handle-values handle-values-ildiet handle-values-trimmed handle-values-unshared)
    if ! reflection_full_profile; then
        axes=(default identity convertible-reflected-delegate-ildiet reflected-values handle-values-trimmed)
    fi
    for axis in "${axes[@]}"; do
        flags=(--no-ildiet)
        runtime_held_identity_only=false
        runtime_held_convertible_only=false
        runtime_held_convertible_route=direct
        runtime_held_reflected_value_only=false
        runtime_held_handle_value_only=false
        case "$axis" in
            trimmed) flags+=(--reflection-trim-level conservative) ;;
            unshared) flags+=(--no-shared-generics) ;;
            ildiet) flags=() ;;
            identity) runtime_held_identity_only=true ;;
            identity-trimmed) runtime_held_identity_only=true; flags+=(--reflection-trim-level conservative) ;;
            convertible) runtime_held_convertible_only=true ;;
            convertible-ildiet) runtime_held_convertible_only=true; flags=() ;;
            convertible-group) runtime_held_convertible_only=true; runtime_held_convertible_route=group ;;
            convertible-group-ildiet) runtime_held_convertible_only=true; runtime_held_convertible_route=group; flags=() ;;
            convertible-reflected) runtime_held_convertible_only=true; runtime_held_convertible_route=reflected ;;
            convertible-reflected-ildiet) runtime_held_convertible_only=true; runtime_held_convertible_route=reflected; flags=() ;;
            convertible-reflected-delegate) runtime_held_convertible_only=true; runtime_held_convertible_route=reflected-delegate ;;
            convertible-reflected-delegate-ildiet) runtime_held_convertible_only=true; runtime_held_convertible_route=reflected-delegate; flags=() ;;
            convertible-to-type) runtime_held_convertible_only=true; runtime_held_convertible_route=to-type ;;
            convertible-to-type-ildiet) runtime_held_convertible_only=true; runtime_held_convertible_route=to-type; flags=() ;;
            reflected-values) runtime_held_reflected_value_only=true ;;
            reflected-values-ildiet) runtime_held_reflected_value_only=true; flags=() ;;
            handle-values) runtime_held_handle_value_only=true ;;
            handle-values-ildiet) runtime_held_handle_value_only=true; flags=() ;;
            handle-values-trimmed) runtime_held_handle_value_only=true; flags+=(--reflection-trim-level conservative) ;;
            handle-values-unshared) runtime_held_handle_value_only=true; flags+=(--no-shared-generics) ;;
        esac
        [[ "$axis" == *trimmed ]] || flags+=(--reflection-trim-level none)
        case "$axis" in
            default|trimmed|unshared|ildiet)
                flags+=(--link-xml samples/dotnet/ReflectInvoke/keep-runtime-held-attributes.xml) ;;
        esac
        DN2CPP_STRICT_COMPLETION=1 DN2CPP_OUT_SUFFIX="-runtime-held-$axis" \
            DN2CPP_GATE_EXTRA_CONTEXT="${DN2CPP_GATE_EXTRA_CONTEXT:-}|runtime-held-axis:$axis|strict-completion" \
            corelib_diff_gate "$runtime_held_project" ${flags[@]+"${flags[@]}"}
    done
    eval "$core_definition"
    if [ -n "$asserts_definition" ]; then
        eval "$asserts_definition"
    else
        unset -f gate_extra_asserts
    fi
}
DN2CPP_GATE_EXTRA_INPUTS="${DN2CPP_GATE_EXTRA_INPUTS:-} samples/dotnet/ReflectInvoke/RuntimeHeldInterfacesSubset.cs samples/dotnet/ReflectInvoke/RuntimeHeldConvertibleProviderSubset.cs samples/dotnet/ReflectInvoke/RuntimeHeldReflectedValueSubset.cs samples/dotnet/ReflectInvoke/RuntimeHeldInterfacesOnly.csproj samples/dotnet/ReflectInvoke/RuntimeHeldInterfacesOnlyProgram.cs samples/dotnet/ReflectInvoke/keep-runtime-held-attributes.xml"
DN2CPP_GATE_EXTRA_CONTEXT="${DN2CPP_GATE_EXTRA_CONTEXT:-}|runtime-held-interface:default,trimmed,unshared,ildiet,provider-identity,provider-identity-trimmed,convertible,convertible-ildiet,convertible-group,convertible-group-ildiet,convertible-reflected,convertible-reflected-ildiet,convertible-reflected-delegate,convertible-reflected-delegate-ildiet,convertible-to-type,convertible-to-type-ildiet,reflected-values,reflected-values-ildiet|runtime-held-prefix:before-runtime-held-interfaces|provider-identity-build:RuntimeHeldProviderIdentityOnly=true|runtime-held-reflection-build:RuntimeHeldReflectionOnly=false|runtime-held-convertible-build:RuntimeHeldConvertibleProviderOnly=true|runtime-held-convertible-route:direct,group,reflected,reflected-delegate,to-type|runtime-held-reflected-value-build:RuntimeHeldReflectedValueOnly=true|runtime-held-isolated-assembly-attributes:RUNTIME_HELD_ASSEMBLY_ATTRIBUTES|runtime-held-only:${DN2CPP_RUNTIME_HELD_ONLY:-}"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|reflected-datetimeoffset-serialization:0,90,-330|reflected-values-prefix:DateTime,Decimal|handle-datetimeoffset-callback:default,ildiet,trimmed,unshared|handle-value-prefix:before-handle-value|runtime-held-handle-value-build:RuntimeHeldHandleValueOnly=true"
if [ "${DN2CPP_RUNTIME_HELD_ONLY:-}" = 1 ]; then
    runtime_held_interface_diff_axes
    exit 0
fi
DN2CPP_GATE_EXTRA_INPUTS="${DN2CPP_GATE_EXTRA_INPUTS:-} samples/dotnet/ReflectInvoke/ArrayCloneInterfaceSubset.cs samples/dotnet/ReflectInvoke/ArrayCloneReflectionOnlySubset.cs"
DN2CPP_GATE_EXTRA_CONTEXT="${DN2CPP_GATE_EXTRA_CONTEXT:-}|array-clone:typed,erased,constrained,constrained-unshared,interface-group,class-group,alias,null,trimmed,unshared,reflected,md,md-unshared|array-clone-prefix:before-array-clone-interfaces"
DN2CPP_GATE_EXTRA_INPUTS="$DN2CPP_GATE_EXTRA_INPUTS gates/_runtime-lifetime-interfaces.sh samples/dotnet/ReflectInvoke/RuntimeLifetimeInterfacesOnly.csproj samples/dotnet/ReflectInvoke/RuntimeLifetimeInterfacesOnlyProgram.cs samples/dotnet/ReflectInvoke/DelegateCloneFieldTypeSubset.cs"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|runtime-lifetime-disposal:isolated,trimmed,unshared|runtime-lifetime-prefix:before-runtime-lifetime-interfaces"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|safehandle-method-groups:isolated,trimmed,unshared|safehandle-prefix:before-safehandle-method-groups"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|clone-interfaces:isolated,trimmed,unshared|clone-prefix:before-runtime-clone-interfaces"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|delegate-clone-class:isolated,override-only,reflection-created,field-type-created,native-created,trimmed,unshared,rewritten-slots|delegate-clone-class-prefix:before-delegate-clone-class-groups"
DN2CPP_GATE_EXTRA_INPUTS="${DN2CPP_GATE_EXTRA_INPUTS:-} gates/_pointer-array-types.sh samples/dotnet/ReflectInvoke/PointerArrayTypesOnly.csproj samples/dotnet/ReflectInvoke/PointerArrayTypesOnlyProgram.cs"
DN2CPP_GATE_EXTRA_CONTEXT="${DN2CPP_GATE_EXTRA_CONTEXT:-}|pointer-array-layout:packed,native,uncompressed,trimmed,unshared|pointer-array-prefix-argv:before-pointer-array-types"
DN2CPP_GATE_EXTRA_INPUTS="${DN2CPP_GATE_EXTRA_INPUTS:-} gates/_reflection-signature-types.sh gates/_headerless-reference-identity.sh samples/dotnet/ReflectInvoke/ReflectionSignatureTypesOnly.csproj samples/dotnet/ReflectInvoke/keep-signature-shapes.xml"
DN2CPP_GATE_EXTRA_CONTEXT="${DN2CPP_GATE_EXTRA_CONTEXT:-}|signature-type-query:packed,native,uncompressed,trimmed,unshared|signature-prefix-argv:before-reflection-signature-types|generic-signature-prefix-argv:before-generic-signature-arguments"
DN2CPP_GATE_EXTRA_INPUTS="$DN2CPP_GATE_EXTRA_INPUTS gates/_delegate-identity.sh gates/fold-delegate-fixture.py samples/dotnet/ReflectInvoke/DelegateVirtualIdentityOnly.csproj samples/dotnet/ReflectInvoke/DelegateVirtualIdentityLibrary.csproj samples/dotnet/ReflectInvoke/DelegateVirtualIdentityOnlyProgram.cs"
DN2CPP_GATE_EXTRA_INPUTS="$DN2CPP_GATE_EXTRA_INPUTS samples/dotnet/ReflectInvoke/DelegateObjectEqualityOnly.csproj samples/dotnet/ReflectInvoke/DelegateObjectEqualityOnlyProgram.cs"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|object-equality-only:default,trimmed,no-Method-read,retained-Object-virtual-tokens"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|virtual-delegate-identity:default,trimmed,unshared,folded,opaque|virtual-delegate-prefix-argv:before-virtual-delegate-identity|runtime-owned-method-groups-prefix-argv:before-runtime-owned-method-groups"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|opaque-object-virtual-prefix-argv:before-opaque-object-virtuals|opaque-object-virtual-inheritance:il,reflected,subclass,override"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|runtime-delegate-identities-prefix-argv:before-runtime-delegate-identities|runtime-delegate-identities:static,instance,object,interface,array,closed-generic,value-default"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|object-virtual-equality-prefix-argv:before-object-virtual-equality|object-virtual-equality:base,override,reflection,remove,hash,unknown-metadata"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|inherited-object-virtual-equality-prefix-argv:before-inherited-object-virtual-equality|inherited-object-virtual-equality:Exception,AggregateException,private-ancestor"
DN2CPP_GATE_EXTRA_INPUTS="${DN2CPP_GATE_EXTRA_INPUTS:-} gates/fixtures/check-reflection-layout.py gates/measure-reflection-metadata.py gates/expected/reflection-allocations.csv gates/fixtures/delegate-invocation-cache/DelegateInvocationCache.csproj gates/fixtures/delegate-invocation-cache/Program.cs gates/fixtures/reflection-metadata-codec.cpp"
DN2CPP_GATE_EXTRA_CONTEXT="${DN2CPP_GATE_EXTRA_CONTEXT:-}|empty-string-clone-prefix:${DN2CPP_BEFORE_EMPTY_STRING_CLONE:-}|delegate-list-prefix:${DN2CPP_BEFORE_DELEGATE_LISTS:-}|recursive-delegate-prefix:${DN2CPP_BEFORE_RECURSIVE_DELEGATE:-}|ordinary-interface-prefix:${DN2CPP_BEFORE_ORDINARY_IL_INTERFACE:-}|object-methodimpl-prefix:${DN2CPP_BEFORE_OBJECT_METHODIMPL:-}"
DN2CPP_GATE_EXTRA_INPUTS="$DN2CPP_GATE_EXTRA_INPUTS gates/fixtures/recursive-delegate/RecursiveDelegate.csproj gates/fixtures/recursive-delegate/Program.cs"
DN2CPP_GATE_EXTRA_INPUTS="$DN2CPP_GATE_EXTRA_INPUTS samples/dotnet/ReflectInvoke/ReflectNameBindOnly.csproj samples/dotnet/ReflectInvoke/ReflectNameBindOnlyProgram.cs"
DN2CPP_GATE_EXTRA_INPUTS="$DN2CPP_GATE_EXTRA_INPUTS samples/dotnet/ReflectInvoke/ReflectAttributeDiscoveryOnly.csproj samples/dotnet/ReflectInvoke/ReflectAttributeDiscoveryOnlyProgram.cs"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|attribute-discovery-prefix-argv:before-attribute-discovery"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|delegate-name-boundary-argv:delegate-name-boundary-outcomes"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|delegate-signature-prefix-argv:before-delegate-signature-bindings|delegate-signature-boundary-argv:delegate-signature-boundary-outcomes"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|function-pointer-invoke-prefix-argv:before-runtime-function-pointer-invoke"
DN2CPP_GATE_EXTRA_INPUTS="$DN2CPP_GATE_EXTRA_INPUTS gates/_runtime-template-bindings.sh gates/fixtures/ldftn-local/Program.cs gates/fixtures/ldftn-local/LdftnLocalFixture.csproj samples/dotnet/ReflectInvoke/RuntimeTemplateBindingOnly.csproj samples/dotnet/ReflectInvoke/RuntimeTemplateBindingOnlyProgram.cs samples/dotnet/ReflectInvoke/keep-runtime-templates.xml"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|runtime-template-binding:packed,native,uncompressed,trimmed,ildiet|runtime-template-binding-prefix:before-runtime-template-bindings"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|runtime-base-projections:permuted,dropped,chained,AOT,synthesized,generic-virtual|runtime-base-projection-prefix:before-runtime-base-projections"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|memberwise-clone-collection-prefix:before-memberwise-clone-collection"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|unsupported-referent-prefix-argv:before-unsupported-referent-signatures"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|ordinary-template-prefix-argv:before-ordinary-template-signatures|ordinary-template-boundary-prefix-argv:delegate-signature-before-ordinary-boundary"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|ordinary-overload-prefix-argv:before-ordinary-overload-selection|ordinary-overload-boundary-prefix-argv:delegate-signature-before-overload-boundary|shape-overload-prefix-argv:before-shape-overload-selection|shape-overload-boundary-prefix-argv:delegate-signature-before-shape-boundary|leaf-overload-prefix-argv:before-leaf-overload-selection|leaf-overload-boundary-prefix-argv:delegate-signature-before-leaf-boundary"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|intrinsic-only-prefix-argv:before-intrinsic-overloads|intrinsic-only-boundary-argv:intrinsic-boundary"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|runtime-argument-prefix-argv:before-runtime-argument-overloads|runtime-argument-boundary-prefix-argv:delegate-signature-before-runtime-argument-boundary"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|family-type-prefix-argv:before-family-type-overloads"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|enum-signature-prefix-argv:before-enum-signature-bindings"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|intrinsic-pointer-prefix-argv:before-intrinsic-pointer-bindings"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|intrinsic-pointer-overload-prefix-argv:before-intrinsic-pointer-overloads"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|intrinsic-pointer-family-prefix-argv:before-intrinsic-pointer-families"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|intrinsic-generic-prefix-argv:before-intrinsic-generic-pointers|intrinsic-array-prefix-argv:before-intrinsic-array-arguments"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|intrinsic-constant-prefix-argv:before-intrinsic-constant-arguments"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|intrinsic-array-child-prefix-argv:before-intrinsic-array-children"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|intrinsic-MD-array-child-prefix-argv:before-intrinsic-MD-array-children"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|intrinsic-only-array-prefix-argv:before-intrinsic-array-elements"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|intrinsic-array-leaf-prefix-argv:before-intrinsic-array-leaves|intrinsic-constant-leaf-prefix-argv:before-intrinsic-constant-leaves"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|intrinsic-closed-generic-prefix-argv:before-intrinsic-closed-generic-arguments"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|constructor-name-prefix-argv:before-delegate-constructor-names|initializer-name-prefix-argv:before-delegate-initializer-names"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|app-library-initializer-prefix-argv:before-app-library-initializer-names"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|identity-overload-prefix-argv:before-identity-overload-selection|identity-overload-boundary-prefix-argv:delegate-signature-before-identity-boundary"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|delegate-origin-prefix-argv:before-delegate-origin-boundaries|delegate-origin-modes:argument,field,array,checked-conv,arithmetic,box,call,local,stack-join,byref-argument"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|runtime-type-relations-prefix-argv:before-runtime-type-relations"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|generic-method-definitions-prefix-argv:before-generic-method-definitions|generic-method-boundary-argv:generic-method-boundary-outcomes"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|formal-method-parameters-prefix-argv:before-formal-method-parameters|formal-type-boundary-argv:formal-type-boundary-outcomes"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|mixed-generic-definitions-prefix-argv:before-mixed-generic-definitions|generic-signature-boundary-argv:generic-signature-boundary-outcomes"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|formal-reflected-owners-prefix-argv:before-formal-reflected-owners"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|formal-classification-prefix-argv:before-formal-classification|unused-signatures:absent-ext,default,trim,strict-completion"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|metadata-formal-attributes-prefix-argv:before-metadata-formal-attributes"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|formal-member-types-prefix-argv:before-formal-member-types"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|definition-signature-closure-prefix-argv:before-definition-signature-closure"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|delegate-name-bindings-prefix-argv:before-delegate-name-bindings"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|nested-signature-layouts:absent-ext,loaded-ext,body-required,default,trim|nested-signature-layout-argv:describe-unused-layouts"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|open-signature-layouts:absent-ext,loaded-ext,default,trim|open-signature-boundary-argv:return-type"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|signature-dependencies:absent-ext,loaded-ext,default,trim,depth40,body-required|signature-dependencies-argv:describe-layout-dependencies|signature-paths-argv:describe-layout-paths|default-interface-layout-argv:describe-default-interface-layout|completion-layout-argv:describe-completion-layouts"
DN2CPP_GATE_EXTRA_INPUTS="$DN2CPP_GATE_EXTRA_INPUTS gates/fixtures/reflection-unused-signatures/Ext/Ext.csproj gates/fixtures/reflection-unused-signatures/Ext/Box.cs gates/fixtures/reflection-unused-signatures/Lib/Lib.csproj gates/fixtures/reflection-unused-signatures/Lib/Subject.cs gates/fixtures/reflection-unused-signatures/App/App.csproj gates/fixtures/reflection-unused-signatures/App/Program.cs gates/fixtures/reflection-unused-signatures/AppOwned/AppOwned.csproj gates/fixtures/reflection-unused-signatures/AppOwned/Program.cs gates/fixtures/reflection-unused-signatures/Enumeration/Enumeration.csproj gates/fixtures/reflection-unused-signatures/Enumeration/Program.cs"
DN2CPP_GATE_EXTRA_INPUTS="$DN2CPP_GATE_EXTRA_INPUTS gates/fixtures/ldftn-local/Program.cs"
DN2CPP_GATE_EXTRA_INPUTS="$DN2CPP_GATE_EXTRA_INPUTS gates/fixtures/reflection-unused-signatures/AppNested/AppNested.csproj gates/fixtures/reflection-unused-signatures/AppNested/Program.cs gates/fixtures/reflection-unused-signatures/BodyNeeded/BodyNeeded.csproj"
DN2CPP_GATE_EXTRA_INPUTS="$DN2CPP_GATE_EXTRA_INPUTS gates/fixtures/reflection-unused-signatures/AppOpen/AppOpen.csproj gates/fixtures/reflection-unused-signatures/AppOpen/Program.cs"
DN2CPP_GATE_EXTRA_INPUTS="$DN2CPP_GATE_EXTRA_INPUTS gates/fixtures/reflection-unused-signatures/AppDependencies/AppDependencies.csproj gates/fixtures/reflection-unused-signatures/AppDependencies/Program.cs gates/fixtures/reflection-unused-signatures/MethodBodyNeeded/MethodBodyNeeded.csproj gates/fixtures/reflection-unused-signatures/GrowthBodyNeeded/GrowthBodyNeeded.csproj"
gate_optional_argument_asserts() {
    local out="$1" native line native_file
    native_file="$out/metadata-layout.stdout"
    gate_output view "$native_file" "$native_file.records" --policy crlf
    native="$native_file.records"
    if reflection_full_profile; then
        DN2CPP_BEFORE_OPTIONAL_ARGUMENTS=1 gate_capture_ok "$out/before-optional-arguments" run_bounded "$out/ReflectInvoke$EXE_EXT"
        gate_output select "$out/metadata-layout.stdout" "$out/optional-arguments-prefix.stdout" --before '== reflective optional arguments ==' --policy crlf \
            --compare-exact "$out/before-optional-arguments.stdout"
    fi
    reflection_assert_lines "$native_file" any \
        '== reflective optional arguments ==' 'missing aliases: True' 'missing address alias: True' \
        'default metadata: True:True:True:False:False' \
        'integer first: int:12' 'integer cached: int:12' 'integer cached args: Int32:12' \
        'Boxed: boxed:5' 'Boxed args: missing' 'Decimal: decimal:1.25' 'Date: date:123' \
        'NullableEnum: nullable-enum:7' 'NullableEnum args: Tiny:B' \
        'enums args: Tiny:B,Wide:High' 'byref args: Int32:7,String:ref' \
        'validation failure args: missing,Object:System.Object' 'target failure args: missing' \
        'generic value args: missing' 'generic reference args: null' \
        'constructor: 27:Int32:27' 'dynamic invoke: int:23:Int32:23' \
        'direct delegate: int:31' 'reflective optional arguments end'
}

gate_empty_string_clone_asserts() {
    local out="$1" native line native_file
    native_file="$out/metadata-layout.stdout"
    gate_output view "$native_file" "$native_file.records" --policy crlf
    native="$native_file.records"
    if reflection_full_profile; then
        DN2CPP_BEFORE_EMPTY_STRING_CLONE=1 gate_capture_ok "$out/before-empty-string-clone" run_bounded "$out/ReflectInvoke$EXE_EXT"
        gate_output select "$out/metadata-layout.stdout" "$out/empty-string-clone-prefix.stdout" --before '== empty string clone identity ==' --policy crlf \
            --compare-exact "$out/before-empty-string-clone.stdout"
    fi
    reflection_assert_lines "$native_file" any \
        '== empty string clone identity ==' \
        'empty clone 0=0:System.String:False:False:False' \
        'empty clone 1=0:System.String:False:False:False' \
        'empty clone 2=0:System.String:False:False:False' \
        'empty clone 3=0:System.String:False:False:False' \
        'empty string clone identity end'
}

gate_memberwise_clone_collection_asserts() {
    local out="$1" axis before full prefix line full_file before_file prefix_file
    for axis in dotnet native; do
        if [ "$axis" = dotnet ]; then
            if reflection_full_profile; then
                gate_capture_ok "$out/memberwise-clone-before.$axis" reflection_oracle "$_CG_APP" before-memberwise-clone-collection
                before_file="$out/memberwise-clone-before.$axis.stdout"

            fi
            gate_capture_ok "$out/memberwise-clone-full.$axis" reflection_oracle "$_CG_APP"
            full_file="$out/memberwise-clone-full.$axis.stdout"

        else
            if reflection_full_profile; then
                gate_capture_ok "$out/memberwise-clone-before.$axis" run_bounded "$out/ReflectInvoke$EXE_EXT" before-memberwise-clone-collection
                before_file="$out/memberwise-clone-before.$axis.stdout"

            fi
            gate_capture_ok "$out/memberwise-clone-full.$axis" reflection_native_full "$out" ReflectInvoke
            full_file="$out/memberwise-clone-full.$axis.stdout"

        fi

        prefix_file="${full_file}.before-memberwise-clone-collection"

        gate_output select "$full_file" "$prefix_file" --before '== memberwise clone collection ==' --policy crlf
        if reflection_full_profile; then
            gate_output compare "$prefix_file" "$before_file"
        fi
        reflection_assert_lines "$full_file" any \
            '== memberwise clone collection ==' \
                'empty clones survive GC=0:System.String:False:False:False' \
                'memberwise clone collection end'
    done
}

gate_opaque_object_virtual_asserts() {
    local out="$1" axis line
    for axis in dotnet native; do
        if reflection_full_profile; then
            if [ "$axis" = dotnet ]; then
                gate_capture_ok "$out/opaque-object-virtual-prefix.$axis.raw" reflection_oracle "$_CG_APP" before-opaque-object-virtuals
            else
                gate_capture_ok "$out/opaque-object-virtual-prefix.$axis.raw" run_bounded "$out/ReflectInvoke$EXE_EXT" before-opaque-object-virtuals
            fi

            gate_output select "$out/virtual-delegate-full.$axis.raw.stdout" "$out/opaque-object-virtual-old.$axis.stdout" --before '== opaque exception inherited Object virtuals ==' --policy crlf \
                --compare-exact "$out/opaque-object-virtual-prefix.$axis.raw.stdout"
        fi
        reflection_assert_lines "$out/virtual-delegate-full.$axis.raw.stdout" 1 \
            '== opaque exception inherited Object virtuals ==' \
            'opaque-object-virtual-AggregateException=Object.GetHashCode>Object.GetHashCode/True/True/True|Object.Equals>Object.Equals/True/True/True|Object.GetHashCode>Object.GetHashCode/True/True/True|Object.Equals>Object.Equals/True/True/True' \
            'opaque-object-virtual-InheritingAggregateException=Object.GetHashCode>Object.GetHashCode/True/True/True|Object.Equals>Object.Equals/True/True/True|Object.GetHashCode>Object.GetHashCode/True/True/True|Object.Equals>Object.Equals/True/True/True' \
            'opaque-object-virtual-HashEqualsAggregateException=HashEqualsAggregateException.GetHashCode>Object.GetHashCode/False/False/True|HashEqualsAggregateException.Equals>Object.Equals/False/False/True|Object.GetHashCode>Object.GetHashCode/True/True/True|Object.Equals>Object.Equals/True/True/True' \
            'opaque exception inherited Object virtuals end'
        gate_output witness "$out/virtual-delegate-full.$axis.raw.stdout" 'opaque-object-virtual-text=True' --count 3 --policy crlf \
            || { echo "FAIL: opaque exception ToString bound to a wrong method: $axis" >&2; return 1; }
    done
    if reflection_full_profile; then
        gate_output compare "$out/opaque-object-virtual-prefix.native.raw.stdout" "$out/opaque-object-virtual-prefix.dotnet.raw.stdout"
    fi
    grep -Fq -- '{ &dn2cpp_aggregate_exception_type, 14 }' "$out"/generated*.cpp \
        || { echo 'FAIL: opaque exception virtual inheritance has no raw-metadata proof' >&2; return 1; }
}

gate_runtime_delegate_method_asserts() {
    local out="$1" axis line section
    for axis in dotnet native; do
        if reflection_full_profile; then
            if [ "$axis" = dotnet ]; then
                gate_capture_ok "$out/runtime-delegate-prefix.$axis.raw" reflection_oracle "$_CG_APP" before-runtime-delegate-identities
            else
                gate_capture_ok "$out/runtime-delegate-prefix.$axis.raw" run_bounded "$out/ReflectInvoke$EXE_EXT" before-runtime-delegate-identities
            fi

            gate_output select "$out/virtual-delegate-full.$axis.raw.stdout" "$out/runtime-delegate-old.$axis.stdout" --before '== runtime delegate method identities ==' --policy crlf \
                --compare-exact "$out/runtime-delegate-prefix.$axis.raw.stdout"
        fi
        reflection_assert_lines "$out/virtual-delegate-full.$axis.raw.stdout" 1 \
            '== runtime delegate method identities ==' 'runtime delegate method identities end'
        for line in static instance object-nonvirtual object-clone object-roundtrip object-String object-reflected-String \
                object-Int32 object-reflected-Int32 interface-number interface-string interface-array \
                interface-array-definition interface-array-native interface-closed interface-closed-values interface-value-default; do
            reflection_assert_prefixes "$out/virtual-delegate-full.$axis.raw.stdout" 1 "runtime-$line=" \
                || { echo "FAIL: runtime delegate method witness must run once: $axis/$line" >&2; return 1; }
        done
        gate_output select "$out/virtual-delegate-full.$axis.raw.stdout" "$out/runtime-delegate-section.$axis.stdout" \
            --from '== runtime delegate method identities ==' --through 'runtime delegate method identities end' --policy crlf
        gate_output view "$out/runtime-delegate-section.$axis.stdout" "$out/runtime-delegate-section.$axis.records" --policy crlf
        if grep -Eq -- 'False|missing|accepted' "$out/runtime-delegate-section.$axis.records"; then
            echo "FAIL: runtime delegate method identity/invocation mismatch: $axis" >&2
            return 1
        fi
    done
    if reflection_full_profile; then
        gate_output compare "$out/runtime-delegate-prefix.native.raw.stdout" "$out/runtime-delegate-prefix.dotnet.raw.stdout"
    fi
}

gate_object_virtual_equality_asserts() {
    local out="$1" axis line
    for axis in dotnet native; do
        if reflection_full_profile; then
            if [ "$axis" = dotnet ]; then
                gate_capture_ok "$out/object-virtual-equality-prefix.$axis.raw" reflection_oracle "$_CG_APP" before-object-virtual-equality
            else
                gate_capture_ok "$out/object-virtual-equality-prefix.$axis.raw" run_bounded "$out/ReflectInvoke$EXE_EXT" before-object-virtual-equality
            fi

            gate_output select "$out/virtual-delegate-full.$axis.raw.stdout" "$out/object-virtual-equality-old.$axis.stdout" --before '== Object virtual delegate equality ==' --policy crlf \
                --compare-exact "$out/object-virtual-equality-prefix.$axis.raw.stdout"
        fi
        reflection_assert_lines "$out/virtual-delegate-full.$axis.raw.stdout" 1 \
            '== Object virtual delegate equality ==' \
                'object-virtual-equality-methods=Object/ObjectVirtualEqualityCase/Object' \
                'object-virtual-equality-values=ReflectDelegateIdentitySubset.ObjectVirtualEqualityProgram+ObjectVirtualEqualityCase/override/override' \
                'object-virtual-equality-base=True/True' 'object-virtual-equality-override=True/True/False' \
                'object-virtual-equality-root=True/True/True' \
                'object-virtual-equality-remove=False/ReflectDelegateIdentitySubset.ObjectVirtualEqualityProgram+ObjectVirtualEqualityCase/False/override' \
                'Object virtual delegate equality end' 'object-virtual-equality-base-hash=True'
    done
    if reflection_full_profile; then
        gate_output compare "$out/object-virtual-equality-prefix.native.raw.stdout" "$out/object-virtual-equality-prefix.dotnet.raw.stdout"
    fi
}

gate_inherited_object_virtual_equality_asserts() {
    local out="$1" axis line
    for axis in dotnet native; do
        if reflection_full_profile; then
            if [ "$axis" = dotnet ]; then
                gate_capture_ok "$out/inherited-object-virtual-equality-prefix.$axis.raw" reflection_oracle "$_CG_APP" before-inherited-object-virtual-equality
            else
                gate_capture_ok "$out/inherited-object-virtual-equality-prefix.$axis.raw" run_bounded "$out/ReflectInvoke$EXE_EXT" before-inherited-object-virtual-equality
            fi

            gate_output select "$out/virtual-delegate-full.$axis.raw.stdout" "$out/inherited-object-virtual-equality-old.$axis.stdout" --before '== inherited Object virtual delegate equality ==' --policy crlf \
                --compare-exact "$out/inherited-object-virtual-equality-prefix.$axis.raw.stdout"
        fi
        reflection_assert_lines "$out/virtual-delegate-full.$axis.raw.stdout" 1 \
            '== inherited Object virtual delegate equality ==' \
                'object-inherited-Exception-methods=Exception/ExceptionVirtualEqualityCase/Object' \
                'object-inherited-Exception-values=True/exception-override/exception-override' \
                'object-inherited-Exception-equality=False/False/True/True/False' \
                'object-inherited-Exception-remove=True/True/True/True' \
                'object-inherited-AggregateException-methods=AggregateVirtualEqualityCase/Object' \
                'object-inherited-AggregateException-values=aggregate-override/aggregate-override' \
                'object-inherited-AggregateException-equality=True/True/False' \
                'object-inherited-AggregateException-remove=True/aggregate-override' \
                'inherited Object virtual delegate equality end'
        if reflection_full_profile; then
            printf '%s\n' 'runtime generic base projections end' > "$out/runtime-held-tail.expected"
            gate_output suffix "$out/runtime-held-prefix.$axis.stdout" "$out/runtime-held-tail.expected" --policy crlf \
                || { echo "FAIL: original output prefix lost its runtime generic base projection terminator: $axis" >&2; return 1; }
        fi
    done
    if reflection_full_profile; then
        gate_output compare "$out/inherited-object-virtual-equality-prefix.native.raw.stdout" "$out/inherited-object-virtual-equality-prefix.dotnet.raw.stdout"
    fi
}

gate_extra_asserts() {
    gate_memberwise_clone_collection_asserts "$1"
    runtime_held_interface_prefix_asserts "$1"
    headerless_managed_reference_asserts "$1"
    gate_virtual_delegate_prefix_asserts "$1"
    formal_constraint_prefix_asserts "$1"
    open_signature_prefix_asserts "$1"
    generic_definition_member_prefix_asserts "$1"
    reflected_event_prefix_asserts "$1"
    declaring_method_prefix_asserts "$1"
    gate_runtime_owned_delegate_prefix_asserts "$1"
    gate_reflection_signature_prefix_asserts "$1"
    gate_pointer_array_prefix_asserts "$1"
    gate_runtime_lifetime_prefix_asserts "$1"
    gate_safe_handle_group_prefix_asserts "$1"
    gate_clone_interface_prefix_asserts "$1"
    gate_delegate_clone_class_prefix_asserts "$1"
    gate_array_clone_prefix_asserts "$1"
    gate_opaque_object_virtual_asserts "$1"
    gate_runtime_delegate_method_asserts "$1"
    gate_object_virtual_equality_asserts "$1"
    gate_inherited_object_virtual_equality_asserts "$1"
    local out="$1" native line registry boundary axis route query expected parameter native_file boundary_file
    gate_python gates/fixtures/check-reflection-layout.py "$out" "$reflection_layout_axis"
    # The runtime publishes a constructor's invoke plan only for a record inside a
    # registered extent, so a packed constructor table must appear in the registry.
    registry=$(awk '/^static const Dn2CppMetadataExtent md_extents\[\] = \{$/ { p = 1; next }
        p && /^\};$/ { p = 0 } p || /^const Dn2CppMetadataImage dn2cpp_metadata_image = /' "$out"/generated*.cpp)
    case "$reflection_layout_axis" in
        default)
            grep -Ewq 'md_record_ctortab_ReflectMetadataLayoutSubset_PackedDerived, [1-9][0-9]* \}' <<< "$registry" \
                || { echo 'FAIL: packed PackedDerived registers no constructor table extent' >&2; return 1; } ;;
        uncompressed)
            { grep -Fxq 'const Dn2CppMetadataImage dn2cpp_metadata_image = { nullptr, nullptr, nullptr };' <<< "$registry" \
                && ! grep -Fq 'md_record_ctortab_' <<< "$registry"; } \
                || { echo 'FAIL: uncompressed metadata registers a constructor table extent' >&2; return 1; } ;;
    esac
    gate_capture_ok "$out/metadata-layout" reflection_native_full "$out" ReflectInvoke
    native_file="$out/metadata-layout.stdout"
    gate_output view "$native_file" "$native_file.records" --policy crlf
    native="$native_file.records"
    if reflection_full_profile; then
        local generic_activator_before generic_activator_prefix generic_activator_before_file generic_activator_prefix_file
        gate_capture_ok "$out/generic-activator-before.dotnet" reflection_oracle "$_CG_APP" before-generic-activator-messages
        generic_activator_before_file="$out/generic-activator-before.dotnet.stdout"

        generic_activator_prefix_file="${native_file}.before-generic-activator-constructor-messages"
        gate_output select "$native_file" "$generic_activator_prefix_file" --before '== generic activator constructor messages ==' --policy crlf \
            --compare-exact "$generic_activator_before_file"
    fi
    reflection_assert_lines "$native_file" 1 \
        '== generic activator constructor messages ==' \
        "private generic: MissingMethodException/No parameterless constructor defined for type 'ReflectActivatorGenericSubset.PrivateGeneric\`1[System.Int32]'." \
        "missing generic: MissingMethodException/Cannot dynamically create an instance of type 'ReflectActivatorGenericSubset.MissingGeneric\`1[System.Int32]'. Reason: No parameterless constructor defined." \
        "intrinsic generic: MissingMethodException/No parameterless constructor defined for type 'System.Threading.Tasks.Task\`1[System.Int32]'." \
        "isolated intrinsic generic: MissingMethodException/No parameterless constructor defined for type 'System.Threading.Tasks.Task\`1[System.Int64]'." \
        'generic activator constructor messages end'
    local singular_before singular_prefix singular_native singular_expected singular_expected_file singular_native_file singular_before_file singular_prefix_file
    gate_capture_ok "$out/singular-before.native" run_bounded "$out/ReflectInvoke$EXE_EXT" before-singular-member-lookups
    singular_before_file="$out/singular-before.native.stdout"

    singular_prefix_file="${native_file}.before-singular-member-ignorecase"
    gate_output select "$native_file" "$singular_prefix_file" --before '== singular member IgnoreCase ==' --policy crlf \
        --compare-exact "$singular_before_file"
    gate_capture_ok "$out/singular.native" run_bounded "$out/ReflectInvoke$EXE_EXT" singular-member-lookups
    singular_native_file="$out/singular.native.stdout"

    gate_capture_ok "$out/singular.dotnet" reflection_oracle "$_CG_APP" singular-member-lookups
    singular_expected_file="$out/singular.dotnet.stdout"

    gate_output compare "$singular_native_file" "$singular_expected_file"
    reflection_assert_lines "$singular_native_file" 1 \
        '== singular member IgnoreCase ==' \
        'field folded collision=AmbiguousMatchException' \
        'method overload int=Overload.Echo' \
        'property folded collision=AmbiguousMatchException' \
        'property overridden alias=VirtualDerived.tone' \
        'property overridden exact base=VirtualBase.Tone' \
        'property three-level folded=VirtualLeaf.tone' \
        'property three-level exact base=VirtualBase.Tone' \
        'property new-slot folded=AmbiguousMatchException' \
        'property new-slot exact=SlotNew.Tone' \
        'property shared accessor=DuplicateAccessor.Tone' \
        'property interface shared accessor=AmbiguousMatchException' \
        'property protected override=AmbiguousMatchException' \
        'property setter-only override=AmbiguousMatchException' \
        'singular member IgnoreCase end'
    gate_optional_argument_asserts "$out"
    local primitive_before primitive_prefix primitive_prefix_file primitive_before_file
    if reflection_full_profile; then
        DN2CPP_BEFORE_PRIMITIVE_BINDER=1 gate_capture_ok "$out/primitive-binder-before.dotnet" reflection_oracle "$_CG_APP"
        primitive_before_file="$out/primitive-binder-before.dotnet.stdout"

    fi
    primitive_prefix_file="${native_file}.before-default-binder-primitive-widening"
    gate_output select "$native_file" "$primitive_prefix_file" --before '== default binder primitive widening ==' --policy crlf
    if reflection_full_profile; then
        gate_output compare "$primitive_prefix_file" "$primitive_before_file"
    fi
    reflection_assert_lines "$native_file" any \
        '== default binder primitive widening ==' \
        'binder ushort to char => threw MissingMethodException' \
        'binder flags ushort to char => threw MissingMethodException' \
        'binder byte to char => OnlyChar(65)' 'binder char exact => OnlyChar(65)' \
        'binder null to char => OnlyChar(0)' \
        'binder sbyte to char => threw MissingMethodException' \
        'binder short to char => threw MissingMethodException' \
        'binder int to char => threw MissingMethodException' \
        'binder char to ushort => OnlyUShort(65535)' 'binder char to int => OnlyInt(65535)' \
        'binder ushort to int => OnlyInt(65535)' 'binder float to double => OnlyDouble(1.5)' \
        'binder double to int => threw MissingMethodException' \
        'binder byte prefers char => char' 'binder ushort prefers ushort => ushort' \
        'invoke ushort to char => 65535' 'constructor invoke ushort to char => OnlyChar(65535)' \
        'default binder primitive widening end'
    if reflection_full_profile; then
        DN2CPP_BEFORE_REFLECTION_DISPATCH=1 gate_capture_ok "$out/before-reflection-dispatch" run_bounded "$out/ReflectInvoke$EXE_EXT"
        gate_output select "$out/metadata-layout.stdout" "$out/reflection-dispatch-prefix.stdout" --before '== reflection dispatch extensions ==' --policy crlf \
            --compare-exact "$out/before-reflection-dispatch.stdout"
    fi
    reflection_assert_lines "$native_file" any \
        '== reflection dispatch extensions ==' '== dynamic invoke ==' \
        'dynamic invoke end' 'reflection dispatch extensions end'
    if reflection_full_profile; then
        DN2CPP_BEFORE_ATTRIBUTE_MINTED=1 gate_capture_ok "$out/before-attribute-minted" run_bounded "$out/ReflectInvoke$EXE_EXT"
        gate_output select "$out/metadata-layout.stdout" "$out/attribute-minted-prefix.stdout" --before '== reflection route attribute-minted classes ==' --policy crlf \
            --compare-exact "$out/before-attribute-minted.stdout"
    fi
    reflection_assert_lines "$native_file" any \
        '== reflection route attribute-minted classes ==' \
        'AttrLevel9`1 rows=1 next=AttrRoot' 'reflection route attribute-minted classes end'
    if reflection_full_profile; then
        DN2CPP_BEFORE_TEMPLATE_ACCESSORS=1 gate_capture_ok "$out/before-template-accessors" run_bounded "$out/ReflectInvoke$EXE_EXT"
        gate_output select "$out/metadata-layout.stdout" "$out/template-accessors-prefix.stdout" --before '== template accessor bindings ==' --policy crlf \
            --compare-exact "$out/before-template-accessors.stdout"
    fi
    reflection_assert_lines "$native_file" any \
        '== template accessor bindings ==' 'template Int32, static: static:Int32' \
        'template String, setter over its argument: closed:String' \
        'template Int32, closed: minted:Int32' 'template Int32, null-bound context: Int32' \
        'template String, null-bound context: NullReferenceException' \
        'template String, method: get_Shared/True/True/True' \
        'template Int32, null-bound method: NullReferenceException' \
        'template across instantiations: False/False static:Int32 static:String' \
        'template accessor bindings end'
    if reflection_full_profile; then
        DN2CPP_BEFORE_POINTER_RETURNS=1 gate_capture_ok "$out/before-pointer-returns" run_bounded "$out/ReflectInvoke$EXE_EXT"
        gate_output select "$out/metadata-layout.stdout" "$out/pointer-returns-prefix.stdout" --before '== pointer returns ==' --policy crlf \
            --compare-exact "$out/before-pointer-returns.stdout"
    fi
    reflection_assert_lines "$native_file" any \
        '== pointer returns ==' \
        'pointer: Pointer:System.Reflection.Pointer:0x1230' \
        'pointer to pointer: Pointer:System.Reflection.Pointer:0x80' \
        'function pointer: IntPtr:256' 'ref pointer: Pointer:System.Reflection.Pointer:0x200' \
        'dynamic invoke: Pointer:System.Reflection.Pointer:0x1230' \
        'int*, int* box: Int64:4656' 'uint*, int* box: Int64:4656' 'void*, int** box: Int64:128' \
        "long**, int** box: ArgumentException: Object of type 'System.Reflection.Pointer' cannot be converted to type 'System.Int64**'." \
        'five levels: Pointer:System.Reflection.Pointer:0x50' 'int*****, ref int***** box: Int64:88' \
        "int*****, int****** box: ArgumentException: Object of type 'System.Reflection.Pointer' cannot be converted to type 'System.Int32*****'." \
        "delegate*<long>*, delegate*<int>* box: ArgumentException: Object of type 'System.Reflection.Pointer' cannot be converted to type 'System.Int64()*'." \
        "delegate*<int>, string: ArgumentException: Object of type 'System.String' cannot be converted to type 'System.Int32()'." \
        'pointer returns end'
    # A fresh object's managed-reference stores take the write barrier too
    # (runtime/core/dn2cpp_core.h), so the pointer box stores its type through it.
    line=$(awk '/dn2cpp_set_pointer_box_type\(/ { getline; print; exit }' "$out"/generated*.cpp)
    grep -Fq 'dn2cpp_gc_store_ref(&o->' <<< "$line" \
        || { echo "FAIL: the pointer box stores its type without the write barrier: $line" >&2; return 1; }
    if reflection_full_profile; then
        DN2CPP_BEFORE_DELEGATE_INVOKE_TARGETS=1 gate_capture_ok "$out/before-delegate-invoke-targets" run_bounded "$out/ReflectInvoke$EXE_EXT"
        gate_output select "$out/metadata-layout.stdout" "$out/delegate-invoke-targets-prefix.stdout" --before '== delegate invoke targets ==' --policy crlf \
            --compare-exact "$out/before-delegate-invoke-targets.stdout"
    fi
    reflection_assert_lines "$native_file" any \
        '== delegate invoke targets ==' \
        'converter=n3,n1,n2 target=True method=Invoke/Func`2 entries=1 dynamic=n9' \
        'same type=11 equal=True target=True self=False' 'generic=a!/b!/42/c?/42/L7' \
        'multicast=12121 entries=1/2 last=2' 'by-ref=22/u22' 'struct=w:12/(5, p)' \
        'variance=covariant/sink:x' 'headerless=./,' 'null source=ArgumentException' \
        'virtual load=201 target=True method=Invoke entries=1' 'virtual load null=ArgumentException' \
        'delegate invoke targets end'
    if reflection_full_profile; then
        DN2CPP_BEFORE_NULL_BOUND_CHAINS=1 gate_capture_ok "$out/before-null-bound-chains" run_bounded "$out/ReflectInvoke$EXE_EXT"
        gate_output select "$out/metadata-layout.stdout" "$out/null-bound-chains-prefix.stdout" --before '== null-bound call chains ==' --policy crlf \
            --compare-exact "$out/before-null-bound-chains.stdout"
    fi
    reflection_assert_lines "$native_file" any \
        '== null-bound call chains ==' 'null-bound long chain: 42' \
        'null-bound long chain, field: NullReferenceException' 'open null long chain: 42' \
        'null-bound struct long chain: 7' 'null-bound dense cycle: 16384' \
        'template Int32 long chain, null-bound context: Int32' \
        'template Int32 long chain, null-bound tested: null Int32' \
        'template String long chain, null-bound context: NullReferenceException' \
        'template String long chain, null-bound tested: NullReferenceException' \
        'null-bound call chains end'
    if reflection_full_profile; then
        DN2CPP_BEFORE_RENAMED_SLOT_BINDINGS=1 gate_capture_ok "$out/before-renamed-slot-bindings" run_bounded "$out/ReflectInvoke$EXE_EXT"
        gate_output select "$out/metadata-layout.stdout" "$out/renamed-slot-bindings-prefix.stdout" --before '== reflection-bound delegates over a renamed override ==' --policy crlf \
            --compare-exact "$out/before-renamed-slot-bindings.stdout"
    fi
    reflection_assert_lines "$native_file" any \
        '== reflection-bound delegates over a renamed override ==' \
        'renamed-slot-calls=3/3/3/4' 'renamed-slot-identity=True/True/False/False/Scale/Rescale' \
        'renamed-slot-dedup=2/True/False' 'renamed-slot-chain=True/False' \
        'reflection-bound delegates over a renamed override end'
    if reflection_full_profile; then
        DN2CPP_BEFORE_SETTLED_OBJECT_VIRTUAL=1 gate_capture_ok "$out/before-settled-object-virtual" run_bounded "$out/ReflectInvoke$EXE_EXT"
        gate_output select "$out/metadata-layout.stdout" "$out/settled-object-virtual-prefix.stdout" --before '== settled Object virtual answers ==' --policy crlf \
            --compare-exact "$out/before-settled-object-virtual.stdout"
    fi
    reflection_assert_lines "$native_file" any \
        '== settled Object virtual answers ==' \
        'settled-object-virtual-own=OverridingException.ToString>Object.ToString|OverridingException.GetHashCode>Object.GetHashCode|OverridingException.Equals>Object.Equals|overriding/23/True/False' \
        'settled-object-virtual-inherited=OverridingException.ToString>Object.ToString|OverridingException.GetHashCode>Object.GetHashCode|OverridingException.Equals>Object.Equals|overriding/23/True/False' \
        'settled-object-virtual-reflected=Object.ToString|Object.GetHashCode|Object.Equals/Object.ToString|Object.GetHashCode|Object.Equals' \
        'settled-object-virtual-unsettled=True/True/True/True/True/text/5/True/True' \
        'settled Object virtual answers end'
    if reflection_full_profile; then
        DN2CPP_BEFORE_RENAMED_SLOT_FILLERS=1 gate_capture_ok "$out/before-renamed-slot-fillers" run_bounded "$out/ReflectInvoke$EXE_EXT"
        gate_output select "$out/metadata-layout.stdout" "$out/renamed-slot-fillers-prefix.stdout" --before '== renamed slot fillers ==' --policy crlf \
            --compare-exact "$out/before-renamed-slot-fillers.stdout"
    fi
    reflection_assert_lines "$native_file" any \
        '== renamed slot fillers ==' \
        'renamed-filler-calls=42/43/reuse/RenamedFillerDerived.Weigh' \
        'renamed-filler-interface=True/True/False/2/42/42/IRenamedFiller.Measure/RenamedFillerImpl.Weigh' \
        'renamed-filler-interface-inherited=True/True/False/2/43/43/IRenamedFiller.Measure/RenamedFillerImpl.Weigh' \
        'renamed-filler-object-derived=True/True/False/2/derived/derived/Object.ToString/ObjectMethodImpl.Render|True/True/False/2/907/907/Object.GetHashCode/ObjectMethodImpl.Hash' \
        'renamed-filler-object-hider=True/True/False/2/alias/alias/Object.ToString/ObjectMethodImpl.Render|True/True/False/2/701/701/Object.GetHashCode/ObjectMethodImpl.Hash' \
        'renamed-filler-object-load-generic=ObjectMethodImplGeneric`1.Render/ObjectMethodImplGeneric`1.Hash/generic/1103' \
        'renamed-filler-reuse=True/True/False/2/reuse/reuse/Object.ToString/RenamedObjectReuse.Show' \
        'renamed-filler-minted=True/True/False/2/44/44/IRenamedFiller.Measure/RenamedFillerBox`1.Weigh|True/True/False/2/42/42/IRenamedFiller.Measure/RenamedFillerImpl.Weigh|True/True/False/2/45/45/IRenamedFiller.Measure/RenamedFillerImpl.Weigh' \
        'renamed-filler-minted-object=True/True/False/2/box/box/Object.ToString/ObjectMethodImpl.Render|True/True/False/2/1201/1201/Object.GetHashCode/ObjectMethodImpl.Hash|True/True/False/2/alias/alias/Object.ToString/ObjectMethodImpl.Render' \
        'renamed-filler-minted-load=ObjectMethodImplBox`1.Render/ObjectMethodImpl.Render/RenamedFillerBox`1.Weigh/RenamedFillerImpl.Weigh' \
        'renamed-filler-variant=True/True/False/2/source/source/IRenamedSource`1.Take/RenamedSource.Fetch|True/True/False/2/source/source/IRenamedSource`1.Take/IRenamedSource`1.Take' \
        'renamed-filler-variant-load=source/RenamedSource.Fetch' \
        'renamed slot fillers end'
    if reflection_full_profile; then
        DN2CPP_BEFORE_DELEGATE_LISTS=1 gate_capture_ok "$out/before-delegate-lists" run_bounded "$out/ReflectInvoke$EXE_EXT"
        gate_output select "$out/metadata-layout.stdout" "$out/delegate-lists-prefix.stdout" --before '== invocation list remove runs ==' --policy crlf \
            --compare-exact "$out/before-delegate-lists.stdout"
    fi
    reflection_assert_lines "$native_file" 1 \
        '== invocation list remove runs ==' 'invocation list remove runs end' \
        '== reflected bound delegate remove runs ==' 'reflected bound delegate remove runs end'
    reflection_assert_lines "$native_file" any \
        '== invocation lists ==' 'invocation lists end' \
        '== invocation list entries ==' 'invocation list entries end' \
        '== invocation list enumeration ==' 'invocation list enumeration end' \
        '== invocation list enumeration scale ==' 'long chain: 512/512 entries True' \
        'invocation list enumeration scale end' \
        '== delegate invoker declarations ==' 'cold invoker=ColdInvoker' \
        'cold ref invoker=ColdRefInvoker' 'cold shared distinct=True' \
        'unconstructed variance view=null' \
        'delegate invoker declarations end' \
        '== recursive delegate declarations ==' 'recursive delegate identities=True/True' \
        'recursive delegate declarations end'
    if reflection_full_profile; then
        DN2CPP_BEFORE_RECURSIVE_DELEGATE=1 gate_capture_ok "$out/before-recursive-delegate" run_bounded "$out/ReflectInvoke$EXE_EXT"
        gate_output select "$out/metadata-layout.stdout" "$out/recursive-delegate-prefix.stdout" --before '== recursive delegate declarations ==' --policy crlf \
            --compare-exact "$out/before-recursive-delegate.stdout"
    fi
    reflection_assert_lines "$native_file" any \
        'metadata-layout-begin' \
        'metadata-layout-cache-capacity=72/1296' \
        'metadata-layout-cache-threads=1296/1296' \
        'metadata-layout-interface-receivers=21000' \
        'metadata-layout-end' \
        'metadata-layout-shared-type=True/True/True/True/True' \
        'metadata-compression-begin' \
        'metadata-compression-labels=field/property/constructor/method/parameter' \
        'metadata-compression-inheritance=v5/Direct' \
        'metadata-compression-generic-value=15/Int32/True' \
        'metadata-compression-generic-reference=text/String/True' \
        'metadata-compression-plain-generic=True/True' \
        'metadata-compression-end' \
        'existing-constructor-message: Exception has been thrown by the target of an invocation.' \
        'existing-constructor-method-composed-flags: TargetInvocationException InvalidOperationException 80131604' \
        'existing-constructor-end' \
        'activator-cold-generic=73'
    if reflection_full_profile; then
        DN2CPP_BEFORE_EXISTING_CONSTRUCTOR=1 gate_capture_ok "$out/before-existing-constructor" run_bounded "$out/ReflectInvoke$EXE_EXT"
        gate_output select "$out/metadata-layout.stdout" "$out/existing-constructor-prefix.stdout" --before 'existing-constructor-begin' --policy crlf \
            --compare-exact "$out/before-existing-constructor.stdout"
        DN2CPP_BEFORE_COLD_ACTIVATOR=1 gate_capture_ok "$out/before-cold-activator" run_bounded "$out/ReflectInvoke$EXE_EXT"
        gate_output select "$out/metadata-layout.stdout" "$out/cold-activator-prefix.stdout" --before 'activator-cold-generic=73' --policy crlf \
            --compare-exact "$out/before-cold-activator.stdout"
    fi
    reflection_assert_lines "$native_file" any \
        'delegate-method-shared=True/True' \
        'delegate-method-generic=Int32/String' \
        'delegate-method-runtime-owned=True/True' \
        'delegate-method-struct-interface=StructProbe/Value/31/31' \
        'delegate-method-explicit-interface=ExplicitProbe/True/41/41' \
        'delegate-method-default-interface=IDefaultProbe/Default/101' \
        'delegate-method-interface-generic=ImplicitGeneric/String/ExplicitGeneric/True/Int32/p5' \
        'delegate-method-array-generic=Int32[]/String[]' \
        'delegate-method-generic-hider=GvmBase/base/GvmLeaf/leaf' \
        'delegate-method-generic-covariant=CovariantLeaf/CovariantLeaf/CovariantLeaf' \
        'delegate-method-end' \
        'delegate-method-interface-begin' \
        'delegate-method-generic-explicit-order=explicit/PlainFirstGeneric/True/explicit/ExplicitFirstGeneric/True' \
        'delegate-method-derived-default=derived/IDerivedDefault/True' \
        'delegate-method-derived-generic=derived/IDerivedGenericDefault/True' \
        'delegate-method-derived-struct=derived/IDerivedDefault' \
        'delegate-method-derived-inherited=derived/IDerivedDefault' \
        'delegate-method-derived-typed=derived/True' \
        'delegate-method-derived-same=same/IDerivedSame' \
        'delegate-method-derived-runtime-type=derived/IRuntimeDerivedDefault/True' \
        'delegate-method-derived-generic-runtime-type=derived/derived/IRuntimeGenericDerivedDefault/True' \
        'delegate-method-inherited-generic-runtime-type=mid/mid/RuntimeGvmMid' \
        'delegate-method-interface-end' \
        'interface-gvm-dispatch-begin' \
        'interface-gvm-explicit-overloads=generic/integer' \
        'interface-gvm-explicit-overloads-generic-interface=generic/integer' \
        'interface-gvm-plain-and-explicit-overload=plain/int-explicit/Pick/True' \
        'interface-gvm-qualifier-prefix=plain/longer/Pick/True' \
        'interface-gvm-qualifier-arity=plain/explicit-generic/Pick/True' \
        'interface-gvm-dispatch-end' \
        'interface-redeclaration-begin' \
        'interface-redeclaration-plain=derived-plain/derived-plain/RedeclaredDerived/plain' \
        'interface-redeclaration-unlisted=base-explicit/base-explicit/RedeclaredBase/explicit' \
        'interface-redeclaration-hider=implicit/implicit/ImplicitRedeclared/plain' \
        'interface-redeclaration-abstract=abstract-leaf/abstract-leaf/AbstractLeaf/plain' \
        'interface-redeclaration-generic-class=shared-box-String/shared-box-String/SharedRedeclaredBox`1/plain' \
        'interface-redeclaration-fill=fill-source/fill-source/FillSource/plain/fill-override/fill-override/FillOverride/plain' \
        'interface-redeclaration-explicit-mid=explicit-mid/explicit-mid/ExplicitMidRedeclared/explicit' \
        'interface-redeclaration-default=default/default/IRedeclaredDefault/plain/default-mid/default-mid/DefaultRedeclared/explicit' \
        'interface-redeclaration-closed-generic=of-derived-plain/of-derived-plain/RedeclaredOfDerived/plain' \
        'interface-redeclaration-runtime-type=runtime-box/runtime-box/Tag' \
        'interface-redeclaration-pick-plain=pick-derived-plain/pick-derived-plain/PickDerived/plain' \
        'interface-redeclaration-pick-unlisted=pick-base-explicit/pick-base-explicit/PickBase/explicit' \
        'interface-redeclaration-pick-hider=pick-implicit/pick-implicit/PickImplicit/plain/pick-virtual/pick-virtual/PickVirtual/plain' \
        'interface-redeclaration-pick-override=pick-override/pick-override/PickOverride/plain' \
        'interface-redeclaration-pick-fill=pick-source/pick-source/PickSource/plain/pick-target-override/pick-target-override/PickTargetOverride/plain' \
        'interface-redeclaration-end' \
        'runtime-level-gvm-begin' \
        'runtime-level-gvm-generic-base=root:Int32/String|leaf:Int32/String+root:Int32/String|leaf:Int32/String+root:Int32/String|Tag|True|True|True' \
        'runtime-level-gvm-unconstructed-base=leaf:String/Int32+root:String/Int32|leaf:String/Int32+root:String/Int32|True|Int32' \
        'runtime-level-gvm-two-arguments=pair:Int32,String/String|pair:Int32,Boolean/String|pair:Int32,Boolean/String|True' \
        'runtime-level-gvm-plain-base=own:Decimal/String|own:Decimal/String|True|own:Decimal|True' \
        'runtime-level-method-row=True|own:Decimal|True|Who' \
        'runtime-level-gvm-chain=chain:String+mid:String/Int32|chain:String+mid:String/Int32|True' \
        'runtime-level-gvm-inherited=mid:Boolean/Int32|mid:Boolean/Int32|True|Boolean' \
        'runtime-level-gvm-image-level=abstract-mid:Int32/Int32|True|True|True' \
        'runtime-level-gvm-interface=picker:Int32/String|picker:Int32/String|True|picker:Int32|True|Name' \
        'runtime-level-gvm-end'
    if reflection_full_profile; then
        DN2CPP_BEFORE_RUNTIME_LEVEL_GVM=1 gate_capture_ok "$out/before-runtime-level-gvm" run_bounded "$out/ReflectInvoke$EXE_EXT"
        gate_output select "$out/metadata-layout.stdout" "$out/runtime-level-gvm-prefix.stdout" --before 'runtime-level-gvm-begin' --policy crlf \
            --compare-exact "$out/before-runtime-level-gvm.stdout"
        DN2CPP_BEFORE_INTERFACE_REDECLARATION=1 gate_capture_ok "$out/before-interface-redeclaration" run_bounded "$out/ReflectInvoke$EXE_EXT"
        gate_output select "$out/metadata-layout.stdout" "$out/interface-redeclaration-prefix.stdout" --before 'interface-redeclaration-begin' --policy crlf \
            --compare-exact "$out/before-interface-redeclaration.stdout"
        DN2CPP_BEFORE_INTERFACE_SELECTION=1 gate_capture_ok "$out/before-interface-selection" run_bounded "$out/ReflectInvoke$EXE_EXT"
        gate_output select "$out/metadata-layout.stdout" "$out/interface-selection-prefix.stdout" --before 'delegate-method-interface-begin' --policy crlf \
            --compare-exact "$out/before-interface-selection.stdout"
        DN2CPP_BEFORE_DELEGATE_METHOD=1 gate_capture_ok "$out/before-delegate-method" run_bounded "$out/ReflectInvoke$EXE_EXT"
        gate_output select "$out/metadata-layout.stdout" "$out/delegate-method-prefix.stdout" --before 'delegate-method-begin' --policy crlf \
            --compare-exact "$out/before-delegate-method.stdout"
    fi
    reflection_assert_lines "$native_file" any \
        'ldftn-local-direct=12/Add' \
        'ldftn-local-nop=12/Add' \
        'ldftn-local-conv=12/Add' \
        'ldftn-local-snapshot=12/Add' \
        'ldftn-local-selected=12/Add/2/Subtract' \
        'ldftn-local-stack-join=12/Add/2/Subtract' \
        'ldftn-local-closed=C:x/Decorate' \
        'ldftn-local-calli=14' \
        'ldftn-local-dead-origin=2/Subtract' \
        'ldftn-local-virtual=15/VirtualDerived.Scale' \
        'ldftn-local-instance=15/Offset' \
        'ldftn-local-int64=12/Add' \
        'ldftn-local-address-taken=42/9/12/Add' \
        'ldftn-local-end'
    if reflection_full_profile; then
        DN2CPP_BEFORE_TYPEDEF_MEMBERREF=1 gate_capture_ok "$out/before-typedef-memberref" reflection_oracle "$_CG_APP"
        gate_output select "$out/metadata-layout.stdout" "$out/typedef-memberref-prefix.stdout" --before '== same-module TypeDef MemberRefs ==' --policy crlf \
            --compare-exact "$out/before-typedef-memberref.stdout"
    fi
    reflection_assert_lines "$native_file" any \
        '== same-module TypeDef MemberRefs ==' \
        'typedef overloads=25/x:body' 'typedef instance=15' \
        'typedef generic method=9' 'typedef generic owner=31/owner' \
        'same-module TypeDef MemberRefs end'
    if reflection_full_profile; then
        DN2CPP_BEFORE_ORDINARY_IL_INTERFACE=1 gate_capture_ok "$out/before-ordinary-interface-il" reflection_oracle "$_CG_APP"
        gate_output select "$out/metadata-layout.stdout" "$out/ordinary-interface-il-prefix.stdout" --before '== ordinary interface and ValueType IL ==' --policy crlf \
            --compare-exact "$out/before-ordinary-interface-il.stdout"
    fi
    reflection_assert_lines "$native_file" any \
        '== ordinary interface and ValueType IL ==' \
        'ldftn-local-sealed-interface=105/ISealedScale.Scale/205/ISealedScale.Shift' \
        'ldftn-local-valuetype-null=NRE/NRE/NRE/NRE' \
        'ldftn-local-valuetype-boxed=True/False/5/5' \
        '== value-type predicates folded for an enum ==' \
        'folded: DayOfWeek=True/False Shade=True/False Enum=False/True' \
        'folded in a generic body: Shade=True/False DayOfWeek=True/False int=True/False string=False/True' \
        'value-type predicates folded for an enum end' \
        'ordinary interface and ValueType IL end'
    if reflection_full_profile; then
        DN2CPP_BEFORE_OBJECT_METHODIMPL=1 gate_capture_ok "$out/before-object-methodimpl" reflection_oracle "$_CG_APP"
        gate_output select "$out/metadata-layout.stdout" "$out/object-methodimpl-prefix.stdout" --before '== Object slots with MethodImpl bodies ==' --policy crlf \
            --compare-exact "$out/before-object-methodimpl.stdout"
    fi
    reflection_assert_lines "$native_file" any \
        '== Object slots with MethodImpl bodies ==' \
        'object-methodimpl-body-base=alias/True/False/701' \
        'object-methodimpl-base=alias/alias/True/True/False/701' \
        'object-methodimpl-call-base=alias/True/True/False/701' \
        'object-methodimpl-body-derived=derived/True/False/907' \
        'object-methodimpl-derived=derived/derived/True/True/False/907' \
        'object-methodimpl-call-derived=derived/True/True/False/907' \
        'object-methodimpl-body-hider=alias/True/False/701' \
        'object-methodimpl-hider=alias/alias/True/True/False/701' \
        'object-methodimpl-call-hider=alias/True/True/False/701' \
        'object-methodimpl-body-generic-string=generic/True/False/1103' \
        'object-methodimpl-generic-string=generic/generic/True/True/False/1103' \
        'object-methodimpl-call-generic-string=generic/True/True/False/1103' \
        'object-methodimpl-body-generic-object=generic/True/False/1103' \
        'object-methodimpl-generic-object=generic/generic/True/True/False/1103' \
        'object-methodimpl-call-generic-object=generic/True/True/False/1103' \
        'Object slots with MethodImpl bodies end'
    # Every emitted body follows its `// Type::Method` line, CRLF-terminated on a
    # Windows host. Delegate tags belong to the rewritten bodies alone, since C#
    # never builds a delegate from a stored or joined address.
    local tag_owners stray_owners
    tag_owners=$(LC_ALL=C awk '{ sub(/\r$/, "") } /^\/\/ .*::/ { owner = substr($0, 4) }
        /int32_t [A-Za-z0-9_]+_delegate_tag/ { print owner }' "$out"/generated*.cpp | LC_ALL=C sort -u)
    grep -Fxq 'LdftnLocalSubset.Program::Selected' <<<"$tag_owners"
    stray_owners=$(grep -Ev '^LdftnLocalSubset\.Program::(Stored|NopSeparated|NativeConvert|SnapshotBeforeOverwrite|Selected|StackJoin|ClosedStored|RawCalli|DeadOrigins|VirtualStored|InstanceStored|Int64Stored|SealedInterface|SealedGenericInterface|OriginBoundary)$' <<<"$tag_owners" || true)
    if [ -n "$stray_owners" ]; then
        printf 'error: delegate tags outside the rewritten bodies:\n%s\n' "$stray_owners" >&2
        return 1
    fi
    if reflection_full_profile; then
        DN2CPP_BEFORE_LDFTN_LOCAL=1 gate_capture_ok "$out/before-ldftn-local" run_bounded "$out/ReflectInvoke$EXE_EXT"
        gate_output select "$out/metadata-layout.stdout" "$out/ldftn-local-prefix.stdout" --before 'ldftn-local-begin' --policy crlf \
            --compare-exact "$out/before-ldftn-local.stdout"
    fi
    reflection_assert_lines "$native_file" any \
        '== reflection invoke validation ==' \
        'target calls: 2' \
        'plain get, stray index: TargetParameterCountException' \
        'bound ValueType delegate: boxed:5' \
        'nullable result without value: null' \
        'current number format: separator:.' \
        'number from int: number:7' \
        'number from long: ArgumentException'
    if reflection_full_profile; then
        DN2CPP_BEFORE_INVOKE_VALIDATION=1 gate_capture_ok "$out/before-invoke-validation" run_bounded "$out/ReflectInvoke$EXE_EXT"
        gate_output select "$out/metadata-layout.stdout" "$out/invoke-validation-prefix.stdout" --before '== reflection invoke validation ==' --policy crlf \
            --compare-exact "$out/before-invoke-validation.stdout"
    fi
    reflection_assert_lines "$native_file" any \
        '== runtime handle relations ==' \
        'runtime NullReferenceException chain: NullReferenceException > SystemException > Exception > Object' \
        'ManualResetEvent after IDisposable: ObjectDisposedException' \
        'runtime handle relations end'
    local install
    for install in 'dn2cpp_set_relation_rows(rel_itf_sets, ' \
            'dn2cpp_intrinsic_set_base(&dn2cpp_null_reference_exception_type, &ti_System_SystemException);' \
            'dn2cpp_intrinsic_set_interfaces(&dn2cpp_semaphore_type, '; do
        if ! grep -Fq "$install" "$out"/generated*.cpp; then
            printf 'error: the init prologue lacks %s\n' "$install" >&2
            return 1
        fi
    done
    if reflection_full_profile; then
        DN2CPP_BEFORE_RUNTIME_HANDLE_RELATIONS=1 gate_capture_ok "$out/before-runtime-handle-relations" run_bounded "$out/ReflectInvoke$EXE_EXT"
        gate_output select "$out/metadata-layout.stdout" "$out/runtime-handle-relations-prefix.stdout" --before '== runtime handle relations ==' --policy crlf \
            --compare-exact "$out/before-runtime-handle-relations.stdout"
    fi
    gate_empty_string_clone_asserts "$out"

    if reflection_full_profile; then
        gate_capture_ok "$out/origin-before.dotnet" reflection_oracle "$_CG_APP" before-delegate-origin-boundaries
        gate_capture_ok "$out/origin-before.native" run_bounded "$out/ReflectInvoke$EXE_EXT" before-delegate-origin-boundaries
        gate_output select "$out/metadata-layout.stdout" "$out/origin-prefix.stdout" --before '== delegate origin boundaries ==' --policy crlf \
            --compare-exact "$out/origin-before.dotnet.stdout"
        gate_output compare "$out/origin-prefix.stdout" "$out/origin-before.native.stdout"
    fi
    reflection_assert_lines "$native_file" any \
        '== delegate origin boundaries ==' 'delegate-origin-first=12/Add/True' \
        'delegate-origin-second=2/Subtract/True' 'delegate origin boundaries end'

    gate_capture_ok "$out/runtime-type-relations.dotnet" reflection_oracle "$_CG_APP"
    gate_capture_ok "$out/runtime-type-relations.native" reflection_native_full "$out" ReflectInvoke
    gate_output compare "$out/runtime-type-relations.native.stdout" "$out/runtime-type-relations.dotnet.stdout"
    if reflection_full_profile; then
        gate_capture_ok "$out/runtime-type-relations-before.dotnet" reflection_oracle "$_CG_APP" before-runtime-type-relations
        gate_capture_ok "$out/runtime-type-relations-before.native" run_bounded "$out/ReflectInvoke$EXE_EXT" before-runtime-type-relations
        gate_output select "$out/runtime-type-relations.dotnet.stdout" "$out/runtime-type-relations-prefix.dotnet.stdout" --before '== runtime Type and Task relations ==' --policy crlf
        gate_output select "$out/runtime-type-relations.native.stdout" "$out/runtime-type-relations-prefix.native.stdout" --before '== runtime Type and Task relations ==' --policy crlf
        gate_output compare "$out/runtime-type-relations-prefix.dotnet.stdout" "$out/runtime-type-relations-before.dotnet.stdout"
        gate_output compare "$out/runtime-type-relations-prefix.native.stdout" "$out/runtime-type-relations-before.native.stdout"
    fi
    reflection_assert_lines "$native_file" any \
        '== runtime Type and Task relations ==' 'runtime Type and Task relations end'

    gate_capture_ok "$out/generic-method-definitions.dotnet" reflection_oracle "$_CG_APP"
    gate_capture_ok "$out/generic-method-definitions.native" reflection_native_full "$out" ReflectInvoke
    gate_output compare "$out/generic-method-definitions.native.stdout" "$out/generic-method-definitions.dotnet.stdout"
    if reflection_full_profile; then
        gate_capture_ok "$out/generic-method-definitions-before.dotnet" reflection_oracle "$_CG_APP" before-generic-method-definitions
        gate_capture_ok "$out/generic-method-definitions-before.native" run_bounded "$out/ReflectInvoke$EXE_EXT" before-generic-method-definitions
        gate_output select "$out/generic-method-definitions.dotnet.stdout" "$out/generic-method-definitions-prefix.dotnet.stdout" --before '== generic method definitions ==' --policy crlf
        gate_output select "$out/generic-method-definitions.native.stdout" "$out/generic-method-definitions-prefix.native.stdout" --before '== generic method definitions ==' --policy crlf
        gate_output compare "$out/generic-method-definitions-prefix.dotnet.stdout" "$out/generic-method-definitions-before.dotnet.stdout"
        gate_output compare "$out/generic-method-definitions-prefix.native.stdout" "$out/generic-method-definitions-before.native.stdout"
    fi
    reflection_assert_lines "$native_file" any \
        '== generic method definitions ==' 'generic method definitions end'
    for line in class struct owners overloads; do
        grep -Eq "^definition roots $line=" "$native" \
            || { echo "FAIL: generic method definition root witness missing: $line" >&2; return 1; }
    done
    reflection_expected_lines=()
    for line in class struct owner-int owner-string inherited echo private unreached template-unreached; do
        reflection_expected_lines+=("definition $line list: count=1 definitions=True identity=True" "definition $line flags: generic=True definition=True contains=True" "definition $line parameter 0: name=U generic=True contains=True identity=True" "definition $line open invoke=InvalidOperationException/InvalidOperationException/InvalidOperationException")
    done
    reflection_assert_lines "$native_file" any "${reflection_expected_lines[@]}"
    reflection_expected_lines=()
    for line in class struct owner-int owner-string echo private; do
        reflection_expected_lines+=("definition $line canonical: operator=True equals=True reference=True lookup=True self=True")
    done
    reflection_assert_lines "$native_file" any "${reflection_expected_lines[@]}"
    reflection_assert_lines "$native_file" any \
        'definition inherited canonical: operator=True equals=True reference=True lookup=False self=False' \
        'definition echo signature: return=True parameter=True'
    gate_capture_ok "$out/generic-method-boundary.dotnet" reflection_oracle "$_CG_APP" generic-method-boundary-outcomes
    gate_capture_ok "$out/generic-method-boundary.native" run_bounded "$out/ReflectInvoke$EXE_EXT" generic-method-boundary-outcomes
    for axis in dotnet native; do
        boundary_file="$out/generic-method-boundary.$axis.stdout"
        gate_output view "$boundary_file" "$boundary_file.records" --policy crlf
        boundary="$boundary_file.records"
        gate_output select "$boundary_file" "$out/closed-method-constraints.$axis.stdout" \
            --from '== closed method constraints ==' --policy crlf || return 1
        reflection_assert_lines "$boundary_file" any \
            '== generic method AOT instantiations ==' 'generic method AOT instantiations end'
        for line in unreached missing-argument template-unreached; do
            gate_output witness "$boundary_file" "definition boundary $line found=True" --count any --policy crlf \
                || { echo "FAIL: generic method boundary definition missing ($axis): $line" >&2; return 1; }
            if [ "$axis" = native ]; then
                gate_output witness "$boundary_file" "definition boundary $line fault=PlatformNotSupportedException" --count any --policy crlf \
                    || { echo "FAIL: missing AOT instantiation was not refused: $line" >&2; return 1; }
            fi
        done
        if [ "$axis" = dotnet ]; then
            reflection_assert_lines "$boundary_file" any \
                'definition boundary unreached result=never:Int32:8' \
                'definition boundary missing-argument result=Boolean:8' \
                'definition boundary template-unreached result=Int64:8' \
                'missing constrained body argument=True invoke=True'
        else
            gate_output witness "$boundary_file" \
                'missing constrained body PlatformNotSupportedException: ReflectGenericMethodSubset.DefinitionSignatureOwner::NewConstrained[ReflectGenericMethodSubset.DefinitionConstraintBase] in ReflectInvoke: this closed generic instantiation has no compiled code; fix: name the closed generic instantiation statically' --policy crlf || return 1
        fi
    done
    gate_output compare "$out/closed-method-constraints.native.stdout" "$out/closed-method-constraints.dotnet.stdout" --policy crlf || return 1
    gate_output byte-witness "$out/closed-method-constraints.native.stdout" \
        'constructor valid argument=True invoke=True' --policy crlf || return 1
    for line in constructor interface; do
        gate_output match-record "$out/closed-method-constraints.native.stdout" "^$line invalid ArgumentException: .+" --policy crlf || return 1
    done

    if reflection_full_profile; then
        gate_capture_ok "$out/formal-method-parameters-before.dotnet" reflection_oracle "$_CG_APP" before-formal-method-parameters
        gate_capture_ok "$out/formal-method-parameters-before.native" run_bounded "$out/ReflectInvoke$EXE_EXT" before-formal-method-parameters
    fi
    for axis in dotnet native; do
        if reflection_full_profile; then
            gate_output select "$out/generic-method-definitions.$axis.stdout" "$out/formal-method-parameters-prefix.$axis.stdout" --before '== formal method parameters ==' --policy crlf \
                --compare-exact "$out/formal-method-parameters-before.$axis.stdout"
        fi
    done
    reflection_assert_lines "$native_file" any \
        '== formal method parameters ==' 'formal method parameters end' \
        'formal names: name=U full=<null> qualified=<null>' 'formal assembly owner=True' \
        'formal namespaces: parameter=ReflectGenericMethodSubset declaring=ReflectGenericMethodSubset' \
        'formal global names: namespace=<null> name=U' \
        'formal assembly closed-owner=True inherited=True' 'formal activation=ArgumentException' \
        'formal array allocation=NotSupportedException' 'formal uninitialized=ArgumentException' \
        'formal signature: found=True reference=True' 'formal foreign signature found=False'
    # The CLR oracle decides normalization for both definition and closed sources.
    grep -Eq '^formal mapped definition: ' "$native"
    grep -Eq '^formal mapped closed: ' "$native"
    gate_capture_ok "$out/formal-type-boundary.dotnet" reflection_oracle "$_CG_APP" formal-type-boundary-outcomes
    gate_capture_ok "$out/formal-type-boundary.native" run_bounded "$out/ReflectInvoke$EXE_EXT" formal-type-boundary-outcomes
    for axis in dotnet native; do
        boundary_file="$out/formal-type-boundary.$axis.stdout"
        gate_output view "$boundary_file" "$boundary_file.records" --policy crlf
        boundary="$boundary_file.records"
        reflection_assert_lines "$boundary_file" any \
            '== formal type compositions ==' 'formal type compositions end' \
            '== formal method compositions ==' 'formal method compositions end'
        reflection_expected_lines=()
        for line in generic array rank2-array; do
            reflection_expected_lines+=("formal composition $line contains=True")
        done
        reflection_assert_lines "$boundary_file" any "${reflection_expected_lines[@]}"
        gate_output witness "$boundary_file" 'formal composition generic activation=ArgumentException' --count any --policy crlf
        reflection_expected_lines=()
        for line in metadata-answer compiled; do
            reflection_expected_lines+=("formal method composition $line: definition=False contains=True" "formal method composition $line invoke=InvalidOperationException")
        done
        reflection_assert_lines "$boundary_file" any "${reflection_expected_lines[@]}"
    done
    gate_output compare "$out/formal-type-boundary.native.stdout" "$out/formal-type-boundary.dotnet.stdout"

    if reflection_full_profile; then
        gate_capture_ok "$out/mixed-generic-definitions-before.dotnet" reflection_oracle "$_CG_APP" before-mixed-generic-definitions
        gate_capture_ok "$out/mixed-generic-definitions-before.native" run_bounded "$out/ReflectInvoke$EXE_EXT" before-mixed-generic-definitions
    fi
    for axis in dotnet native; do
        if reflection_full_profile; then
            gate_output select "$out/generic-method-definitions.$axis.stdout" "$out/mixed-generic-definitions-prefix.$axis.stdout" --before '== mixed generic method definitions ==' --policy crlf \
                --compare-exact "$out/mixed-generic-definitions-before.$axis.stdout"
        fi
    done
    reflection_assert_lines "$native_file" any \
        '== mixed generic method definitions ==' 'mixed generic method definitions end' 'mixed roots=7/text' \
        'formal declaring own: reference=True operator=True method-owner=True' \
        'formal declaring owner-int: reference=True operator=True method-owner=False' \
        'formal declaring owner-string: reference=True operator=True method-owner=False' \
        'formal declaring inherited: reference=True operator=True method-owner=True'
    for line in Never Echo; do
        gate_output witness "$native_file" "mixed $line GetMethods count=1" --count any --policy crlf
        for route in GetMember GetMembers; do
            reflection_assert_lines "$native_file" any \
                "mixed $line $route count=1" \
                "mixed $line $route flags: generic=True definition=True contains=True" \
                "mixed $line $route arguments=1 name=U" \
                "mixed $line $route identity: reference=True operator=True equals=True" \
                "mixed $line $route signature: return=True parameter=True return-parameter=True" \
                "mixed $line $route invoke=InvalidOperationException"
        done
    done
    gate_capture_ok "$out/generic-signature-boundary.dotnet" reflection_oracle "$_CG_APP" generic-signature-boundary-outcomes
    gate_capture_ok "$out/generic-signature-boundary.native" run_bounded "$out/ReflectInvoke$EXE_EXT" generic-signature-boundary-outcomes
    for axis in dotnet native; do
        boundary_file="$out/generic-signature-boundary.$axis.stdout"
        gate_output view "$boundary_file" "$boundary_file.records" --policy crlf
        boundary="$boundary_file.records"
        reflection_assert_lines "$boundary_file" any \
            '== generic signature type boundaries ==' 'generic signature type boundaries end' \
            'signature roots: array=1 byref=7 list=1 enumerable=True function=True task=True' \
            'signature closed byref invoke=7 value=7'
        for line in ArrayShape RefShape ListShape EnumerableShape FunctionShape TaskShape; do
            reflection_assert_lines "$boundary_file" any \
                "signature $line GetMethods count=1" \
                "signature $line closed definition=False contains=False"
            for route in GetMethod GetMethods; do
                gate_output witness "$boundary_file" "signature $line $route definition=True contains=True" --count any --policy crlf
                for query in return parameter return-parameter; do
                    if [ "$line" = RefShape ] && [ "$query" != parameter ]; then
                        gate_output witness "$boundary_file" "signature $line $route $query=type:U|parameter=True|contains=True" --count any --policy crlf
                    else
                        gate_output match-record "$boundary_file" "signature $line $route $query=type:.*\\|parameter=False\\|contains=True" --policy crlf --count any \
                            || { echo "FAIL: CLR composed signature oracle missing: $line $route $query" >&2; return 1; }
                    fi
                done
            done
            if [ "$line" != RefShape ]; then
                case "$line" in
                    ArrayShape) expected='System.Int32[]' ;;
                    ListShape) expected='System.Collections.Generic.List`1[System.Int32]' ;;
                    EnumerableShape) expected='System.Collections.Generic.IEnumerable`1[System.Int32]' ;;
                    FunctionShape) expected='System.Func`2[System.Int32,System.Boolean]' ;;
                    TaskShape) expected='System.Threading.Tasks.Task`1[System.Int32]' ;;
                esac
                for query in return parameter return-parameter; do
                    gate_output witness "$boundary_file" "signature $line closed $query=type:$expected|parameter=False|contains=False" --count any --policy crlf
                done
            fi
        done
        # Closed byref queries use the same signature handle as MakeByRefType.
        reflection_assert_lines "$boundary_file" any \
            'signature RefShape closed return=type:System.Int32|parameter=False|contains=False' \
            'signature RefShape closed return-parameter=type:System.Int32|parameter=False|contains=False' \
            'signature RefShape closed parameter=type:System.Int32&|parameter=False|contains=False'
        reflection_assert_lines "$boundary_file" any \
            'signature constraints Unconstrained count=0' 'signature constraints ValueConstrained count=1'             'signature constraints ValueConstrained type=System.ValueType'             'signature constraints InterfaceConstrained count=1'             'signature constraints InterfaceConstrained type=ReflectGenericMethodSubset.IDefinitionConstraint'             'signature constraints ReferenceConstrained count=0' 'signature constraints BaseConstrained count=1'             'signature constraints BaseConstrained type=ReflectGenericMethodSubset.DefinitionConstraintBase'
        expected='ReflectGenericMethodSubset.DefinitionConstraintBase'
        reflection_assert_lines "$boundary_file" any \
            'signature constrained InterfaceConstrained interfaces=1' \
            'signature constrained InterfaceConstrained interface=ReflectGenericMethodSubset.IDefinitionConstraint' \
            "signature constrained BaseConstrained base=$expected" \
            'signature constrained BaseConstrained interfaces=0' \
            'signature constrained InterfaceConstrained base=System.Object'
    done

    gate_output compare "$out/generic-signature-boundary.native.stdout" "$out/generic-signature-boundary.dotnet.stdout"

    if reflection_full_profile; then
        gate_capture_ok "$out/formal-reflected-owners-before.dotnet" reflection_oracle "$_CG_APP" before-formal-reflected-owners
        gate_capture_ok "$out/formal-reflected-owners-before.native" run_bounded "$out/ReflectInvoke$EXE_EXT" before-formal-reflected-owners
    fi
    for axis in dotnet native; do
        if reflection_full_profile; then
            gate_output select "$out/generic-method-definitions.$axis.stdout" "$out/formal-reflected-owners-prefix.$axis.stdout" --before '== formal parameter reflected owners ==' --policy crlf \
                --compare-exact "$out/formal-reflected-owners-before.$axis.stdout"
        fi
    done
    reflection_assert_lines "$native_file" any \
        '== formal parameter reflected owners ==' 'formal parameter reflected owners end'
    for line in own owner-int owner-string inherited global; do
        gate_output witness "$native_file" "formal reflected $line: declaring-reference=True declaring-operator=True reflected-reference=True reflected-operator=True same-reference=True same-operator=True" --count any --policy crlf
        case "$line" in
            own|global) expected=True ;;
            *) expected=False ;;
        esac
        gate_output witness "$native_file" "formal reflected $line lookup: expected=True parameter-same=$expected" --count any --policy crlf
    done

    if reflection_full_profile; then
        gate_capture_ok "$out/formal-classification-before.dotnet" reflection_oracle "$_CG_APP" before-formal-classification
        gate_capture_ok "$out/formal-classification-before.native" run_bounded "$out/ReflectInvoke$EXE_EXT" before-formal-classification
    fi
    for axis in dotnet native; do
        if reflection_full_profile; then
            gate_output select "$out/generic-method-definitions.$axis.stdout" "$out/formal-classification-prefix.$axis.stdout" --before '== formal method parameter classification ==' --policy crlf \
                --compare-exact "$out/formal-classification-before.$axis.stdout"
        fi
    done
    reflection_assert_lines "$native_file" any \
        '== formal method parameter classification ==' 'formal method parameter classification end'
    for line in Free Value Reference; do
        expected='nested=True value=False class=True base=System.Object interfaces=0'
        if [ "$line" = Value ]; then
            expected='nested=True value=True class=False base=System.ValueType interfaces=0'
        fi
        for route in GetMethod GetMethods; do
            gate_output witness "$native_file" "formal classification $line $route: $expected" --count any --policy crlf
        done
        gate_output witness "$native_file" "formal classification $line GetMethods count=1" --count any --policy crlf
    done

    gate_output witness "$native_file" 'formal classification Value allocation: activation=ArgumentException array=NotSupportedException uninitialized=ArgumentException' --count any --policy crlf

    if reflection_full_profile; then
        gate_capture_ok "$out/metadata-formal-attributes-before.dotnet" reflection_oracle "$_CG_APP" before-metadata-formal-attributes
        gate_capture_ok "$out/metadata-formal-attributes-before.native" run_bounded "$out/ReflectInvoke$EXE_EXT" before-metadata-formal-attributes
    fi
    for axis in dotnet native; do
        if reflection_full_profile; then
            gate_output select "$out/generic-method-definitions.$axis.stdout" "$out/metadata-formal-attributes-prefix.$axis.stdout" --before '== metadata formal parameter attributes ==' --policy crlf \
                --compare-exact "$out/metadata-formal-attributes-before.$axis.stdout"
        fi
    done
    reflection_assert_lines "$native_file" any \
        '== metadata formal parameter attributes ==' 'metadata formal parameter attributes end'
    for line in metadata ordinary; do
        case "$line" in
            metadata) expected=32; parameter=T ;;
            ordinary) expected=0; parameter=U ;;
        esac
        reflection_assert_lines "$native_file" any \
            "metadata formal $line: name=$parameter attributes=$expected definition=True contains=True nested=True value=False class=True" \
            "metadata formal $line definition: attributes=$expected canonical=True" \
            "metadata formal $line closed definition: attributes=$expected canonical=True"
    done

    if reflection_full_profile; then
        gate_capture_ok "$out/formal-member-types-before.dotnet" reflection_oracle "$_CG_APP" before-formal-member-types
        gate_capture_ok "$out/formal-member-types-before.native" run_bounded "$out/ReflectInvoke$EXE_EXT" before-formal-member-types
    fi
    for axis in dotnet native; do
        if reflection_full_profile; then
            gate_output select "$out/generic-method-definitions.$axis.stdout" "$out/formal-member-types-prefix.$axis.stdout" --before '== formal parameter member types ==' --policy crlf \
                --compare-exact "$out/formal-member-types-before.$axis.stdout"
        fi
    done
    reflection_assert_lines "$native_file" any \
        '== formal parameter member types ==' 'formal parameter member types end'
    reflection_expected_lines=()
    for line in free value reference metadata; do
        reflection_expected_lines+=("formal member $line: type=32 memberinfo=32 nested=True")
    done
    reflection_assert_lines "$native_file" any "${reflection_expected_lines[@]}"
    reflection_assert_lines "$native_file" any \
        'formal member nested: type=128 memberinfo=128 nested=True' \
        'formal member top-level: type=32 memberinfo=32 nested=False'

    if reflection_full_profile; then
        gate_capture_ok "$out/definition-signature-closure-before.dotnet" reflection_oracle "$_CG_APP" before-definition-signature-closure
        gate_capture_ok "$out/definition-signature-closure-before.native" run_bounded "$out/ReflectInvoke$EXE_EXT" before-definition-signature-closure
    fi
    for axis in dotnet native; do
        if reflection_full_profile; then
            gate_output select "$out/generic-method-definitions.$axis.stdout" "$out/definition-signature-closure-prefix.$axis.stdout" --before '== definition signature closure ==' --policy crlf \
                --compare-exact "$out/definition-signature-closure-before.$axis.stdout"
        fi
    done
    reflection_assert_lines "$native_file" any \
        '== definition signature closure ==' 'definition signature closure end'
    for line in Pick QueuePick; do
        case "$line" in
            Pick) expected='DefinitionSignatureHolder`1' ;;
            QueuePick) expected='Queue`1' ;;
        esac
        for route in GetMethod GetMethods; do
            gate_output witness "$native_file" "signature closure $line $route definition=True" --count any --policy crlf
            for query in return parameter return-parameter; do
                gate_output match-record "$native_file" "signature closure $line $route $query: name=$expected full=.+ generic=True" --policy crlf --count any \
                    || { echo "FAIL: definition's closed signature type missing: $line $route $query" >&2; return 1; }
            done
            gate_output witness "$native_file" "signature closure $line $route identity: parameter=True return-parameter=True" --count any --policy crlf
        done
        gate_output witness "$native_file" "signature closure $line GetMethods count=1" --count any --policy crlf
    done

    if reflection_full_profile; then
        gate_capture_ok "$out/delegate-name-before.dotnet" reflection_oracle "$_CG_APP" before-delegate-name-bindings
        gate_capture_ok "$out/delegate-name-before.native" run_bounded "$out/ReflectInvoke$EXE_EXT" before-delegate-name-bindings
    fi
    for axis in dotnet native; do
        if reflection_full_profile; then
            gate_output select "$out/generic-method-definitions.$axis.stdout" "$out/delegate-name-prefix.$axis.stdout" --before '== delegate method name bindings ==' --policy crlf \
                --compare-exact "$out/delegate-name-before.$axis.stdout"
        fi
    done
    reflection_assert_lines "$native_file" any \
        '== delegate method name bindings ==' 'delegate method name bindings end'

    if reflection_full_profile; then
        gate_capture_ok "$out/delegate-signature-before.dotnet" reflection_oracle "$_CG_APP" before-delegate-signature-bindings
        gate_capture_ok "$out/delegate-signature-before.native" run_bounded "$out/ReflectInvoke$EXE_EXT" before-delegate-signature-bindings
    fi
    for axis in dotnet native; do
        if reflection_full_profile; then
            gate_output select "$out/generic-method-definitions.$axis.stdout" "$out/delegate-signature-prefix.$axis.stdout" --before '== delegate signature compatibility ==' --policy crlf \
                --compare-exact "$out/delegate-signature-before.$axis.stdout"
        fi
    done
    reflection_assert_lines "$native_file" any \
        '== delegate signature compatibility ==' \
        'signature ref object to value => null/null' 'signature value to ref object => null/null' \
        'signature ref to out => bound/bound' 'signature out to ref => bound/bound' \
        'signature pointer signedness => bound/null' 'signature native vs fixed pointer => null/null' \
        'signature native pointer signedness => bound/null' 'signature bool vs byte pointer => null/null' \
        'signature reference pointer argument => bound/null' 'signature reference pointer return => bound/null' \
        'signature reference deep pointer => null/null' 'signature function leaf to object pointer => null/null' \
        'signature headerless value return to ref => null/null' 'signature headerless ref alias => True' \
        'signature byref-like ref referent mismatch => null/null' 'signature byref-like ref exact => bound/bound' \
        'signature reference pointer calls => 46/256' \
        'signature function return mismatch => null/null' 'signature managed vs Cdecl => null/null' \
        'signature Cdecl vs Stdcall => bound/bound' 'signature suppressed order => bound/bound' \
        'signature function argument mismatch => null/null' 'signature closed static byref => null/null' \
        'signature shell MulticastDelegate => ArgumentException/type/ArgumentException/delegateType' \
        'signature byref modes => 44/44/45/closed' 'signature relaxed pointer call => 42' \
        'signature function return calls => 256/512' 'signature ref function alias => 1280' \
        'signature template known return mismatch => null/null' 'signature template known argument mismatch => null/null' \
        'signature template fixed => 1536/1792/2048/2304/True' 'delegate signature compatibility end'

    if reflection_full_profile; then
        gate_capture_ok "$out/function-pointer-invoke-before.dotnet" reflection_oracle "$_CG_APP" before-runtime-function-pointer-invoke
        gate_capture_ok "$out/function-pointer-invoke-before.native" run_bounded "$out/ReflectInvoke$EXE_EXT" before-runtime-function-pointer-invoke
    fi
    for axis in dotnet native; do
        if reflection_full_profile; then
            gate_output select "$out/generic-method-definitions.$axis.stdout" "$out/function-pointer-invoke-prefix.$axis.stdout" --before '== runtime function pointer invocation descriptors ==' --policy crlf \
                --compare-exact "$out/function-pointer-invoke-before.$axis.stdout"
        fi
    done
    reflection_assert_lines "$native_file" any \
        '== runtime function pointer invocation descriptors ==' \
        'signature invoke string => ArgumentException/0' 'signature invoke boxed integer => ArgumentException/0' \
        'signature invoke int pointer box => ArgumentException/0' 'signature invoke IntPtr => 256/1' \
        'signature invoke nested box => True/512' 'signature invoke nested box roundtrip => 512/1' \
        'runtime function pointer invocation descriptors end'

    if reflection_full_profile; then
        gate_capture_ok "$out/unsupported-referent-before.dotnet" reflection_oracle "$_CG_APP" before-unsupported-referent-signatures
        gate_capture_ok "$out/unsupported-referent-before.native" run_bounded "$out/ReflectInvoke$EXE_EXT" before-unsupported-referent-signatures
    fi
    for axis in dotnet native; do
        if reflection_full_profile; then
            gate_output select "$out/generic-method-definitions.$axis.stdout" "$out/unsupported-referent-prefix.$axis.stdout" --before '== unsupported referent delegate signatures ==' --policy crlf \
                --compare-exact "$out/unsupported-referent-before.$axis.stdout"
        fi
    done
    reflection_assert_lines "$native_file" any \
        '== unsupported referent delegate signatures ==' \
        'signature opaque return to object => null/null' 'signature opaque return mismatch => null/null' \
        'signature opaque return opposite => null/null' 'signature opaque return exact => bound/bound' \
        'signature opaque argument mismatch => null/null' 'signature opaque argument opposite => null/null' \
        'signature opaque argument exact => bound/bound' 'signature opaque typed alias => False/True/True' \
        'unsupported referent delegate signatures end'

    if reflection_full_profile; then
        gate_capture_ok "$out/ordinary-template-before.dotnet" reflection_oracle "$_CG_APP" before-ordinary-template-signatures
        gate_capture_ok "$out/ordinary-template-before.native" run_bounded "$out/ReflectInvoke$EXE_EXT" before-ordinary-template-signatures
    fi
    for axis in dotnet native; do
        if reflection_full_profile; then
            gate_output select "$out/generic-method-definitions.$axis.stdout" "$out/ordinary-template-prefix.$axis.stdout" --before '== ordinary runtime delegate signature controls ==' --policy crlf \
                --compare-exact "$out/ordinary-template-before.$axis.stdout"
        fi
    done
    reflection_assert_lines "$native_file" any \
        '== ordinary runtime delegate signature controls ==' \
        'signature ordinary known return mismatch => null/null' \
        'signature ordinary known argument mismatch => null/null' \
        'signature ordinary known shape mismatch => null/null' \
        'signature ordinary template fixed => 7/8/True' \
        'signature ordinary compiled ref => 42/42/42' \
        'ordinary runtime delegate signature controls end'

    if reflection_full_profile; then
        gate_capture_ok "$out/ordinary-overload-before.dotnet" reflection_oracle "$_CG_APP" before-ordinary-overload-selection
        gate_capture_ok "$out/ordinary-overload-before.native" run_bounded "$out/ReflectInvoke$EXE_EXT" before-ordinary-overload-selection
    fi
    for axis in dotnet native; do
        if reflection_full_profile; then
            gate_output select "$out/generic-method-definitions.$axis.stdout" "$out/ordinary-overload-prefix.$axis.stdout" --before '== ordinary runtime overload selection ==' --policy crlf \
                --compare-exact "$out/ordinary-overload-before.$axis.stdout"
        fi
    done
    reflection_assert_lines "$native_file" any \
        '== ordinary runtime overload selection ==' \
        'signature overload ref => bound/7/11/bound/7/11' \
        'signature overload declaring base => bound/37/11/bound/37/11' \
        'signature overload reference arguments => 27/fixed' \
        'signature overload pointer => 17/11' 'signature overload pointer return => 256' \
        'signature overload ref return => 19/19' \
        'signature overload composed types => True/True/True' \
        'signature overload composed ref => bound/47/True/bound/47/True' \
        'signature overload generic family => 57/True' 'signature overload constant argument => 67/True' \
        'ordinary runtime overload selection end'

    if reflection_full_profile; then
        gate_capture_ok "$out/shape-overload-before.dotnet" reflection_oracle "$_CG_APP" before-shape-overload-selection
        gate_capture_ok "$out/shape-overload-before.native" run_bounded "$out/ReflectInvoke$EXE_EXT" before-shape-overload-selection
    fi
    for axis in dotnet native; do
        if reflection_full_profile; then
            gate_output select "$out/generic-method-definitions.$axis.stdout" "$out/shape-overload-prefix.$axis.stdout" --before '== structured runtime overload selection ==' --policy crlf \
                --compare-exact "$out/shape-overload-before.$axis.stdout"
        fi
    done
    reflection_assert_lines "$native_file" any \
        '== structured runtime overload selection ==' \
        'signature overload function => 87/87' 'signature overload deep pointer => 97/97' \
        'signature overload distinct deep levels => 107/107' 'structured runtime overload selection end'

    if reflection_full_profile; then
        gate_capture_ok "$out/leaf-overload-before.dotnet" reflection_oracle "$_CG_APP" before-leaf-overload-selection
        gate_capture_ok "$out/leaf-overload-before.native" run_bounded "$out/ReflectInvoke$EXE_EXT" before-leaf-overload-selection
    fi
    for axis in dotnet native; do
        if reflection_full_profile; then
            gate_output select "$out/generic-method-definitions.$axis.stdout" "$out/leaf-overload-prefix.$axis.stdout" --before '== function leaf overload selection ==' --policy crlf \
                --compare-exact "$out/leaf-overload-before.$axis.stdout"
        fi
    done
    reflection_assert_lines "$native_file" any \
        '== function leaf overload selection ==' \
        'signature overload array => 117/117' 'signature overload matrix => 127/127' \
        'signature overload array rank => 137/137' 'signature overload opaque function leaf => 157/157/157/157' \
        'function leaf overload selection end'

    if reflection_full_profile; then
        gate_capture_ok "$out/identity-overload-before.dotnet" reflection_oracle "$_CG_APP" before-identity-overload-selection
        gate_capture_ok "$out/identity-overload-before.native" run_bounded "$out/ReflectInvoke$EXE_EXT" before-identity-overload-selection
    fi
    for axis in dotnet native; do
        if reflection_full_profile; then
            gate_output select "$out/generic-method-definitions.$axis.stdout" "$out/identity-overload-prefix.$axis.stdout" --before '== omitted identity overload selection ==' --policy crlf \
                --compare-exact "$out/identity-overload-before.$axis.stdout"
        fi
    done
    reflection_assert_lines "$native_file" any \
        '== omitted identity overload selection ==' \
        'signature overload absent generic family => 167/167' \
        'omitted identity overload selection end'

    if reflection_full_profile; then
        gate_capture_ok "$out/runtime-argument-before.dotnet" reflection_oracle "$_CG_APP" before-runtime-argument-overloads
        gate_capture_ok "$out/runtime-argument-before.native" run_bounded "$out/ReflectInvoke$EXE_EXT" before-runtime-argument-overloads
    fi
    for axis in dotnet native; do
        if reflection_full_profile; then
            gate_output select "$out/generic-method-definitions.$axis.stdout" "$out/runtime-argument-prefix.$axis.stdout" --before '== runtime type argument overload selection ==' --policy crlf \
                --compare-exact "$out/runtime-argument-before.$axis.stdout"
        fi
    done
    reflection_assert_lines "$native_file" any \
        '== runtime type argument overload selection ==' \
        'signature overload synthesized argument => 87/87' 'signature overload generic argument difference => 177/177' \
        'runtime type argument overload selection end'

    if reflection_full_profile; then
        gate_capture_ok "$out/family-type-before.dotnet" reflection_oracle "$_CG_APP" before-family-type-overloads
        gate_capture_ok "$out/family-type-before.native" run_bounded "$out/ReflectInvoke$EXE_EXT" before-family-type-overloads
    fi
    for axis in dotnet native; do
        if reflection_full_profile; then
            gate_output select "$out/generic-method-definitions.$axis.stdout" "$out/family-type-prefix.$axis.stdout" --before '== generic family and runtime type overload selection ==' --policy crlf \
                --compare-exact "$out/family-type-before.$axis.stdout"
        fi
    done
    reflection_assert_lines "$native_file" any \
        '== generic family and runtime type overload selection ==' \
        'signature overload nongeneric shape => 197/197' \
        'signature overload runtime child difference => 197/197' \
        'signature overload runtime family difference => 197/197' \
        'generic family and runtime type overload selection end'

    if reflection_full_profile; then
        gate_capture_ok "$out/enum-signature-before.dotnet" reflection_oracle "$_CG_APP" before-enum-signature-bindings
        gate_capture_ok "$out/enum-signature-before.native" run_bounded "$out/ReflectInvoke$EXE_EXT" before-enum-signature-bindings
    fi
    for axis in dotnet native; do
        if reflection_full_profile; then
            gate_output select "$out/generic-method-definitions.$axis.stdout" "$out/enum-signature-prefix.$axis.stdout" --before '== delegate enum signature compatibility ==' --policy crlf \
                --compare-exact "$out/enum-signature-before.$axis.stdout"
        fi
    done
    reflection_assert_lines "$native_file" any \
        '== delegate enum signature compatibility ==' \
        'enum closed instance name => -113/-113/1/True' \
        'enum closed instance method => -113/-113/1/True' \
        'enum MethodInfo type => 227/227/1' 'enum MethodInfo generic => 60001/60001/1' \
        'enum runtime clone name => 4045620583/4045620583/1' \
        'enum runtime clone method => 4045620583/4045620583/1' \
        'enum closed static => 60001/60004/1' 'enum closed static value => null' \
        'delegate enum signature compatibility end'
    for backing_value in S8:-113 U8:227 S16:-30001 U16:60001 S32:-2000000001 \
        U32:4045620583 S64:-8000000000000000001 U64:17293822569102704641; do
        backing=${backing_value%%:*}
        value=${backing_value#*:}
        for relation in 'underlying to enum' 'enum to underlying' 'distinct enums'; do
            for api in name method; do
                gate_output witness "$native_file" "enum $backing $relation $api => $value/$value/1/True" --count any --policy crlf \
                    || { echo "FAIL: enum delegate value changed: $backing/$relation/$api" >&2; return 1; }
            done
        done
    done
    for query in signedness width bool char 'native int' 'ordinary widening' \
        'ref enum to int' 'ref int to enum' 'out enum to int' 'ref return enum' 'function identity'; do
        for api in name method; do
            gate_output witness "$native_file" "enum $query $api => null" --count any --policy crlf \
                || { echo "FAIL: enum delegate accepted an incompatible signature: $query/$api" >&2; return 1; }
        done
    done
    for query in 'pointer enum to int' 'pointer enum to uint'; do
        gate_output witness "$native_file" "enum $query name => null" --count any --policy crlf \
            || { echo "FAIL: named enum pointer identity changed: $query" >&2; return 1; }
        gate_output witness "$native_file" "enum $query method => bound" --count any --policy crlf \
            || { echo "FAIL: MethodInfo enum pointer compatibility changed: $query" >&2; return 1; }
    done

    if reflection_full_profile; then
        gate_capture_ok "$out/intrinsic-pointer-before.dotnet" reflection_oracle "$_CG_APP" before-intrinsic-pointer-bindings
        gate_capture_ok "$out/intrinsic-pointer-before.native" run_bounded "$out/ReflectInvoke$EXE_EXT" before-intrinsic-pointer-bindings
    fi
    for axis in dotnet native; do
        if reflection_full_profile; then
            gate_output select "$out/generic-method-definitions.$axis.stdout" "$out/intrinsic-pointer-prefix.$axis.stdout" --before '== intrinsic pointer identity actual ==' --policy crlf \
                --compare-exact "$out/intrinsic-pointer-before.$axis.stdout"
        fi
        reflection_assert_lines "$out/generic-method-definitions.$axis.stdout" 1 \
            '== intrinsic pointer identity actual ==' 'intrinsic pointer identity actual end' \
            'Invoke return => True/4660/1' 'Invoke wrong argument => ArgumentException/0'
        for api in name method; do
            for query in 'Token object' 'Token registration' 'parameter object' 'parameter registration' \
                'return object' 'return registration' 'deep registration' 'deep depth' 'ordinary leaf' 'ordinary depth' 'clone object'; do
                gate_output witness "$out/generic-method-definitions.$axis.stdout" "bind $query $api => null/calls=0" --policy crlf --count any \
                    || { echo "FAIL: incompatible intrinsic pointer accepted: $axis/$query/$api" >&2; return 1; }
            done
            reflection_assert_lines "$out/generic-method-definitions.$axis.stdout" any \
                "call Token $api => True/4660/4660/2" "call parameter $api => 7/0/1" \
                "call return $api => 4660/1" "call deep $api => 4660/4660/1" "call ordinary $api => 4660/1" \
                "call clone $api => 4660/4660/1"
        done
        for query in primitive reference; do
            for api_result in name:null method:bound; do
                api=${api_result%%:*}
                result=${api_result#*:}
                gate_output witness "$out/generic-method-definitions.$axis.stdout" "bind $query relaxation $api => $result/calls=0" --policy crlf --count any \
                    || { echo "FAIL: ordinary pointer relaxation changed: $axis/$query/$api" >&2; return 1; }
            done
        done
    done

    if reflection_full_profile; then
        gate_capture_ok "$out/intrinsic-pointer-overload-before.dotnet" reflection_oracle "$_CG_APP" before-intrinsic-pointer-overloads
        gate_capture_ok "$out/intrinsic-pointer-overload-before.native" run_bounded "$out/ReflectInvoke$EXE_EXT" before-intrinsic-pointer-overloads
    fi
    for axis in dotnet native; do
        if reflection_full_profile; then
            gate_output select "$out/generic-method-definitions.$axis.stdout" "$out/intrinsic-pointer-overload-prefix.$axis.stdout" --before '== intrinsic pointer overload identity ==' --policy crlf \
                --compare-exact "$out/intrinsic-pointer-overload-before.$axis.stdout"
        fi
        reflection_assert_lines "$out/generic-method-definitions.$axis.stdout" 1 \
            '== intrinsic pointer overload identity ==' 'intrinsic pointer overload identity end' \
            'call pointer overload soft => True/4660/4660/14' 'call pointer overload hard => True/4660/4660/14'
    done

    if reflection_full_profile; then
        gate_capture_ok "$out/intrinsic-pointer-family-before.dotnet" reflection_oracle "$_CG_APP" before-intrinsic-pointer-families
        gate_capture_ok "$out/intrinsic-pointer-family-before.native" run_bounded "$out/ReflectInvoke$EXE_EXT" before-intrinsic-pointer-families
    fi
    for axis in dotnet native; do
        if reflection_full_profile; then
            gate_output select "$out/generic-method-definitions.$axis.stdout" "$out/intrinsic-pointer-family-prefix.$axis.stdout" --before '== intrinsic pointer family identity ==' --policy crlf \
                --compare-exact "$out/intrinsic-pointer-family-before.$axis.stdout"
        fi
        reflection_assert_lines "$out/generic-method-definitions.$axis.stdout" 1 \
            '== intrinsic pointer family identity ==' 'intrinsic pointer family identity end' \
            'pointer family => ValueTask`1' 'call pointer family soft => True/4660/4660/14' \
            'call pointer family hard => True/4660/4660/14'
    done

    for section in generic array; do
        if [ "$section" = generic ]; then
            before=before-intrinsic-generic-pointers
            begin='== intrinsic generic pointer identity =='
            end='intrinsic generic pointer identity end'
        else
            before=before-intrinsic-array-arguments
            begin='== intrinsic pointer array argument identity =='
            end='intrinsic pointer array argument identity end'
        fi
        if reflection_full_profile; then
            gate_capture_ok "$out/intrinsic-$section-before.dotnet" reflection_oracle "$_CG_APP" "$before"
            gate_capture_ok "$out/intrinsic-$section-before.native" run_bounded "$out/ReflectInvoke$EXE_EXT" "$before"
        fi
        for axis in dotnet native; do
            if reflection_full_profile; then
                gate_output select "$out/generic-method-definitions.$axis.stdout" "$out/intrinsic-$section-prefix.$axis.stdout" --before "$begin" --policy crlf
                gate_output compare "$out/intrinsic-$section-prefix.$axis.stdout" "$out/intrinsic-$section-before.$axis.stdout" \
                    || { echo "FAIL: opaque pointer prefix changed: $axis/$section" >&2; return 1; }
            fi
            reflection_assert_lines "$out/generic-method-definitions.$axis.stdout" 1 \
                "$begin" "$end" \
                "call pointer $section soft => True/4660/4660/14/0/True" \
                "call pointer $section hard => True/4660/4660/14/0/True"
            if [ "$section" = array ]; then
                gate_output witness "$out/generic-method-definitions.$axis.stdout" 'pointer dynamic array => 1/True' --policy crlf --count 1 \
                    || { echo "FAIL: dynamic array must run once: $axis" >&2; return 1; }
            fi
        done
    done

    for section in 'constant argument' 'array child' 'MD array child'; do
        case "$section" in
            'constant argument') before=before-intrinsic-constant-arguments ;;
            'array child') before=before-intrinsic-array-children ;;
            'MD array child') before=before-intrinsic-MD-array-children ;;
        esac
        key=${section// /-}
        begin="== intrinsic pointer $section identity =="
        end="intrinsic pointer $section identity end"
        if reflection_full_profile; then
            gate_capture_ok "$out/intrinsic-$key-before.dotnet" reflection_oracle "$_CG_APP" "$before"
            gate_capture_ok "$out/intrinsic-$key-before.native" run_bounded "$out/ReflectInvoke$EXE_EXT" "$before"
        fi
        for axis in dotnet native; do
            if reflection_full_profile; then
                gate_output select "$out/generic-method-definitions.$axis.stdout" "$out/intrinsic-$key-prefix.$axis.stdout" --before "$begin" --policy crlf
                gate_output compare "$out/intrinsic-$key-prefix.$axis.stdout" "$out/intrinsic-$key-before.$axis.stdout" \
                    || { echo "FAIL: pointer structure prefix changed: $axis/$section" >&2; return 1; }
            fi
            reflection_assert_lines "$out/generic-method-definitions.$axis.stdout" 1 \
                "$begin" "$end" \
                "call pointer $section soft => True/4660/4660/14/0/True" \
                "call pointer $section hard => True/4660/4660/14/0/True"
        done
    done

    runtime_template_binding_prefix_asserts "$out"

    # Full identities bind independently of Invoke marshalling and template shape.
    gate_capture_ok "$out/delegate-signature-boundary.dotnet" reflection_oracle "$_CG_APP" delegate-signature-boundary-outcomes
    gate_capture_ok "$out/delegate-signature-boundary.native" run_bounded "$out/ReflectInvoke$EXE_EXT" delegate-signature-boundary-outcomes
    for axis in dotnet native; do
        boundary_file="$out/delegate-signature-boundary.$axis.stdout"
        gate_output view "$boundary_file" "$boundary_file.records" --policy crlf
        boundary="$boundary_file.records"
        reflection_assert_lines "$boundary_file" any \
            '== runtime delegate signature boundaries ==' 'signature template missing => null' \
            'runtime delegate signature boundaries end'
        for query in 'return' 'nested return' 'nested argument'; do
            reflection_assert_lines "$boundary_file" any \
                "signature template dependent $query => null/null" \
                "signature template matching $query => bound/bound"
        done
        reflection_assert_lines "$boundary_file" any \
            'signature opaque return invoke => returned' \
            'signature opaque argument invoke => ArgumentException'
        for query in 'ref' 'pointer' 'ref return' 'pointer return' 'class ref' 'class return'; do
            reflection_assert_lines "$boundary_file" any \
                "signature ordinary $query matching => bound/bound" \
                "signature ordinary $query mismatch => null/null"
        done
        if [ "$axis" = dotnet ]; then
            reflection_assert_lines "$boundary_file" any \
                'signature ordinary ref object => null/null' \
                'signature ordinary ref invoke => null' \
                'signature ordinary pointer invoke => returned'
        else
            reflection_assert_lines "$boundary_file" any \
                'signature ordinary ref object => null/null' \
                'signature ordinary ref invoke => NotSupportedException' \
                'signature ordinary pointer invoke => NotSupportedException'
        fi
        reflection_assert_lines "$boundary_file" any \
            '== ordinary runtime delegate signature boundaries ==' \
            'signature ordinary template missing => null' 'ordinary runtime delegate signature boundaries end'
    done
    if reflection_full_profile; then
        gate_capture_ok "$out/ordinary-template-boundary-before.dotnet" reflection_oracle "$_CG_APP" delegate-signature-before-ordinary-boundary
        gate_capture_ok "$out/ordinary-template-boundary-before.native" run_bounded "$out/ReflectInvoke$EXE_EXT" delegate-signature-before-ordinary-boundary
    fi
    for axis in dotnet native; do
        if reflection_full_profile; then
            gate_output select "$out/delegate-signature-boundary.$axis.stdout" "$out/ordinary-template-boundary-prefix.$axis.stdout" --before '== ordinary runtime delegate signature boundaries ==' --policy crlf \
                --compare-exact "$out/ordinary-template-boundary-before.$axis.stdout"
        fi
    done
    if reflection_full_profile; then
        gate_capture_ok "$out/ordinary-overload-boundary-before.dotnet" reflection_oracle "$_CG_APP" delegate-signature-before-overload-boundary
        gate_capture_ok "$out/ordinary-overload-boundary-before.native" run_bounded "$out/ReflectInvoke$EXE_EXT" delegate-signature-before-overload-boundary
    fi
    for axis in dotnet native; do
        if reflection_full_profile; then
            gate_output select "$out/delegate-signature-boundary.$axis.stdout" "$out/ordinary-overload-boundary-prefix.$axis.stdout" --before '== unresolved ordinary overload selection ==' --policy crlf \
                --compare-exact "$out/ordinary-overload-boundary-before.$axis.stdout"
        fi
        boundary_file="$out/delegate-signature-boundary.$axis.stdout"
        gate_output view "$boundary_file" "$boundary_file.records" --policy crlf
        boundary="$boundary_file.records"
        reflection_assert_lines "$boundary_file" any \
            '== unresolved ordinary overload selection ==' 'unresolved ordinary overload selection end'
        reflection_assert_lines "$boundary_file" any \
            'signature overload coincident ref => bound/8/10/bound/8/10' \
            'signature overload coincident composed => bound/48/False/bound/48/False'
        result=bound
        gate_output witness "$boundary_file" 'signature overload reordered base => bound' --count any --policy crlf
        for query in 'coincident reference' 'coincident pointer' 'coincident pointer return' \
            'coincident ref return' 'coincident constant'; do
            gate_output witness "$boundary_file" "signature overload $query => $result" --count any --policy crlf
        done
    done

    if reflection_full_profile; then
        gate_capture_ok "$out/shape-overload-boundary-before.dotnet" reflection_oracle "$_CG_APP" delegate-signature-before-shape-boundary
        gate_capture_ok "$out/shape-overload-boundary-before.native" run_bounded "$out/ReflectInvoke$EXE_EXT" delegate-signature-before-shape-boundary
    fi
    for axis in dotnet native; do
        if reflection_full_profile; then
            gate_output select "$out/delegate-signature-boundary.$axis.stdout" "$out/shape-overload-boundary-prefix.$axis.stdout" --before '== unresolved structured overload selection ==' --policy crlf \
                --compare-exact "$out/shape-overload-boundary-before.$axis.stdout"
        fi
        boundary_file="$out/delegate-signature-boundary.$axis.stdout"
        gate_output view "$boundary_file" "$boundary_file.records" --policy crlf
        boundary="$boundary_file.records"
        reflection_assert_lines "$boundary_file" any \
            '== unresolved structured overload selection ==' 'unresolved structured overload selection end'
        result=bound
        for query in 'coincident function' 'coincident deep pointer'; do
            gate_output witness "$boundary_file" "signature overload $query => $result" --count any --policy crlf
        done
    done

    if reflection_full_profile; then
        gate_capture_ok "$out/leaf-overload-boundary-before.dotnet" reflection_oracle "$_CG_APP" delegate-signature-before-leaf-boundary
        gate_capture_ok "$out/leaf-overload-boundary-before.native" run_bounded "$out/ReflectInvoke$EXE_EXT" delegate-signature-before-leaf-boundary
    fi
    for axis in dotnet native; do
        if reflection_full_profile; then
            gate_output select "$out/delegate-signature-boundary.$axis.stdout" "$out/leaf-overload-boundary-prefix.$axis.stdout" --before '== unresolved function leaf overload selection ==' --policy crlf \
                --compare-exact "$out/leaf-overload-boundary-before.$axis.stdout"
        fi
        boundary_file="$out/delegate-signature-boundary.$axis.stdout"
        gate_output view "$boundary_file" "$boundary_file.records" --policy crlf
        boundary="$boundary_file.records"
        reflection_assert_lines "$boundary_file" any \
            '== unresolved function leaf overload selection ==' 'unresolved function leaf overload selection end'
        result=bound
        for query in 'coincident array' 'coincident matrix' 'direct array identity'; do
            gate_output witness "$boundary_file" "signature overload $query => $result" --count any --policy crlf
        done
    done

    if reflection_full_profile; then
        gate_capture_ok "$out/identity-overload-boundary-before.dotnet" reflection_oracle "$_CG_APP" delegate-signature-before-identity-boundary
        gate_capture_ok "$out/identity-overload-boundary-before.native" run_bounded "$out/ReflectInvoke$EXE_EXT" delegate-signature-before-identity-boundary
    fi
    for axis in dotnet native; do
        if reflection_full_profile; then
            gate_output select "$out/delegate-signature-boundary.$axis.stdout" "$out/identity-overload-boundary-prefix.$axis.stdout" --before '== unresolved omitted identity overload selection ==' --policy crlf \
                --compare-exact "$out/identity-overload-boundary-before.$axis.stdout"
        fi
        boundary_file="$out/delegate-signature-boundary.$axis.stdout"
        gate_output view "$boundary_file" "$boundary_file.records" --policy crlf
        boundary="$boundary_file.records"
        reflection_assert_lines "$boundary_file" any \
            '== unresolved omitted identity overload selection ==' 'unresolved omitted identity overload selection end'
        result=bound
        for query in 'coincident generic family'; do
            for mode in soft hard; do
                gate_output witness "$boundary_file" "signature overload $query $mode => $result" --count any --policy crlf
            done
        done
    done

    if reflection_full_profile; then
        gate_capture_ok "$out/runtime-argument-boundary-before.dotnet" reflection_oracle "$_CG_APP" delegate-signature-before-runtime-argument-boundary
        gate_capture_ok "$out/runtime-argument-boundary-before.native" run_bounded "$out/ReflectInvoke$EXE_EXT" delegate-signature-before-runtime-argument-boundary
    fi
    for axis in dotnet native; do
        if reflection_full_profile; then
            gate_output select "$out/delegate-signature-boundary.$axis.stdout" "$out/runtime-argument-boundary-prefix.$axis.stdout" --before '== matching runtime generic identity boundaries ==' --policy crlf \
                --compare-exact "$out/runtime-argument-boundary-before.$axis.stdout"
        fi
        boundary_file="$out/delegate-signature-boundary.$axis.stdout"
        gate_output view "$boundary_file" "$boundary_file.records" --policy crlf
        boundary="$boundary_file.records"
        result=bound
        reflection_assert_lines "$boundary_file" any \
            '== matching runtime generic identity boundaries ==' 'matching runtime generic identity boundaries end' \
            "signature overload generic identity soft => $result" "signature overload generic identity hard => $result"
    done

    for axis in dotnet native; do
        if [ "$axis" = dotnet ]; then
            if reflection_full_profile; then
                gate_capture_ok "$out/constructor-name-before.$axis" reflection_oracle "$_CG_APP" before-delegate-constructor-names
            fi
            gate_capture_ok "$out/constructor-name-full.$axis" reflection_oracle "$_CG_APP"
        else
            if reflection_full_profile; then
                gate_capture_ok "$out/constructor-name-before.$axis" run_bounded "$out/ReflectInvoke$EXE_EXT" before-delegate-constructor-names
            fi
            gate_capture_ok "$out/constructor-name-full.$axis" reflection_native_full "$out" ReflectInvoke
        fi
        if reflection_full_profile; then
            gate_output select "$out/constructor-name-full.$axis.stdout" "$out/constructor-name-prefix.$axis.stdout" --before '== delegate constructor body names ==' --policy crlf
            gate_output compare "$out/constructor-name-prefix.$axis.stdout" "$out/constructor-name-before.$axis.stdout" \
                || { echo "FAIL: constructor name prefix changed: $axis" >&2; return 1; }
        fi
        reflection_assert_lines "$out/constructor-name-full.$axis.stdout" 1 \
            '== delegate constructor body names ==' 'delegate constructor body names end' \
            'constructor soft => 5/True/InvalidCastException' \
            'constructor hard => 17/InvalidCastException' \
            'constructor normalized => 5/InvalidCastException' \
            'constructor private base => 29/9/InvalidCastException' \
            'constructor soft mismatches => True/True/True' 'constructor missing => True' \
            'constructor hard mismatch => ArgumentException' 'constructor hard missing => ArgumentException'
    done

    gate_capture_ok "$out/delegate-name-boundary.dotnet" reflection_oracle "$_CG_APP" delegate-name-boundary-outcomes
    gate_capture_ok "$out/delegate-name-boundary.native" run_bounded "$out/ReflectInvoke$EXE_EXT" delegate-name-boundary-outcomes
    for axis in dotnet native; do
        boundary_file="$out/delegate-name-boundary.$axis.stdout"
        gate_output view "$boundary_file" "$boundary_file.records" --policy crlf
        boundary="$boundary_file.records"
        reflection_assert_lines "$boundary_file" any \
            '== delegate name signature boundaries ==' \
            'name boundary unrelated function name => null' \
            'name boundary function argument mismatch => null' \
            'name boundary function return => bound' \
            'name boundary function return mismatch => null' \
            'name boundary MethodInfo function return mismatch => null' \
            'name boundary MethodInfo ref object mismatch => null' \
            'name boundary constructor return mismatch => null' \
            'name boundary constructor argument mismatch => null' \
            'name boundary initializer argument mismatch => null' \
            'name boundary MethodInfo ref value mismatch => null' \
            'name boundary enum underlying => bound' \
            'name boundary MethodInfo enum underlying => bound' \
            'delegate name signature boundaries end'
        reflection_expected_lines=()
        for line in \
            'own constructor => bound' 'base constructor => bound' 'static initializer => bound' \
            'constructor query normalization => bound' 'initializer query normalization => bound'; do
            reflection_expected_lines+=("name boundary $line")
        done
        reflection_assert_lines "$boundary_file" any "${reflection_expected_lines[@]}"
    done

    # Initial intrinsic lookup allocates one native method row; enumeration can
    # allocate inherited Object rows. Each native row includes its symbolic signature and return-attribute table.
    # Synthesized metadata rows hold MethodInfo inline and are interned on cold lookup.
    # Enforce each operation's first and repeated allocation budget independently.
    # The capture reports time too, but timing is not a pass/fail threshold.
    DN2CPP_REFLECTION_MEASURE=1 gate_capture_ok "$out/allocations" run_bounded "$out/ReflectInvoke$EXE_EXT"
    cp "$out/allocations.stdout" "$out/allocations.csv"
    if ! gate_python gates/measure-reflection-metadata.py --check-allocation-limits \
            gates/expected/reflection-allocations.csv "$out/allocations.csv" \
            > "$out/allocation-check.json"; then
        cat "$out/allocation-check.json" >&2
        return 1
    fi
    echo "reflection allocation budgets OK"
}

# This gate measures C++ member inference from the original assembly metadata.
# Managed preservation is covered by build-and-run-preserve-control.sh.
DN2CPP_GATE_EXTRA_CONTEXT="${DN2CPP_GATE_EXTRA_CONTEXT:-}|managed-format-provider-identity|before-headerless-reference-identity"
DN2CPP_GATE_EXTRA_INPUTS="$DN2CPP_GATE_EXTRA_INPUTS gates/_formal-constraint-metadata.sh samples/dotnet/ReflectInvoke/FormalConstraintsOnly.csproj samples/dotnet/ReflectInvoke/FormalConstraintsOnlyProgram.cs samples/dotnet/TrimReflectLib/TrimReflectLib.csproj samples/dotnet/TrimReflectLib/Lib.cs samples/dotnet/MultiAssemblyAlias/MultiAssemblyAlias.csproj samples/dotnet/MultiAssemblyAlias/FormalConstraintCollision.cs"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|formal-constraints:packed,native,uncompressed,trimmed,unshared,parallel,recursive,closed-synth|formal-declaring-methods:typical-owner,cold-reverse,token-zero,unloaded,stripped,parallel|formal-declaring-methods-prefix:before-formal-declaring-methods|formal-constraints-unshared-build:-p:FormalConstraintsUnshared=true|formal-constraints-prefix:before-formal-constraint-metadata|stripped-formal-constraints:repeated-owner-guard"
DN2CPP_GATE_EXTRA_INPUTS="$DN2CPP_GATE_EXTRA_INPUTS gates/fixtures/reflection-unused-signatures/Ext/ConstraintCollision.cs"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|open-signatures:raw-MethodDef-context,metadata-only-methods,validated-Make,parallel,unloaded|formal-constraints:scoped-nongeneric,unloaded-identity,lazy-relations,finite-nested,unloaded-scoped-leaves,nested-assignability"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|definition-members:symbolic,inheritance,typed-lookup,guards,nested,parallel,cold-warm-transitive-relations|definition-members-packed:normal-ildiet|definition-members-prefix:before-generic-definition-members"
DN2CPP_GATE_EXTRA_INPUTS="$DN2CPP_GATE_EXTRA_INPUTS gates/_reflected-events.sh samples/dotnet/ReflectInvoke/ReflectedEventsOnly.csproj samples/dotnet/ReflectInvoke/ReflectedEventsOnlyProgram.cs samples/dotnet/ReflectInvoke/ReflectedEventsPreservationProgram.cs gates/fixtures/reflected-event-preservation.xml"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|reflected-events:packed,native,uncompressed,trimmed,unshared,normal-ildiet,exotic-semantics,runtime-owner|reflected-events-unshared-build:-p:ReflectedEventsUnshared=true|reflected-events-prefix:before-reflected-events|reflected-events-preservation-build:-p:ReflectedEventsPreservation=true"
reflection_layout_axis=default
gate_python gates/fixtures/reflection-gate-inputs-test.py
bash gates/fixtures/reflection-gate-inputs.sh "${DN2CPP_PYTHON:-}"
DN2CPP_STRICT_COMPLETION=1 DN2CPP_GATE_EXTRA_CONTEXT="${DN2CPP_GATE_EXTRA_CONTEXT:-}|strict-completion" \
    corelib_diff_gate ReflectInvoke --no-ildiet --reflection-trim-level none --link-xml samples/dotnet/ReflectInvoke/link.xml System.ComponentModel.TypeConverter System.Linq System.Threading.Tasks.Parallel \
        --reflection-metadata 'ReflectInvoke.ReturnParameterAttributesSubset+PackedReturnRows`1=packed'
# The default driver's existing CLR comparison checks parity; pin the new
# witness so a skipped tail cannot make both outputs look successful.
gate_output byte-witness "$_CG_OUT/gate.native.stdout" --count 1 --policy crlf \
    'runtime Int16.CompareTo(Int16): 4' 'runtime Byte.Parse(String): 42' \
    'runtime IntPtr.ToInt64(): -17' 'runtime Byte.Parse by name: no unique overload' \
    'runtime Task.FromResult<int>: 73/True/True/True' \
    'new T() type=System.Object same=False' \
    'new T() pooled=Exception/WaitingForActivation' \
    'value-type predicate of a runtime argument: int=True string=False' \
    'parameter modifier arrays=0/0' 'property attributes: SpecialName/True' 'default comparer=True/False/5/True' \
    'TypeInfo declared Int32 Twice(Int32) returns 42' 'default binder finds Int32 Thrice(Int32) returns 42' \
    'runtime Exception.Message: set/reworded' 'runtime Void .ctor(System.String, System.Exception): outer/reworded' \
    'runtime bound: True/Int32 CompareTo(System.Object)/Void Pick(System.Exception)/Void Pick(System.Exception)' 'members: 1/1/1/1' \
    'runtime Void .ctor(): built' 'runtime Void .ctor(Char, Int32): xxx/True' 'runtime System.Type[] EmptyTypes: True' \
    'runtime System.Object GetFormat(System.Type): System.Int32/True' 'runtime System.Object Clone(): 5' \
    'runtime struct result: System.Runtime.CompilerServices.TaskAwaiter`1[System.SByte]/True/5' \
    "runtime struct argument: Object of type 'System.Int32' cannot be converted to type 'System.Runtime.CompilerServices.TaskAwaiter\`1[System.SByte]'." \
    'runtime handle result: System.Threading.CancellationTokenRegistration/True/True' \
    'runtime nested result: System.Runtime.CompilerServices.YieldAwaitable+YieldAwaiter/System.Runtime.CompilerServices.YieldAwaitable' \
    'delegates over culture slots end' \
    'runtime type System.Threading.WaitHandle: 100081/False/True' \
    'culture slots read as objects end' \
    'selected Int32 Length: 3' \
    'selected T[] Empty[T](): System.Guid[]' \
    'selected System.Threading.Tasks.ValueTask`1[TResult] FromResult[TResult](TResult): 00000000-0000-0000-0000-000000000000' \
    'selected Byte CreateSaturating[TOther](TOther): 255' \
    'selected Type fields: ./True' \
    'selected Exception._message denied: False' \
    'unknown receiver System.Runtime.CompilerServices.TaskAwaiter`1[System.Int16]: 7/True///True' \
    'unknown receiver System.Text.StringBuilder: //4//True' \
    'unknown receiver System.Int32[]: //2//True' \
    'unknown receiver System.TimeSpan: ///-00:00:03/True' \
    'runtime closed: 0/0/False' \
    'inherited Int32 GetHashCode(): System.Object/False/1/1'
for axis in native dotnet; do
    if [ "$axis" = native ]; then
        gate_capture_ok "$_CG_OUT/private-accessors-before.$axis" run_bounded "$_CG_OUT/ReflectInvoke$EXE_EXT" before-inherited-private-accessors
    else
        gate_capture_ok "$_CG_OUT/private-accessors-before.$axis" reflection_oracle "$_CG_APP" before-inherited-private-accessors
    fi
    gate_output select "$_CG_OUT/gate.$axis.stdout" "$_CG_OUT/private-accessors-prefix.$axis.stdout" --before '== inherited private property accessors ==' --policy crlf \
        --compare-exact "$_CG_OUT/private-accessors-before.$axis.stdout"
    reflection_assert_lines "$_CG_OUT/gate.$axis.stdout" 1 \
        '== inherited private property accessors ==' \
        'inherited setter capabilities=True/False methods=True/False' \
        'inherited getter capabilities=False/True methods=False/True' \
        'inherited index setter capabilities=True/False methods=True/False' \
        'inherited index getter capabilities=False/True methods=False/True' \
        'cold inherited setter capabilities=True/False methods=True/False' \
        'cold inherited getter capabilities=False/True methods=False/True' \
        'inherited private property accessors end'
done
for axis in native dotnet; do
    if [ "$axis" = native ]; then
        gate_capture_ok "$_CG_OUT/return-attributes-before.$axis" run_bounded "$_CG_OUT/ReflectInvoke$EXE_EXT" before-return-parameter-attributes
    else
        gate_capture_ok "$_CG_OUT/return-attributes-before.$axis" reflection_oracle "$_CG_APP" before-return-parameter-attributes
    fi
    gate_output select "$_CG_OUT/gate.$axis.stdout" "$_CG_OUT/return-attributes-prefix.$axis.stdout" --before '== return parameter attributes ==' --policy crlf \
        --compare-exact "$_CG_OUT/return-attributes-before.$axis.stdout"
    gate_output byte-witness "$_CG_OUT/gate.$axis.stdout" --count 1 --policy crlf \
        '== return parameter attributes ==' 'return parameter attributes end' \
        'return native data=True/2' 'return packed data=True/1/T' \
        'ordinary parameter data=True/1' \
        'return native arg=1/String/data' 'return native arg=1/String/retained' 'return packed arg=1/String/generic' \
        'return native instance=native/named/7/-1/True' 'return packed instance=packed/generic/9/U/True' \
        'late parameter data=1/1' 'late parameter call=17'
done
if grep -Eq '^// (NativeReturnRows|PackedReturnRows[^:]*)::|^// ReturnDataAttribute::(\.ctor|set_Name)$' "$_CG_OUT"/generated*.cpp "$_CG_OUT/generated.h"; then
    echo 'FAIL: a return-parameter metadata read retained an owner or attribute body' >&2
    exit 1
fi
for member in .ctor set_Name; do
    grep -qE "^// ReturnNoteAttribute::${member//./\\.}$" "$_CG_OUT"/generated*.cpp "$_CG_OUT/generated.h" \
        || { echo "FAIL: return attribute construction omitted $member" >&2; exit 1; }
done
grep -qE '^// ReturnKeptAttribute::\.ctor$' "$_CG_OUT"/generated*.cpp "$_CG_OUT/generated.h" \
    || { echo 'FAIL: return attribute independent constructor control was not retained' >&2; exit 1; }
grep -qE '^extern const Dn2CppMethodInfo md_native_methtab_.*NativeReturnRows\[\]' "$_CG_OUT"/generated*.cpp \
    || { echo 'FAIL: native return attribute method rows were not exercised' >&2; exit 1; }
grep -qE '^alignas\(2\) static const uint8_t md_record_definition_.*PackedReturnRows.*_methods\[\]' "$_CG_OUT"/generated*.cpp \
    || { echo 'FAIL: packed return attribute definition rows were not exercised' >&2; exit 1; }
for axis in native dotnet; do
    if [ "$axis" = native ]; then
        gate_capture_ok "$_CG_OUT/public-type-before.$axis" run_bounded "$_CG_OUT/ReflectInvoke$EXE_EXT" before-public-type-predicates
    else
        gate_capture_ok "$_CG_OUT/public-type-before.$axis" reflection_oracle "$_CG_APP" before-public-type-predicates
    fi
    gate_output select "$_CG_OUT/gate.$axis.stdout" "$_CG_OUT/public-type-prefix.$axis.stdout" \
        --before '== public type predicates ==' --policy crlf \
        --compare-exact "$_CG_OUT/public-type-before.$axis.stdout"
    gate_output byte-witness "$_CG_OUT/gate.$axis.stdout" '== public type predicates ==' \
        'type predicates Int32=True/False/False' 'type predicates List`1=True/False/False' \
        'type predicates List`1=False/False/False' 'type predicates Int32[]=False/False/False' \
        'type predicates T=False/True/False' 'type predicates T=False/False/True' 'public type predicates end' \
        '== custom MemberInfo construction ==' 'custom member=custom-name/Custom/True' \
        'custom MemberInfo construction end' 'module attribute masks=2/2/2/3 constructed=0' \
        'module attribute data read-only' 'custom module overrides=2 base=NotImplementedException' \
        'null module=NullReferenceException' 'null module argument=target' \
        'module method=True/True/2/2' --count 1 --policy crlf
done
for axis in native dotnet; do
    if [ "$axis" = native ]; then
        gate_capture_ok "$_CG_OUT/invoke-member-before.$axis" run_bounded "$_CG_OUT/ReflectInvoke$EXE_EXT" before-invoke-member
        gate_capture_ok "$_CG_OUT/activator-static-before.$axis" run_bounded "$_CG_OUT/ReflectInvoke$EXE_EXT" before-activator-static-lookup
        gate_capture_ok "$_CG_OUT/intrinsic-selected-before.$axis" run_bounded "$_CG_OUT/ReflectInvoke$EXE_EXT" before-intrinsic-selected-members
        gate_capture_ok "$_CG_OUT/invoke-member-boundaries.$axis" run_bounded "$_CG_OUT/ReflectInvoke$EXE_EXT" \
            invoke-member-boundaries OnlyDynamic
    else
        gate_capture_ok "$_CG_OUT/invoke-member-before.$axis" reflection_oracle "$_CG_APP" before-invoke-member
        gate_capture_ok "$_CG_OUT/activator-static-before.$axis" reflection_oracle "$_CG_APP" before-activator-static-lookup
        gate_capture_ok "$_CG_OUT/intrinsic-selected-before.$axis" reflection_oracle "$_CG_APP" before-intrinsic-selected-members
        gate_capture_ok "$_CG_OUT/invoke-member-boundaries.$axis" reflection_oracle "$_CG_APP" \
            invoke-member-boundaries OnlyDynamic
    fi
    gate_output select "$_CG_OUT/gate.$axis.stdout" "$_CG_OUT/invoke-member-prefix.$axis.stdout" \
        --before '== Type.InvokeMember ==' --policy crlf \
        --compare-exact "$_CG_OUT/invoke-member-before.$axis.stdout"
    gate_output select "$_CG_OUT/gate.$axis.stdout" "$_CG_OUT/activator-static-prefix.$axis.stdout" \
        --before '== Activator static constructor lookup ==' --policy crlf \
        --compare-exact "$_CG_OUT/activator-static-before.$axis.stdout"
    gate_output select "$_CG_OUT/gate.$axis.stdout" "$_CG_OUT/intrinsic-selected-prefix.$axis.stdout" \
        --before '== intrinsic members a lookup selects ==' --policy crlf \
        --compare-exact "$_CG_OUT/intrinsic-selected-before.$axis.stdout"
    gate_output byte-witness "$_CG_OUT/gate.$axis.stdout" --count 1 --policy crlf \
        '== intrinsic members a lookup selects ==' 'Math.Abs invoke=7 delegate=7' 'by-name delegates=True,True,7,0,' \
        'preserved Math.Sqrt delegate=3 Type.GetElementType invoke=System.String' \
        'TaskFactory<int>.StartNew optional= bound=7' 'intrinsic members a lookup selects end'
    gate_output select "$_CG_OUT/activator-static-prefix.$axis.stdout" "$_CG_OUT/activator-visibility.$axis.stdout" \
        --from 'public default, nonpublic flags => threw MissingMethodException' \
        --through 'private default, nonpublic flags => R(private)' --policy crlf
    gate_assert_text "$_CG_OUT/activator-visibility.$axis.stdout" "$(printf '%s\n' \
        'public default, nonpublic flags => threw MissingMethodException' \
        'public default, public flags => P()' 'private default, nonpublic flags => R(private)')"
    # The exact diff pins every result; these prove the success paths ran.
    gate_output byte-witness "$_CG_OUT/gate.$axis.stdout" --count 1 --policy crlf \
        '== Type.InvokeMember ==' 'Type.InvokeMember end' \
        'invoke int = 2' 'invoke string = s:x' 'default flags static = 8' 'widen int to long = 3' \
        'value over object = int' 'by-ref sibling = int' 'exact array = uint[]' 'generic sibling = object' \
        'widening past ambiguity = int' 'ignore case = 2' 'prefix one = 9' 'optional binding = 6' \
        'hide by signature = 2' 'exception get type = System.ArgumentException' \
        'default binder = 2' 'culture overload = 5' 'named overload = 7' \
        'empty name = Target!' 'empty name inherited = InvokeMemberSubset.Plain' \
        'default member = pick4' 'inherited default member = pick5' 'default indexer = 2' \
        'get static field default flags = 3' 'set field widen = 8' 'field falls to property = 5' \
        'field falls to method = 2' 'set property = 11' 'put dispatch property = 12' 'set indexer = 9' \
        'create = Target!' 'create with arguments = 33' \
        'IntPtr.Size matches direct = True' 'UIntPtr.Size matches direct = True' \
        'P, static nonpublic => threw MissingMethodException' \
        'P, static nonpublic instance => threw MissingMethodException' \
        'P, all constructors => P()' \
        'P, static public => threw MissingMethodException' \
        'WithInitializer, static nonpublic => WithInitializer()' \
        'WithInitializer, static nonpublic instance => WithInitializer()' \
        'WithInitializer, all constructors => threw AmbiguousMatchException' \
        'WithInitializer, static public => threw MissingMethodException' \
        'WithBeforeFieldInit, static nonpublic => WithBeforeFieldInit()' \
        'WithBeforeFieldInit, static nonpublic instance => WithBeforeFieldInit()' \
        'WithBeforeFieldInit, all constructors => threw AmbiguousMatchException' \
        'WithBeforeFieldInit, static public => threw MissingMethodException' \
        "ctor first ambiguous message => threw AmbiguousMatchException: Ambiguous match found for 'ReflectActivatorSubset.WithInitializer Void .ctor()'." \
        "cctor first ambiguous message => threw AmbiguousMatchException: Ambiguous match found for 'ReflectActivatorSubset.WithCctorFirst Void .cctor()'." \
        'cctor private default, static nonpublic => WithInitializerPrivate(private)' \
        'cctor private default, static nonpublic instance => threw AmbiguousMatchException' \
        'cctor no default, static nonpublic => threw MissingMethodException' \
        'cctor invoke-member retention, static nonpublic => WithInitializerInvokeMemberOnly()' \
        'cctor boxed flags, public instance => WithInitializerBoxedFlags()' \
        'cctor boxed invoke-member, static nonpublic => WithInitializerBoxedInvokeMember()' \
        'generic template static public miss => threw MissingMethodException' \
        'struct no cctor, static nonpublic => threw MissingMethodException' \
        'struct with cctor, static nonpublic => StructWithInitializer(0) (beforeToString=0, afterToString=1)' \
        'struct with cctor and ctor, all constructors => StructWithInitializerAndCtor(7)' \
        'struct with cctor and ctor, static nonpublic => StructWithInitializerAndCtor(7)' \
        'void static nonpublic => threw NotSupportedException: Cannot dynamically create an instance of System.Void.' \
        'void pointer static nonpublic => threw NotSupportedException: Cannot dynamically create an instance of System.Void.' \
        'argiterator static nonpublic => threw NotSupportedException: Cannot dynamically create an instance of ArgIterator.' \
        'bool static nonpublic => False' \
        'timespan static nonpublic => 00:00:00' \
        'datetimeoffset static nonpublic => 01/01/0001 00:00:00 +00:00' \
        "waithandle all constructors => threw AmbiguousMatchException: Ambiguous match found for 'System.Threading.WaitHandle Void .ctor()'." \
        "waithandle static nonpublic => threw MissingMethodException: Cannot dynamically create an instance of type 'System.Threading.WaitHandle'. Reason: Cannot create an abstract class." \
        "waithandle nonmatching arg => threw MissingMethodException: Constructor on type 'System.Threading.WaitHandle' not found." \
        "idisposable default => threw MissingMethodException: Cannot dynamically create an instance of type 'System.IDisposable'. Reason: Cannot create an instance of an interface." \
        'task<int> nonpublic instance => System.Threading.Tasks.Task`1[System.Int32]' \
        'yieldawaiter static nonpublic => System.Runtime.CompilerServices.YieldAwaitable+YieldAwaiter' \
        'yieldawaitable static nonpublic => threw MissingMethodException' \
        "vararg first ambiguous message => threw AmbiguousMatchException: Ambiguous match found for 'ReflectActivatorSubset.VarargFirst Void .ctor(...)'." \
        'vararg before bare, public default => threw MissingMethodException' \
        'vararg before bare, public flags => VarargBeforeBare(bare-private)' \
        "vararg before bare, all instance => threw AmbiguousMatchException: Ambiguous match found for 'ReflectActivatorSubset.VarargBeforeBare Void .ctor(...)'."
done
gate_assert_text "$_CG_OUT/invoke-member-boundaries.dotnet.stdout" "$(printf '%s\n' \
    '== Type.InvokeMember AOT boundaries ==' \
    'custom binder ! NotImplementedException: The method or operation is not implemented.' \
    'named arguments = 2/b' 'array field get = 20' 'array field set = 99' 'non-constant name = 300' \
    'Type.InvokeMember AOT boundaries end' \
    '== reflection invoker AOT boundaries ==' \
    'method invoker over constructor = MethodInvoker' 'constructor invoker = ConstructorInvoker' \
    'reflection invoker AOT boundaries end')"
gate_assert_text "$_CG_OUT/invoke-member-boundaries.native.stdout" "$(printf '%s\n' \
    '== Type.InvokeMember AOT boundaries ==' \
    'custom binder ! PlatformNotSupportedException: a custom reflection Binder is not supported in AOT-compiled code (pass null / Type.DefaultBinder)' \
    'named arguments ! PlatformNotSupportedException: Type.InvokeMember: named parameters are not supported in AOT-compiled code' \
    'array field get ! PlatformNotSupportedException: Type.InvokeMember: indexing an array field is not supported in AOT-compiled code' \
    'array field set ! PlatformNotSupportedException: Type.InvokeMember: indexing an array field is not supported in AOT-compiled code' \
    'non-constant name ! PlatformNotSupportedException: InvokeMemberSubset.OnlyDynamicHost::Int32 OnlyDynamic(Int32) in ReflectInvoke: reflection found this member but its body was not retained; fix: [Preserve] on the target, or link.xml <assembly fullname="ReflectInvoke"><type fullname="InvokeMemberSubset.OnlyDynamicHost"><method name="OnlyDynamic" /></type></assembly>' \
    'Type.InvokeMember AOT boundaries end' \
    '== reflection invoker AOT boundaries ==' \
    'method invoker over constructor ! PlatformNotSupportedException: System.Reflection.RuntimeConstructorInfo.get_Signature requires CoreCLR invocation state. Use ConstructorInfo.Invoke or MethodBase.Invoke instead.' \
    'constructor invoker ! PlatformNotSupportedException: System.Reflection.RuntimeConstructorInfo.get_Signature requires CoreCLR invocation state. Use ConstructorInfo.Invoke or MethodBase.Invoke instead.' \
    'reflection invoker AOT boundaries end')"
# The non-constant name reports its site with the owner's remedy instead of retaining a body.
awk -F '\t' 'index($3, "InvokeMemberSubset.Program+") == 1 && index($5, "System.Type.InvokeMember(") == 1 &&
        index($7, "<type fullname=\"InvokeMemberSubset.OnlyDynamicHost\" preserve=\"all\" />") {
            count++
            if ($6 != "member comes from a name not known statically") bad = 1
        }
    END { exit bad || count != 1 }' "$_CG_OUT/reflection-unrecognized.tsv" \
    || { echo 'FAIL: the non-constant InvokeMember name has no unrecognized-site row naming its owner' >&2; exit 1; }
for axis in native dotnet; do
    if [ "$axis" = native ]; then
        gate_capture_ok "$_CG_OUT/type-initializers-before.$axis" run_bounded "$_CG_OUT/ReflectInvoke$EXE_EXT" before-type-initializers
        gate_capture_ok "$_CG_OUT/constructor-arguments-before.$axis" run_bounded "$_CG_OUT/ReflectInvoke$EXE_EXT" before-constructor-arguments
    else
        gate_capture_ok "$_CG_OUT/type-initializers-before.$axis" reflection_oracle "$_CG_APP" before-type-initializers
        gate_capture_ok "$_CG_OUT/constructor-arguments-before.$axis" reflection_oracle "$_CG_APP" before-constructor-arguments
    fi
    gate_output select "$_CG_OUT/gate.$axis.stdout" "$_CG_OUT/type-initializers-prefix.$axis.stdout" \
        --before '== declared static constructors ==' --policy crlf \
        --compare-exact "$_CG_OUT/type-initializers-before.$axis.stdout"
    gate_output byte-witness "$_CG_OUT/gate.$axis.stdout" --count 1 --policy crlf \
        'ordinary initializer=.cctor/.cctor rows=1/1/1' 'ordinary flags=Constructor/False/True/True' \
        'ordinary allocating=MemberAccessException/0' 'ordinary target=null/1' 'ordinary repeat=null/1' \
        'open initializer=.cctor/.cctor rows=1/1/1' 'open target=MemberAccessException/1' \
        'closed initializer=.cctor/.cctor rows=1/1/1' 'closed repeat=null/11' \
        'derived initializer=-/- rows=0/0/0' 'metadata-only initializer=.cctor/11' 'static initializer activation=True' \
        'interface allocating=MemberAccessException/Cannot create an instance of ActivatorSubset.Program+IInitialized because it is an interface.'
    gate_output select "$_CG_OUT/gate.$axis.stdout" "$_CG_OUT/constructor-arguments-prefix.$axis.stdout" \
        --before '== constructor argument binding ==' --policy crlf \
        --compare-exact "$_CG_OUT/constructor-arguments-before.$axis.stdout"
    gate_output byte-witness "$_CG_OUT/gate.$axis.stdout" --count 1 --policy crlf \
        'optional with initializer=17/19' 'optional without flag=MissingMethodException' 'InvokeMember optional=5/19' \
        'empty params=0:' 'params without CreateInstance=MissingMethodException' 'expanded params=2:4,6' \
        'prepacked params identity=True' 'assembly params=left/right' 'zero-formal vararg=NotSupportedException' \
        'generic vararg=MissingMethodException'
done
if grep -Eq '^// LookupOnlyInitializer::\.cctor( |$)' "$_CG_OUT"/generated*.cpp "$_CG_OUT/generated.h"; then
    echo 'FAIL: reading TypeInitializer retained its uninvoked body' >&2
    exit 1
fi
if ! reflection_full_profile; then
    exit 0
fi

typeconverter="$(dirname "$_CG_CORELIB")/System.ComponentModel.TypeConverter.dll"

if reflection_full_profile; then
    reflection_layout_axis=overrides
    DN2CPP_OUT_SUFFIX="${DN2CPP_OUT_SUFFIX:-}-metadata-overrides" \
        corelib_diff_gate ReflectInvoke --no-ildiet --reflection-trim-level none --link-xml samples/dotnet/ReflectInvoke/link.xml System.ComponentModel.TypeConverter System.Linq System.Threading.Tasks.Parallel \
            --reflection-metadata 'ReflectInvoke::ReflectMetadataLayoutSubset.NativeBase=packed' \
            --reflection-metadata 'ReflectMetadataLayoutSubset.PackedBase=native' \
            --reflection-metadata 'ReflectMetadataLayoutSubset.Generic`1[System.String]=packed' \
            --reflection-metadata 'ReflectMetadataLayoutSubset.Generic`1[System.Object]=native' \
            --reflection-metadata 'ReflectMetadataCompressionSubset.Direct=packed' \
            --reflection-metadata 'ReflectMetadataCompressionSubset.Generic`1[System.String]=packed' \
            --reflection-metadata 'ReflectMetadataCompressionSubset.CliBase=native' \
            --reflection-metadata 'System.String=native'

    reflection_layout_axis=uncompressed
    DN2CPP_OUT_SUFFIX="${DN2CPP_OUT_SUFFIX:-}-metadata-uncompressed" \
        corelib_diff_gate ReflectInvoke --no-ildiet --reflection-trim-level none --no-metadata-compression --link-xml samples/dotnet/ReflectInvoke/link.xml System.ComponentModel.TypeConverter System.Linq System.Threading.Tasks.Parallel \
            --reflection-metadata 'ReflectMetadataLayoutSubset.NativeBase=packed' \
            --reflection-metadata 'ReflectMetadataCompressionSubset.Direct=packed' \
            --reflection-metadata 'System.String=packed'

fi

# A global opt-out dominates packed selectors in either argument order.
uncompressed_reverse=artifacts/reflection-metadata-uncompressed-reverse
run_bounded invoke_cli "$_CG_APP" --reflection-trim-level none -r "$_CG_CORELIB" -r "$typeconverter" \
        -r "$(dirname "$_CG_CORELIB")/System.Linq.dll" -r "$(dirname "$_CG_CORELIB")/System.Threading.Tasks.Parallel.dll" --no-ildiet \
    --link-xml samples/dotnet/ReflectInvoke/link.xml \
    --reflection-metadata 'ReflectMetadataLayoutSubset.NativeBase=packed' \
    --reflection-metadata 'ReflectMetadataCompressionSubset.Direct=packed' \
    --reflection-metadata 'System.String=packed' --no-metadata-compression \
    -o "$uncompressed_reverse"
gate_python gates/fixtures/check-reflection-layout.py "$uncompressed_reverse" uncompressed

invalid_out=artifacts/reflection-metadata-invalid
mkdir -p "$invalid_out"
expect_policy_rejection() {
    local name="$1" diagnostic="$2" status=0
    shift 2
    run_bounded invoke_cli "$_CG_APP" -r "$_CG_CORELIB" -r "$typeconverter" \
        -r "$(dirname "$_CG_CORELIB")/System.Linq.dll" -r "$(dirname "$_CG_CORELIB")/System.Threading.Tasks.Parallel.dll" --no-ildiet \
        -o "$invalid_out/$name" "$@" > "$invalid_out/$name.log" 2>&1 || status=$?
    if [ "$status" -ne 2 ] || ! grep -Fq -- "$diagnostic" "$invalid_out/$name.log"; then
        cat "$invalid_out/$name.log" >&2
        echo "error: invalid reflection metadata policy $name was not rejected" >&2
        return 1
    fi
}
expect_policy_rejection malformed '--reflection-metadata expects <type>=native|packed' \
    --reflection-metadata 'ReflectMetadataLayoutSubset.NativeBase'
expect_policy_rejection conflicting 'Duplicate --reflection-metadata selector' \
    --reflection-metadata 'ReflectMetadataLayoutSubset.NativeBase=native' \
    --reflection-metadata 'ReflectMetadataLayoutSubset.NativeBase=packed'
expect_policy_rejection runtime-owned "cannot select packed metadata for runtime-owned type 'System.String'" \
    --reflection-metadata 'System.String=packed'

# Each mode rewrites Stored to overwrite its local's Add with Subtract through
# the local's address. .NET binds Subtract; dn2cpp must refuse, never bind Add.
ldftn_fixture_dir="$_reflection_inputs/ldftn-local"
gate_build_fixture gates/fixtures/ldftn-local/LdftnLocalFixture.csproj "$ldftn_fixture_dir"
ldftn_fixture="$ldftn_fixture_dir/LdftnLocalFixture.dll"
byref_diagnostic='a delegate target loaded from an address-taken local cannot preserve delegate identity'
DN2CPP_BEFORE_LDFTN_LOCAL=1 gate_capture_ok "$invalid_out/byref-prefix" reflection_oracle "$_CG_APP"
for byref_mode in overwrite overwrite-int64 copy; do
    byref_dir="$invalid_out/byref-$byref_mode"
    byref_app="$byref_dir/app/ReflectInvoke.dll"
    mkdir -p "$byref_dir/app"
    cp "$_CG_APP" "$byref_app"
    cp "${_CG_APP%.dll}.runtimeconfig.json" "$byref_dir/app/ReflectInvoke.runtimeconfig.json"
    cp "${_CG_APP%.dll}.deps.json" "$byref_dir/app/ReflectInvoke.deps.json"
    cp "$(dirname "$_CG_APP")/Dn2Cpp.Runtime.dll" "$byref_dir/app/Dn2Cpp.Runtime.dll"
    run_bounded dotnet exec "$ldftn_fixture" \
        "$byref_app" "--byref-$byref_mode"
    gate_capture_ok "$byref_dir/dotnet" reflection_oracle "$byref_app"
    byref_dotnet_file="$byref_dir/dotnet.stdout"

    gate_output witness "$byref_dotnet_file" 'ldftn-local-direct=2/Subtract' --count any --policy crlf
    gate_output select "$byref_dir/dotnet.stdout" "$byref_dir/dotnet-prefix.stdout" --before 'ldftn-local-begin' --policy crlf \
        --compare-exact "$invalid_out/byref-prefix.stdout"
    byref_status=0
    run_bounded invoke_cli "$byref_app" --reflection-trim-level none -r "$_CG_CORELIB" -r "$typeconverter" \
        -r "$(dirname "$_CG_CORELIB")/System.Linq.dll" -r "$(dirname "$_CG_CORELIB")/System.Threading.Tasks.Parallel.dll" --no-ildiet \
        --link-xml samples/dotnet/ReflectInvoke/link.xml \
        -o "$byref_dir/out" > "$byref_dir/transpile.log" 2>&1 || byref_status=$?
    if [ "$byref_mode" = copy ]; then
        if [ "$byref_status" -ne 0 ]; then
            cat "$byref_dir/transpile.log" >&2
            echo 'error: a copied address-taken delegate target did not transpile' >&2
            exit 1
        fi
    elif [ "$byref_status" -ne 2 ] \
        || ! grep -Fq "LdftnLocalSubset.Program.Stored: $byref_diagnostic" "$byref_dir/transpile.log"; then
        cat "$byref_dir/transpile.log" >&2
        echo "error: byref-$byref_mode delegate target was not rejected" >&2
        exit 1
    fi
done

# The copy carries its origin only at run time, so construction must throw.
byref_copy="$invalid_out/byref-copy"
compile_console "$byref_copy/out" ReflectInvoke
gate_capture "$byref_copy/native" run_bounded "$byref_copy/out/ReflectInvoke$EXE_EXT"
byref_status=$(cat "$byref_copy/native.status")
if [ "$byref_status" -eq 0 ] \
    || ! grep -Fq "System.NotSupportedException: $byref_diagnostic" "$byref_copy/native.stderr" \
    || grep -q '^ldftn-local-direct=' "$byref_copy/native.stdout"; then
    cat "$byref_copy/native.stderr" >&2
    echo 'error: a copied address-taken delegate target was not refused at construction' >&2
    exit 1
fi
gate_output select "$byref_copy/native.stdout" "$byref_copy/native-prefix.stdout" --before 'ldftn-local-begin' --policy crlf \
    --compare-exact "$invalid_out/byref-prefix.stdout"

# An argument/field constructor body has no load origin; local and stack joins
# also have a tracked edge, which must succeed before the untracked edge refuses.
origin_diagnostic='a delegate target without a preserved method identity is not supported'
gate_capture_ok "$invalid_out/origin-prefix" reflection_oracle "$_CG_APP" before-delegate-origin-boundaries
for origin_mode in argument field array checked-conv arithmetic box call local stack-join byref-argument; do
    origin_dir="$invalid_out/origin-$origin_mode"
    origin_app="$origin_dir/app/ReflectInvoke.dll"
    mkdir -p "$origin_dir/app"
    cp "$_CG_APP" "$origin_app"
    cp "${_CG_APP%.dll}.runtimeconfig.json" "$origin_dir/app/ReflectInvoke.runtimeconfig.json"
    cp "${_CG_APP%.dll}.deps.json" "$origin_dir/app/ReflectInvoke.deps.json"
    cp "$(dirname "$_CG_APP")/Dn2Cpp.Runtime.dll" "$origin_dir/app/Dn2Cpp.Runtime.dll"
    run_bounded dotnet exec "$ldftn_fixture" \
        "$origin_app" "--delegate-origin-$origin_mode" > "$origin_dir/fixture.log"
    origin_fixture_file="$origin_dir/fixture.log"

    gate_output witness "$origin_fixture_file" "delegate origin fixture verified: --delegate-origin-$origin_mode" --count any --policy crlf
    gate_capture_ok "$origin_dir/dotnet" reflection_oracle "$origin_app"
    origin_dotnet_file="$origin_dir/dotnet.stdout"

    gate_output witness "$origin_dotnet_file" 'delegate-origin-first=12/Add/True' --count any --policy crlf
    origin_second='delegate-origin-second=12/Add/False'
    if [ "$origin_mode" = local ] || [ "$origin_mode" = stack-join ]; then
        origin_second='delegate-origin-second=2/Subtract/True'
    fi
    reflection_assert_lines "$origin_dotnet_file" any \
        "$origin_second" \
        'delegate origin boundaries end'
    gate_output select "$origin_dir/dotnet.stdout" "$origin_dir/dotnet-prefix.stdout" --before '== delegate origin boundaries ==' --policy crlf \
        --compare-exact "$invalid_out/origin-prefix.stdout"
    origin_status=0
    run_bounded invoke_cli "$origin_app" --reflection-trim-level none -r "$_CG_CORELIB" -r "$typeconverter" \
        -r "$(dirname "$_CG_CORELIB")/System.Linq.dll" -r "$(dirname "$_CG_CORELIB")/System.Threading.Tasks.Parallel.dll" --no-ildiet \
        --link-xml samples/dotnet/ReflectInvoke/link.xml \
        -o "$origin_dir/out" > "$origin_dir/transpile.log" 2>&1 || origin_status=$?
    if [ "$origin_mode" = local ] || [ "$origin_mode" = stack-join ]; then
        if [ "$origin_status" -ne 0 ]; then
            cat "$origin_dir/transpile.log" >&2
            echo "error: origin-$origin_mode rejected its tracked construction edge" >&2
            exit 1
        fi
        compile_console "$origin_dir/out" ReflectInvoke
        gate_capture "$origin_dir/native" run_bounded "$origin_dir/out/ReflectInvoke$EXE_EXT"
        origin_status=$(cat "$origin_dir/native.status")
        origin_native_file="$origin_dir/native.stdout"
        gate_output view "$origin_native_file" "$origin_native_file.records" --policy crlf
        origin_native="$origin_native_file.records"
        if [ "$origin_status" -eq 0 ] \
            || ! grep -Fq "System.NotSupportedException: $origin_diagnostic" "$origin_dir/native.stderr" \
            || ! gate_output witness "$origin_native_file" 'delegate-origin-first=12/Add/True' --count any --policy crlf \
            || grep -q '^delegate-origin-second=' "$origin_native"; then
            cat "$origin_dir/native.stderr" >&2
            echo "error: origin-$origin_mode did not refuse its untracked construction edge" >&2
            exit 1
        fi
        gate_output select "$origin_dir/native.stdout" "$origin_dir/native-prefix.stdout" --before '== delegate origin boundaries ==' --policy crlf \
            --compare-exact "$invalid_out/origin-prefix.stdout"
    else
        origin_owner=OriginBoundary
        [ "$origin_mode" = field ] && origin_owner=FromField
        if [ "$origin_mode" = argument ] || [ "$origin_mode" = byref-argument ]; then
            origin_owner=FromArgument
        fi
        if [ "$origin_status" -ne 2 ] \
            || ! grep -Fq "LdftnLocalSubset.Program.$origin_owner: $origin_diagnostic" "$origin_dir/transpile.log"; then
            cat "$origin_dir/transpile.log" >&2
            echo "error: origin-$origin_mode delegate target was not rejected" >&2
            exit 1
        fi
    fi
done

# Exercise representation boundaries that C# metadata cannot express, using
# the production decoder and the same CMake/Ninja path as the parity binary.
codec_out=artifacts/reflection-metadata-codec
mkdir -p "$codec_out"
cp gates/fixtures/reflection-metadata-codec.cpp "$codec_out/generated.cpp"
printf '#pragma once\n' > "$codec_out/generated.h"
compile_console "$codec_out" MetadataCodec
gate_capture_ok "$codec_out/codec-native" run_bounded "$codec_out/MetadataCodec$EXE_EXT"
codec_native_file="$codec_out/codec-native.stdout"

codec_prefix_file="${codec_native_file}.before-metadata-missing-invocation-diagnostics-begin"

gate_output select "$codec_native_file" "$codec_prefix_file" --before 'metadata missing invocation diagnostics begin' --policy crlf
gate_assert_text "$codec_prefix_file" \
    "$(printf '%s\n' 'metadata codec boundaries OK' 'metadata invoker refusal fields OK')"
gate_assert_text "$codec_native_file" "$(printf '%s\n' 'metadata codec boundaries OK' \
    'metadata invoker refusal fields OK' 'metadata missing invocation diagnostics begin' \
    'metadata missing native invoker' 'metadata missing native body' \
    'metadata missing packed invoker' 'metadata missing packed body' \
    'metadata missing invocation diagnostics OK' 'metadata unrecorded interface guard begin' \
    'metadata unrecorded interface guard OK' 'metadata Object virtual equality guard begin' \
    'metadata Object virtual equality guard OK' 'metadata named field rows begin' \
    'metadata named field rows OK')"
codec_old_file="${codec_native_file}.before-metadata-unrecorded-interface-guard-begin"
gate_output select "$codec_native_file" "$codec_old_file" --before 'metadata unrecorded interface guard begin' --policy crlf
gate_assert_text "$codec_old_file" "$(printf '%s\n' 'metadata codec boundaries OK' \
    'metadata invoker refusal fields OK' 'metadata missing invocation diagnostics begin' \
    'metadata missing native invoker' 'metadata missing native body' \
    'metadata missing packed invoker' 'metadata missing packed body' \
    'metadata missing invocation diagnostics OK')"
codec_object_old_file="${codec_native_file}.before-metadata-object-virtual-equality-guard-begin"
gate_output select "$codec_native_file" "$codec_object_old_file" --before 'metadata Object virtual equality guard begin' --policy crlf
gate_assert_text "$codec_object_old_file" "$(printf '%s\n' 'metadata codec boundaries OK' \
    'metadata invoker refusal fields OK' 'metadata missing invocation diagnostics begin' \
    'metadata missing native invoker' 'metadata missing native body' \
    'metadata missing packed invoker' 'metadata missing packed body' \
    'metadata missing invocation diagnostics OK' 'metadata unrecorded interface guard begin' \
    'metadata unrecorded interface guard OK')"
codec_named_old_file="${codec_native_file}.before-metadata-named-field-rows-begin"
gate_output select "$codec_native_file" "$codec_named_old_file" --before 'metadata named field rows begin' --policy crlf
gate_assert_text "$codec_named_old_file" "$(printf '%s\n' 'metadata codec boundaries OK' \
    'metadata invoker refusal fields OK' 'metadata missing invocation diagnostics begin' \
    'metadata missing native invoker' 'metadata missing native body' \
    'metadata missing packed invoker' 'metadata missing packed body' \
    'metadata missing invocation diagnostics OK' 'metadata unrecorded interface guard begin' \
    'metadata unrecorded interface guard OK' 'metadata Object virtual equality guard begin' \
    'metadata Object virtual equality guard OK')"

cache_project=gates/fixtures/delegate-invocation-cache/DelegateInvocationCache.csproj
run_bounded dotnet build "$cache_project" -c "$CONFIG" --nologo -v:q
cache_app=gates/fixtures/delegate-invocation-cache/bin/$CONFIG/$TFM/DelegateInvocationCache.dll
cache_out=artifacts/reflectinvoke-delegate-cache
DN2CPP_STRICT_COMPLETION=1 invoke_cli "$cache_app" -r "$_CG_CORELIB" -o "$cache_out"
compile_console "$cache_out" DelegateInvocationCache
gate_capture_ok "$cache_out/cache-expected" reflection_oracle "$cache_app"
cache_expected_file="$cache_out/cache-expected.stdout"

gate_capture_ok "$cache_out/cache-actual" run_bounded "$cache_out/DelegateInvocationCache$EXE_EXT"
cache_actual_file="$cache_out/cache-actual.stdout"

gate_output compare "$cache_actual_file" "$cache_expected_file"
gate_output witness "$cache_actual_file" --count any --policy crlf '== invocation list cache GC ==' \
    'cache survives GC=True' 'span combine=3 True True True' 'empty span null=True' \
    'parallel clone cache=True' 'null span 0=True' \
    'null span 1=NullReferenceException:Object reference not set to an instance of an object.' \
    'null span 2=NullReferenceException:Object reference not set to an instance of an object.' \
    'equals argument evaluated' 'static equals=False/True' \
    'null hash=NullReferenceException:Object reference not set to an instance of an object.' \
    'null equals=NullReferenceException:Object reference not set to an instance of an object.' \
    'delegate cache fixture end' || exit 1

recursive_project=gates/fixtures/recursive-delegate/RecursiveDelegate.csproj
run_bounded dotnet build "$recursive_project" -c "$CONFIG" --nologo -v:q
recursive_app=gates/fixtures/recursive-delegate/bin/$CONFIG/$TFM/RecursiveDelegate.dll
gate_capture_ok "artifacts/reflectinvoke-recursive-oracle/recursive-expected" reflection_oracle "$recursive_app"
recursive_expected_file="artifacts/reflectinvoke-recursive-oracle/recursive-expected.stdout"

for recursive_mode in shared-generics no-shared-generics; do
    recursive_out="artifacts/reflectinvoke-recursive-$recursive_mode"
    DN2CPP_STRICT_COMPLETION=1 invoke_cli "$recursive_app" -r "$_CG_CORELIB" \
        "--$recursive_mode" -o "$recursive_out"
    compile_console "$recursive_out" RecursiveDelegate
    gate_capture_ok "$recursive_out/recursive-actual" run_bounded "$recursive_out/RecursiveDelegate$EXE_EXT"
    recursive_actual_file="$recursive_out/recursive-actual.stdout"

    gate_output compare "$recursive_actual_file" "$recursive_expected_file"
    gate_output witness "$recursive_actual_file" 'recursive delegate identities=True/True' --count any --policy crlf \
        || { echo 'FAIL: recursive delegate declaration witness missing' >&2; exit 1; }
done
# FieldInfo validation, ordinary visibility/binding guards, sealed interface own
# bodies, ByRefLike refusal and uncapped member lookups use an isolated driver.
unset -f gate_extra_asserts
source gates/_ordinary-reflection.sh
gate_extra_asserts() {
    local out="$1" native line before prefix modifiers_before modifiers_prefix constructor_messages activation modifiers_prefix_file before_file native_file modifiers_before_file prefix_file
    gate_capture_ok "$out/ordinary-leaves.native" run_bounded "$out/OrdinaryReflectionLeaves$EXE_EXT" || return $?
    native_file="$out/ordinary-leaves.native.stdout"
    gate_output view "$native_file" "$native_file.records" --policy crlf
    native="$native_file.records"

    DN2CPP_BEFORE_RUNTIME_MEMBER_ATTRIBUTES=1 gate_capture_ok "$out/runtime-member-attributes-before.dotnet" reflection_oracle "$_CG_APP" || return $?
    before_file="$out/runtime-member-attributes-before.dotnet.stdout"

    prefix_file="${native_file}.before-runtime-member-attributes"

    gate_output select "$native_file" "$prefix_file" --before '== runtime member attributes ==' --policy crlf \
        --compare-exact "$before_file"
    DN2CPP_BEFORE_RUNTIME_RETURN_MODIFIERS=1 gate_capture_ok "$out/runtime-return-modifiers-before.dotnet" reflection_oracle "$_CG_APP" || return $?
    modifiers_before_file="$out/runtime-return-modifiers-before.dotnet.stdout"

    modifiers_prefix_file="${native_file}.before-runtime-return-modifiers"

    gate_output select "$native_file" "$modifiers_prefix_file" --before '== runtime return modifiers ==' --policy crlf \
        --compare-exact "$modifiers_before_file"
    DN2CPP_BEFORE_POINTER_FIELDS=1 gate_capture_ok "$out/pointer-fields-before.dotnet" reflection_oracle "$_CG_APP" || return $?
    before_file="$out/pointer-fields-before.dotnet.stdout"

    prefix_file="${native_file}.before-reflected-pointer-fields"

    gate_output select "$native_file" "$prefix_file" --before '== reflected pointer fields ==' --policy crlf \
        --compare-exact "$before_file"
    gate_capture_ok "$out/object-method-enumeration-before.dotnet" reflection_oracle "$_CG_APP" before-object-method-enumeration || return $?
    before_file="$out/object-method-enumeration-before.dotnet.stdout"

    prefix_file="${native_file}.before-object-family-method-enumeration"

    gate_output select "$native_file" "$prefix_file" --before '== Object family method enumeration ==' --policy crlf \
        --compare-exact "$before_file"
    gate_capture_ok "$out/property-accessors-before.dotnet" reflection_oracle "$_CG_APP" before-property-accessors || return $?
    before_file="$out/property-accessors-before.dotnet.stdout"

    prefix_file="${native_file}.before-property-accessor-arrays"
    gate_output select "$native_file" "$prefix_file" --before '== property accessor arrays ==' --policy crlf \
        --compare-exact "$before_file"
    gate_capture_ok "$out/constructor-signatures-before.dotnet" reflection_oracle "$_CG_APP" before-constructor-signatures || return $?
    before_file="$out/constructor-signatures-before.dotnet.stdout"

    prefix_file="${native_file}.before-constructor-signature-binding"
    gate_output select "$native_file" "$prefix_file" --before '== constructor signature binding ==' --policy crlf \
        --compare-exact "$before_file"
    prefix_file="${native_file}.before-written-generic-arguments"
    gate_output select "$native_file" "$prefix_file" --before '== written generic arguments ==' --policy crlf
    gate_capture_ok "$out/written-generic-arguments-before.native" run_bounded "$out/OrdinaryReflectionLeaves$EXE_EXT" before-written-generic-arguments || return $?
    before_file="$out/written-generic-arguments-before.native.stdout"

    gate_output compare "$prefix_file" "$before_file"
    gate_capture_ok "$out/written-generic-arguments-before.dotnet" reflection_oracle "$_CG_APP" before-written-generic-arguments || return $?
    before_file="$out/written-generic-arguments-before.dotnet.stdout"

    gate_output compare "$prefix_file" "$before_file"
    prefix_file="${native_file}.before-property-signature-hiding"
    gate_output select "$native_file" "$prefix_file" --before '== property signature hiding ==' --policy crlf
    gate_capture_ok "$out/property-hiding-before.native" run_bounded "$out/OrdinaryReflectionLeaves$EXE_EXT" before-property-hiding || return $?
    before_file="$out/property-hiding-before.native.stdout"

    gate_output compare "$prefix_file" "$before_file"
    gate_capture_ok "$out/property-hiding-before.dotnet" reflection_oracle "$_CG_APP" before-property-hiding || return $?
    before_file="$out/property-hiding-before.dotnet.stdout"

    gate_output compare "$prefix_file" "$before_file"
    prefix_file="${native_file}.before-activator-constructor-messages"
    gate_output select "$native_file" "$prefix_file" --before '== activator constructor messages ==' --policy crlf
    gate_capture_ok "$out/constructor-messages-before.native" run_bounded "$out/OrdinaryReflectionLeaves$EXE_EXT" before-constructor-messages || return $?
    before_file="$out/constructor-messages-before.native.stdout"

    gate_output compare "$prefix_file" "$before_file"
    gate_capture_ok "$out/constructor-messages-before.dotnet" reflection_oracle "$_CG_APP" before-constructor-messages || return $?
    before_file="$out/constructor-messages-before.dotnet.stdout"

    gate_output compare "$prefix_file" "$before_file"
    constructor_messages=$(cat <<'CONSTRUCTOR_MESSAGES'
== activator constructor messages ==
private default type: MissingMethodException/No parameterless constructor defined for type 'ReflectReturnLib.ConstructorPrivateDefault'.
private default false: MissingMethodException/No parameterless constructor defined for type 'ReflectReturnLib.ConstructorPrivateDefault'.
private default empty: MissingMethodException/Constructor on type 'ReflectReturnLib.ConstructorPrivateDefault' not found.
private default null: MissingMethodException/Constructor on type 'ReflectReturnLib.ConstructorPrivateDefault' not found.
string only type: MissingMethodException/Cannot dynamically create an instance of type 'ReflectReturnLib.ConstructorStringOnly'. Reason: No parameterless constructor defined.
string only empty: MissingMethodException/Constructor on type 'ReflectReturnLib.ConstructorStringOnly' not found.
private string public: MissingMethodException/Constructor on type 'ReflectReturnLib.ConstructorPrivateOnly' not found.
public default type: made
public default empty: made
public default null: made
closed generic wrong: MissingMethodException/Constructor on type 'ReflectReturnLib.ConstructorNested`1[[System.Int32, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]]' not found.
private generic type: MissingMethodException/No parameterless constructor defined for type 'ReflectReturnLib.ConstructorPrivateGenericDefault`1[System.Int32]'.
private generic false: MissingMethodException/No parameterless constructor defined for type 'ReflectReturnLib.ConstructorPrivateGenericDefault`1[System.Int32]'.
missing generic type: MissingMethodException/Cannot dynamically create an instance of type 'ReflectReturnLib.ConstructorNested`1[System.Int32]'. Reason: No parameterless constructor defined.
missing generic false: MissingMethodException/Cannot dynamically create an instance of type 'ReflectReturnLib.ConstructorNested`1[System.Int32]'. Reason: No parameterless constructor defined.
activator constructor messages end
CONSTRUCTOR_MESSAGES
)
    gate_output select "$native_file" "$native_file.constructor-messages" --from '== activator constructor messages ==' --policy crlf
    gate_assert_text "$native_file.constructor-messages" "$constructor_messages"
    reflection_assert_lines "$native_file" 1 \
        '== property signature hiding ==' 'property signature hiding end' \
        'properties public=PropertyBase.Changed():Int32;PropertyBase.Item(String):Int32;PropertyDerived.Changed():String;PropertyDerived.Item(Int32):Int32;PropertyDerived.Item(Int64):Int32;PropertyDerived.Same():Int32;reflected=True' \
        'properties generic-closed=GenericPropertyBase`1.Item(String):String;GenericPropertyDerived`1.Item(Int32):String;GenericPropertyDerived`1.Item(Int64):String;reflected=True' \
        'properties generic-open=GenericPropertyBase`1.Item(String):T;GenericPropertyDerived`1.Item(Int32):T;GenericPropertyDerived`1.Item(Int64):T;reflected=True' \
        'properties nonpublic=PropertyBase.Family():Int32;PropertyBase.FamilyGet():Int32;PropertyBase.FamilySet():Int32;PropertyDerived.PrivateDerived():Int32;reflected=True' \
        'properties generic-closed-nonpublic=GenericPropertyBase`1.FamilyGet():String;GenericPropertyBase`1.FamilySet():String;reflected=True' \
        'properties generic-open-nonpublic=GenericPropertyBase`1.FamilyGet():T;GenericPropertyBase`1.FamilySet():T;reflected=True' \
        'property selected=PropertyDerived.Item(Int32):Int32' \
        'property selected=PropertyBase.Item(String):Int32' \
        'property selected=PropertyDerived.Item(Int64):Int32'
    reflection_assert_lines "$native_file" 1 \
        '== written generic arguments ==' 'written generic arguments: pair:Int32,Int64' \
        'written generic arguments end'
    grep -qE '^// OrdinaryReflectionLeaves\.Pair_(\$CnAny0_\$CnAny1|Int32_Int64)::Shape$' "$out"/generated*.cpp "$out/generated.h" \
        || { echo 'FAIL: written generic arguments did not admit Pair.Shape' >&2; return 1; }
    grep -qE '^// OrdinaryReflectionLeaves\.Pair_(\$CnAny0_\$CnAny1|Int32_Int64)::\.ctor$' "$out"/generated*.cpp "$out/generated.h" \
        || { echo 'FAIL: written generic arguments did not admit Pair..ctor' >&2; return 1; }
    if grep -qE '^// OrdinaryReflectionLeaves\.Pair_Int32_String::' "$out"/generated*.cpp "$out/generated.h"; then
        echo 'FAIL: written generic arguments admitted overwritten Pair<Int32, String>' >&2
        return 1
    fi
    reflection_assert_lines "$native_file" 1 \
        '== constructor signature binding ==' 'constructor signature binding end' \
        'unretained wrong type: MissingMethodException/MissingMethodException' \
        'unretained wrong arity: MissingMethodException/<null>' \
        'unretained private visibility: MissingMethodException/<null>' \
        'unretained private wrong type: MissingMethodException/MissingMethodException' \
        'unretained private default: MissingMethodException/<null>' \
        'unretained nested signature: MissingMethodException/MissingMethodException' \
        'constructor field control=True' 'unretained field signature: MissingMethodException/MissingMethodException' \
        'retained constructor control=string/object/1' 'retained dominant: string' \
        'retained widened: 9' 'unretained ambiguous: AmbiguousMatchException/<null>'
    local constructor
    for constructor in ConstructorStringOnly ConstructorPrivateOnly ConstructorFifteen ConstructorPrivateDefault ConstructorFieldTarget; do
        assert_no_word_match "metadata-only constructor $constructor acquired a body" \
            "ReflectReturnLib\\.$constructor::\\.ctor" "$out"/generated*.cpp "$out"/generated.h || return $?
    done
    if [[ "$out" == *-native ]]; then
        assert_no_word_match 'private default constructor row was retained' \
            'ctortab_ReflectReturnLib_ConstructorPrivateDefault' "$out"/generated*.cpp || return $?
        activation=$(awk '/^static const Dn2CppTypeReflection md_native_refl_ti_ReflectReturnLib_ConstructorPrivateDefault\[\] = \{$/ { getline; print }' \
            "$out"/generated*.cpp | sed -nE 's/.*,[[:space:]]*([0-9]+)LL[[:space:]]*\},/\1/p')
        if [[ ! "$activation" =~ ^[0-9]+$ ]] || (( (activation & 2) == 0 )); then
            echo 'FAIL: omitted private default constructor has no activation bit' >&2
            return 1
        fi
    fi
    grep -qwxF '// ReflectReturnLib.ConstructorDominant::.ctor' "$out"/generated*.cpp "$out"/generated.h \
        || { echo 'FAIL: retained constructor control is absent' >&2; return 1; }
    local nested_shapes
    nested_shapes=$(grep -o 't_ReflectReturnLib_ConstructorNested_[A-Za-z0-9_]*' "$out/generated.h" | sort -u | wc -l | tr -d ' ')
    [ "$nested_shapes" = 2 ] \
        || { echo "FAIL: constructor signature closure produced $nested_shapes nested shapes" >&2; return 1; }
    local refusal_actual refusal_expected label owner display refusal_actual_file
    gate_capture_ok "$out/constructor-refusals.native" run_bounded "$out/OrdinaryReflectionLeaves$EXE_EXT" constructor-refusals || return $?
    refusal_actual_file="$out/constructor-refusals.native.stdout"

    refusal_expected='== unretained constructor selection =='
    while IFS='|' read -r label owner display; do
        refusal_expected="$refusal_expected
$label: PlatformNotSupportedException 80131539 ReflectReturnLib.$owner::$display in ReflectReturnLib: reflection found this member but its body was not retained; fix: [Preserve] on the target, or link.xml <assembly fullname=\"ReflectReturnLib\"><type fullname=\"ReflectReturnLib.$owner\"><method name=\".ctor\" /></type></assembly>"
    done <<'CONSTRUCTOR_REFUSALS'
matching string|ConstructorStringOnly|Void .ctor(System.String)
matching private|ConstructorPrivateOnly|Void .ctor(System.String)
matching fifteen|ConstructorFifteen|Void .ctor(Int32, Int32, Int32, Int32, Int32, Int32, Int32, Int32, Int32, Int32, Int32, Int32, Int32, Int32, Int32)
matching default|ConstructorPrivateDefault|Void .ctor()
omitted dominant|ConstructorOmittedDominant|Void .ctor(System.String)
matching field signature|ConstructorFieldTarget|Void .ctor(System.String)
CONSTRUCTOR_REFUSALS
    refusal_expected="$refusal_expected
unretained constructor selection end"
    gate_assert_text "$refusal_actual_file" "$refusal_expected"
    reflection_assert_lines "$native_file" any \
        '== property accessor arrays ==' \
        'accessors AccessorCell/Value default=get_Value;false=get_Value;true=get_Value,set_Value;identity=True;declared=AccessorCell;reflected=AccessorCell' \
        'accessors AccessorCell/Hidden default=;false=;true=get_Hidden,set_Hidden;identity=True;declared=AccessorCell;reflected=AccessorCell' \
        'accessors AccessorCell/Reverse default=get_Reverse,set_Reverse;false=get_Reverse,set_Reverse;true=get_Reverse,set_Reverse;identity=True;declared=AccessorCell;reflected=AccessorCell' \
        'accessors AccessorCell/PrivateInherited default=get_PrivateInherited;false=get_PrivateInherited;true=get_PrivateInherited;identity=True;declared=AccessorBase;reflected=AccessorCell' \
        'accessors AccessorCell/WriteInherited default=set_WriteInherited;false=set_WriteInherited;true=set_WriteInherited;identity=True;declared=AccessorBase;reflected=AccessorCell' \
        'accessors AccessorBase/PrivateInherited default=get_PrivateInherited;false=get_PrivateInherited;true=get_PrivateInherited,set_PrivateInherited;identity=True;declared=AccessorBase;reflected=AccessorBase' \
        'accessors AccessorBase/WriteInherited default=set_WriteInherited;false=set_WriteInherited;true=get_WriteInherited,set_WriteInherited;identity=True;declared=AccessorBase;reflected=AccessorBase' \
        'accessors invoke value=15' 'accessors invoke static=23' \
        'accessors invoke indexed=21' 'accessors invoke inherited=17' \
        'accessors null default: NullReferenceException/<null>' \
        'accessors null true: NullReferenceException/<null>' 'property accessor arrays end'
    reflection_assert_lines "$native_file" any \
        '== Object family method enumeration ==' \
        'method order Object/20=GetType/0|ToString/0|Equals/1|GetHashCode/0' \
        'method order Object/28=GetType/0|ToString/0|Equals/1|Equals/2|ReferenceEquals/2|GetHashCode/0' \
        'method order Object/60=GetType/0|MemberwiseClone/0|Finalize/0|ToString/0|Equals/1|Equals/2|ReferenceEquals/2|GetHashCode/0' \
        'method order ObjectLeaf/20=Local/0|GetType/0|ToString/0|Equals/1|GetHashCode/0' \
        'method order VirtualFactory/20=MakeVirtual/1|GetType/0|ToString/0|Equals/1|GetHashCode/0' \
        'methods Object/20=4:same=True' 'methods Object/28=6:same=True' 'methods Object/60=8:same=True' \
        'methods Object/62=8:same=True' 'methods ObjectLeaf/20=5:same=True' \
        'methods ObjectLeaf/28=5:same=True' 'methods ObjectLeaf/60=7:same=True' 'methods ObjectLeaf/124=9:same=True' \
        'methods ObjectLeaf/62=1:same=True' 'methods ObjectLeaf/88=2:same=True' \
        'methods ObjectLeaf/36=2:same=True' 'methods ObjectLeaf/0=0:same=True' \
        'methods ObjectOverride/20=5:same=True' 'methods ObjectNewSlot/20=6:same=True' \
        'methods ObjectNewPlain/20=6:same=True' 'methods ObjectOverload/20=6:same=True' \
        'methods VirtualFactory/20=5:same=True' 'methods VirtualFactory/62=1:same=True' \
        'methods VirtualFactory/124=9:same=True' 'methods ObjectValue/20=4:same=True' \
        'method order ValueType/20=Equals/1|GetHashCode/0|ToString/0|GetType/0' \
        'method order ObjectPlainValue/20=Equals/1|GetHashCode/0|ToString/0|GetType/0' \
        'methods ValueType/20=4:same=True' 'methods ObjectPlainValue/20=4:same=True' \
        'methods ObjectValue/62=1:same=True' 'enumerated invocation=True:True' \
        'Object family method enumeration end'
    reflection_assert_lines "$native_file" any \
        '== reflected pointer fields ==' \
        'Int pointer get: String:System.Reflection.Pointer:120' \
        'Int pointer set null: String:System.Reflection.Pointer:0/storage:0' \
        'Int pointer set IntPtr: String:System.Reflection.Pointer:340/storage:340' \
        'Int pointer set uint*: String:System.Reflection.Pointer:120/storage:120' \
        'Void pointer set UIntPtr: String:System.Reflection.Pointer:340/storage:340' \
        'Twice pointer set int**: String:System.Reflection.Pointer:120/storage:120' \
        'Point pointer set struct*: String:System.Reflection.Pointer:120/storage:120' \
        'Function pointer get: String:System.IntPtr:120' \
        'SharedInt pointer set IntPtr: String:System.Reflection.Pointer:340/storage:340' \
        'SharedVoid pointer set UIntPtr: String:System.Reflection.Pointer:340/storage:340' \
        'SharedTwice pointer set int**: String:System.Reflection.Pointer:120/storage:120' \
        'SharedPoint pointer set struct*: String:System.Reflection.Pointer:120/storage:120' \
        'SharedFunction pointer set IntPtr: String:System.IntPtr:340/storage:340' \
        'readonly ordinary get: Int32:41' 'reflected pointer fields end'
    local layout=record
    [[ "$out" = *-native ]] && layout=native
    grep -wq "md_${layout}_fldtab_ReflectFieldValidationSubset_PointerFields" "$out"/generated*.cpp \
        || { echo "FAIL: pointer fields lack $layout metadata" >&2; return 1; }
    reflection_assert_lines "$native_file" any \
        '== field validation ==' 'field validation end' \
        'const Money Decimal literal=False initonly=True: Decimal:1.25' \
        "decimal const set: FieldAccessException 0x80131507 Cannot set initonly static field 'Money' after type 'ReflectFieldValidationSubset.Constants' is initialized." \
        "nested readonly set: FieldAccessException 0x80131507 Cannot set initonly static field 'Value' after type 'Nested' is initialized." \
        "generic readonly set: FieldAccessException 0x80131507 Cannot set initonly static field 'Value' after type 'ReflectFieldValidationSubset.Generic\`1' is initialized." \
        '== ordinary ambiguous messages ==' 'ordinary ambiguous messages end' \
        'sealed direct=CUSTOM-HELLO' 'sealed bound=CUSTOM-HELLO/IGreeting.Shout' \
        'bind ordinary=42' 'bind generic=12' 'bind boxed=7' \
        'bind first object=7' 'bind first interface=7' \
        'SizeOf attributes=0096:True:0100' \
        'static abstract invoke: TargetInvocationException/BadImageFormatException' \
        'static abstract unwrapped: BadImageFormatException/<null>' \
        'static interface bound Abs: BadImageFormatException/<null>' \
        'static interface bound Virt: virt' \
        'wide slots=1/0' 'wide get member=1' 'wide get method=SlotWide' \
        'wide properties=270/0' 'wide constructor=A39' \
        '== constructor binder faults ==' 'constructor matched=17' \
        'constructor wrong count inner=<null>' 'constructor binder faults end' \
        'ordinary reflection leaves end' '== runtime member attributes ==' \
        'memberwise clone attributes=0085/False/True' 'runtime member attributes end' \
        '== runtime return modifiers ==' 'return modifiers MemberwiseClone=0/-1:0/0' \
        'return modifiers SizeOf definition=0/-1:0/0' 'return modifiers SizeOf Int32=0/-1:0/0' \
        'return modifiers SizeOf String=0/-1:0/0' \
        'runtime clone method display=System.Object MemberwiseClone()' \
        'runtime clone return display=System.Object' 'runtime SizeOf return display=Int32' \
        'runtime return modifiers end'
}
build_gate_proj samples/dotnet/ReflectReturnLib/ReflectReturnLib.csproj
object_methods_library="$PWD/samples/dotnet/ReflectReturnLib/bin/$CONFIG/$TFM/ReflectReturnLib.dll"
DN2CPP_STRICT_COMPLETION=1 ordinary_fixture_diff_gate ReflectInvoke OrdinaryReflectionLeaves --no-ildiet --reflection-trim-level none \
    -r "$object_methods_library" --link-xml samples/dotnet/ReflectInvoke/keep-object-methods.xml \
    --link-xml samples/dotnet/ReflectInvoke/keep-field-initializers.xml \
    --reflection-metadata ReflectReturnLib.VirtualFactory=packed \
    --reflection-metadata ReflectFieldValidationSubset.PointerFields=packed \
    --reflection-metadata OrdinaryReflectionLeaves.PropertyBase=packed \
    --reflection-metadata OrdinaryReflectionLeaves.PropertyDerived=packed \
    --reflection-metadata 'OrdinaryReflectionLeaves.GenericPropertyBase`1=packed' \
    --reflection-metadata 'OrdinaryReflectionLeaves.GenericPropertyDerived`1=packed' \
    --reflection-metadata 'OrdinaryReflectionLeaves.GenericPropertyBase`1[System.String]=packed' \
    --reflection-metadata 'OrdinaryReflectionLeaves.GenericPropertyDerived`1[System.String]=packed'
if reflection_full_profile; then
    DN2CPP_OUT_SUFFIX=-native DN2CPP_STRICT_COMPLETION=1 \
        ordinary_fixture_diff_gate ReflectInvoke OrdinaryReflectionLeaves --no-ildiet --reflection-trim-level none --no-metadata-compression \
            -r "$object_methods_library" --link-xml samples/dotnet/ReflectInvoke/keep-object-methods.xml \
            --link-xml samples/dotnet/ReflectInvoke/keep-field-initializers.xml
fi
unset -f gate_extra_asserts
# These drivers have no application pointer field or pointer-returning method.
# One reads an allocated library owner's inherited field; the other names only a
# preserved static field through Type.GetType, so the two rooting paths stand alone.
build_gate_proj samples/dotnet/ReflectReturnLib/ReflectReturnLib.csproj
gate_extra_asserts() {
    local out="$1" native line owner layout=record native_file
    gate_capture_ok "$out/ordinary-fixture.native" run_bounded "$out/$(basename "$_CG_APP" .dll)$EXE_EXT" || return $?
    native_file="$out/ordinary-fixture.native.stdout"
    gate_output view "$native_file" "$native_file.records" --policy crlf
    native="$native_file.records"

    local lines=()
    case "$_CG_APP" in
        */ReflectPointerFieldsPreserved.dll)
            owner=ReflectReturnLib_PreservedPointerField
            lines=('preserved pointer=System.Reflection.Pointer:560' 'preserved stored=System.Reflection.Pointer:780') ;;
        *)
            owner=ReflectReturnLib_PointerFieldBase
            lines=('library inherited=System.Reflection.Pointer:120' 'library static=System.Reflection.Pointer:340' \
                'library stored=System.Reflection.Pointer:780') ;;
    esac
    lines+=('pointer fields only end')
    reflection_assert_lines "$native_file" any \
        "${lines[@]}"
    [[ "$out" = *-native ]] && layout=native
    grep -wq "md_${layout}_fldtab_${owner}" "$out"/generated*.cpp \
        || { echo "FAIL: isolated pointer field lacks $layout metadata" >&2; return 1; }
}
pointer_field_library="$PWD/samples/dotnet/ReflectReturnLib/bin/$CONFIG/$TFM/ReflectReturnLib.dll"
DN2CPP_STRICT_COMPLETION=1 ordinary_fixture_diff_gate ReflectInvoke ReflectPointerFieldsOnly --no-ildiet -r "$pointer_field_library" \
    --reflection-metadata ReflectReturnLib.PointerFieldBase=packed
if reflection_full_profile; then
    DN2CPP_OUT_SUFFIX=-native DN2CPP_STRICT_COMPLETION=1 ordinary_fixture_diff_gate ReflectInvoke ReflectPointerFieldsOnly --no-ildiet \
        -r "$pointer_field_library" --no-metadata-compression
fi
DN2CPP_STRICT_COMPLETION=1 ordinary_fixture_diff_gate ReflectInvoke ReflectPointerFieldsPreserved --no-ildiet -r "$pointer_field_library" \
    --link-xml samples/dotnet/ReflectInvoke/keep-pointer-field.xml \
    --reflection-metadata ReflectReturnLib.PreservedPointerField=packed
if reflection_full_profile; then
    DN2CPP_OUT_SUFFIX=-native DN2CPP_STRICT_COMPLETION=1 ordinary_fixture_diff_gate ReflectInvoke ReflectPointerFieldsPreserved --no-ildiet \
        -r "$pointer_field_library" --link-xml samples/dotnet/ReflectInvoke/keep-pointer-field.xml --no-metadata-compression
fi
unset -f gate_extra_asserts
gate_extra_asserts() {
    local out="$1" native line native_file
    gate_capture_ok "$out/method-groups.native" run_bounded "$out/ReflectionMethodGroupsOnly$EXE_EXT" || return $?
    native_file="$out/method-groups.native.stdout"
    gate_output view "$native_file" "$native_file.records" --policy crlf
    native="$native_file.records"

    reflection_assert_lines "$native_file" any \
        'activator: made' 'constructor: built' 'method: hello group' \
        'property get: label' 'property set: glad' 'static create delegate: hello static' \
        'create delegate: hello bind' 'make generic: box:String' 'attributes: TagAttribute' \
        'preserved initializer: start:1'
}
DN2CPP_STRICT_COMPLETION=1 ordinary_fixture_diff_gate ReflectInvoke ReflectionMethodGroupsOnly --no-ildiet \
    --link-xml samples/dotnet/ReflectInvoke/keep-method-groups.xml
unset -f gate_extra_asserts
if reflection_full_profile; then
    DN2CPP_OUT_SUFFIX=-ildiet DN2CPP_STRICT_COMPLETION=1 \
        ordinary_fixture_diff_gate ReflectInvoke ReflectionMethodGroupsOnly \
            --link-xml samples/dotnet/ReflectInvoke/keep-method-groups.xml
fi

# Other drivers construct reflected application types, which independently roots
# the attribute constructor this abstract-slot signature must discover.
gate_extra_asserts() {
    local out="$1" axis line output output_file
    gate_capture_ok "$out/attribute-discovery.native" run_bounded "$out/ReflectAttributeDiscoveryOnly$EXE_EXT"
    gate_capture_ok "$out/attribute-discovery.dotnet" reflection_oracle "$_CG_APP"
    gate_capture_ok "$out/attribute-discovery-before.native" run_bounded "$out/ReflectAttributeDiscoveryOnly$EXE_EXT" before-attribute-discovery
    gate_capture_ok "$out/attribute-discovery-before.dotnet" reflection_oracle "$_CG_APP" before-attribute-discovery
    for axis in native dotnet; do
        output_file="$out/attribute-discovery.$axis.stdout"

        gate_output select "$out/attribute-discovery.$axis.stdout" "$out/attribute-discovery-prefix.$axis.stdout" --before '== reflection route final-pass attributes ==' --policy crlf \
            --compare-exact "$out/attribute-discovery-before.$axis.stdout"
        for line in 'reflection discovery baseline=23' '== reflection route final-pass attributes ==' \
            'discovery return rows=1' 'discovery return value=17' \
            'reflection route final-pass attributes end' 'parameter data=OutAttribute' \
            'attribute filter=OutAttribute' 'object filter=OutAttribute'; do
            gate_output witness "$output_file" "$line" --count 1 --policy crlf \
                || { echo "FAIL: attribute-discovery witness must run once ($axis): $line" >&2; return 1; }
        done
    done
}
DN2CPP_STRICT_COMPLETION=1 ordinary_fixture_diff_gate ReflectInvoke ReflectAttributeDiscoveryOnly --no-ildiet
if reflection_full_profile; then
    DN2CPP_OUT_SUFFIX=-ildiet DN2CPP_STRICT_COMPLETION=1 \
        ordinary_fixture_diff_gate ReflectInvoke ReflectAttributeDiscoveryOnly
fi
unset -f gate_extra_asserts

# Delegate binding as a program's only reflection call needs an isolated driver.
gate_extra_asserts() {
    local out="$1" native line native_file
    gate_capture_ok "$out/reflect-bind.native" run_bounded "$out/ReflectBindOnly$EXE_EXT" || return $?
    native_file="$out/reflect-bind.native.stdout"
    gate_output view "$native_file" "$native_file.records" --policy crlf
    native="$native_file.records"

    reflection_assert_lines "$native_file" any \
        'static: 42' 'generic: 12' 'instance: hello bind' 'override: circle' \
        'interface static: unit' 'bind-only end' 'contravariant: null' 'type return: Circle' \
        'variance view: null' 'signature types end' 'scheduler: 7'
}
ordinary_fixture_diff_gate ReflectInvoke ReflectBindOnly --no-ildiet
unset -f gate_extra_asserts

# A never-boxed struct crosses a bound call unboxed; only Invoke would box it.
gate_extra_asserts() {
    local out="$1" native refusal native_file
    gate_capture_ok "$out/unboxed-invoke.native" run_bounded "$out/UnboxedStructBindOnly$EXE_EXT" invoke || return $?
    native_file="$out/unboxed-invoke.native.stdout"
    gate_output view "$native_file" "$native_file.records" --policy crlf
    native="$native_file.records"

    refusal='in UnboxedStructBindOnly: invoking it boxes UnboxedStructBind.Kept, which this image never allocates; fix: [Preserve] on the target, or link.xml <assembly fullname="UnboxedStructBindOnly"><type fullname="UnboxedStructBind.Kept" preserve="all" /></assembly>'
    reflection_assert_lines "$native_file" 1 \
        '== bound calls over a never-boxed struct ==' 'bound make: 42' 'bound fill: 8' \
        'bound calls over a never-boxed struct end' 'direct kept: 8' \
        '== invoke over a never-boxed struct ==' \
        "invoke keep refused: UnboxedStructBind.Targets::UnboxedStructBind.Kept Keep() $refusal" \
        "invoke refill refused: UnboxedStructBind.Targets::Void Refill(UnboxedStructBind.Kept ByRef) $refusal" \
        'invoked targets ran: 0' 'invoke over a never-boxed struct end'
}
ordinary_fixture_diff_gate ReflectInvoke UnboxedStructBindOnly --reflection-trim-level none
unset -f gate_extra_asserts

# The generated bodies distinguish independent retention from the binding that executes.
gate_extra_asserts() {
    local out="$1" body native axis output line native_file output_file
    for body in TagAttribute::set_P RunBase::.cctor Guarded::set_P Guarded::set_All Guarded::add_Hidden \
            NamedMethods::Other 'NamedTemplate_$CnAny0::Other' EnumerationProbe::.cctor \
            CASEBUILT::.ctor CASETYPED::.ctor OpaqueBuilt::.ctor OpaqueTyped::.ctor \
            ExcludedRowAttribute::.ctor ExcludedRowAttribute::.cctor; do
        if grep -qwxF "// AdmissionFilters.$body" "$out"/generated*.cpp "$out"/generated.h; then
            echo "FAIL: AdmissionFilters.$body was admitted although its site's filter excludes it" >&2
            return 1
        fi
    done
    for body in LabelAttribute::set_P RunDerived::Run SeedBase::.cctor Guarded::get_All Opened::set_P \
            NamedMethods::Safe 'NamedTemplate_$CnAny0::Safe' \
            CaseBuilt::.ctor CaseTyped::.ctor MixedBuilt::.ctor MixedTyped::.ctor; do
        grep -qwxF "// AdmissionFilters.$body" "$out"/generated*.cpp "$out"/generated.h \
            || { echo "FAIL: the control body AdmissionFilters.$body was not admitted" >&2; return 1; }
    done
    if grep -qE '^// AdmissionFilters\.DeclaredMethod(Base|Owner|Template(_[^:]+)?)::(Safe|SafeExtra)$' \
            "$out"/generated*.cpp "$out"/generated.h; then
        echo 'FAIL: a TypeInfo method enumeration admitted a method body' >&2
        return 1
    fi
    for body in SelectedRow OpenRow OpenParameterRow OpenPropertyRow OpenGetterRow \
            OpenEventRow OpenAdderRow OpenFieldRow OpenEnumerationRow NestedRow TemplateParameterRow \
            FieldProjection PropertyProjection ReturnProjection ParameterProjection InterfaceRow \
            TemplateFieldType TemplatePropertyType TemplateReturnType TemplateGetterType TemplateParameterType \
            ConstructedMethodRow ConstructedParameterRow ConstructedReturnType ConstructedParameterType UnknownConstructedRow; do
        grep -qwxF "// AdmissionFilters.${body}Attribute::.ctor" "$out"/generated*.cpp "$out"/generated.h \
            || { echo "FAIL: selected attribute constructor $body was not admitted" >&2; return 1; }
    done
    grep -qwxF '// AdmissionFilters.SelectedRowAttribute::set_Marker' "$out"/generated*.cpp "$out"/generated.h \
        || { echo 'FAIL: selected attribute named setter was not admitted' >&2; return 1; }
    grep -qwxF '// AdmissionFilters.ConstructedMethodRowAttribute::set_Marker' "$out"/generated*.cpp "$out"/generated.h \
        || { echo 'FAIL: constructed open method attribute setter was not admitted' >&2; return 1; }
    if grep -qwE '^// AdmissionFilters\.(AttributeTemplate|AttributeBase|OpenAttributeRows|NestedAttributeRows|SubstitutedAttributeRows|SubstitutedAttributeBase)(_[^:]*)?::(Run|Bound|Signature|SignatureArray|Generic|Hidden|Overridden|Method|Return|Enumerated|get_Property|get_Accessor|add_Event|add_AccessorEvent)$' \
            "$out"/generated*.cpp "$out"/generated.h; then
        echo 'FAIL: an attribute metadata read admitted its generic member body' >&2
        return 1
    fi
    grep -qwxF 'struct t_AdmissionFilters_AttributeTemplate__CnAny0;' "$out/generated.h" \
        || { echo 'FAIL: selected attribute template layout is absent' >&2; return 1; }
    grep -qwxF 'extern const Dn2CppTypeInfo ti_AdmissionFilters_OpenAttributeRows_Int32;' "$out/generated.h" \
        || { echo 'FAIL: constructed attribute-owner type control is absent' >&2; return 1; }
    if grep -qwE '^(struct t_|extern const Dn2CppTypeInfo ti_)AdmissionFilters_NestedAttribute(Rows|Base)_[[:alnum:]_]+' \
            "$out/generated.h"; then
        echo 'FAIL: nested signature metadata created an executable generic type' >&2
        return 1
    fi
    grep -qwxF 'struct t_AdmissionFilters_ProjectedTemplate__CnAny0;' "$out/generated.h" \
        || { echo 'FAIL: projected member template layout is absent' >&2; return 1; }
    grep -wq 'gendef_AdmissionFilters_ProjectedDefinition_1' "$out"/generated*.cpp "$out"/generated.h \
        || { echo 'FAIL: detached signature owner definition is absent' >&2; return 1; }
    if grep -qwE '^// AdmissionFilters\.(ProjectedTemplate|ProjectedDefinition|ConstructedOpenMethods)(_[^:]*)?::(get_Property|get_Accessor|Return|Parameter|NestedArray|Map|Unknown|Unselected)$' \
            "$out"/generated*.cpp "$out"/generated.h; then
        echo 'FAIL: a projected metadata read admitted its generic member body' >&2
        return 1
    fi
    if grep -qwE '^(struct t_|extern const Dn2CppTypeInfo ti_)AdmissionFilters_(ProjectedTemplate_Int32|(ProjectedArrayElement|ProjectedDefinition|ConstructedOpenMethods)_[[:alnum:]_]+)' \
            "$out/generated.h"; then
        echo 'FAIL: a projected metadata read created an executable closed owner' >&2
        return 1
    fi
    gate_capture_ok "$out/admission-filters.native" reflection_native_full "$out" AdmissionFiltersOnly || return $?
    native_file="$out/admission-filters.native.stdout"
    gate_output view "$native_file" "$native_file.records" --policy crlf
    native="$native_file.records"
    reflection_assert_lines "$native_file" 1 \
        '== named enumeration admission ==' 'named enumeration admission end' \
        '== type-name case alternatives ==' 'construct choice: CaseBuilt' 'type choice: CaseTyped' \
        'construct mixed: MixedBuilt' 'type mixed: MixedTyped' 'type-name case alternatives end'
    cp "$native_file" "$out/attribute-selection.native.stdout"
    gate_capture_ok "$out/attribute-selection.dotnet" reflection_oracle "$_CG_APP"
    gate_capture_ok "$out/attribute-selection-before.native" run_bounded "$out/AdmissionFiltersOnly$EXE_EXT" before-attribute-selection
    gate_capture_ok "$out/attribute-selection-before.dotnet" reflection_oracle "$_CG_APP" before-attribute-selection
    gate_capture_ok "$out/metadata-projections-before.native" run_bounded "$out/AdmissionFiltersOnly$EXE_EXT" before-metadata-projections
    gate_capture_ok "$out/metadata-projections-before.dotnet" reflection_oracle "$_CG_APP" before-metadata-projections
    gate_capture_ok "$out/selection-filters-before.native" run_bounded "$out/AdmissionFiltersOnly$EXE_EXT" before-selection-filters
    gate_capture_ok "$out/selection-filters-before.dotnet" reflection_oracle "$_CG_APP" before-selection-filters
    gate_capture_ok "$out/reflection-alternatives-before.native" run_bounded "$out/AdmissionFiltersOnly$EXE_EXT" before-reflection-alternatives
    gate_capture_ok "$out/reflection-alternatives-before.dotnet" reflection_oracle "$_CG_APP" before-reflection-alternatives
    gate_capture_ok "$out/template-lookups-before.native" run_bounded "$out/AdmissionFiltersOnly$EXE_EXT" before-template-lookups
    gate_capture_ok "$out/template-lookups-before.dotnet" reflection_oracle "$_CG_APP" before-template-lookups
    gate_capture_ok "$out/library-bindings-before.native" run_bounded "$out/AdmissionFiltersOnly$EXE_EXT" before-library-bindings
    gate_capture_ok "$out/library-bindings-before.dotnet" reflection_oracle "$_CG_APP" before-library-bindings
    gate_capture_ok "$out/typeinfo-declared-methods-before.native" run_bounded "$out/AdmissionFiltersOnly$EXE_EXT" before-typeinfo-declared-methods
    gate_capture_ok "$out/typeinfo-declared-methods-before.dotnet" reflection_oracle "$_CG_APP" before-typeinfo-declared-methods
    for axis in native dotnet; do
        output_file="$out/attribute-selection.$axis.stdout"

        gate_output select "$out/attribute-selection.$axis.stdout" "$out/typeinfo-declared-methods-prefix.$axis.stdout" --before '== TypeInfo declared methods ==' --policy crlf \
            --compare-exact "$out/typeinfo-declared-methods-before.$axis.stdout"
        reflection_assert_lines "$out/attribute-selection.$axis.stdout" 1 \
            '== TypeInfo declared methods ==' 'ordinary Safe/0' 'ordinary Safe/1' \
            'ordinary count=2' 'ordinary null=0' 'ordinary wildcard=0' \
            'template Safe/0' 'template Safe/1' 'template count=2' \
            'template null=0' 'template wildcard=0' 'object Equals=1/1' \
            'TypeInfo declared methods end'
        gate_output select "$out/attribute-selection.$axis.stdout" "$out/attribute-selection-prefix.$axis.stdout" --before '== selected generic member attributes ==' --policy crlf \
            --compare-exact "$out/attribute-selection-before.$axis.stdout"
        for line in '== selected generic member attributes ==' \
                'template method=1' 'template typed=1' 'template signature=1' 'template struct array=1' \
                'template arity=1' 'template override=1' 'template substituted override=1' 'template hidden property=1' 'template hidden event=1' \
                'template property=1' 'template getter=1' 'template event=1' 'template adder=1' \
                'template field=1' 'template hidden field=1' 'template field enumeration=3' 'template field members=2' \
                'template constructor=1' 'template parameter=1' \
                'definition method=1' 'definition parameter=1' 'definition property=1' \
                'definition getter=1' 'definition event=1' 'definition adder=1' 'definition field=1' \
                'definition field type=1' 'definition property type=1' 'definition return type=1' 'definition parameter type=1' \
                'definition enumeration=2' 'nested definition=1' 'interface definition=1' 'selected generic member attributes end'; do
            gate_output witness "$output_file" "$line" --count 1 --policy crlf \
                || { echo "FAIL: attribute-selection witness must run once ($axis): $line" >&2; return 1; }
        done
        gate_output select "$out/attribute-selection.$axis.stdout" "$out/metadata-projections-prefix.$axis.stdout" --before '== template and constructed method projections ==' --policy crlf \
            --compare-exact "$out/metadata-projections-before.$axis.stdout"
        for line in '== template and constructed method projections ==' \
                'template field type=1' 'template property type=1' 'template return type=1' \
                'template getter type=1' 'template parameter type=1' 'constructed method marker=31' \
                'constructed method open=True:False' 'constructed parameter row=1' \
                'constructed return type=1' 'constructed parameter type=1' 'unknown constructed row=1' \
                'template and constructed method projections end'; do
            gate_output witness "$output_file" "$line" --count 1 --policy crlf \
                || { echo "FAIL: metadata-projection witness must run once ($axis): $line" >&2; return 1; }
        done
        gate_output select "$out/attribute-selection.$axis.stdout" "$out/selection-filters-prefix.$axis.stdout" --before '== template selection filters ==' --policy crlf \
            --compare-exact "$out/selection-filters-before.$axis.stdout"
        for line in '== template selection filters ==' \
                'delegate template=Int32' 'delegate eligibility=Int32' 'delegate static=static:Int32' \
                'property template=13' 'property eligibility=23' 'property static=33' \
                'field hidden=0' 'field declared Hidden=0' 'field declared Selected=selected' 'field declared Generic=generic:Int32' \
                'assembly application=application' 'assembly library=library unique' \
                'construct application=application constructed' 'construct library=library unique constructed' \
                'assembly mixed=known assembly' 'array sz row=Run' 'array sz=library sz' \
                'array md row=Run' 'array md=library md' 'template selection filters end'; do
            gate_output witness "$output_file" "$line" --count 1 --policy crlf \
                || { echo "FAIL: selection-filter witness must run once ($axis): $line" >&2; return 1; }
        done
    done
    for axis in native dotnet; do
        gate_output select "$out/attribute-selection.$axis.stdout" "$out/reflection-alternatives-prefix.$axis.stdout" --before '== reflection operand alternatives ==' --policy crlf \
            --compare-exact "$out/reflection-alternatives-before.$axis.stdout"
        reflection_assert_lines "$out/attribute-selection.$axis.stdout" 1 \
            '== reflection operand alternatives ==' \
            'type null array=Int32' 'type null array fault=ArgumentNullException' \
            'type opaque array=Int32' 'type opaque element=Int32' \
            'type null element=Int32' 'type null element fault=ArgumentNullException' \
            'type invalid element=Int32' \
            'method null array=Int32' 'method null array fault=ArgumentNullException' \
            'method opaque array=Int32' 'method opaque element=Int32' \
            'method null element=Int32' 'method null element fault=ArgumentNullException' \
            'interface open lookup=open lookup' 'interface open enumeration=open enumeration' \
            'interface open inherited=open inherited' 'interface open fixed generic=open fixed generic:Int32' \
            'interface case choice=exact case' \
            'interface case choice fault=AmbiguousMatchException' \
            'interface definite ambiguity=AmbiguousMatchException' \
            'interface first choice=first name' 'interface second choice=second name' \
            'interface unicode=unicode known' 'reflection operand alternatives end'
        gate_output select "$out/attribute-selection.$axis.stdout" "$out/template-lookups-prefix.$axis.stdout" --before '== template lookup policies ==' --policy crlf \
            --compare-exact "$out/template-lookups-before.$axis.stdout"
        reflection_assert_lines "$out/attribute-selection.$axis.stdout" 1 \
            '== template lookup policies ==' \
            'hidden template=Int32' 'hidden opaque=Int32' 'hidden static=static:Int32' \
            'hidden generic=Int32:String' 'hidden ambiguity=AmbiguousMatchException' \
            'private template=private:Int32' 'private opaque=opaque:Int32' 'private static=static:Int32' \
            'template lookup policies end'
        gate_output select "$out/attribute-selection.$axis.stdout" "$out/library-bindings-prefix.$axis.stdout" --before '== library private named bindings ==' --policy crlf \
            --compare-exact "$out/library-bindings-before.$axis.stdout"
        reflection_assert_lines "$out/attribute-selection.$axis.stdout" 1 \
            '== library private named bindings ==' 'library private=library private' \
            'library template=library template:Int32' 'library opaque=library opaque:Int32' \
            'library static=library static:Int32' 'library private named bindings end'
    done
    local templates
    templates=$(awk '/^static const Dn2CppRuntimeTemplate dn2cpp_runtime_template_rows\[\]/ { print }' "$out/generated.cpp")
    grep -qwF 'ti_AdmissionFilters_NamedTemplate__CnAny0' <<< "$templates" \
        || { echo 'FAIL: the eligible runtime-template table control is absent' >&2; return 1; }
    for type in MostDerivedTemplate MostDerivedOpaque PrivateBindingTemplate PrivateBindingOpaque; do
        grep -qwF "ti_AdmissionFilters_${type}__CnAny0" <<< "$templates" \
            || { echo "FAIL: lookup-selected runtime template $type is absent" >&2; return 1; }
        if grep -qwE "^(struct t_|extern const Dn2CppTypeInfo ti_)AdmissionFilters_${type}_Int32" "$out/generated.h"; then
            echo "FAIL: an eligible lookup forced a static $type tuple" >&2; return 1
        fi
    done
    for type in MostDerivedTemplate MostDerivedOpaque MostDerivedStatic MostDerivedGeneric \
            PrivateBindingTemplate PrivateBindingOpaqueBase \
            AmbiguousTemplate AmbiguousTemplateBase; do
        case "$type" in Private*) body=Pick ;; *) body=Make ;; esac
        [ "$(grep -hwE "^// AdmissionFilters\.${type}_[^:]+::$body$" "$out"/generated*.cpp "$out"/generated.h | wc -l | tr -d ' ')" = 1 ] \
            || { echo "FAIL: lookup policy must retain exactly the selected $type::$body body" >&2; return 1; }
    done
    for type in MostDerivedStatic MostDerivedGeneric PrivateBindingStaticBase DelegateArityStatic; do
        case "$type" in Private*|Delegate*) body=Pick ;; *) body=Make ;; esac
        grep -qwxF "// AdmissionFilters.${type}_Int32::$body" "$out"/generated*.cpp "$out"/generated.h \
            || { echo "FAIL: lookup static fallback $type::$body is absent" >&2; return 1; }
    done
    if grep -qwE '^// AdmissionFilters\.MostDerived(Template|Opaque|Static|Generic)Base_[^:]+::Make$' \
            "$out"/generated*.cpp "$out"/generated.h; then
        echo 'FAIL: a singular template lookup admitted a hidden base body' >&2; return 1
    fi
    for body in HiddenLookupProbe::Touch HiddenLookupProbe::.cctor NamedBindingProbe::Touch NamedBindingProbe::.cctor; do
        if grep -qwxF "// AdmissionFilters.$body" "$out"/generated*.cpp "$out"/generated.h; then
            echo "FAIL: an excluded lookup body retained AdmissionFilters.$body" >&2; return 1
        fi
    done
    grep -qwxF '// AdmissionFilters.LibraryPrivateBindingBase::Pick' "$out"/generated*.cpp "$out"/generated.h \
        || { echo 'FAIL: selected private library base body is absent' >&2; return 1; }
    [ "$(grep -hwxF '// AdmissionFilters.LibraryPrivateBindingBase::Pick' "$out"/generated*.cpp "$out"/generated.h | wc -l | tr -d ' ')" = 1 ] \
        || { echo 'FAIL: a wrong-arity private library overload was admitted' >&2; return 1; }
    for type in LibraryPrivateTemplate LibraryPrivateOpaque; do
        grep -qwF "ti_AdmissionFilters_${type}__CnAny0" <<< "$templates" \
            || { echo "FAIL: library private-binding runtime template $type is absent" >&2; return 1; }
        if grep -qwE "^(struct t_|extern const Dn2CppTypeInfo ti_)AdmissionFilters_${type}_Int32" "$out/generated.h"; then
            echo "FAIL: an eligible library binding forced a static $type tuple" >&2; return 1
        fi
    done
    for type in LibraryPrivateTemplate LibraryPrivateOpaqueBase; do
        [ "$(grep -hwE "^// AdmissionFilters\.${type}_[^:]+::Pick$" "$out"/generated*.cpp "$out"/generated.h | wc -l | tr -d ' ')" = 1 ] \
            || { echo "FAIL: library binding must retain exactly the selected $type::Pick body" >&2; return 1; }
    done
    grep -qwxF '// AdmissionFilters.LibraryPrivateStaticBase_Int32::Pick' "$out"/generated*.cpp "$out"/generated.h \
        || { echo 'FAIL: library private-binding static fallback body is absent' >&2; return 1; }
    for type in PrivateBindingStaticBase LibraryPrivateStaticBase; do
        [ "$(grep -hwE "^// AdmissionFilters\.${type}_[^:]+::Pick$" "$out"/generated*.cpp "$out/generated.h" | wc -l | tr -d ' ')" = 2 ] \
            || { echo "FAIL: AllMethods must retain both inherited $type::Pick overloads" >&2; return 1; }
    done
    grep -qwE '^// AdmissionFilters\.LibraryPrivateStaticBase_[^:]+::Other$' "$out"/generated*.cpp "$out/generated.h" \
        || { echo 'FAIL: AllMethods lost the private library method with a different name' >&2; return 1; }
    if grep -qwE '^// AdmissionFilters\.LibraryPrivate(BindingBase|(Template|OpaqueBase)_[^:]+)::Other$' \
            "$out"/generated*.cpp "$out"/generated.h; then
        echo 'FAIL: named library binding admitted an unselected name' >&2; return 1
    fi
    for body in LibraryNamedBindingProbe::Touch LibraryNamedBindingProbe::.cctor; do
        if grep -qwxF "// AdmissionFilters.$body" "$out"/generated*.cpp "$out"/generated.h; then
            echo "FAIL: an excluded library binding retained AdmissionFilters.$body" >&2; return 1
        fi
    done
    for type in NullArrayType OpaqueArrayType OpaqueElementType NullElementType InvalidElementType; do
        grep -qwxF "// AdmissionFilters.${type}_Int32::Name" "$out"/generated*.cpp "$out"/generated.h \
            || { echo "FAIL: finite argument alternative lost $type<Int32>::Name" >&2; return 1; }
        if grep -qwE "^// AdmissionFilters\.${type}_[^:]+::Other$" "$out"/generated*.cpp "$out"/generated.h; then
            echo "FAIL: argument alternative admitted an unselected $type member" >&2; return 1
        fi
        if grep -qwE "^(struct t_|extern const Dn2CppTypeInfo ti_)AdmissionFilters_${type}_(System_)?(Void|TypedReference)" "$out/generated.h"; then
            echo "FAIL: an invalid argument minted $type" >&2; return 1
        fi
        [ "$(grep -hwE "^// AdmissionFilters\.${type}_[^:]+::Name$" "$out"/generated*.cpp "$out"/generated.h | wc -l | tr -d ' ')" = 1 ] \
            || { echo "FAIL: $type must retain exactly its finite argument body" >&2; return 1; }
        if grep -qwF "ti_AdmissionFilters_${type}__CnAny0" <<< "$templates"; then
            echo "FAIL: an initializer-bearing $type received a runtime-instantiation template" >&2; return 1
        fi
    done
    for body in AlternativeMethods::NullArray AlternativeMethods::OpaqueArray AlternativeMethods::OpaqueElement \
            AlternativeMethods::NullElement IOpenLookupFixed::Run IOpenEnumerationFixed::Run \
            IOpenInheritedFixed::Run IOpenGenericFixed_Int32::Run ICaseExact::Run \
            IFirstChoice::Run ISecondChoice::Run IUnicodeChoice::Run IUnicodeRemainder::Run; do
        grep -qwxF "// AdmissionFilters.$body" "$out"/generated*.cpp "$out"/generated.h \
            || { echo "FAIL: selected alternative control AdmissionFilters.$body is absent" >&2; return 1; }
    done
    for body in AlternativeMethods::Other IOpenLookupFixed::Other IOpenEnumerationFixed::Other \
            IOpenInheritedFixed::Other IOpenGenericFixed_Int32::Other ICaseExact::Other \
            ICASEEXACT::Run IAmbiguousName::Run iambiguousname::Run; do
        if grep -qwxF "// AdmissionFilters.$body" "$out"/generated*.cpp "$out"/generated.h; then
            echo "FAIL: a throwing or unselected interface alternative retained AdmissionFilters.$body" >&2; return 1
        fi
    done
    grep -wq 'gendef_AdmissionFilters_OpenLookupOwner_1' "$out"/generated*.cpp "$out"/generated.h \
        || { echo 'FAIL: the open-interface owner metadata control is absent' >&2; return 1; }
    grep -wq 'gendef_AdmissionFilters_OpenDependentOwner_1' "$out"/generated*.cpp "$out"/generated.h \
        || { echo 'FAIL: the dependent-interface owner metadata control is absent' >&2; return 1; }
    if grep -qwE '^// AdmissionFilters\.IOpenDependent_[^:]+::Run$' "$out"/generated*.cpp "$out"/generated.h; then
        echo 'FAIL: an open dependent interface admitted an executable body' >&2; return 1
    fi
    if grep -qwE '^(struct t_|extern const Dn2CppTypeInfo ti_)AdmissionFilters_Open(LookupOwner|EnumerationOwner|InterfaceBase|InheritedOwner|GenericFixedOwner|DependentOwner)_[[:alnum:]_]+' "$out/generated.h"; then
        echo 'FAIL: an open-definition interface projection minted its executable owner' >&2; return 1
    fi
    for body in DelegateArityProbe::.cctor DelegateArityProbe::Touch \
            PropertyReturnProbe::.cctor PropertyReturnProbe::Touch \
            StaticPropertyReturnProbe::.cctor StaticPropertyReturnProbe::Touch \
            HiddenFieldBox::.cctor HiddenFieldBox::ToString InheritedFieldBox::.cctor InheritedFieldBox::ToString \
            PrivateFieldBox::.cctor PrivateFieldBox::ToString; do
        if grep -qwxF "// AdmissionFilters.$body" "$out"/generated*.cpp "$out"/generated.h; then
            echo "FAIL: an excluded template member retained AdmissionFilters.$body" >&2
            return 1
        fi
    done
    for type in DelegateArityTemplate DelegateArityEligibility; do
        grep -qwxF "struct t_AdmissionFilters_${type}__CnAny0;" "$out/generated.h" \
            || { echo "FAIL: arity-selected template $type is absent" >&2; return 1; }
        if grep -qwE "^(struct t_|extern const Dn2CppTypeInfo ti_)AdmissionFilters_${type}_Int32" "$out/generated.h"; then
            echo "FAIL: an excluded delegate overload forced a static $type tuple" >&2; return 1
        fi
    done
    for type in PropertyReturnTemplate PropertyReturnEligibility; do
        grep -qwxF "struct t_AdmissionFilters_${type}__CnAny0;" "$out/generated.h" \
            || { echo "FAIL: return-selected template $type is absent" >&2; return 1; }
        if grep -qwE "^(struct t_|extern const Dn2CppTypeInfo ti_)AdmissionFilters_${type}_Int32" "$out/generated.h"; then
            echo "FAIL: an excluded property return forced a static $type tuple" >&2; return 1
        fi
    done
    for type in DelegateArityTemplate DelegateArityEligibility DelegateArityStatic \
            PropertyReturnTemplate PropertyReturnEligibility PropertyReturnStatic; do
        case "$type" in Delegate*) body=Pick ;; *) body=get_Item ;; esac
        [ "$(grep -hwE "^// AdmissionFilters\.${type}_[^:]+::$body$" "$out"/generated*.cpp "$out"/generated.h | wc -l | tr -d ' ')" = 1 ] \
            || { echo "FAIL: $type must retain exactly its selected overload" >&2; return 1; }
    done
    for body in SelectedFieldBox::ToString MixedAssemblyTarget::Run SelectionSzTarget::Run SelectionMdTarget::Run \
            LibraryAssemblyChoiceTarget::Run LibraryAssemblyConstructedTarget::.ctor LibraryAssemblyConstructedTarget::ToString; do
        grep -qwxF "// AdmissionFilters.$body" "$out"/generated*.cpp "$out"/generated.h \
            || { echo "FAIL: selected control AdmissionFilters.$body is absent" >&2; return 1; }
    done
    grep -qwE '^// AdmissionFilters\.GenericFieldBox_[^:]+::ToString$' "$out"/generated*.cpp "$out"/generated.h \
        || { echo 'FAIL: the selected fixed generic field lost its boxed ToString body' >&2; return 1; }
    # Both duplicate-name bodies are required even though only the application branch
    # runs; the distinct library name executes the other receiver alternative.
    for body in AssemblyChoiceTarget::Run AssemblyConstructedTarget::.ctor AssemblyConstructedTarget::ToString; do
        [ "$(grep -hwxF "// AdmissionFilters.$body" "$out"/generated*.cpp "$out"/generated.h | wc -l | tr -d ' ')" = 2 ] \
            || { echo "FAIL: both assembly alternatives must retain $body" >&2; return 1; }
    done
    local admission_metadata
    admission_metadata=$(cat <<'METADATA'
Metadata	AdmissionFiltersOnly	AdmissionFilters.Program::InterfaceUnicode(System.String[])	IL_0027	System.Type.GetMethod(String)	the reflected value comes from GetInterface("IÅlpha") ignoring case over a name outside ASCII	--reflection-root TYPE
Metadata	AdmissionFiltersOnly	AdmissionFilters.Program::InvokeDependentInterface()	IL_0019	System.Type.GetMethod(String)	the reflected value comes from an interface whose type depends on an open generic parameter	--reflection-root TYPE
Metadata	AdmissionFiltersOnly	AdmissionFilters.Program::MixedAssemblyChoice(System.Reflection.Assembly,System.Boolean)	IL_0025	System.Type.GetMethod(String)	the reflected value comes from a type name searched in an assembly that comes from parameter 1	--reflection-root TYPE
Metadata	AdmissionFiltersOnly	AdmissionFilters.Program::MostDerivedSelections()	IL_0099	System.Type.GetMethod(String, BindingFlags)	the reflected value comes from MakeGenericType over the result of AdmissionFilters.Program::OpaqueArgument	--reflection-root TYPE
Metadata	AdmissionFiltersOnly	AdmissionFilters.Program::TypeOpaqueArray(System.String[])	IL_0034	System.Type.GetMethod(String)	the reflected value comes from MakeGenericType over the result of AdmissionFilters.Program::OpaqueArguments	--reflection-root TYPE
Metadata	AdmissionFiltersOnly	AdmissionFilters.Program::TypeOpaqueElement(System.String[])	IL_0034	System.Type.GetMethod(String)	the reflected value comes from MakeGenericType over the result of AdmissionFilters.Program::OpaqueArgument	--reflection-root TYPE
Metadata	System.Private.CoreLib	System.Reflection.TypeInfo::<GetDeclaredMethods>g__GetDeclaredOnlyMethods|10_0(System.Type)	IL_0003	System.Type.GetMethods(BindingFlags)	the reflected value comes from parameter 1	--reflection-root TYPE
METADATA
    )
    assert_output "$(awk -F '\t' '$1 == "Metadata"' "$out/reflection-unrecognized.tsv")" "$admission_metadata" || return 1
    awk -F '\t' '$1 == "Metadata" { next } \
        $1 == "Execution" && $2 == "AdmissionFiltersOnly" && \
        $3 ~ /^AdmissionFilters.Program::(ConstructChoice|TypeChoice|ConstructMixed|TypeMixed|OpaqueChoices)\(/ { count++; next } \
        $1 == "Execution" && $2 == "AdmissionFiltersOnly" && \
        $3 ~ /^AdmissionFilters.Program::MixedAssemblyChoice\(/ { mixed++; next } \
        $1 == "AttributeInstances" && $2 == "AdmissionFiltersOnly" && \
        $3 == "AdmissionFilters.Program::InspectDetachedProjection()" && \
        $5 == "System.Reflection.MemberInfo.GetCustomAttributes(Boolean)" && \
        $6 == "attribute owner comes from a generic member signature without an executable instantiation" \
            { projection++; next } \
        $1 == "ClosedGeneric" && $2 == "AdmissionFiltersOnly" && \
        $3 ~ /^AdmissionFilters.Program::(TypeOpaqueArray|TypeOpaqueElement|MethodOpaqueArray|MethodOpaqueElement)\(/ \
            { alternatives++; next } \
        $1 == "Execution" && $2 == "AdmissionFiltersOnly" && \
        $3 ~ /^AdmissionFilters.Program::TypeOpaque(Array|Element)\(System.String\[\]\)$/ && \
        $4 == "IL_003b" && $5 == "System.Reflection.MethodBase.Invoke(Object, Object[])" && \
        $6 ~ /^MethodInfo comes from GetMethod\("Name"\) on a Type that comes from MakeGenericType over the result of AdmissionFilters.Program::OpaqueArguments? — no method body retained$/ \
            { downstream++; next } \
        $1 == "Execution" && $2 == "AdmissionFiltersOnly" && \
        $3 ~ /^AdmissionFilters.Program::MethodOpaque(Array|Element)\(System.String\[\]\)$/ && \
        $4 == "IL_003b" && $5 == "System.Reflection.MethodBase.Invoke(Object, Object[])" && \
        $6 ~ /^MethodInfo comes from the result of AdmissionFilters.Program::OpaqueArguments? — no method body retained$/ \
            { downstream++; next } \
        $1 == "Execution" && $2 == "AdmissionFiltersOnly" && \
        $3 == "AdmissionFilters.Program::MostDerivedSelections()" && $4 == "IL_00a0" && \
        $5 == "System.Reflection.MethodBase.Invoke(Object, Object[])" && \
        $6 == "MethodInfo comes from GetMethod(\"Make\") on a Type that comes from MakeGenericType over the result of AdmissionFilters.Program::OpaqueArgument — no method body retained" \
            { opaque++; next } \
        $1 == "Execution" && $2 == "AdmissionFiltersOnly" && \
        (($3 == "AdmissionFilters.Program::PrivateNamedBindings()" && $4 == "IL_009b") || \
         ($3 == "AdmissionFilters.Program::LibraryPrivateNamedBindings()" && $4 == "IL_00ef")) && \
        $5 == "System.Delegate.CreateDelegate(Type, Type, String, Boolean)" && \
        $6 == "target comes from MakeGenericType over the result of AdmissionFilters.Program::OpaqueArgument — no method body retained" \
            { opaque++; next } \
        $1 == "AttributeInstances" && $2 == "AdmissionFiltersOnly" && \
        $3 == "AdmissionFilters.Program::UnknownConstructedRow(System.Type)" && $4 == "IL_0024" && \
        $5 == "System.Reflection.MemberInfo.GetCustomAttributes(Boolean)" && \
        $6 == "attribute owner comes from parameter 1" { unknownRow++; next } \
        $1 == "Execution" && $2 == "AdmissionFiltersOnly" && \
        $3 == "AdmissionFilters.Program::InterfaceUnicode(System.String[])" && \
        $6 ~ /GetInterface.*outside ASCII/ { unicode++; next } \
        $1 == "Execution" && $2 == "AdmissionFiltersOnly" && \
        $3 == "AdmissionFilters.Program::InvokeDependentInterface()" && \
        $6 ~ /interface whose type depends on an open generic parameter/ { dependent++; next } \
        { bad = 1 } END { exit bad || count != 6 || projection != 1 || mixed != 1 || alternatives != 4 || downstream != 4 || opaque != 3 || unknownRow != 1 || unicode != 1 || dependent != 1 }' "$out/reflection-unrecognized.tsv" \
        || { echo "FAIL: admission-filter diagnostics must match the unknown choices and detached signature projection" >&2; return 1; }
}
build_gate_proj samples/dotnet/ReflectReturnLib/ReflectReturnLib.csproj
admission_library="$PWD/samples/dotnet/ReflectReturnLib/bin/$CONFIG/$TFM/ReflectReturnLib.dll"
DN2CPP_STRICT_COMPLETION=1 ordinary_fixture_diff_gate ReflectInvoke AdmissionFiltersOnly --no-ildiet --reflection-trim-level none -r "$admission_library" --link-xml samples/dotnet/ReflectInvoke/keep-admission-bindings.xml
if reflection_full_profile; then
    DN2CPP_OUT_SUFFIX=-ildiet DN2CPP_STRICT_COMPLETION=1 ordinary_fixture_diff_gate ReflectInvoke AdmissionFiltersOnly --reflection-trim-level none -r "$admission_library" --link-xml samples/dotnet/ReflectInvoke/keep-admission-bindings.xml
fi
unset -f gate_extra_asserts

# Recognized reflection runs with no preserve: an unrecognized site or an
# unselected sibling body would mean the summary admits other than what runs.
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|recognized-prefix-argv:before-nested-names,before-delegate-attributes,before-sequence-defaults,before-isinst-null,before-written-reflected-arrays,before-repeated-array-copies"
recognized_definitions() {
    local header="// ${3:-RecognizedReflection}.$2"
    cat "$1"/generated*.cpp "$1"/generated.h | grep -A1 -xF -- "$header" \
        | grep -vxF -e "$header" -e -- || true
}
recognized_body_count() {
    grep -c . <<< "$(recognized_definitions "$1" "$2" "${3:-}")" || true
}
sequence_defaults_body_asserts() {
    local out="$1" member definitions
    for member in First Last Single ElementAt Predicate; do
        [ "$(recognized_body_count "$out" "SequenceDefaultTarget::RecognizedReflection.ISequenceDefaults.$member")" = 1 ] \
            || { echo "FAIL: implicit sequence default must admit the private interface implementation $member" >&2; return 1; }
    done
    for member in SequenceDefaultTarget::Other SequenceReferenceDefault::Other; do
        [ "$(recognized_body_count "$out" "$member")" = 0 ] \
            || { echo "FAIL: implicit sequence default admitted an unselected body: $member" >&2; return 1; }
    done
    [ "$(recognized_body_count "$out" SequenceReferenceDefault::Run)" = 1 ] \
        || { echo "FAIL: the implicit reference default must remain null for the default binder" >&2; return 1; }
    for member in SequenceZeroOptions SequenceThrowingOptions SequenceExplicitOptions; do
        definitions=$(recognized_definitions "$out" "$member::.ctor")
        [ "$(recognized_body_count "$out" "$member::.ctor")" = 1 ] \
            || { echo "FAIL: sequence default precision changed the selected $member constructor" >&2; return 1; }
        case "$member" in
            SequenceZeroOptions) grep -qF 'Dn2CppString*' <<< "$definitions" ;;
            *) grep -qF 'Dn2CppObject*' <<< "$definitions" ;;
        esac || { echo "FAIL: sequence default admitted the wrong $member constructor" >&2; return 1; }
    done
    [ "$(recognized_body_count "$out" SequenceJoinedOptions::.ctor)" = 2 ] \
        || { echo "FAIL: OrDefault must retain both source flags and their implicit zero alternative" >&2; return 1; }
}
nullable_type_test_body_asserts() {
    local out="$1" member definitions
    for member in AsFailedOptions AsSuccessfulOptions; do
        definitions=$(recognized_definitions "$out" "$member::.ctor")
        [ "$(recognized_body_count "$out" "$member::.ctor")" = 2 ] \
            && grep -qF 'Dn2CppObject*' <<< "$definitions" \
            && ! grep -qF 'Dn2CppString*' <<< "$definitions" \
            || { echo "FAIL: nullable type test must retain both public $member constructors and no private constructor" >&2; return 1; }
    done
    definitions=$(recognized_definitions "$out" CastclassOptions::.ctor)
    [ "$(recognized_body_count "$out" CastclassOptions::.ctor)" = 1 ] \
        && grep -qF 'Dn2CppObject*' <<< "$definitions" \
        && ! grep -qF 'Dn2CppString*' <<< "$definitions" \
        || { echo 'FAIL: castclass must retain only the public one-argument constructor' >&2; return 1; }
}
written_reflected_arrays_body_asserts() {
    local out="$1" member closed_suffix shape_pat ctor_pat
    for member in WrittenDirectPair WrittenCopyPair WrittenChainTriple WrittenSymbolicTarget; do
        if [ "$member" = WrittenChainTriple ]; then
            closed_suffix='Int32_Int64_Double'
        else
            closed_suffix='Int32_Int64'
        fi
        if [[ "$out" == *-unshared* ]]; then
            shape_pat="^// RecognizedReflection\\.${member}_${closed_suffix}::Shape$"
            ctor_pat="^// RecognizedReflection\\.${member}_${closed_suffix}::\\.ctor$"
        else
            shape_pat="^// RecognizedReflection\\.${member}_\\\$CnAny0_[^:]*::Shape$"
            ctor_pat="^// RecognizedReflection\\.${member}_\\\$CnAny0_[^:]*::\\.ctor$"
        fi
        [ "$(grep -hE "^// RecognizedReflection\\.${member}(_[^:]*)?::Shape$" \
                "$out"/generated*.cpp "$out/generated.h" | wc -l | tr -d ' ')" = 1 ] \
            && grep -qE "$shape_pat" "$out"/generated*.cpp "$out/generated.h" \
            || { echo "FAIL: written reflected array admitted unexpected Shape body for $member" >&2; return 1; }
        [ "$(grep -hE "^// RecognizedReflection\\.${member}(_[^:]*)?::\\.ctor$" \
                "$out"/generated*.cpp "$out/generated.h" | wc -l | tr -d ' ')" = 1 ] \
            && grep -qE "$ctor_pat" "$out"/generated*.cpp "$out/generated.h" \
            || { echo "FAIL: written reflected array admitted unexpected constructor body for $member" >&2; return 1; }
        if grep -qE "^// RecognizedReflection\\.${member}(_[^:]*)?::Other$" \
                "$out"/generated*.cpp "$out/generated.h"; then
            echo "FAIL: written reflected array admitted unselected $member.Other" >&2
            return 1
        fi
    done
    if grep -qE '^// RecognizedReflection\.(WrittenDirectPair|WrittenCopyPair|WrittenSymbolicTarget)_Int32_String::|^// RecognizedReflection\.WrittenChainTriple_(Boolean|Int32_String|Int32_Int64_Int16)[^:]*::' \
            "$out"/generated*.cpp "$out/generated.h"; then
        echo 'FAIL: written reflected array admitted an overwritten instantiation body' >&2
        return 1
    fi
    if grep -qwF ti_RecognizedReflection_WrittenSymbolicTarget_Int32_String "$out/generated.h"; then
        echo 'FAIL: symbolic written array materialized an overwritten target type identity' >&2
        return 1
    fi
}
recognized_table_asserts() {
    local out="$1" native member row axis native_file
    gate_capture_ok "$out/recognized-reflection.native" reflection_native_full "$out" RecognizedReflectionOnly || return $?
    native_file="$out/recognized-reflection.native.stdout"
    gate_output view "$native_file" "$native_file.records" --policy crlf
    native="$native_file.records"

    reflection_assert_lines "$native_file" 1 \
        '== suspended variables ==' 'async variable: awaited' 'iterator variable: then yielded' \
        'async lambda variable: lambda:argument' 'exchanged variables: first/second' \
        'captured array: written' 'narrowed variable: object' 'suspended variables end' || return 1
    gate_capture_ok "$out/suspended-before.native" run_bounded "$out/RecognizedReflectionOnly$EXE_EXT" before-suspended-variables || return 1
    gate_capture_ok "$out/suspended-before.dotnet" reflection_oracle "$_CG_APP" before-suspended-variables || return 1
    for axis in native dotnet; do
        gate_output select "$out/gate.$axis.stdout" "$out/suspended-prefix.$axis.stdout" --before '== suspended variables ==' --policy crlf || return 1
        gate_output compare "$out/suspended-prefix.$axis.stdout" "$out/suspended-before.$axis.stdout" || return 1
    done
    reflection_assert_lines "$native_file" 1 \
        '== named activation ==' 'named caller default: NamedDefaultOnly' \
        'named caller attributes: NamedDefaultOnly' 'named caller arguments: NamedArgumentOnly' \
        'named explicit: NamedDefaultOnly' 'named type miss: TypeLoadException' \
        'named assembly miss: FileNotFoundException' 'named library caller: ReflectReturnLib' 'named activation end'
    gate_capture_ok "$out/named-before.native" run_bounded "$out/RecognizedReflectionOnly$EXE_EXT" before-named-activation
    gate_capture_ok "$out/named-before.dotnet" reflection_oracle "$_CG_APP" before-named-activation
    for axis in native dotnet; do
        gate_output select "$out/gate.$axis.stdout" "$out/named-prefix.$axis.stdout" --before '== named activation ==' --policy crlf
        gate_output compare "$out/named-prefix.$axis.stdout" "$out/named-before.$axis.stdout" --policy crlf
    done
    reflection_assert_lines "$native_file" 1 \
        '== recognized array shapes ==' 'recognized array shapes end' \
        'known array SZ: True/True/True/True' 'known array rank: True/True/True/True/True/True' \
        'known array invalid chain: TypeLoadException' 'known array void chain: TypeLoadException'
    if grep -Eq '^extern const Dn2CppTypeInfo ti_(md_Int32Md33|arr_Int32Md33|arr_(System_)?Void(Arr)*);$' "$out/generated.h"; then
        echo 'FAIL: an invalid ranked array escaped into a retained shape' >&2; return 1
    fi
    gate_capture_ok "$out/array-shapes-before.native" run_bounded "$out/RecognizedReflectionOnly$EXE_EXT" before-array-shapes
    gate_capture_ok "$out/array-shapes-before.dotnet" reflection_oracle "$_CG_APP" before-array-shapes
    for axis in native dotnet; do
        gate_output select "$out/gate.$axis.stdout" "$out/array-shapes-prefix.$axis.stdout" --before '== recognized array shapes ==' --policy crlf
        gate_output compare "$out/array-shapes-prefix.$axis.stdout" "$out/array-shapes-before.$axis.stdout" || return 1
    done
    if grep -Eq '^// RecognizedReflection.Program[+/]ShapeOnly::' "$out"/generated*.cpp; then
        echo 'FAIL: retaining an array shape admitted an element body' >&2; return 1
    fi

    reflection_assert_lines "$native_file" 1 \
        '== recognized reflection table ==' 'recognized reflection table end' \
        'lookup method by types: echo:typed' 'lookup field: 11/revealed/shared' 'lookup property: renamed/12/lookups' \
        'lookup constructor by flags: built:default' 'lookup event: raised 2' \
        'enumerate methods: steps 321' 'enumerate runtime methods: runs 54000' 'enumerate constructors: 5,9' \
        'bind named static: hushed' 'construct nonpublic: secluded' 'construct named type: named' \
        'instantiate type: box:Int32=42' 'instantiate type array: pair:Int64,String' \
        'instantiate method: [String:wrapped]' 'attribute instances: lookups#3' 'attribute member: kind#1' \
        'type array lookup: mix:3x' 'binding flags arithmetic: whisper:arithmetic/hidden' 'joined names: left' \
        'method type argument: spec class/spec value' 'closure capture: captured' 'nested closure: nested' \
        'filter assignment: chosen' 'filter declined: sibling' 'converted index: low' \
        'copied array write: written/original' 'written generic arguments: pair:Int32,Int64' \
        'binding flags join: inherited' 'inherited indexer: base:k,derived:3' 'interface closure: root' \
        'interface names: root/generic/root/root' 'default members: 1 picked' 'delegate arity join: one:x' \
        'run class constructor: ran' 'bound initializer: bound/initialized' 'captured array write: left,wide' \
        'attribute parameter: parameter' 'attribute generic class: generic class' 'attribute definition: definition' \
        'attribute known owners: scanned generic/scanned parameter' 'known generic arguments: load:LaterArgument' \
        'named generic: named:Int32' 'template fallback: List`1/True' 'listed definition: ListedBox`1:True' \
        'template projections: argument run/base run/described:ProjectedOther' \
        'library template: library template:ProjectedArgument' 'library listing: 1/1' \
        'constant field: 7/not initialized' 'attribute known assembly: assembly note' \
        'unknown flags inherited: created' \
        'construct default lookup flags: default lookup' \
        'typed lookup binder choice: derived:s/base not initialized' 'sequence default: first/last/single' \
        'specialization base: specialized base' \
        'attribute defined before construction: True/RecognizedReflection.LateLabelAttribute/0' \
        'member name prefix: alpha,beta/cased/1:starred' \
        'inherited private accessor: Id:False:0' 'listed generic definition: Make:True' 'typed indexer: int:3' \
        'create instance ignoring case: cased' \
        'forwarded qualifier: List`1:0' 'uninitialized object: derived' 'construct widened argument: long:16' \
        'wrapped index: wrapped' 'boxed nullable: nullable/argument' 'primitive owner: True/True' \
        'hidden base method: derived/probe not initialized' 'written accessors: replaced' \
        'default flag element: default element' \
        '== nested generic constant names ==' 'nested chained control: chained' \
        'nested constant: nested' 'nested deep: deep' 'nested qualified: qualified' \
        'nested constrained: constrained' 'nested generic constant names end' \
        '== named delegate method attributes ==' \
        'delegate object attributes: object/object note' \
        'delegate inherited attributes: inherited/inherited note' \
        'delegate template attributes: template:Int32/template note' \
        'named delegate method attributes end' \
        '== implicit sequence defaults ==' 'implicit first: first' 'implicit last: last' \
        'implicit single: single' 'implicit element: element' 'implicit predicate: predicate' \
        'implicit zero: zero' 'implicit joined: source' 'implicit reference: reference' \
        'throwing sequence: throwing/throwing/throwing/throwing' 'explicit sequence: explicit/explicit/explicit' \
        'implicit sequence defaults end' \
        '== nullable type tests ==' 'failed as arguments: default' \
        'successful as arguments: argument' 'castclass arguments: argument' 'nullable type tests end' \
        '== written reflected arrays ==' 'written reflected direct: direct:Int32,Int64' \
        'written reflected copied: copied:Int32,Int64' 'written reflected chained: chained:Int32,Int64,Double' \
        'written reflected symbolic: symbolic:Int32,Int64' 'written reflected arrays end' \
        '== repeated array copies ==' 'written copied loop: original' 'repeated array copies end' \
        || return 1
    if grep -q 'Exception: ' "$native"; then
        echo "FAIL: a recognized reflection case threw" >&2
        return 1
    fi
    if [ -f "$out/reflection-unrecognized.tsv" ] \
            && awk -F '\t' '$2 == "RecognizedReflectionOnly" { found = 1 } END { exit !found }' \
                "$out/reflection-unrecognized.tsv"; then
        echo "FAIL: a recognized reflection site was reported unrecognized:" >&2
        awk -F '\t' '$2 == "RecognizedReflectionOnly"' "$out/reflection-unrecognized.tsv" >&2
        return 1
    fi
    gate_capture_ok "$out/nested-names-before.native" run_bounded "$out/RecognizedReflectionOnly$EXE_EXT" before-nested-names
    gate_capture_ok "$out/nested-names-before.dotnet" reflection_oracle "$_CG_APP" before-nested-names
    for axis in native dotnet; do
        gate_output select "$out/gate.$axis.stdout" "$out/nested-names-prefix.$axis.stdout" --before '== nested generic constant names ==' --policy crlf
        gate_output compare "$out/nested-names-prefix.$axis.stdout" "$out/nested-names-before.$axis.stdout" || return 1
    done
    gate_capture_ok "$out/delegate-attributes-before.native" run_bounded "$out/RecognizedReflectionOnly$EXE_EXT" before-delegate-attributes
    gate_capture_ok "$out/delegate-attributes-before.dotnet" reflection_oracle "$_CG_APP" before-delegate-attributes
    for axis in native dotnet; do
        gate_output select "$out/gate.$axis.stdout" "$out/delegate-attributes-prefix.$axis.stdout" --before '== named delegate method attributes ==' --policy crlf
        gate_output compare "$out/delegate-attributes-prefix.$axis.stdout" "$out/delegate-attributes-before.$axis.stdout" || return 1
    done
    gate_capture_ok "$out/sequence-defaults-before.native" run_bounded "$out/RecognizedReflectionOnly$EXE_EXT" before-sequence-defaults
    gate_capture_ok "$out/sequence-defaults-before.dotnet" reflection_oracle "$_CG_APP" before-sequence-defaults
    for axis in native dotnet; do
        gate_output select "$out/gate.$axis.stdout" "$out/sequence-defaults-prefix.$axis.stdout" --before '== implicit sequence defaults ==' --policy crlf
        gate_output compare "$out/sequence-defaults-prefix.$axis.stdout" "$out/sequence-defaults-before.$axis.stdout" || return 1
    done
    sequence_defaults_body_asserts "$out" || return $?
    gate_capture_ok "$out/isinst-null-before.native" run_bounded "$out/RecognizedReflectionOnly$EXE_EXT" before-isinst-null
    gate_capture_ok "$out/isinst-null-before.dotnet" reflection_oracle "$_CG_APP" before-isinst-null
    for axis in native dotnet; do
        gate_output select "$out/gate.$axis.stdout" "$out/isinst-null-prefix.$axis.stdout" --before '== nullable type tests ==' --policy crlf
        gate_output compare "$out/isinst-null-prefix.$axis.stdout" "$out/isinst-null-before.$axis.stdout" || return 1
    done
    nullable_type_test_body_asserts "$out" || return $?
    gate_capture_ok "$out/written-reflected-arrays-before.native" run_bounded "$out/RecognizedReflectionOnly$EXE_EXT" before-written-reflected-arrays
    gate_capture_ok "$out/written-reflected-arrays-before.dotnet" reflection_oracle "$_CG_APP" before-written-reflected-arrays
    for axis in native dotnet; do
        gate_output select "$out/gate.$axis.stdout" "$out/written-reflected-arrays-prefix.$axis.stdout" --before '== written reflected arrays ==' --policy crlf
        gate_output compare "$out/written-reflected-arrays-prefix.$axis.stdout" "$out/written-reflected-arrays-before.$axis.stdout" || return 1
    done
    written_reflected_arrays_body_asserts "$out" || return $?
    gate_capture_ok "$out/repeated-array-copies-before.native" run_bounded "$out/RecognizedReflectionOnly$EXE_EXT" before-repeated-array-copies
    gate_capture_ok "$out/repeated-array-copies-before.dotnet" reflection_oracle "$_CG_APP" before-repeated-array-copies
    for axis in native dotnet; do
        gate_output select "$out/gate.$axis.stdout" "$out/repeated-array-copies-prefix.$axis.stdout" --before '== repeated array copies ==' --policy crlf
        gate_output compare "$out/repeated-array-copies-prefix.$axis.stdout" "$out/repeated-array-copies-before.$axis.stdout" || return 1
    done
    for member in ObjectBindingNoteAttribute::.ctor InheritedBindingNoteAttribute::.ctor TemplateBindingNoteAttribute::.ctor; do
        [ "$(recognized_body_count "$out" "$member")" = 1 ] \
            || { echo "FAIL: named Delegate.Method must admit exactly $member" >&2; return 1; }
    done
    for member in ExcludedBindingNoteAttribute::.ctor NamedAttributeProbe::Touch NamedAttributeProbe::.cctor; do
        [ "$(recognized_body_count "$out" "$member")" = 0 ] \
            || { echo "FAIL: named Delegate.Method admitted unselected dependency $member" >&2; return 1; }
    done
    [ "$(recognized_body_count "$out" NamedAttributeObject::Pick)" = 1 ] \
        && [ "$(recognized_body_count "$out" NamedAttributeObject::Other)" = 0 ] \
        || { echo 'FAIL: object binding must retain only the selected NamedAttributeObject.Pick overload' >&2; return 1; }
    for member in NamedAttributeBase NamedAttributeTemplateBase; do
        [ "$(grep -hwE "^// RecognizedReflection\\.${member}(_[^:]*)?::Pick$" \
                "$out"/generated*.cpp "$out/generated.h" | wc -l | tr -d ' ')" = 2 ] \
            || { echo "FAIL: AllMethods must retain both $member.Pick overloads" >&2; return 1; }
        grep -qwE "^// RecognizedReflection\\.${member}(_[^:]*)?::Other$" "$out"/generated*.cpp "$out/generated.h" \
            || { echo "FAIL: AllMethods lost $member.Other" >&2; return 1; }
    done
    for member in NestedNameOuter DeepNameOuter QualifiedNameOuter ConstrainedNameOuter ChainedNameOuter; do
        [ "$(grep -hE "^// RecognizedReflection\\.${member}(_[^:]*)?::Run$" \
                "$out"/generated*.cpp "$out/generated.h" | wc -l | tr -d ' ')" = 1 ] \
            || { echo "FAIL: the nested generic name must admit exactly $member.Run" >&2; return 1; }
    done
    if grep -qE '^// RecognizedReflection\.(NestedName(Inner|Outer)|DeepName(Leaf|Middle|Outer)|QualifiedName(Inner|Outer)|ConstrainedName(Inner|Outer)|ChainedName(Inner|Outer))(_[^:]*)?::(Unselected|Rejected|\.ctor|\.cctor)$' \
            "$out"/generated*.cpp "$out/generated.h"; then
        echo 'FAIL: a nested generic name admitted an unselected body' >&2
        return 1
    fi
    for member in NestedNameInner_Int32 DeepNameLeaf_Int32 QualifiedNameInner_Int32 ConstrainedNameInner_Int32; do
        grep -qwF "ti_RecognizedReflection_$member" "$out/generated.h" \
            || { echo "FAIL: the nested generic argument lacks its exact identity: $member" >&2; return 1; }
    done
    grep -qE '^extern const Dn2CppTypeInfo ti_RecognizedReflection_DeepNameMiddle_Ginst[0-9]+_NRecognizedReflectionOnly[0-9]+_XRecognizedReflection_002EDeepNameLeaf_00601_1_6_NInt32End;$' \
        "$out/generated.h" \
        || { echo 'FAIL: the deep generic argument lacks its exact nested Int32 identity' >&2; return 1; }
    if grep -qwF ti_RecognizedReflection_ConstrainedNameInner_String "$out/generated.h"; then
        echo 'FAIL: a nested generic name minted a constraint-rejected argument' >&2
        return 1
    fi
    for member in Lookups::Echo Mixer::Mix Joins::Left Joins::Right; do
        [ "$(recognized_body_count "$out" "$member")" = 1 ] \
            || { echo "FAIL: $member must compile exactly the selected body" >&2; return 1; }
    done
    grep -qF 'Dn2CppString* a1)' <<< "$(recognized_definitions "$out" Lookups::Echo)" \
        || { echo "FAIL: the typed lookup compiled Echo(Int32) instead of Echo(String)" >&2; return 1; }
    grep -qF '(int32_t a0, Dn2CppString* a1)' <<< "$(recognized_definitions "$out" Mixer::Mix)" \
        || { echo "FAIL: the Type[] lookup compiled the other Mix overload" >&2; return 1; }
    for member in Lookups::.ctor Built::.ctor; do
        [ "$(recognized_body_count "$out" "$member")" = 2 ] \
            || { echo "FAIL: $member must compile exactly its default and String constructors" >&2; return 1; }
        if grep -qw int32_t <<< "$(recognized_definitions "$out" "$member")"; then
            echo "FAIL: no site selects an Int32 overload of $member, yet its body was compiled" >&2
            return 1
        fi
    done
    [ "$(recognized_body_count "$out" Joins::Unpicked)" = 0 ] \
        || { echo "FAIL: the joined names admitted Joins.Unpicked" >&2; return 1; }
    [ "$(recognized_body_count "$out" Defaulted::Pick)" = 1 ] && [ "$(recognized_body_count "$out" Defaulted::Other)" = 0 ] \
        || { echo "FAIL: GetDefaultMembers must admit exactly the DefaultMember-named method" >&2; return 1; }
    [ "$(recognized_body_count "$out" Arities::Pick)" = 2 ] \
        || { echo "FAIL: a name binding must admit the Pick overload of each delegate arity" >&2; return 1; }
    # The typed lookup admits the overload the default binder returns; the inherited
    # one it passes over compiles no body and reaches no type initializer.
    [ "$(recognized_body_count "$out" BinderDerived::Pick ReflectReturnLib)" = 1 ] \
        && [ "$(recognized_body_count "$out" BinderBase::Pick ReflectReturnLib)" = 0 ] \
        && [ "$(recognized_body_count "$out" BinderBase::.cctor ReflectReturnLib)" = 0 ] \
        || { echo "FAIL: the typed lookup admitted an overload the default binder does not return" >&2; return 1; }
    # A name-only lookup admits only the nearer of two identically signed statics; the
    # hidden one compiles no body and reaches no initializer.
    [ "$(recognized_body_count "$out" HidingDerived::Make)" = 1 ] \
        && [ "$(recognized_body_count "$out" HidingBase::Make)" = 0 ] \
        && [ "$(recognized_body_count "$out" HiddenProbe::.cctor)" = 0 ] \
        || { echo "FAIL: the name-only lookup admitted the static its nearer one hides" >&2; return 1; }
    [ "$(recognized_body_count "$out" Constants::.cctor)" = 0 ] \
        || { echo "FAIL: reading a constant field compiled its type initializer" >&2; return 1; }
    for member in Prefixed::RunAlpha Prefixed::RunBeta Prefixed::Cased Starred::Only; do
        [ "$(recognized_body_count "$out" "$member")" = 1 ] \
            || { echo "FAIL: the GetMember name prefix did not admit $member" >&2; return 1; }
    done
    [ "$(recognized_body_count "$out" Prefixed::Other)" = 0 ] \
        || { echo "FAIL: the GetMember name prefix admitted Prefixed.Other" >&2; return 1; }
    # An inherited property associates no private accessor; an indexer lookup by index
    # type runs only that indexer's getter.
    [ "$(recognized_body_count "$out" EntityBase::set_Id ReflectReturnLib)" = 0 ] \
        || { echo "FAIL: the derived type's property lookup admitted the base's private setter" >&2; return 1; }
    [ "$(recognized_body_count "$out" TwoIndexes::get_Item)" = 1 ] \
        && grep -qw int32_t <<< "$(recognized_definitions "$out" TwoIndexes::get_Item)" \
        || { echo "FAIL: the Int32 indexer lookup admitted another indexer's getter" >&2; return 1; }
    gate_python gates/fixtures/check-recognized-sibling-rows.py "$out"
}
gate_extra_asserts() {
    recognized_table_asserts "$1"
}
recognized_out=artifacts/recognizedreflectiononly
build_gate_proj samples/dotnet/ReflectReturnLib/ReflectReturnLib.csproj
recognized_library="$PWD/samples/dotnet/ReflectReturnLib/bin/$CONFIG/$TFM/ReflectReturnLib.dll"
DN2CPP_STRICT_COMPLETION=1 ordinary_fixture_diff_gate ReflectInvoke RecognizedReflectionOnly --reflection-trim-level none --no-ildiet System.Linq \
    -r "$recognized_library"
gate_extra_asserts() {
    local out="$1"
    recognized_table_asserts "$out" || return $?
    if [ -f "$recognized_out/reflection-unrecognized.tsv" ] || [ -f "$out/reflection-unrecognized.tsv" ]; then
        cmp "$recognized_out/reflection-unrecognized.tsv" "$out/reflection-unrecognized.tsv" \
            || { echo "FAIL: ILDiet changed the unrecognized-site report" >&2; return 1; }
    fi
}
if reflection_full_profile; then
    DN2CPP_OUT_SUFFIX=-ildiet DN2CPP_STRICT_COMPLETION=1 \
        ordinary_fixture_diff_gate ReflectInvoke RecognizedReflectionOnly --reflection-trim-level none System.Linq -r "$recognized_library"
    DN2CPP_OUT_SUFFIX=-unshared DN2CPP_STRICT_COMPLETION=1 \
        ordinary_fixture_diff_gate ReflectInvoke RecognizedReflectionOnly --reflection-trim-level none --no-ildiet --no-shared-generics \
        System.Linq -r "$recognized_library"
    DN2CPP_OUT_SUFFIX=-unshared-ildiet DN2CPP_STRICT_COMPLETION=1 \
        ordinary_fixture_diff_gate ReflectInvoke RecognizedReflectionOnly --reflection-trim-level none --no-shared-generics \
        System.Linq -r "$recognized_library"
fi
unset -f gate_extra_asserts recognized_table_asserts written_reflected_arrays_body_asserts

gate_extra_asserts() {
    local out="$1" native line axis result boundary native_file boundary_file
    gate_capture_ok "$out/name-bind.native" reflection_native_full "$out" ReflectNameBindOnly || return $?
    native_file="$out/name-bind.native.stdout"
    gate_output view "$native_file" "$native_file.records" --policy crlf
    native="$native_file.records"

    reflection_assert_lines "$native_file" any \
        '== delegate names as the only reflection entry ==' \
        'instance names: 42/42/42' 'static names: 42/42/42' 'delegate names only end' \
        '== intrinsic identity overload selection ==' 'intrinsic argument => 181/181' \
        'intrinsic leaf => 191/191/191/191' 'intrinsic identity overload selection end'
    for axis in dotnet native; do
        if [ "$axis" = dotnet ]; then
            gate_capture_ok "$out/initializer-name-before.$axis" reflection_oracle "$_CG_APP" before-delegate-initializer-names
            gate_capture_ok "$out/initializer-name-full.$axis" reflection_oracle "$_CG_APP"
        else
            gate_capture_ok "$out/initializer-name-before.$axis" run_bounded "$out/ReflectNameBindOnly$EXE_EXT" before-delegate-initializer-names
            gate_capture_ok "$out/initializer-name-full.$axis" reflection_native_full "$out" ReflectNameBindOnly
        fi
        gate_output select "$out/initializer-name-full.$axis.stdout" "$out/initializer-name-prefix.$axis.stdout" --before '== delegate cold initializer body names ==' --policy crlf
        gate_output compare "$out/initializer-name-prefix.$axis.stdout" "$out/initializer-name-before.$axis.stdout" \
            || { echo "FAIL: initializer name prefix changed: $axis" >&2; return 1; }
        reflection_assert_lines "$out/initializer-name-full.$axis.stdout" 1 \
            '== delegate cold initializer body names ==' 'delegate cold initializer body names end' \
            'cold initializer before => 0' 'cold initializer bind => 0/True/InvalidCastException' \
            'cold initializer soft call => 1' 'cold initializer hard call => 2/InvalidCastException' \
            'helper initializer bind => 0' 'helper initializer first => 2' \
            'helper initializer second => 3/InvalidCastException' \
            'inherited initializer bind => 0' 'inherited initializer calls => 2/InvalidCastException' \
            'generic initializer bind => 0' 'generic initializer calls => 2/String/InvalidCastException' \
            'initializer mismatch => True/True' 'initializer absent => True' \
            'initializer absent hard => ArgumentException'
    done

    for axis in dotnet native; do
        if [ "$axis" = dotnet ]; then
            gate_capture_ok "$out/app-library-initializer-before.$axis" reflection_oracle "$_CG_APP" before-app-library-initializer-names
            gate_capture_ok "$out/app-library-initializer-full.$axis" reflection_oracle "$_CG_APP"
        else
            gate_capture_ok "$out/app-library-initializer-before.$axis" run_bounded "$out/ReflectNameBindOnly$EXE_EXT" before-app-library-initializer-names
            gate_capture_ok "$out/app-library-initializer-full.$axis" reflection_native_full "$out" ReflectNameBindOnly
        fi
        gate_output select "$out/app-library-initializer-full.$axis.stdout" "$out/app-library-initializer-prefix.$axis.stdout" --before '== application library initializer names ==' --policy crlf
        gate_output compare "$out/app-library-initializer-prefix.$axis.stdout" "$out/app-library-initializer-before.$axis.stdout" \
            || { echo "FAIL: application library initializer prefix changed: $axis" >&2; return 1; }
        reflection_assert_lines "$out/app-library-initializer-full.$axis.stdout" 1 \
            '== application library initializer names ==' 'application library initializer names end' \
            'app library initializer before => 0' \
            'app library initializer bind => 0/True/True/InvalidCastException' \
            'app library initializer soft call => 1' \
            'app library initializer hard call => 2/InvalidCastException'
    done

    for axis in dotnet native; do
        if [ "$axis" = dotnet ]; then
            gate_capture_ok "$out/intrinsic-array-element-before.$axis" reflection_oracle "$_CG_APP" before-intrinsic-array-elements
            gate_capture_ok "$out/intrinsic-array-element-full.$axis" reflection_oracle "$_CG_APP"
        else
            gate_capture_ok "$out/intrinsic-array-element-before.$axis" run_bounded "$out/ReflectNameBindOnly$EXE_EXT" before-intrinsic-array-elements
            gate_capture_ok "$out/intrinsic-array-element-full.$axis" reflection_native_full "$out" ReflectNameBindOnly
        fi
        gate_output select "$out/intrinsic-array-element-full.$axis.stdout" "$out/intrinsic-array-element-prefix.$axis.stdout" --before '== intrinsic pointer array element identity ==' --policy crlf
        gate_output compare "$out/intrinsic-array-element-prefix.$axis.stdout" "$out/intrinsic-array-element-before.$axis.stdout" \
            || { echo "FAIL: array element prefix changed: $axis" >&2; return 1; }
        reflection_assert_lines "$out/intrinsic-array-element-full.$axis.stdout" 1 \
            '== intrinsic pointer array element identity ==' 'intrinsic pointer array element identity end' \
            'pointer Token array => 1/True' \
            'call pointer array element soft => True/4660/4660/14/0/True' \
            'call pointer array element hard => True/4660/4660/14/0/True'
    done

    local section before before_file
    for section in 'array leaf' 'constant leaf'; do
        if [ "$section" = 'array leaf' ]; then
            before=before-intrinsic-array-leaves
        else
            before=before-intrinsic-constant-leaves
        fi
        for axis in dotnet native; do
            if [ "$axis" = dotnet ]; then
                gate_capture_ok "$out/intrinsic-$section-before.$axis" reflection_oracle "$_CG_APP" "$before"
                gate_capture_ok "$out/intrinsic-$section-full.$axis" reflection_oracle "$_CG_APP"
            else
                gate_capture_ok "$out/intrinsic-$section-before.$axis" run_bounded "$out/ReflectNameBindOnly$EXE_EXT" "$before"
                gate_capture_ok "$out/intrinsic-$section-full.$axis" reflection_native_full "$out" ReflectNameBindOnly
            fi
            gate_output select "$out/intrinsic-$section-full.$axis.stdout" "$out/intrinsic-$section-prefix.$axis.stdout" --before "== intrinsic pointer $section identity ==" --policy crlf
            gate_output compare "$out/intrinsic-$section-prefix.$axis.stdout" "$out/intrinsic-$section-before.$axis.stdout" \
                || { echo "FAIL: pointer leaf prefix changed: $axis/$section" >&2; return 1; }
            reflection_assert_lines "$out/intrinsic-$section-full.$axis.stdout" 1 \
                "== intrinsic pointer $section identity ==" "intrinsic pointer $section identity end" \
                "call pointer $section soft => True/4660/4660/14/0/True" \
                "call pointer $section hard => True/4660/4660/14/0/True"
        done
    done

    for axis in dotnet native; do
        if [ "$axis" = dotnet ]; then
            gate_capture_ok "$out/intrinsic-closed-generic-before.$axis" reflection_oracle "$_CG_APP" before-intrinsic-closed-generic-arguments
            gate_capture_ok "$out/intrinsic-closed-generic-full.$axis" reflection_oracle "$_CG_APP"
        else
            gate_capture_ok "$out/intrinsic-closed-generic-before.$axis" run_bounded "$out/ReflectNameBindOnly$EXE_EXT" before-intrinsic-closed-generic-arguments
            gate_capture_ok "$out/intrinsic-closed-generic-full.$axis" reflection_native_full "$out" ReflectNameBindOnly
        fi
        gate_output select "$out/intrinsic-closed-generic-full.$axis.stdout" "$out/intrinsic-closed-generic-prefix.$axis.stdout" --before '== intrinsic closed generic pointer argument ==' --policy crlf
        gate_output compare "$out/intrinsic-closed-generic-prefix.$axis.stdout" "$out/intrinsic-closed-generic-before.$axis.stdout" \
            || { echo "FAIL: closed generic pointer prefix changed: $axis" >&2; return 1; }
        reflection_assert_lines "$out/intrinsic-closed-generic-full.$axis.stdout" 1 \
            '== intrinsic closed generic pointer argument ==' 'intrinsic closed generic pointer argument end' \
            'call pointer closed generic soft => True/4660/4660/14/0/True' \
            'call pointer closed generic hard => True/4660/4660/14/0/True'
    done

    for axis in dotnet native; do
        if [ "$axis" = dotnet ]; then
            gate_capture_ok "$out/intrinsic-before.$axis" reflection_oracle "$_CG_APP" before-intrinsic-overloads
            gate_capture_ok "$out/intrinsic-full.$axis" reflection_oracle "$_CG_APP"
            gate_capture_ok "$out/intrinsic-boundary.$axis" reflection_oracle "$_CG_APP" intrinsic-boundary
        else
            gate_capture_ok "$out/intrinsic-before.$axis" run_bounded "$out/ReflectNameBindOnly$EXE_EXT" before-intrinsic-overloads
            gate_capture_ok "$out/intrinsic-full.$axis" reflection_native_full "$out" ReflectNameBindOnly
            gate_capture_ok "$out/intrinsic-boundary.$axis" run_bounded "$out/ReflectNameBindOnly$EXE_EXT" intrinsic-boundary
        fi
        gate_output select "$out/intrinsic-full.$axis.stdout" "$out/intrinsic-prefix.$axis.stdout" --before '== intrinsic identity overload selection ==' --policy crlf \
            --compare-exact "$out/intrinsic-before.$axis.stdout"
        boundary_file="$out/intrinsic-boundary.$axis.stdout"
        gate_output view "$boundary_file" "$boundary_file.records" --policy crlf
        boundary="$boundary_file.records"
        reflection_assert_lines "$boundary_file" any \
            '== matching intrinsic overload boundary ==' 'matching intrinsic overload boundary end' \
            'intrinsic coincident soft => bound' 'intrinsic coincident hard => bound'
    done
    gate_output compare "$out/intrinsic-boundary.native.stdout" "$out/intrinsic-boundary.dotnet.stdout"
}
DN2CPP_STRICT_COMPLETION=1 ordinary_fixture_diff_gate ReflectInvoke ReflectNameBindOnly --no-ildiet -r "$pointer_field_library" \
    --link-xml samples/dotnet/ReflectInvoke/keep-name-bind-overloads.xml
if reflection_full_profile; then
    DN2CPP_OUT_SUFFIX=-ildiet DN2CPP_STRICT_COMPLETION=1 \
        ordinary_fixture_diff_gate ReflectInvoke ReflectNameBindOnly -r "$pointer_field_library" \
            --link-xml samples/dotnet/ReflectInvoke/keep-name-bind-overloads.xml
fi
unset -f gate_extra_asserts

# Stripped interface diagnostics retain exact implementation selectors with stripped metadata.
# The refusals need their CoreLib overrides stripped, so they run in an image
# that holds nothing else, over packed and native metadata.
# The refusal of a reflective call whose receiver's override (type, method, assembly)
# the image did not retain.
override_refusal() {
    printf 'PlatformNotSupportedException 0x80131539 %s::%s in %s: the receiver'"'"'s override was not retained; fix: [Preserve] on the target, or link.xml <assembly fullname="%s"><type fullname="%s"><method name="%s" /></type></assembly>' \
        "$1" "$2" "$3" "$3" "$1" "$2"
}

# A refusal must identify the dispatched MethodImpl, and its printed selector
# must admit that body without admitting same-named overloads or static decoys.
interface_remedy_replay() {
    local out="$1" native replay body binary="${interface_remedy_binary:-StrippedOverrideRefusals}" native_file
    shift
    gate_capture_ok "$out/interface-remedies.native" run_bounded "$out/$binary$EXE_EXT" interface-remedies
    native_file="$out/interface-remedies.native.stdout"
    gate_output view "$native_file" "$native_file.records" --policy crlf
    native="$native_file.records"
    reflection_assert_lines "$native_file" any '== stripped interface remedies ==' \
        "interface remedy alpha: $(override_refusal StrippedOverrideRefusals.InterfaceRemedyImplementation StrippedOverrideRefusals.IInterfaceRemedyAlpha.M StrippedOverrideRefusals)" \
        "interface remedy beta: $(override_refusal StrippedOverrideRefusals.InterfaceRemedyImplementation StrippedOverrideRefusals.IInterfaceRemedyBeta.M StrippedOverrideRefusals)" \
        'stripped interface remedies end'
    for body in M StrippedOverrideRefusals.IInterfaceRemedyAlpha.M StrippedOverrideRefusals.IInterfaceRemedyBeta.M; do
        if grep -qwxF "// StrippedOverrideRefusals.InterfaceRemedyImplementation::$body" "$out"/generated*.cpp "$out"/generated.h; then
            echo "FAIL: an opaque interface call admitted $body" >&2
            return 1
        fi
    done
    grep -qwxF '// StrippedOverrideRefusals.Program::InterfaceRemedy' "$out"/generated*.cpp "$out"/generated.h
    # Replay the actual diagnostic, including its exact XML escaping and metadata name.
    { printf '<linker>\n'; sed -n 's/^interface remedy .*; fix: .*link.xml //p' "$native"; printf '</linker>\n'; } \
        > "$out/interface-remedies.xml"
    replay="$out-remedy"
    DN2CPP_STRICT_COMPLETION=1 invoke_cli "$_CG_APP" -r "$_CG_CORELIB" "$@" \
        --link-xml "$out/interface-remedies.xml" -o "$replay"
    compile_console "$replay" "$binary"
    gate_capture_ok "$replay/interface-remedies.dotnet" reflection_oracle "$_CG_APP" interface-remedies
    gate_capture_ok "$replay/interface-remedies.native" run_bounded "$replay/$binary$EXE_EXT" interface-remedies
    gate_output compare "$replay/interface-remedies.native.stdout" "$replay/interface-remedies.dotnet.stdout"
    reflection_assert_lines "$replay/interface-remedies.native.stdout" any \
        '== stripped interface remedies ==' 'interface remedy alpha: 17' 'interface remedy beta: 29' \
        'stripped interface remedies end'
    for body in StrippedOverrideRefusals.IInterfaceRemedyAlpha.M StrippedOverrideRefusals.IInterfaceRemedyBeta.M; do
        grep -qwxF "// StrippedOverrideRefusals.InterfaceRemedyImplementation::$body" "$replay"/generated*.cpp "$replay"/generated.h
    done
    if grep -qwxF '// StrippedOverrideRefusals.InterfaceRemedyImplementation::M' "$replay"/generated*.cpp "$replay"/generated.h; then
        echo 'FAIL: an exact interface remedy admitted an unrelated method' >&2
        return 1
    fi
}

interface_remedy_image() {
    local out="$1"
    shift
    DN2CPP_STRICT_COMPLETION=1 invoke_cli "$_CG_APP" -r "$_CG_CORELIB" "$@" -o "$out"
    compile_console "$out" StrippedOverrideRefusals
    interface_remedy_replay "$out" "$@"
    class_remedy_replay "$out" "$@"
}

# A referenced receiver keeps dispatch while its reflection rows are absent.
# This entry has no delegate binding or Delegate.Method read to request the map.
interface_remedy_metadata_only() {
    local fixture=artifacts/stripped-interface-remedy-wrapper
    local out=artifacts/stripped-interface-remedies-metadata
    mkdir -p "$fixture"
    cat > "$fixture/InterfaceRemedyMetadataOnly.csproj" <<PROJECT
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>$TFM</TargetFramework>
    <ImplicitUsings>disable</ImplicitUsings>
    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="Program.cs" />
    <ProjectReference Include="../../samples/dotnet/ReflectInvoke/StrippedOverrideRefusals.csproj" />
  </ItemGroup>
</Project>
PROJECT
    cat > "$fixture/Program.cs" <<'PROGRAM'
using System.Globalization;

static class Program
{
    static void Main()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
        StrippedOverrideRefusals.Program.RunInterfaceRemedies();
    }
}
PROGRAM
    reflection_build_once "$fixture/InterfaceRemedyMetadataOnly.csproj" "$fixture/app"
    local _CG_APP="$fixture/app/InterfaceRemedyMetadataOnly.dll"
    local interface_remedy_binary=InterfaceRemedyMetadataOnly
    local flags=(--no-ildiet --reflection-trim-level conservative -r "$fixture/app/StrippedOverrideRefusals.dll")
    DN2CPP_STRICT_COMPLETION=1 invoke_cli "$_CG_APP" -r "$_CG_CORELIB" "${flags[@]}" -o "$out"
    grep -Eq '^const Dn2CppTypeInfo ti_StrippedOverrideRefusals_InterfaceRemedyImplementation = .*DN2CPP_TF_METADATA_STRIPPED' "$out"/generated*.cpp \
        || { echo 'FAIL: the interface implementation still has reflection metadata' >&2; return 1; }
    if grep -qw 'delegate_method_catalog' "$out"/generated*.cpp "$out/generated.h"; then
        echo 'FAIL: the isolated interface invocation requested delegate metadata' >&2
        return 1
    fi
    grep -qw 'itfmethods_StrippedOverrideRefusals_InterfaceRemedyImplementation_StrippedOverrideRefusals_IInterfaceRemedyAlpha' "$out"/generated*.cpp
    compile_console "$out" "$interface_remedy_binary"
    interface_remedy_replay "$out" "${flags[@]}"
}

# An inherited receiver has no declaration matching its selected virtual body.
# Replaying the actual diagnostic must retain the declaring base, not a leaf decoy.
class_remedy_replay() {
    local out="$1" native replay body binary="${class_remedy_binary:-StrippedOverrideRefusals}" native_file
    shift
    gate_capture_ok "$out/class-remedies.native" run_bounded "$out/$binary$EXE_EXT" class-remedies
    native_file="$out/class-remedies.native.stdout"
    gate_output view "$native_file" "$native_file.records" --policy crlf
    native="$native_file.records"
    reflection_assert_lines "$native_file" any '== stripped class remedies ==' \
        "class remedy inherited: $(override_refusal StrippedOverrideRefusals.ClassRemedyMiddle M StrippedOverrideRefusals)" \
        "class remedy decoy: $(override_refusal StrippedOverrideRefusals.ClassRemedyMiddle M StrippedOverrideRefusals)" \
        'stripped class remedies end'
    for body in ClassRemedyMiddle::M ClassRemedyMiddle::Unrelated ClassRemedyDecoyLeaf::M; do
        if grep -qwxF "// StrippedOverrideRefusals.$body" "$out"/generated*.cpp "$out"/generated.h; then
            echo "FAIL: an opaque class call admitted $body" >&2
            return 1
        fi
    done
    grep -qwxF '// StrippedOverrideRefusals.Program::ClassRemedy' "$out"/generated*.cpp "$out"/generated.h
    { printf '<linker>\n'; sed -n 's/^class remedy .*; fix: .*link.xml //p' "$native"; printf '</linker>\n'; } \
        > "$out/class-remedies.xml"
    replay="$out-class-remedy"
    DN2CPP_STRICT_COMPLETION=1 invoke_cli "$_CG_APP" -r "$_CG_CORELIB" "$@" \
        --link-xml "$out/class-remedies.xml" -o "$replay"
    compile_console "$replay" "$binary"
    gate_capture_ok "$replay/class-remedies.dotnet" reflection_oracle "$_CG_APP" class-remedies
    gate_capture_ok "$replay/class-remedies.native" run_bounded "$replay/$binary$EXE_EXT" class-remedies
    gate_output compare "$replay/class-remedies.native.stdout" "$replay/class-remedies.dotnet.stdout"
    reflection_assert_lines "$replay/class-remedies.native.stdout" any \
        '== stripped class remedies ==' 'class remedy inherited: 7' 'class remedy decoy: 7' \
        'stripped class remedies end'
    grep -qwxF '// StrippedOverrideRefusals.ClassRemedyMiddle::M' "$replay"/generated*.cpp "$replay"/generated.h
    for body in ClassRemedyMiddle::Unrelated ClassRemedyDecoyLeaf::M; do
        if grep -qwxF "// StrippedOverrideRefusals.$body" "$replay"/generated*.cpp "$replay"/generated.h; then
            echo "FAIL: an exact class remedy admitted $body" >&2
            return 1
        fi
    done
    gate_python - "$out" "$replay" <<'PY_BODY_DELTA'
import pathlib, sys

def bodies(directory):
    root = pathlib.Path(directory)
    files = [root / 'generated.h', *root.glob('generated*.cpp')]
    return {line for path in files for line in path.read_text(encoding='utf-8').splitlines()
            if line.startswith('// ') and '::' in line}

before, after = map(bodies, sys.argv[1:])
assert before <= after, sorted(before - after)
assert after - before == {'// StrippedOverrideRefusals.ClassRemedyMiddle::M'}, sorted(after - before)
PY_BODY_DELTA
}

class_remedy_library() {
    local fixture=artifacts/stripped-class-remedy-wrapper
    local mode="$1" out="artifacts/stripped-class-remedies-library-$1"
    mkdir -p "$fixture"
    cat > "$fixture/ClassRemedyLibrary.csproj" <<PROJECT
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>$TFM</TargetFramework>
    <ImplicitUsings>disable</ImplicitUsings>
    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="Program.cs" />
    <ProjectReference Include="../../samples/dotnet/ReflectInvoke/StrippedOverrideRefusals.csproj" />
  </ItemGroup>
</Project>
PROJECT
    cat > "$fixture/Program.cs" <<'PROGRAM'
using System.Globalization;

static class Program
{
    static void Main()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
        StrippedOverrideRefusals.Program.RunClassRemedies();
    }
}
PROGRAM
    reflection_build_once "$fixture/ClassRemedyLibrary.csproj" "$fixture/app"
    local _CG_APP="$fixture/app/ClassRemedyLibrary.dll"
    local class_remedy_binary=ClassRemedyLibrary
    local flags=(--no-ildiet -r "$fixture/app/StrippedOverrideRefusals.dll")
    if [[ "$mode" == trim ]]; then
        flags+=(--reflection-trim-level conservative)
    else
        flags+=(--reflection-trim-level none)
    fi
    DN2CPP_STRICT_COMPLETION=1 invoke_cli "$_CG_APP" -r "$_CG_CORELIB" "${flags[@]}" -o "$out"
    if [[ "$mode" == trim ]]; then
        grep -Eq '^const Dn2CppTypeInfo ti_StrippedOverrideRefusals_ClassRemedyMiddle = .*DN2CPP_TF_METADATA_STRIPPED' "$out"/generated*.cpp \
            || { echo 'FAIL: the intermediate override still has reflection metadata' >&2; return 1; }
    fi
    if grep -qw 'methtab_StrippedOverrideRefusals_ClassRemedyMiddle' "$out"/generated*.cpp "$out/generated.h"; then
        echo 'FAIL: the intermediate override still has method rows' >&2
        return 1
    fi
    if grep -qw 'delegate_method_catalog' "$out"/generated*.cpp "$out/generated.h"; then
        echo 'FAIL: the isolated class invocation requested delegate metadata' >&2
        return 1
    fi
    compile_console "$out" "$class_remedy_binary"
    class_remedy_replay "$out" "${flags[@]}"
}

gate_extra_asserts() {
    local out="$1" line native native_file
    local calendar_days calendar_years
    calendar_days=$(override_refusal System.Globalization.GregorianCalendar GetDayOfMonth System.Private.CoreLib)
    calendar_years=$(override_refusal System.Globalization.GregorianCalendar AddYears System.Private.CoreLib)
    DN2CPP_STRIPPED_OVERRIDES=1 gate_capture_ok "$out/stripped-overrides" run_bounded "$out/StrippedOverrideRefusals$EXE_EXT"
    native_file="$out/stripped-overrides.stdout"
    gate_output view "$native_file" "$native_file.records" --policy crlf
    native="$native_file.records"
    reflection_assert_lines "$native_file" any \
        \
        "stripped struct-returning slot: $calendar_years" \
        "stripped slot: $calendar_days" \
        "stripped interface struct-returning slot: $(override_refusal System.DBNull System.IConvertible.ToDateTime System.Private.CoreLib)" \
        "stripped interface slot: $(override_refusal System.DBNull System.IConvertible.ToInt32 System.Private.CoreLib)" \
        "stripped slot, delegate: $calendar_days" \
        'stripped end' \
        "stripped slot, nested invoke: TargetInvocationException 0x80131604 inner $calendar_days" \
        "stripped slot, nested invoke unwrapped: $calendar_days" \
        "stripped slot, nested object virtual: TargetInvocationException 0x80131604 inner $calendar_days" \
        "stripped slot, nested constructor: TargetInvocationException 0x80131604 inner $calendar_days" \
        'stripped nested end'
    gate_capture_ok "$out/retained-overrides" run_bounded "$out/StrippedOverrideRefusals$EXE_EXT"
    native_file="$out/retained-overrides.stdout"
    gate_output view "$native_file" "$native_file.records" --policy crlf
    native="$native_file.records"
    reflection_assert_lines "$native_file" 1 'stripped override rows end' \
        'retained generic override, base row: leaf Int32' \
        'retained late generic override, base row: late leaf Int32' \
        'retained generic overrides end' '== interface remedy rows ==' \
        'interface remedy control: 41' 'interface remedy rows end'
    gate_capture_ok "$out/interface-remedies-prefix.native" run_bounded "$out/StrippedOverrideRefusals$EXE_EXT" before-interface-remedy-rows
    gate_capture_ok "$out/interface-remedies-prefix.dotnet" reflection_oracle "$_CG_APP" before-interface-remedy-rows
    gate_output select "$out/retained-overrides.stdout" "$out/interface-remedies-prefix.stdout" --before '== interface remedy rows ==' --policy crlf \
        --compare-exact "$out/interface-remedies-prefix.native.stdout"
    gate_output compare "$out/interface-remedies-prefix.native.stdout" "$out/interface-remedies-prefix.dotnet.stdout"
    interface_remedy_replay "$out" "${interface_remedy_flags[@]}"
    class_remedy_replay "$out" "${interface_remedy_flags[@]}"
}
# Preserve method rows, not the stripped implementations exercised by the diagnostics.
interface_remedy_flags=(--no-ildiet --reflection-trim-level none)
DN2CPP_STRICT_COMPLETION=1 ordinary_fixture_diff_gate ReflectInvoke StrippedOverrideRefusals "${interface_remedy_flags[@]}"
interface_remedy_metadata_only
class_remedy_library rows
class_remedy_library trim
if reflection_full_profile; then
    interface_remedy_flags+=(--no-metadata-compression)
    DN2CPP_OUT_SUFFIX=-native DN2CPP_STRICT_COMPLETION=1 \
        ordinary_fixture_diff_gate ReflectInvoke StrippedOverrideRefusals "${interface_remedy_flags[@]}"
fi
interface_remedy_image artifacts/stripped-interface-remedies-ildiet
unset -f gate_extra_asserts

gate_extra_asserts() {
    local out="$1" native identity identity_file native_file
    gate_capture_ok "$out/library-struct-return" reflection_native_full "$out" ReflectFrameworkBind
    identity_file="$out/library-struct-return.stdout"

    reflection_assert_lines "$identity_file" any \
        '== direct library struct return ==' \
        'direct library struct return end' 'framework array element initialized: 42'
    DN2CPP_BEFORE_LIBRARY_STRUCT_RETURN=1 gate_capture_ok "$out/before-library-struct-return" run_bounded "$out/ReflectFrameworkBind$EXE_EXT"
    gate_output select "$out/library-struct-return.stdout" "$out/library-struct-return-prefix.stdout" --before '== direct library struct return ==' --policy crlf
    gate_output compare "$out/before-library-struct-return.stdout" "$out/library-struct-return-prefix.stdout"
    local refused="ArgumentException 0x80070057 Object of type 'System.Reflection.Pointer' cannot be converted to type" line
    reflection_assert_lines "$identity_file" any \
        '== function pointer identity ==' 'local leaf cell, local sink: 16' 'peer leaf cell, peer sink: 272' \
        "local leaf cell, peer sink: $refused 'FunctionPointerTwin.Leaf()*'." \
        "peer leaf cell, local sink: $refused 'FunctionPointerTwin.Leaf()*'." \
        "local node cell, peer sink: $refused 'FunctionPointerTwin.Node()*'." \
        "local list cell, peer sink: $refused 'System.Collections.Generic.List\`1[FunctionPointerTwin.Node]()*'." \
        "local nested cell, peer sink: $refused 'System.Void(FunctionPointerTwin.Leaf())*'." \
        'function pointer identity end'
    DN2CPP_BEFORE_FUNCTION_POINTER_IDENTITY=1 gate_capture_ok "$out/before-function-pointer-identity" run_bounded "$out/ReflectFrameworkBind$EXE_EXT"
    gate_output select "$out/library-struct-return.stdout" "$out/function-pointer-identity-prefix.stdout" --before '== function pointer identity ==' --policy crlf
    gate_output compare "$out/before-function-pointer-identity.stdout" "$out/function-pointer-identity-prefix.stdout"
    # The reached sibling pins the symbol spelling the absence check below relies on.
    if ! grep -hEq 'LibraryResult_Label_m[0-9]+\(' "$out"/generated*.cpp "$out/generated.h"; then
        echo 'FAIL: reached library result body missing' >&2
        return 1
    fi
    if grep -hEq 'DeadResult_Label_m[0-9]+\(' "$out"/generated*.cpp "$out/generated.h"; then
        echo 'FAIL: unrelated library result body was reached' >&2
        return 1
    fi
    DN2CPP_STRIPPED_OVERRIDES=1 gate_capture_ok "$out/stripped-overrides" run_bounded "$out/ReflectFrameworkBind$EXE_EXT"
    native_file="$out/stripped-overrides.stdout"
    gate_output view "$native_file" "$native_file.records" --policy crlf
    native="$native_file.records"
    reflection_assert_lines "$native_file" any \
        "framework generic virtual row, library override: $(override_refusal ReflectFrameworkBindLib.LibraryProvider RegisterType System.ReflectFrameworkBind)" \
        'framework bind end' \
        "framework generic virtual row, library receiver allocated late: $(override_refusal ReflectFrameworkBindLib.LateProvider RegisterType System.ReflectFrameworkBind)"
    if grep -hEq '(LibraryProvider|LateProvider)_RegisterType_TisTagged_m[0-9]+\(' "$out"/generated*.cpp "$out/generated.h"; then
        echo 'FAIL: a refused library generic override body was retained' >&2
        return 1
    fi
    DN2CPP_INHERITED_GVM_REMEDY=1 gate_capture_ok "$out/inherited-gvm" run_bounded "$out/ReflectFrameworkBind$EXE_EXT"
    reflection_assert_lines "$out/inherited-gvm.stdout" any \
        '== inherited generic virtual remedy ==' \
        "inherited generic virtual override: $(override_refusal ReflectFrameworkBindLib.LibraryProvider RegisterType System.ReflectFrameworkBind)" \
        'inherited generic virtual remedy end'
    { printf '<linker>\n'; sed -n 's/^inherited generic virtual override: .*; fix: .*link.xml //p' "$out/inherited-gvm.stdout"; printf '</linker>\n'; } \
        > "$out/inherited-gvm.xml"
    local replay="$out-inherited-remedy"
    DN2CPP_STRICT_COMPLETION=1 invoke_cli "$_CG_APP" -r "$_CG_CORELIB" --no-ildiet \
        -r "$(dirname "$_CG_CORELIB")/System.ComponentModel.TypeConverter.dll" \
        -r "samples/dotnet/ReflectFrameworkBind/bin/$CONFIG/$TFM/System.ReflectFrameworkBind.dll" \
        -r "samples/dotnet/ReflectFrameworkBind/bin/$CONFIG/$TFM/ReflectReturnLib.dll" \
        --link-xml samples/dotnet/ReflectFrameworkBind/link.xml --link-xml "$out/inherited-gvm.xml" -o "$replay"
    compile_console "$replay" ReflectFrameworkBind
    DN2CPP_INHERITED_GVM_REMEDY=1 gate_capture_ok "$replay/inherited-gvm.dotnet" reflection_oracle "$_CG_APP"
    DN2CPP_INHERITED_GVM_REMEDY=1 gate_capture_ok "$replay/inherited-gvm" run_bounded "$replay/ReflectFrameworkBind$EXE_EXT"
    gate_output compare "$replay/inherited-gvm.stdout" "$replay/inherited-gvm.dotnet.stdout"
    reflection_assert_lines "$replay/inherited-gvm.stdout" any \
        '== inherited generic virtual remedy ==' 'inherited generic virtual override: library:Tagged' \
        'inherited generic virtual remedy end'
    if ! grep -hEq 'LibraryProvider_RegisterType_TisTagged_m[0-9]+\(' "$replay"/generated*.cpp "$replay/generated.h"; then
        echo 'FAIL: the inherited generic virtual remedy did not admit its declaring body' >&2
        return 1
    fi
    if grep -hEq 'LateProvider_RegisterType_TisTagged_m[0-9]+\(' "$replay"/generated*.cpp "$replay/generated.h"; then
        echo 'FAIL: the inherited generic virtual remedy admitted an unrelated override' >&2
        return 1
    fi
    gate_python - "$out" "$replay" <<'PY_GVM_BODY_DELTA'
import pathlib, sys

def bodies(directory):
    root = pathlib.Path(directory)
    return {line for path in [root / 'generated.h', *root.glob('generated*.cpp')]
            for line in path.read_text(encoding='utf-8').splitlines() if line.startswith('// ') and '::' in line}

before, after = map(bodies, sys.argv[1:])
assert before <= after, sorted(before - after)
assert after - before == {'// ReflectFrameworkBindLib.LibraryProvider::RegisterType'}, sorted(after - before)
PY_GVM_BODY_DELTA
}
corelib_diff_gate ReflectFrameworkBind --no-ildiet System.ComponentModel.TypeConverter \
    -r "samples/dotnet/ReflectFrameworkBind/bin/$CONFIG/$TFM/System.ReflectFrameworkBind.dll" \
    -r "samples/dotnet/ReflectFrameworkBind/bin/$CONFIG/$TFM/ReflectReturnLib.dll" \
    --link-xml samples/dotnet/ReflectFrameworkBind/link.xml

gate_extra_asserts() {
    local out="$1" dotnet dotnet_file
    DN2CPP_STRIPPED_OVERRIDES=1 gate_capture_ok "$out/kept-overrides" run_bounded "$out/ReflectFrameworkBind$EXE_EXT"
    DN2CPP_STRIPPED_OVERRIDES=1 gate_capture_ok "$out/kept-overrides.dotnet" reflection_oracle "$_CG_APP"
    dotnet_file="$out/kept-overrides.dotnet.stdout"

    reflection_assert_lines "$dotnet_file" any \
        'framework generic virtual row, library override: library:Tagged' \
        'framework generic virtual row, library receiver allocated late: late:Tagged'
    gate_output compare "$out/kept-overrides.stdout" "$out/kept-overrides.dotnet.stdout"
}
DN2CPP_OUT_SUFFIX=-kept-override corelib_diff_gate ReflectFrameworkBind --no-ildiet System.ComponentModel.TypeConverter \
    -r "samples/dotnet/ReflectFrameworkBind/bin/$CONFIG/$TFM/System.ReflectFrameworkBind.dll" \
    -r "samples/dotnet/ReflectFrameworkBind/bin/$CONFIG/$TFM/ReflectReturnLib.dll" \
    --link-xml samples/dotnet/ReflectFrameworkBind/link.xml \
    --link-xml samples/dotnet/ReflectFrameworkBind/keep-library-override.xml
unset -f gate_extra_asserts

# Each load set omits Ext although the CLR build needs it to describe the unused signature.
unused_fixture="$PWD/gates/fixtures/reflection-unused-signatures"
# The dependency fixture samples trimming; every missing-layout control still runs.
unused_modes=(default)
if reflection_full_profile; then unused_modes+=(trim); fi
for subject in App AppOwned; do
    dotnet build "$unused_fixture/$subject/$subject.csproj" -c "$CONFIG" --nologo -v q
    case "$subject" in
        App) unused_assembly=ReflectionUnusedApp ;;
        AppOwned) unused_assembly=ReflectionUnusedAppOwned ;;
    esac
    unused_app="$unused_fixture/$subject/bin/$CONFIG/$TFM/$unused_assembly.dll"
    unused_refs=(-r "$_CG_CORELIB")
    if [ "$subject" = App ]; then
        unused_refs+=(-r "$unused_fixture/Lib/bin/$CONFIG/$TFM/ReflectionUnusedLib.dll")
    fi
    for mode in "${unused_modes[@]}"; do
        unused_out="artifacts/reflection-unused-signatures/$subject-$mode"
        unused_flags=(--reflection-trim-level none)
        if [ "$mode" = trim ]; then
            unused_flags=(--reflection-trim-level conservative)
        fi
        DN2CPP_STRICT_COMPLETION=1 run_bounded invoke_cli "$unused_app" "${unused_refs[@]}" \
            --no-ildiet ${unused_flags[@]+"${unused_flags[@]}"} -o "$unused_out"
        compile_console "$unused_out" "$unused_assembly"
        gate_capture_ok "$unused_out/dotnet" reflection_oracle "$unused_app"
        gate_capture_ok "$unused_out/native" run_bounded "$unused_out/$unused_assembly$EXE_EXT"
        gate_output compare "$unused_out/native.stdout" "$unused_out/dotnet.stdout"
        unused_native_file="$unused_out/native.stdout"
        gate_output view "$unused_native_file" "$unused_native_file.records" --policy crlf
        unused_native="$unused_native_file.records"
        reflection_assert_lines "$unused_native_file" any \
            '== unused generic signature ==' 'used=42' 'supported=7' \
            'definition=True parameter=U' 'unused generic signature end'
    done
done

# Only additional definitions depend on these absent layouts. Explicit references
# keep the rows; a layout needed by a compiled body cannot use the omission path.
for subject in AppNested BodyNeeded; do
    dotnet build "$unused_fixture/$subject/$subject.csproj" -c "$CONFIG" --nologo -v q
    case "$subject" in
        AppNested) unused_assembly=ReflectionUnusedAppNested ;;
        BodyNeeded) unused_assembly=ReflectionSignatureBodyNeeded ;;
    esac
    unused_app="$unused_fixture/$subject/bin/$CONFIG/$TFM/$unused_assembly.dll"
    unused_ext="$unused_fixture/Ext/bin/$CONFIG/$TFM/ReflectionUnusedExt.dll"
    for mode in "${unused_modes[@]}"; do
        unused_flags=(--reflection-trim-level none)
        if [ "$mode" = trim ]; then
            unused_flags=(--reflection-trim-level conservative)
        fi
        for load in absent loaded; do
            unused_out="artifacts/reflection-unused-signatures/$subject-$mode-$load"
            unused_refs=(-r "$_CG_CORELIB")
            if [ "$load" = loaded ]; then
                unused_refs+=(-r "$unused_ext")
            fi
            mkdir -p "$unused_out"
            unused_status=0
            DN2CPP_STRICT_COMPLETION=1 run_bounded invoke_cli "$unused_app" "${unused_refs[@]}" \
                --no-ildiet ${unused_flags[@]+"${unused_flags[@]}"} -o "$unused_out" \
                > "$unused_out/emission.log" 2>&1 || unused_status=$?
            if [ "$subject" = BodyNeeded ] && [ "$load" = absent ]; then
                if [ "$unused_status" -ne 2 ] || ! grep -Fq 'external generic types' "$unused_out/emission.log"; then
                    cat "$unused_out/emission.log" >&2
                    echo "FAIL: a body-required missing layout was not refused ($mode)" >&2
                    exit 1
                fi
                continue
            fi
            if [ "$unused_status" -ne 0 ]; then
                cat "$unused_out/emission.log" >&2
                echo "FAIL: optional signature layout rejected the image ($subject/$mode/$load)" >&2
                exit 1
            fi
            compile_console "$unused_out" "$unused_assembly"
            gate_capture_ok "$unused_out/dotnet" reflection_oracle "$unused_app"
            gate_capture_ok "$unused_out/native" run_bounded "$unused_out/$unused_assembly$EXE_EXT"
            gate_output compare "$unused_out/native.stdout" "$unused_out/dotnet.stdout"
            unused_native_file="$unused_out/native.stdout"
            gate_output view "$unused_native_file" "$unused_native_file.records" --policy crlf
            unused_native="$unused_native_file.records"
            reflection_assert_lines "$unused_native_file" any \
                '== nested generic signature ==' 'used=42' 'supported=7' \
                'definition=True parameter=U' 'nested generic signature end'
            if [ "$subject" = BodyNeeded ]; then
                gate_output witness "$unused_native_file" 'body needed=True' --count any --policy crlf
            fi
            gate_capture_ok "$unused_out/definitions.dotnet" reflection_oracle "$unused_app" describe-unused-layouts
            gate_capture_ok "$unused_out/definitions.native" run_bounded "$unused_out/$unused_assembly$EXE_EXT" describe-unused-layouts
            unused_native_file="$unused_out/definitions.native.stdout"
            gate_output view "$unused_native_file" "$unused_native_file.records" --policy crlf
            unused_native="$unused_native_file.records"
            unused_clr_file="$unused_out/definitions.dotnet.stdout"
            gate_output view "$unused_clr_file" "$unused_clr_file.records" --policy crlf
            unused_clr="$unused_clr_file.records"
            reflection_assert_lines "$unused_native_file" any \
                '== unused layout definitions ==' 'unused layout definitions end'
            reflection_assert_lines "$unused_clr_file" any \
                '== unused layout definitions ==' 'unused layout definitions end'
            for line in Pick First Second OwnerFirst OwnerSecond TaskShape TaskLayout; do
                gate_output witness "$unused_clr_file" "$line found=True" --count any --policy crlf
                if [ "$load" = absent ]; then
                    gate_output witness "$unused_native_file" "$line found=False" --count any --policy crlf \
                        || { echo "FAIL: an unavailable definition layout survived ($mode): $line" >&2; exit 1; }
                else
                    reflection_assert_lines "$unused_native_file" any \
                        "$line found=True" \
                        "$line identity=True/True"
                fi
            done
            if [ "$load" = loaded ]; then
                gate_output compare "$unused_out/definitions.native.stdout" "$unused_out/definitions.dotnet.stdout"
            fi
        done
    done
done

# Ordinary retained rows need their shapes; symbolic field growth cannot be a
# successful-output decision made by the environment's monomorphization bound.
for subject in AppDependencies MethodBodyNeeded GrowthBodyNeeded; do
    dotnet build "$unused_fixture/$subject/$subject.csproj" -c "$CONFIG" --nologo -v q
    case "$subject" in
        AppDependencies) unused_assembly=ReflectionSignatureDependencies ;;
        MethodBodyNeeded) unused_assembly=ReflectionMethodBodyNeeded ;;
        GrowthBodyNeeded) unused_assembly=ReflectionGrowthBodyNeeded ;;
    esac
    unused_app="$unused_fixture/$subject/bin/$CONFIG/$TFM/$unused_assembly.dll"
    dependency_modes=("${unused_modes[@]}")
    if [ "$subject" = AppDependencies ]; then dependency_modes=(default trim); fi
    for mode in "${dependency_modes[@]}"; do
        unused_flags=(--reflection-trim-level none)
        if [ "$mode" = trim ]; then
            unused_flags=(--reflection-trim-level conservative)
        fi
        for load in absent loaded; do
            unused_out="artifacts/reflection-unused-signatures/$subject-$mode-$load"
            unused_refs=(-r "$_CG_CORELIB" -r "$unused_fixture/Lib/bin/$CONFIG/$TFM/ReflectionUnusedLib.dll")
            if [ "$load" = loaded ]; then
                unused_refs+=(-r "$unused_fixture/Ext/bin/$CONFIG/$TFM/ReflectionUnusedExt.dll")
            fi
            mkdir -p "$unused_out"
            unused_status=0
            DN2CPP_STRICT_COMPLETION=1 run_bounded invoke_cli "$unused_app" "${unused_refs[@]}" \
                --no-ildiet ${unused_flags[@]+"${unused_flags[@]}"} -o "$unused_out" \
                > "$unused_out/emission.log" 2>&1 || unused_status=$?
            if [ "$subject" = GrowthBodyNeeded ] || { [ "$subject" = MethodBodyNeeded ] && [ "$load" = absent ]; }; then
                if [ "$unused_status" -ne 2 ]; then
                    cat "$unused_out/emission.log" >&2
                    echo "FAIL: a required dependency was not refused ($subject/$mode/$load)" >&2
                    exit 1
                fi
                if [ "$subject" = GrowthBodyNeeded ]; then
                    grep -Fq 'DN2CPP_MAX_GENERIC_DEPTH' "$unused_out/emission.log"
                    grep -Eq 'Driven by the signature of field .*Node.*\.Next' "$unused_out/emission.log"
                else
                    grep -Fq 'external generic types' "$unused_out/emission.log"
                fi
                continue
            fi
            if [ "$unused_status" -ne 0 ]; then
                cat "$unused_out/emission.log" >&2
                echo "FAIL: optional dependencies rejected the image ($subject/$mode/$load)" >&2
                exit 1
            fi
            compile_console "$unused_out" "$unused_assembly"
            gate_capture_ok "$unused_out/dotnet" reflection_oracle "$unused_app"
            gate_capture_ok "$unused_out/native" run_bounded "$unused_out/$unused_assembly$EXE_EXT"
            gate_output compare "$unused_out/native.stdout" "$unused_out/dotnet.stdout"
            if [ "$subject" != AppDependencies ]; then
                continue
            fi
            gate_capture_ok "$unused_out/dependencies.dotnet" reflection_oracle "$unused_app" describe-layout-dependencies
            gate_capture_ok "$unused_out/dependencies.native" run_bounded "$unused_out/$unused_assembly$EXE_EXT" describe-layout-dependencies
            unused_clr_file="$unused_out/dependencies.dotnet.stdout"
            gate_output view "$unused_clr_file" "$unused_clr_file.records" --policy crlf
            unused_clr="$unused_clr_file.records"
            unused_native_file="$unused_out/dependencies.native.stdout"
            gate_output view "$unused_native_file" "$unused_native_file.records" --policy crlf
            unused_native="$unused_native_file.records"
            reflection_assert_lines "$unused_native_file" any \
                '== signature dependency layouts ==' 'used=42' 'definition=True parameter=U' \
                '== unused signature dependencies ==' 'unused signature dependencies end' 'signature dependency layouts end'
            reflection_assert_lines "$unused_clr_file" any \
                '== signature dependency layouts ==' 'used=42' 'definition=True parameter=U' \
                '== unused signature dependencies ==' 'unused signature dependencies end' 'signature dependency layouts end'
            gate_output select "$unused_native_file" "$unused_out/dependencies-prefix.stdout" --exclude-start '== unused signature dependencies ==' --exclude-end 'unused signature dependencies end' --policy crlf \
                --compare-exact "$unused_out/native.stdout"
            omitted=(Growing CrossGrowing)
            if [ "$load" = absent ]; then
                omitted+=(MethodOnly CtorOnly InterfaceOnly)
            fi
            for line in MethodOnly CtorOnly InterfaceOnly GenericOwner Growing CrossGrowing Reset Swap Converging; do
                gate_output witness "$unused_clr_file" "$line found=True" --count any --policy crlf
                case "$line/$load" in
                    Growing/*|CrossGrowing/*|MethodOnly/absent|CtorOnly/absent|InterfaceOnly/absent)
                        gate_output witness "$unused_native_file" "$line found=False" --count any --policy crlf ;;
                    *)
                        gate_output witness "$unused_native_file" "$line found=True" --count any --policy crlf
                        gate_output witness "$unused_native_file" "$line identity=True/True" --count any --policy crlf ;;
                esac
            done
            gate_output witness "$unused_clr_file" 'GenericOwner member found=True' --count any --policy crlf
            if [ "$load" = absent ]; then
                gate_output witness "$unused_native_file" 'GenericOwner member found=False' --count any --policy crlf
            else
                gate_output witness "$unused_native_file" 'GenericOwner member found=True' --count any --policy crlf
            fi
            # Filter bytes, not Windows text streams: these views were normalized once.
            omitted_prefixes=()
            for owner in "${omitted[@]}"; do
                for field in ' found=' ' types=' ' identity='; do
                    omitted_prefixes+=(--prefix "$owner$field")
                done
            done
            omitted_prefixes+=(--prefix 'GenericOwner member found=')
            gate_output omit-prefix "$unused_clr" "$unused_out/filter-1.dotnet.records" "${omitted_prefixes[@]}" --count all --policy exact
            gate_output omit-prefix "$unused_native" "$unused_out/filter-1.native.records" "${omitted_prefixes[@]}" --count all --policy exact
            gate_output compare "$unused_out/filter-1.native.records" "$unused_out/filter-1.dotnet.records"
            gate_capture_ok "$unused_out/paths.dotnet" reflection_oracle "$unused_app" describe-layout-paths
            gate_capture_ok "$unused_out/paths.native" run_bounded "$unused_out/$unused_assembly$EXE_EXT" describe-layout-paths
            unused_clr_file="$unused_out/paths.dotnet.stdout"
            gate_output view "$unused_clr_file" "$unused_clr_file.records" --policy crlf
            unused_clr="$unused_clr_file.records"
            unused_native_file="$unused_out/paths.native.stdout"
            gate_output view "$unused_native_file" "$unused_native_file.records" --policy crlf
            unused_native="$unused_native_file.records"
            reflection_assert_lines "$unused_native_file" any \
                '== additional signature paths ==' 'additional signature paths end'
            reflection_assert_lines "$unused_clr_file" any \
                '== additional signature paths ==' 'additional signature paths end'
            gate_output select "$unused_native_file" "$unused_out/paths-prefix.stdout" --exclude-start '== additional signature paths ==' --exclude-end 'additional signature paths end' --policy crlf \
                --compare-exact "$unused_out/native.stdout"
            omitted=(Branched OriginOverlap)
            if [ "$load" = absent ]; then
                omitted+=(OverrideOnly InheritedSlot)
            fi
            for line in Branched OriginOverlap BranchFinite OverrideOnly InheritedSlot VirtualSibling; do
                gate_output witness "$unused_clr_file" "$line found=True" --count any --policy crlf
                case "$line/$load" in
                    Branched/*|OriginOverlap/*|OverrideOnly/absent|InheritedSlot/absent)
                        gate_output witness "$unused_native_file" "$line found=False" --count any --policy crlf ;;
                    *)
                        gate_output witness "$unused_native_file" "$line found=True" --count any --policy crlf
                        gate_output witness "$unused_native_file" "$line identity=True/True" --count any --policy crlf ;;
                esac
            done
            # Filter bytes, not Windows text streams: these views were normalized once.
            omitted_prefixes=()
            for owner in "${omitted[@]}"; do
                for field in ' found=' ' types=' ' identity='; do
                    omitted_prefixes+=(--prefix "$owner$field")
                done
            done
            gate_output omit-prefix "$unused_clr" "$unused_out/filter-2.dotnet.records" "${omitted_prefixes[@]}" --count all --policy exact
            gate_output omit-prefix "$unused_native" "$unused_out/filter-2.native.records" "${omitted_prefixes[@]}" --count all --policy exact
            gate_output compare "$unused_out/filter-2.native.records" "$unused_out/filter-2.dotnet.records"
            gate_capture_ok "$unused_out/default-interface.dotnet" reflection_oracle "$unused_app" describe-default-interface-layout
            gate_capture_ok "$unused_out/default-interface.native" run_bounded "$unused_out/$unused_assembly$EXE_EXT" describe-default-interface-layout
            unused_clr_file="$unused_out/default-interface.dotnet.stdout"
            gate_output view "$unused_clr_file" "$unused_clr_file.records" --policy crlf
            unused_clr="$unused_clr_file.records"
            unused_native_file="$unused_out/default-interface.native.stdout"
            gate_output view "$unused_native_file" "$unused_native_file.records" --policy crlf
            unused_native="$unused_native_file.records"
            reflection_assert_lines "$unused_native_file" any \
                '== default interface layout ==' 'default interface layout end'
            reflection_assert_lines "$unused_clr_file" any \
                '== default interface layout ==' 'default interface layout end'
            gate_output select "$unused_native_file" "$unused_out/default-interface-prefix.stdout" --exclude-start '== default interface layout ==' --exclude-end 'default interface layout end' --policy crlf \
                --compare-exact "$unused_out/native.stdout"
            for line in DefaultInterface SupportedDefaultInterface RelationOnlyInterface; do
                gate_output witness "$unused_clr_file" "$line found=True" --count any --policy crlf
                if [ "$line/$load" = DefaultInterface/absent ]; then
                    gate_output witness "$unused_native_file" "$line found=False" --count any --policy crlf
                else
                    reflection_assert_lines "$unused_native_file" any \
                        "$line found=True" \
                        "$line identity=True/True"
                fi
            done
            if [ "$load" = absent ]; then
                omitted_prefixes=(--prefix 'DefaultInterface found=' --prefix 'DefaultInterface types=' --prefix 'DefaultInterface identity=')
                gate_output omit-prefix "$unused_clr" "$unused_out/filter-3.dotnet.records" "${omitted_prefixes[@]}" --count all --policy exact
                gate_output omit-prefix "$unused_native" "$unused_out/filter-3.native.records" "${omitted_prefixes[@]}" --count all --policy exact
                gate_output compare "$unused_out/filter-3.native.records" "$unused_out/filter-3.dotnet.records"
            else
                gate_output compare "$unused_out/default-interface.native.stdout" "$unused_out/default-interface.dotnet.stdout"
            fi
            gate_capture_ok "$unused_out/completion.dotnet" reflection_oracle "$unused_app" describe-completion-layouts
            gate_capture_ok "$unused_out/completion.native" run_bounded "$unused_out/$unused_assembly$EXE_EXT" describe-completion-layouts
            unused_clr_file="$unused_out/completion.dotnet.stdout"
            gate_output view "$unused_clr_file" "$unused_clr_file.records" --policy crlf
            unused_clr="$unused_clr_file.records"
            unused_native_file="$unused_out/completion.native.stdout"
            gate_output view "$unused_native_file" "$unused_native_file.records" --policy crlf
            unused_native="$unused_native_file.records"
            reflection_assert_lines "$unused_native_file" any \
                '== completion signature layouts ==' 'completion signature layouts end' \
                'ordinary row=True generic=False' 'OverrideFinite getter=ResetNode`1 identity=True parameters=0'
            reflection_assert_lines "$unused_clr_file" any \
                '== completion signature layouts ==' 'completion signature layouts end' \
                'ordinary row=True generic=False' 'OverrideFinite getter=ResetNode`1 identity=True parameters=0'
            gate_output select "$unused_native_file" "$unused_out/completion-prefix.stdout" --exclude-start '== completion signature layouts ==' --exclude-end 'completion signature layouts end' --policy crlf \
                --compare-exact "$unused_out/native.stdout"
            for line in OverrideGrowth OverrideFinite ExplicitGrowth ExplicitFinite StructDefinitionOnly StructPair; do
                gate_output witness "$unused_clr_file" "$line found=True" --count any --policy crlf
                case "$line" in
                    OverrideGrowth|ExplicitGrowth)
                        gate_output witness "$unused_native_file" "$line found=False" --count any --policy crlf ;;
                    *)
                        reflection_assert_lines "$unused_native_file" any \
                            "$line found=True" \
                            "$line definition=True formal=U"
                        gate_output witness "$unused_native_file" "$line identity=True/True" --count any --policy crlf ;;
                esac
            done
            omitted_prefixes=()
            for owner in OverrideGrowth ExplicitGrowth; do
                for field in ' found=' ' definition=' ' types=' ' identity='; do
                    omitted_prefixes+=(--prefix "$owner$field")
                done
            done
            gate_output omit-prefix "$unused_clr" "$unused_out/filter-4.dotnet.records" "${omitted_prefixes[@]}" --count all --policy exact
            gate_output omit-prefix "$unused_native" "$unused_out/filter-4.native.records" "${omitted_prefixes[@]}" --count all --policy exact
            gate_output compare "$unused_out/filter-4.native.records" "$unused_out/filter-4.dotnet.records"
            DN2CPP_MAX_GENERIC_DEPTH=40 DN2CPP_STRICT_COMPLETION=1 run_bounded invoke_cli \
                "$unused_app" "${unused_refs[@]}" --no-ildiet ${unused_flags[@]+"${unused_flags[@]}"} \
                -o "$unused_out-depth40" > "$unused_out-depth40.log" 2>&1
            for unused_generated in "$unused_out"/generated*.cpp "$unused_out"/generated.h; do
                cmp "$unused_generated" "$unused_out-depth40/$(basename "$unused_generated")"
            done
        done
    done
done

# An open signature needs its base shape but never the base's unused field layout.
dotnet build "$unused_fixture/AppOpen/AppOpen.csproj" -c "$CONFIG" --nologo -v q
unused_app="$unused_fixture/AppOpen/bin/$CONFIG/$TFM/ReflectionUnusedAppOpen.dll"
for mode in "${unused_modes[@]}"; do
    unused_flags=(--reflection-trim-level none)
    if [ "$mode" = trim ]; then
        unused_flags=(--reflection-trim-level conservative)
    fi
    for load in absent loaded; do
        unused_out="artifacts/reflection-unused-signatures/AppOpen-$mode-$load"
        unused_refs=(-r "$_CG_CORELIB" -r "$unused_fixture/Lib/bin/$CONFIG/$TFM/ReflectionUnusedLib.dll")
        if [ "$load" = loaded ]; then
            unused_refs+=(-r "$unused_fixture/Ext/bin/$CONFIG/$TFM/ReflectionUnusedExt.dll")
        fi
        DN2CPP_STRICT_COMPLETION=1 run_bounded invoke_cli "$unused_app" "${unused_refs[@]}" \
            --no-ildiet ${unused_flags[@]+"${unused_flags[@]}"} -o "$unused_out"
        compile_console "$unused_out" ReflectionUnusedAppOpen
        gate_capture_ok "$unused_out/dotnet" reflection_oracle "$unused_app"
        gate_capture_ok "$unused_out/native" run_bounded "$unused_out/ReflectionUnusedAppOpen$EXE_EXT"
        gate_output compare "$unused_out/native.stdout" "$unused_out/dotnet.stdout"
        unused_native_file="$unused_out/native.stdout"
        gate_output view "$unused_native_file" "$unused_native_file.records" --policy crlf
        unused_native="$unused_native_file.records"
        reflection_assert_lines "$unused_native_file" any \
            '== open signature base layout ==' 'used=42' 'found=True' \
            'definition=True' 'formal=U' 'open signature base layout end'
        gate_capture_ok "$unused_out/return.dotnet" reflection_oracle "$unused_app" return-type
        gate_capture_ok "$unused_out/return.native" run_bounded "$unused_out/ReflectionUnusedAppOpen$EXE_EXT" return-type
        unused_clr_file="$unused_out/return.dotnet.stdout"
        gate_output view "$unused_clr_file" "$unused_clr_file.records" --policy crlf
        unused_clr="$unused_clr_file.records"
        unused_native_file="$unused_out/return.native.stdout"
        gate_output view "$unused_native_file" "$unused_native_file.records" --policy crlf
        unused_native="$unused_native_file.records"
        gate_output witness "$unused_clr_file" 'return=OpenHolder`1 contains=True' --count any --policy crlf \
            || { echo "FAIL: CLR open signature type witness missing ($mode/$load)" >&2; exit 1; }
        gate_output witness "$unused_native_file" 'return=OpenHolder`1 contains=True' --count any --policy crlf \
            || { echo "FAIL: native open signature type witness missing ($mode/$load)" >&2; exit 1; }
        gate_output compare "$unused_out/return.native.stdout" "$unused_out/return.dotnet.stdout"
        gate_output view "$unused_out/dotnet.stdout" "$unused_out/dotnet.return-prefix.records" --policy crlf
        gate_output omit-prefix "$unused_clr" "$unused_out/dotnet.return-filtered.records" --prefix 'return=' --count all --policy exact
        gate_output compare "$unused_out/dotnet.return-filtered.records" "$unused_out/dotnet.return-prefix.records"
        gate_output view "$unused_out/native.stdout" "$unused_out/native.return-prefix.records" --policy crlf
        gate_output omit-prefix "$unused_native" "$unused_out/native.return-filtered.records" --prefix 'return=' --count all --policy exact
        gate_output compare "$unused_out/native.return-filtered.records" "$unused_out/native.return-prefix.records"
    done
done

# This driver names the formal's base handle through no GetMethod or typeof(ValueType).
dotnet build "$unused_fixture/Enumeration/Enumeration.csproj" -c "$CONFIG" --nologo -v q
formal_enumeration_app="$unused_fixture/Enumeration/bin/$CONFIG/$TFM/FormalMethodEnumeration.dll"
formal_enumeration_out=artifacts/formal-method-enumeration
DN2CPP_STRICT_COMPLETION=1 run_bounded invoke_cli "$formal_enumeration_app" -r "$_CG_CORELIB" \
    --no-ildiet -o "$formal_enumeration_out"
compile_console "$formal_enumeration_out" FormalMethodEnumeration
gate_capture_ok "$formal_enumeration_out/dotnet" reflection_oracle "$formal_enumeration_app"
gate_capture_ok "$formal_enumeration_out/native" run_bounded "$formal_enumeration_out/FormalMethodEnumeration$EXE_EXT"
gate_output compare "$formal_enumeration_out/native.stdout" "$formal_enumeration_out/dotnet.stdout"
formal_enumeration_native_file="$formal_enumeration_out/native.stdout"

reflection_assert_lines "$formal_enumeration_native_file" any \
    '== enumerated formal parameter ==' \
    'nested=True value=True class=False base=System.ValueType' 'count=1' 'enumerated formal parameter end'

# The isolated driver uses the same appended delegate section with actual folding
# and with receiver reflection metadata absent.
delegate_object_equality_only
delegate_identity_diff_axes

reflection_signature_diff_axes

pointer_array_diff_axes
runtime_lifetime_diff_routes
runtime_held_interface_diff_axes

formal_constraint_diff_axes

reflected_event_diff_axes

reflected_event_preservation

runtime_template_binding_diff_axes
