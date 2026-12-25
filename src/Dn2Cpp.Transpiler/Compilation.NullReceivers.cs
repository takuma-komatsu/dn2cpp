namespace Dn2Cpp;

/// <summary>What a body knows about the receiver it passes to another body.</summary>
internal enum ReceiverFact : byte
{
    MayBeNull,
    /// <summary>The calling body's own receiver: null only when that body was entered with null.</summary>
    Own,
    NonNull,
}

// The null test of an instance call belongs to `callvirt`; a plain `call` on null enters the
// body, whose first member access throws. A body no such call can reach needs no test of
// `this`. The planning pass, which lowers every reachable body before any renders, records the
// calls that may pass null and the bodies that hand their own receiver on. Everything else
// that enters a body holds an object: a slot is read off the receiver's type, a delegate's
// constructor refuses a null target, a reflective Invoke refuses a null receiver, and the
// runtime passes what it allocated. A delegate bound by reflection does not
// (NullReceiverRgctx), so an image with one keeps every test. Neither does `calli` on the
// address of a slot, which names no body, so the virtual bodies of an image with one keep theirs.
internal sealed partial class Compilation
{
    private readonly List<MethodInfo> _maybeNullReceivers = new();
    private readonly Dictionary<MethodInfo, List<MethodInfo>> _handedOnReceivers = new();
    private HashSet<MethodInfo>? _nullReceiverBodies;
    private bool _uninitializedLists;
    private bool _calledSlotAddresses;

    /// <summary>Records what <paramref name="caller"/> knows about the receiver it enters
    /// <paramref name="callee"/> with.</summary>
    internal void NoteReceiver(MethodInfo caller, MethodInfo callee, ReceiverFact receiver)
    {
        if (receiver == ReceiverFact.NonNull || callee.IsStatic || callee.DeclaringClass.IsValueType)
            return;
        if (EntersUnchecked(caller, callee, receiver))
            throw new InvalidOperationException(
                $"emit protocol: {caller.DeclaringClass.FullName}::{caller.Name} may pass null to "
                + $"{callee.DeclaringClass.FullName}::{callee.Name}, which the planning pass did not record");
        if (Phase != EmitPhase.Planning)
            return;
        if (receiver == ReceiverFact.MayBeNull)
            _maybeNullReceivers.Add(callee);
        else if (_handedOnReceivers.TryGetValue(caller, out var callees))
            callees.Add(callee);
        else
            _handedOnReceivers[caller] = new List<MethodInfo> { callee };
    }

    /// <summary>Records an `ldvirtftn` whose result no delegate's constructor takes: `calli` may
    /// pass it another receiver than the one the slot was read from.</summary>
    internal void NoteCalledSlotAddress()
    {
        if (_nullReceiverBodies is not null && !_calledSlotAddresses)
            throw new InvalidOperationException(
                "emit protocol: the address of a virtual slot was first loaded for a calli by the emission pass, "
                + "after virtual bodies without null tests were rendered");
        _calledSlotAddresses = true;
    }

    /// <summary>Closes the recorded calls over the receivers handed on. Legal once
    /// <see cref="MethodInfo.SharedImpl"/> says which body each of them enters.</summary>
    private void CloseNullReceivers()
    {
        var closed = new HashSet<MethodInfo>();
        var pending = new Stack<MethodInfo>(_maybeNullReceivers);
        if (_calledSlotAddresses)
            foreach (var caller in _handedOnReceivers.Keys)
                if (caller.IsVirtual)
                    pending.Push(caller);
        while (pending.Count > 0)
        {
            var body = EnteredBody(pending.Pop());
            if (closed.Add(body) && _handedOnReceivers.TryGetValue(body, out var callees))
                foreach (var callee in callees)
                    pending.Push(callee);
        }
        _nullReceiverBodies = closed;
        _maybeNullReceivers.Clear();
        _handedOnReceivers.Clear();
    }

    /// <summary>The body that runs for <paramref name="m"/>, behind any forwarder.</summary>
    private MethodInfo EnteredBody(MethodInfo m)
    {
        var donor = SharedDonor(m);
        return donor.SharedImpl ?? donor;
    }

    /// <summary>Whether nothing enters <paramref name="m"/>'s body with a null receiver, so the
    /// body does not test it. False until the planning pass is over, and always without one.</summary>
    internal bool ReceiverNeverNull(MethodInfo m) =>
        _nullReceiverBodies is { } bodies && !NullReceiverRgctx
        && !m.IsStatic && !m.DeclaringClass.IsValueType
        && !(_calledSlotAddresses && m.IsVirtual) && !bodies.Contains(EnteredBody(m));

    /// <summary>Whether <paramref name="callee"/> does not test a receiver that
    /// <paramref name="caller"/> cannot vouch for. Only a body that the planning pass did not
    /// lower makes such a call.</summary>
    internal bool EntersUnchecked(MethodInfo caller, MethodInfo callee, ReceiverFact receiver) =>
        receiver != ReceiverFact.NonNull && ReceiverNeverNull(callee)
        && !(receiver == ReceiverFact.Own && ReceiverNeverNull(caller));

    /// <summary>Whether every <c>List&lt;T&gt;</c> holds an array: its constructors set one and
    /// its members only replace it. A list allocated without a constructor does not; this image
    /// allocates none, and no patch can.</summary>
    internal bool ListArrayNeverNull => _nullReceiverBodies is not null && !_uninitializedLists && !_hotUpdateBase;

    /// <summary>Records an allocation without a constructor whose result may be a list.</summary>
    internal void NoteUninitializedList()
    {
        if (ListArrayNeverNull)
            throw new InvalidOperationException(
                "emit protocol: a list without an array was first allocated by the emission pass, "
                + "after bodies that rely on the array were rendered");
        _uninitializedLists = true;
    }

    internal bool IsList(ClassInfo cls) => cls.Module.AssemblyName == "System.Private.CoreLib"
        && GenericDefFullName(cls) == "System.Collections.Generic.List";

    /// <summary>Whether a cast to <paramref name="target"/> refuses every list: a class that is
    /// neither <c>System.Object</c> nor a list.</summary>
    internal bool CastRefusesLists(TypeDesc target)
    {
        if (target is not { Kind: TypeKind.Class, Class: { IsInterface: false } cls }
            || cls.FullName == "System.Object" || ContainsCanonPlaceholder(cls))
            return false;
        for (var level = cls; level is not null; level = EnsureShape(level).BaseClass)
            if (IsList(level))
                return false;
        return true;
    }
}
