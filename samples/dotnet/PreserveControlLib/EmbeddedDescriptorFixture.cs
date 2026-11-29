public static class EmbeddedDescriptorTarget
{
    public static int DescriptorOnly() => 47;
    public static int DescriptorDisabled() => 48;
}

namespace PreserveControlLib
{
    public sealed class EmbeddedDescriptorTarget
    {
        public static int DescriptorOnly() => 0;
        public static int DescriptorMatrix(int[,] values) => 51;
        public int DescriptorValue { get; init; }
    }

    public sealed class DescriptorIndexers
    {
        public int this[int value] => IntIndexMarker(value);
        public int this[string value] => StringIndexMarker(value);
        private static int IntIndexMarker(int value) => value;
        private static int StringIndexMarker(string value) => value.Length;
    }
}

namespace EmbeddedDescriptorFixture
{
    public static class NamespaceTarget
    {
        public static int DescriptorNamespace() => 49;
    }
}
