using System.Reflection.Metadata;
using System.Text;

namespace Dn2Cpp;

/// <summary>The physical layout of the image's class tables. The compiler model
/// continues to use its original logical slot numbers.</summary>
internal sealed class ClassVtableLayout
{
    private readonly Dictionary<(ClassInfo Owner, int Slot), int> _operands = new();
    private readonly Dictionary<ClassInfo, int> _fixedPrefixes = new();
    private readonly HashSet<(ClassInfo Owner, int Slot)> _required = new();
    private readonly HashSet<ClassInfo> _pinned = new();
    private Dictionary<ClassInfo, int[]>? _indices;

    private static bool UsesClassTable(ClassInfo cls) =>
        !cls.IsInterface && !cls.IsValueType && !cls.IsEnum && !cls.IsDelegate;

    internal string BodyOperand(MethodInfo method)
    {
        if (!UsesClassTable(method.DeclaringClass) || method.VtableSlot < 0)
            return method.VtableSlot.ToString();
        var key = (method.DeclaringClass, method.VtableSlot);
        if (!_operands.TryGetValue(key, out int id))
        {
            id = _operands.Count;
            _operands.Add(key, id);
        }
        return $"dn2cpp_class_slot_{id}";
    }

    internal void Keep(MethodInfo? method)
    {
        if (method is { VtableSlot: >= 0 } && UsesClassTable(method.DeclaringClass))
            _required.Add((method.DeclaringClass, method.VtableSlot));
    }

    internal void KeepLayout(ClassInfo cls) => _pinned.Add(cls);

    internal int[] TableSlots(ClassInfo cls) => _indices![cls];

    internal int Index(ClassInfo owner, int logical)
    {
        if (logical < 0 || !UsesClassTable(owner))
            return logical;
        if (_indices is null)
        {
            // Early intrinsic metadata also contains slot numbers in packed rows.
            // A numeric index already written must retain its entire logical prefix.
            _fixedPrefixes[owner] = Math.Max(_fixedPrefixes.GetValueOrDefault(owner), logical + 1);
            return logical;
        }
        if (_indices.TryGetValue(owner, out var slots))
        {
            if (logical < slots.Length && slots[logical] >= 0)
                return slots[logical];
        }
        else if (CoreIntrinsics.RuntimeTypeInfoSymbol(owner) is not null)
            // A native handle may supply late metadata even when no generated
            // class table inherits its layout.
            return logical;
        throw new InvalidOperationException($"unretained class vtable slot {owner.FullName}[{logical}]");
    }

    internal void Freeze(Compilation compilation, IEnumerable<ClassInfo> types)
    {
        var offsets = new Dictionary<ClassInfo, int>();
        var owners = new List<ClassInfo>();
        int count = 0;
        void Add(ClassInfo cls)
        {
            // A reference-only open generic need not finish its layout for emission.
            if (!UsesClassTable(cls) || !cls.MembersReady || cls.Vtable.Count == 0
                || !offsets.TryAdd(cls, count))
                return;
            count = checked(count + cls.Vtable.Count);
            owners.Add(cls);
            if (cls.BaseClass is { } parent)
                Add(parent);
            if (cls.SharedOwner is { } shared)
                Add(shared);
        }
        foreach (var cls in types)
            Add(cls);
        foreach (var (cls, _) in _operands.Keys)
            Add(cls);
        foreach (var (cls, _) in _required)
            Add(cls);
        foreach (var cls in _fixedPrefixes.Keys)
            Add(cls);

        var templateAncestors = new HashSet<(Module, TypeDefinitionHandle)>();
        foreach (var template in compilation.EligibleRuntimeTemplateLevels)
            for (var cls = template; cls is not null; cls = cls.BaseClass)
                if (!cls.Handle.IsNil)
                    templateAncestors.Add((cls.Module, cls.Handle));

        var groups = new int[count];
        var keep = new bool[count];
        for (int i = 0; i < groups.Length; i++)
            groups[i] = i;
        int Root(int i)
        {
            while (groups[i] != i)
            {
                groups[i] = groups[groups[i]];
                i = groups[i];
            }
            return i;
        }
        void JoinPrefix(ClassInfo cls, ClassInfo other)
        {
            int a = offsets[cls], b = offsets[other];
            int common = Math.Min(cls.Vtable.Count, other.Vtable.Count);
            for (int i = 0; i < common; i++)
                groups[Root(a + i)] = Root(b + i);
        }

        // An inherited slot must keep the same physical index as its declaration.
        // Shared bodies can use another closed/canonical spelling of the definition.
        // Joining the whole common prefix makes the kept rank of each shared slot
        // identical, including when two spellings have different suffix layouts.
        var definitions = new Dictionary<(Module, TypeDefinitionHandle), ClassInfo>();
        foreach (var cls in owners)
        {
            if (cls.BaseClass is { } parent && offsets.ContainsKey(parent))
                JoinPrefix(cls, parent);
            if (cls.SharedOwner is { } shared && offsets.ContainsKey(shared))
                JoinPrefix(cls, shared);
            if (cls.Handle.IsNil)
                continue;
            var definition = (cls.Module, cls.Handle);
            if (definitions.TryGetValue(definition, out var other))
            {
                JoinPrefix(cls, other);
                if (cls.Vtable.Count > other.Vtable.Count)
                    definitions[definition] = cls;
            }
            else
                definitions.Add(definition, cls);
        }

        foreach (var cls in owners)
        {
            // Runtime-owned dispatch and synthesized template/closed parents can
            // share a class table outside the emitted inheritance graph.
            int prefix = _pinned.Contains(cls) || templateAncestors.Contains((cls.Module, cls.Handle))
                || CoreIntrinsics.RuntimeTypeInfoSymbol(cls) is not null
                ? cls.Vtable.Count : _fixedPrefixes.GetValueOrDefault(cls);
            int offset = offsets[cls];
            for (int i = 0; i < cls.Vtable.Count; i++)
                if (i < prefix || cls.Vtable[i] is { } filler && compilation.Reachable.Contains(filler))
                    keep[Root(offset + i)] = true;
        }
        void Require(ClassInfo cls, int slot)
        {
            if (!offsets.TryGetValue(cls, out int offset) || slot >= cls.Vtable.Count)
                throw new InvalidOperationException($"unmodeled class vtable slot {cls.FullName}[{slot}]");
            keep[Root(offset + slot)] = true;
        }
        foreach (var (cls, slot) in _required)
            Require(cls, slot);
        foreach (var (cls, slot) in _operands.Keys)
            Require(cls, slot);
        foreach (var (cls, length) in _fixedPrefixes)
            Require(cls, length - 1);

        var indices = new Dictionary<ClassInfo, int[]>(owners.Count);
        foreach (var cls in owners)
        {
            var slots = new int[cls.Vtable.Count];
            int physical = 0, offset = offsets[cls];
            for (int i = 0; i < slots.Length; i++)
                slots[i] = keep[Root(offset + i)] ? physical++ : -1;
            indices.Add(cls, slots);
        }
        _indices = indices;
    }

    internal void EmitOperands(StringBuilder header)
    {
        foreach (var (key, id) in _operands)
            header.AppendLine($"inline constexpr int dn2cpp_class_slot_{id} = {Index(key.Owner, key.Slot)};");
    }
}
