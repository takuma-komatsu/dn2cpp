#nullable enable
using System;
using System.Collections.Generic;
using System.Reflection;

namespace ReflectTypes;

internal static class BoundAttributeReadsSubset
{
    private sealed class GroupMarker : Attribute { }
    private abstract class MarkerBase : Attribute { public int Value { get; set; } }
    private sealed class DelegateMarker : MarkerBase { }

    [GroupMarker]
    private sealed class GroupTarget { }

    [DelegateMarker(Value = 41)]
    private sealed class DelegateTarget { }

    [AttributeUsage(AttributeTargets.Event)]
    private sealed class EventMarker : Attribute { }

    private static class EventTarget
    {
        [EventMarker]
        public static event Action? Changed { add { } remove { } }
    }

    internal static void Run()
    {
        Func<MemberInfo, IEnumerable<GroupMarker>> group = CustomAttributeExtensions.GetCustomAttributes<GroupMarker>;
        Console.WriteLine($"bound attribute method group={group(typeof(GroupTarget)) is GroupMarker[] { Length: 1 }}");

        var definition = typeof(CustomAttributeExtensions).GetMethod(nameof(CustomAttributeExtensions.GetCustomAttributes),
            1, new[] { typeof(MemberInfo) })!;
        var closed = definition.MakeGenericMethod(typeof(DelegateMarker));
        var bound = (Func<MemberInfo, IEnumerable<DelegateMarker>>)Delegate.CreateDelegate(
            typeof(Func<MemberInfo, IEnumerable<DelegateMarker>>), closed);
        foreach (var value in bound(typeof(DelegateTarget)))
            Console.WriteLine($"bound attribute CreateDelegate={value.Value}");

        Func<MemberInfo, IEnumerable<EventMarker>> eventReader = CustomAttributeExtensions.GetCustomAttributes<EventMarker>;
        var @event = typeof(EventTarget).GetEvent(nameof(EventTarget.Changed))!;
        Console.WriteLine($"bound event attribute={eventReader(@event) is EventMarker[] { Length: 1 }}");
    }
}
