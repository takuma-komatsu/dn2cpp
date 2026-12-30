using System;

namespace MiniBcl
{
    // A custom attribute DECLARED in a referenced (non-framework) library, applied to a
    // class/field/method/property DECLARED in that same library: the attribute tables and
    // the attribute-ctor reach route must not be app-module only, or an attribute out here
    // is invisible to the app's GetCustomAttributes/IsDefined. The app asserts it can read
    // Name/Level and the member attributes back across -r.
    public sealed class TagAttribute : Attribute
    {
        public TagAttribute(string name) { Name = name; }

        public string Name;   // positional-ctor-stored field
        public int Level;     // named field
    }

    [Tag("lib-class", Level = 3)]
    public class Tagged
    {
        [Tag("lib-field", Level = 1)]
        public int Field;

        [Tag("lib-prop", Level = 2)]
        public int Prop { get; set; }

        [Tag("lib-method", Level = 4)]
        public void Method() { }
    }
    // The app names this only in an attribute's Type argument: no reached member
    // declares or spells it, so it stays outside the emit set, and only the argument
    // emits its type-info.
    public enum TagShade : byte { Pale = 1, Deep = 9 }

    // The application names these types only through typeof. The serializer
    // sees the field through a Type parameter, without selecting its layout.
    [Serializable]
    public sealed class Stored { [NonSerialized] public int Payload; }

    [Serializable]
    public sealed class Stored<T> { public T Payload; }

    [Serializable]
    public enum StoreKind { Local, Remote }

    public static class FieldContract
    {
        public static bool ShouldSerializePayload(Type type) =>
            ShouldSerialize(type.GetField(nameof(Stored.Payload)));

        // Only the serializer names the filter, and its reader receives both operands.
        public static bool ShouldSerialize(System.Reflection.FieldInfo field) =>
            !HasAttribute(field, typeof(NonSerializedAttribute));

        private static bool HasAttribute(System.Reflection.MemberInfo member, Type filter) =>
            member.GetCustomAttributes(filter, false).Length != 0;
    }
}
